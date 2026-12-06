namespace Broiler.Data.Benchmark;

using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;
using Broiler.Data.File;

internal static class LargeCheckpointPauseProbe
{
    private const int BodySize = 1024 * 1024;
    private const int BodyCount = 256;
    private const long CandidateLimit = 320L * 1024 * 1024;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    internal static int Run(string work)
    {
        byte[] body = new byte[BodySize];
        new Random(1729).NextBytes(body);
        for (int trial = 0; trial < 8; trial++)
        {
            var directory = Directory.CreateDirectory(Path.Combine(work, Guid.NewGuid().ToString("N")));
            try
            {
                string path = Path.Combine(directory.FullName, "mail.bdb");
                using var store = new FileKeyValueStore(path, useJournal: true, useLargeJournal: true);
                for (int i = 0; i < BodyCount; i++)
                {
                    BinaryPrimitives.WriteInt32LittleEndian(body, i);
                    store.Put(Key(i), body);
                }

                using var capture = new WriterAttempt(store);
                using var publication = new WriterAttempt(store);
                var elapsed = Stopwatch.StartNew();
                if (!store.Checkpoint(stage =>
                {
                    if (stage == CheckpointStage.Requested) capture.Start();
                    if (stage == CheckpointStage.SnapshotWriting) capture.Wait();
                    if (stage == CheckpointStage.Installing) publication.Start();
                }, maximumTemporaryBytes: CandidateLimit))
                    throw new InvalidDataException("Expected the candidate to be installed.");

                double checkpointMs = elapsed.Elapsed.TotalMilliseconds;
                double captureMs = capture.Wait(), publicationMs = publication.Wait();
                for (int i = 0; i < BodyCount; i++)
                {
                    BinaryPrimitives.WriteInt32LittleEndian(body, i);
                    if (!SHA256.HashData(store.Get(Key(i))).AsSpan().SequenceEqual(SHA256.HashData(body)))
                        throw new InvalidDataException($"Checkpoint payload {i} differs.");
                }

                Console.WriteLine(FormattableString.Invariant(
                    $"trial={trial} checkpoint_ms={checkpointMs:F3} capture_wait_ms={captureMs:F3} install_wait_ms={publicationMs:F3} candidate_bytes={new FileInfo(path).Length}"));
            }
            finally
            {
                directory.Delete(recursive: true);
            }
        }

        return 0;
    }

    private static string Key(int id) => $"message/{id}";

    private sealed class WriterAttempt : IDisposable
    {
        private readonly ManualResetEventSlim _launch = new();
        private readonly ManualResetEventSlim _trying = new();
        private readonly Task<double> _writer;

        internal WriterAttempt(FileKeyValueStore store)
        {
            _writer = Task.Factory.StartNew(() =>
            {
                _launch.Wait();
                long start = Stopwatch.GetTimestamp();
                _trying.Set();
                using var tx = store.BeginTransaction();
                double pause = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                tx.Rollback();
                return pause;
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }

        internal void Start()
        {
            _launch.Set();
            if (!_trying.Wait(Timeout)) throw new TimeoutException("The writer did not start.");
        }

        internal double Wait() => _writer.WaitAsync(Timeout).GetAwaiter().GetResult();

        public void Dispose()
        {
            _launch.Set();
            try { _writer.GetAwaiter().GetResult(); }
            finally
            {
                _trying.Dispose();
                _launch.Dispose();
            }
        }
    }
}
