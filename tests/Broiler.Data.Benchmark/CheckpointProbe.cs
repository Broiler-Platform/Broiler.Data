namespace Broiler.Data.Benchmark;

using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Broiler.Data.File;
using File = System.IO.File;

internal static class CheckpointProbe
{
    private const int Revisions = 128;
    private static readonly byte[] Small = Enumerable.Repeat((byte)2, 64).ToArray();
    private static readonly byte[] Mixed = Enumerable.Repeat((byte)3, 16 * 1024).ToArray();
    private static readonly byte[] Body = Enumerable.Repeat((byte)4, 1024 * 1024).ToArray();
    private static readonly byte[] RevisedBody = Enumerable.Repeat((byte)5, 1024 * 1024).ToArray();

    internal static int Run(string work, string path, int rows, string shape)
    {
        using var export = new StreamWriter(new FileStream(path, FileMode.CreateNew, FileAccess.Write)) { AutoFlush = true };
        for (int trial = -1; trial < 3; trial++)
        {
            int count = trial < 0 ? 1_000 : rows;
            string db = Path.Combine(work, "checkpoint.db");
            try
            {
                var (initialBytes, original) = Prepare(db, count, shape);
                OpenSample before = Open(db, count, shape);
                long oldLength = new FileInfo(db).Length;
                double checkpointMs, writerPause;
                long memory, peakManaged, tempBytes = 0;
                using (var store = new FileKeyValueStore(db))
                using (var launch = new ManualResetEventSlim())
                using (var trying = new ManualResetEventSlim())
                {
                    Task<double> writer = Task.Factory.StartNew(() =>
                    {
                        launch.Wait();
                        long start = Stopwatch.GetTimestamp();
                        trying.Set();
                        using var tx = store.BeginTransaction();
                        double elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                        tx.Rollback();
                        return elapsed;
                    }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
                    peakManaged = GC.GetTotalMemory(false);
                    long bytes = GC.GetAllocatedBytesForCurrentThread();
                    long start = Stopwatch.GetTimestamp();
                    try
                    {
                        store.Checkpoint(stage =>
                        {
                            if (stage == CheckpointStage.Requested)
                            {
                                launch.Set();
                                if (!trying.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("Writer did not start.");
                            }
                            if (stage == CheckpointStage.SnapshotFlushed)
                                tempBytes = new FileInfo(Directory.EnumerateFiles(work, "*.checkpoint.tmp").Single()).Length;
                            peakManaged = Math.Max(peakManaged, GC.GetTotalMemory(false));
                        });
                        checkpointMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                        memory = GC.GetAllocatedBytesForCurrentThread() - bytes;
                    }
                    finally
                    {
                        launch.Set();
                        writerPause = writer.GetAwaiter().GetResult();
                    }
                }

                OpenSample after = Open(db, count, shape);
                if (before.Checksum != after.Checksum || after.JournalBytes != 0 || before.JournalBytes <= 0 ||
                    tempBytes != new FileInfo(db).Length)
                    throw new InvalidDataException("Checkpoint did not preserve the complete logical fixture.");
                if (trial >= 0)
                {
                    using var process = Process.GetCurrentProcess();
                    var sample = new CheckpointSample(rows, shape, trial, initialBytes, original, oldLength,
                        tempBytes, checked(oldLength + tempBytes), checkpointMs, writerPause, memory, peakManaged,
                        process.PeakWorkingSet64, before, after);
                    export.WriteLine(JsonSerializer.Serialize(sample, CheckpointJson.Default.CheckpointSample));
                }
            }
            finally
            {
                File.Delete(db);
                File.Delete(db + ".lock");
                foreach (string candidate in Directory.EnumerateFiles(work, "*.checkpoint.tmp")) File.Delete(candidate);
            }
        }
        return 0;
    }

    private static (long Initial, long Original) Prepare(string path, int count, string shape)
    {
        using var store = new FileKeyValueStore(path, useJournal: true);
        long original = new FileInfo(path).Length;
        for (int begin = 0; begin < count; begin += 1000)
        {
            using var batch = store.BeginTransaction();
            for (int i = begin; i < Math.Min(begin + 1000, count); i++)
                batch.Put(Key(i), InitialValue(i, shape));
            batch.Commit();
        }
        long initial = new FileInfo(path).Length;
        for (int i = 0; i < Revisions; i++)
        {
            using var batch = store.BeginTransaction();
            batch.Delete(Key(i));
            batch.Put(Key(count + i), [(byte)i]);
            for (int j = 0; j < 4; j++)
                batch.Put(Key(Revisions + i * 4 + j), [(byte)i, (byte)j, 1]);
            if (shape == "blob" && i % 16 == 0) batch.Put(Key(800), RevisedBody);
            batch.Commit();
        }
        return (initial, original);
    }

    private static OpenSample Open(string path, int count, string shape)
    {
        double replay = 0;
        long replayStart = 0, bytes = GC.GetAllocatedBytesForCurrentThread(), start = Stopwatch.GetTimestamp();
        string checksum;
        long allocated;
        double elapsed;
        using (var store = new FileKeyValueStore(path, beforeSnapshotWrite: null, journalFault: stage =>
        {
            if (stage == JournalStage.ReplayStarted) replayStart = Stopwatch.GetTimestamp();
            else if (stage == JournalStage.ReplayFinished) replay = Stopwatch.GetElapsedTime(replayStart).TotalMilliseconds;
        }))
        {
            elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            allocated = GC.GetAllocatedBytesForCurrentThread() - bytes;
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            if (store.Count != count) throw new InvalidDataException("Recovered key count is incorrect.");
            for (int i = 0; i < count + Revisions; i++)
            {
                string key = Key(i);
                if (i < Revisions)
                {
                    if (store.Contains(key)) throw new InvalidDataException("Deleted key reappeared.");
                    continue;
                }
                if (!store.TryGetImmutablePayload(key, out byte[]? actual) || !Expected(i, count, shape, actual))
                    throw new InvalidDataException($"Recovered value for {key} is incorrect.");
                hash.AppendData(actual);
            }
            checksum = Convert.ToHexString(hash.GetHashAndReset());
        }

        using var raw = File.OpenRead(path);
        JournalHeader header = TransactionJournal.ReadHeader(raw);
        long journalBytes = raw.Length - raw.Position - header.SnapshotLength;
        return new OpenSample(elapsed, replay, allocated, header.SnapshotLength, journalBytes, checksum);
    }

    private static bool Expected(int id, int count, string shape, ReadOnlySpan<byte> actual)
    {
        if (id >= count) return actual.Length == 1 && actual[0] == id - count;
        int revised = id - Revisions;
        if (revised < Revisions * 4)
            return actual.Length == 3 && actual[0] == revised / 4 && actual[1] == revised % 4 && actual[2] == 1;
        return actual.SequenceEqual(shape == "blob" && id == 800 ? RevisedBody : InitialValue(id, shape));
    }

    private static byte[] InitialValue(int id, string shape) => shape switch
    {
        "mixed" when id % 128 == 0 => Mixed,
        "blob" when id % 4096 == 800 => Body,
        _ => Small
    };

    private static string Key(int id) => id.ToString(CultureInfo.InvariantCulture);
}

internal sealed record OpenSample(double OpenMs, double ReplayMs, long AllocatedBytes, long SnapshotBytes,
    long JournalBytes, string Checksum);
internal sealed record CheckpointSample(int Rows, string Shape, int Trial, long InitialBytes, long EmptyBytes,
    long BeforeFileBytes, long TempBytes, long CombinedPeakDiskBytes, double CheckpointMs, double WriterPauseMs,
    long AllocatedBytes, long SampledPeakManagedBytes, long PeakWorkingSet, OpenSample Before, OpenSample After);

[JsonSerializable(typeof(CheckpointSample))]
internal partial class CheckpointJson : JsonSerializerContext;
