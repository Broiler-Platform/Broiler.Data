namespace Broiler.Data.Benchmark;

using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Broiler.Data.AdoNet;
using Broiler.Data.File;
using Microsoft.Data.Sqlite;
using File = System.IO.File;
using static Broiler.Data.Benchmark.BenchmarkMatrix;

internal static class PayloadBenchmark
{
    private const string Subject = "payload diagnostic";

    internal static int Run(string[] args)
    {
        if (args is not [string output, string work, string engine, string cap])
            throw new ArgumentException("Expected --payload OUTPUT WORK ENGINE MAX-INPUT-MIB.");
        if (engine is not ("snapshot" or "journal" or "sqlite-delete" or "sqlite-wal"))
            throw new ArgumentException("Unsupported persistence mode.");
        long limit = int.Parse(cap, CultureInfo.InvariantCulture) * 1024L * 1024L;
        bool sqlite = engine.StartsWith("sqlite", StringComparison.Ordinal);
        using var export = new StreamWriter(new FileStream(output, FileMode.CreateNew, FileAccess.Write)) { AutoFlush = true };
        bool failed = false;
        int caseNumber = 0;
        var cases = from size in new[] { 0, 1024, 10 * 1024, 100 * 1024, 1024 * 1024, 5 * 1024 * 1024 }
                    from rows in new[] { 1, 32, 256 }
                    select (Size: size, Rows: rows, Seed: 0, Indexed: true);
        var transactions = from count in new[] { 1, 10, 100, 1_000, 10_000 }
                           from indexed in new[] { false, true }
                           select (Size: 0, Rows: count, Seed: 10_000, Indexed: indexed);
        foreach (var group in cases.Concat(transactions))
        {
            long logical = (8L + Encoding.UTF8.GetByteCount(Subject) + group.Size) * group.Rows;
            string path = Path.Combine(work, $"payload-{caseNumber++}.db");
            if (logical > limit)
            {
                Write("case", "skipped", "Logical input limit exceeded.", null);
                continue;
            }

            try
            {
                // A separate immutable fixture buffer is created outside all timed operations.
                byte[]? body = group.Size == 0 ? null : new byte[group.Size];
                if (body != null) new Random(Seed).NextBytes(body);
                byte[]? expected = body == null ? null : SHA256.HashData(body);
                using (DbConnection db = Open())
                {
                    using var schema = Command(db, "CREATE TABLE msg (uid INTEGER NOT NULL, subject TEXT NOT NULL, body BLOB)");
                    schema.ExecuteNonQuery();
                    if (group.Indexed)
                    {
                        using var index = Command(db, "CREATE INDEX by_uid ON msg (uid)");
                        index.ExecuteNonQuery();
                    }
                    if (group.Seed > 0)
                    {
                        using var seed = db.BeginTransaction();
                        Insert(db, seed, 1, group.Seed, null);
                        seed.Commit();
                    }

                    // Warm the execution path without writing. Report separate committed and transactional reads.
                    using (var warm = Command(db, "SELECT uid FROM msg WHERE uid=0")) warm.ExecuteScalar();
                    if (group.Seed > 0) Record("committed_miss", () => Miss(db, null));
                    using (var tx = db.BeginTransaction())
                    {
                        if (group.Seed > 0) Record("transaction_miss_before", () => Miss(db, tx));
                        Record("stage", () => Insert(db, tx, group.Seed + 1, group.Rows, body));
                        Record("transaction_miss_after", () => Miss(db, tx));
                        Record("commit", tx.Commit);
                    }
                    // This is a separate forced-GC diagnostic, outside mutation timing.
                    Record("retained_with_connection", () => GC.GetTotalMemory(forceFullCollection: true));
                }

                DbConnection? reopened = null;
                Record("reopen", () => reopened = Open());
                using (reopened!)
                using (var command = Command(reopened!, $"SELECT uid, subject, body FROM msg WHERE uid>{group.Seed}"))
                using (var reader = command.ExecuteReader())
                {
                    var seen = new HashSet<long>();
                    while (reader.Read())
                    {
                        long uid = reader.GetInt64(0);
                        if (!seen.Add(uid) || uid <= group.Seed || uid > group.Seed + group.Rows || reader.GetString(1) != Subject)
                            throw new InvalidDataException("Reopened indexed membership differs.");
                        if (expected == null ? !reader.IsDBNull(2) :
                            reader.IsDBNull(2) || !SHA256.HashData((byte[])reader.GetValue(2)).AsSpan().SequenceEqual(expected))
                            throw new InvalidDataException("Reopened payload digest differs.");
                    }
                    if (seen.Count != group.Rows) throw new InvalidDataException("Incorrect reopened row count.");
                }

                long? serialized = null;
                long? membership = null;
                if (!sqlite)
                {
                    using var store = new FileKeyValueStore(path);
                    long bytes = 0;
                    for (int id = group.Seed + 1; id <= group.Seed + group.Rows; id++)
                        bytes += store.Get($"data.msg.rec.{id}").LongLength;
                    serialized = bytes;
                    membership = store.Get("sys.table.msg").LongLength;
                }
                Write("verified", "passed", null, null, serialized, membership);
            }
            catch (Exception ex)
            {
                failed = true;
                Write("case", "failed", ex.ToString(), null);
            }
            finally
            {
                foreach (string file in Directory.EnumerateFiles(work, Path.GetFileName(path) + "*"))
                    File.Delete(file);
            }

            void Record(string phase, Action body)
            {
                using var process = Process.GetCurrentProcess();
                long beforeMain = Length(path), beforeFootprint = Footprint(path);
                long? beforeIo = ProcessIo.Writes(process);
                var gc = new[] { GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2) };
                long alloc = GC.GetTotalAllocatedBytes(precise: true);
                long start = Stopwatch.GetTimestamp();
                body();
                double ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                long allocated = GC.GetTotalAllocatedBytes(precise: true) - alloc;
                long? io = ProcessIo.Writes(process) - beforeIo;
                process.Refresh();
                Write(phase, "observed", null, new PayloadSample(ms, allocated,
                    GC.CollectionCount(0) - gc[0], GC.CollectionCount(1) - gc[1], GC.CollectionCount(2) - gc[2],
                    process.PeakWorkingSet64, GC.GetTotalMemory(false), GC.GetGCMemoryInfo().GenerationInfo[3].SizeAfterBytes,
                    engine == "journal" ? Length(path) - beforeMain : null, Footprint(path), Footprint(path) - beforeFootprint, io));
            }

            void Write(string phase, string status, string? reason, PayloadSample? sample,
                long? serialized = null, long? membership = null) =>
                export.WriteLine(JsonSerializer.Serialize(new PayloadResult(engine, group.Size, group.Rows, group.Seed,
                    group.Indexed, logical, phase, status, reason, sample, serialized, membership), PayloadJson.Default.PayloadResult));

            DbConnection Open()
            {
                DbConnection db = sqlite
                    ? new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ConnectionString)
                    : new BroilerConnection(new BroilerConnectionStringBuilder { DataSource = path, UseJournal = engine == "journal" }.ConnectionString);
                try
                {
                    db.Open();
                    if (sqlite)
                    {
                        using var journal = Command(db, engine == "sqlite-wal" ? "PRAGMA journal_mode=WAL" : "PRAGMA journal_mode=DELETE");
                        if (!string.Equals(journal.ExecuteScalar() as string, engine[7..], StringComparison.OrdinalIgnoreCase))
                            throw new InvalidDataException("SQLite journal mode differs.");
                        using var full = Command(db, "PRAGMA synchronous=FULL");
                        full.ExecuteNonQuery();
                    }
                    return db;
                }
                catch
                {
                    db.Dispose();
                    throw;
                }
            }
        }
        return failed ? 1 : 0;
    }

    private static void Miss(DbConnection db, DbTransaction? tx)
    {
        using var command = Command(db, "SELECT uid FROM msg WHERE uid=@id", tx);
        Add(command, "@id", 0L);
        if (command.ExecuteScalar() != null) throw new InvalidDataException("Missing key was found.");
    }

    private static void Insert(DbConnection db, DbTransaction tx, int first, int count, byte[]? body)
    {
        using var command = Command(db, "INSERT INTO msg VALUES (@id,@subject,@body)", tx);
        Add(command, "@id", 0L);
        Add(command, "@subject", Subject);
        Add(command, "@body", (object?)body ?? DBNull.Value);
        command.Prepare();
        for (int i = first; i < first + count; i++)
        {
            command.Parameters[0].Value = (long)i;
            if (command.ExecuteNonQuery() != 1) throw new InvalidDataException("Insert failed.");
        }
    }

    internal static long Footprint(string path) => Length(path) + Length(path + "-wal") + Length(path + "-shm") + Length(path + "-journal");
    private static long Length(string path) => File.Exists(path) ? new FileInfo(path).Length : 0;
}

internal static class ProcessIo
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Counters
    {
        public ulong ReadOperations, WriteOperations, OtherOperations, ReadBytes, WriteBytes, OtherBytes;
    }

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessIoCounters(IntPtr process, out Counters counters);

    internal static long? Writes(Process process) =>
        OperatingSystem.IsWindows() && GetProcessIoCounters(process.Handle, out var counters) ? (long)counters.WriteBytes : null;
}

internal sealed record PayloadSample(double Ms, long AllocatedBytes, int Gen0, int Gen1, int Gen2, long PeakWorkingSet,
    long ManagedEstimate, long LastGcLohBytes, long? JournalBytes, long FileBytes, long FileGrowth, long? ProcessWriteBytes);
internal sealed record PayloadResult(string Engine, int BodyBytes, int Count, int SeedRows, bool Indexed, long LogicalInputBytes,
    string Phase, string Status, string? Reason, PayloadSample? Sample, long? SerializedRows, long? MembershipBytes);
[JsonSerializable(typeof(PayloadResult))]
internal partial class PayloadJson : JsonSerializerContext;
