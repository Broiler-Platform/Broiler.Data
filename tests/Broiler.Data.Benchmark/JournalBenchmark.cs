namespace Broiler.Data.Benchmark;

using System.Diagnostics;
using System.Globalization;
using Broiler.Data.AdoNet;
using Broiler.Data.File;
using Broiler.Data.Tables;
using File = System.IO.File;

internal static class JournalBenchmark
{
    internal static int Run(string format, int rows)
    {
        if (format is not ("v1" or "journal") || rows < 64)
            throw new ArgumentException("Expected v1 or journal and at least 64 rows.");

        bool journal = format == "journal";
        string directory = Directory.CreateTempSubdirectory("broiler-journal-bench-").FullName;
        string path = Path.Combine(directory, "data.bdb");
        string cleanPath = Path.Combine(directory, "clean.bdb");
        string payload = new('x', 128);
        try
        {
            using (var seed = Open(path))
            {
                seed.TableDatabase.CreateTable(new TableSchema("T", [new ColumnDefinition("value", DataType.Text)]));
                using var batch = seed.TableDatabase.BeginTransaction();
                for (int i = 0; i < rows; i++) batch.Insert("T", new Record(payload));
                batch.Commit();
            }

            using (Open(path, journal)) { }
            File.Copy(path, cleanPath);
            long initialLength = new FileInfo(path).Length;
            Console.WriteLine(FormattableString.Invariant($"format={format},rows={rows},base_bytes={initialLength}"));

            var measurements = Enumerable.Range(0, 4).Select(_ => new List<Sample>()).ToArray();
            using (var db = Open(path))
            {
                var table = db.TableDatabase.GetTable("T");
                for (int repeat = 0; repeat < 6; repeat++)
                {
                    long id = 0;
                    Record update = new(payload + repeat.ToString(CultureInfo.InvariantCulture));
                    Sample insert = Measure(() => id = table.Insert(new Record(payload)), path, journal);
                    Sample modify = Measure(() => table.Update(1, update), path, journal);
                    Sample delete = Measure(() => table.Delete(id), path, journal);
                    Sample transaction = Measure(() =>
                    {
                        using var batch = db.TableDatabase.BeginTransaction();
                        for (int row = 1; row <= 64; row++) batch.Update("T", row, update);
                        batch.Commit();
                    }, path, journal);
                    if (repeat == 0) continue;
                    measurements[0].Add(insert);
                    measurements[1].Add(modify);
                    measurements[2].Add(delete);
                    measurements[3].Add(transaction);
                }
            }

            string[] names = ["insert", "update", "delete", "update64"];
            for (int i = 0; i < names.Length; i++) Print(names[i], measurements[i]);

            // Warm both caches. Interleave samples so base-only and replay openings see comparable conditions.
            using (Open(path)) { }
            using (Open(cleanPath)) { }
            var clean = new List<Sample>();
            var reopen = new List<Sample>();
            for (int i = 0; i < 5; i++)
            {
                clean.Add(Measure(() => { using var db = Open(cleanPath); }));
                reopen.Add(Measure(() => { using var db = Open(path); }));
            }
            Print("base_open", clean);
            Print("reopen", reopen);
            if (journal)
            {
                var replay = new List<Sample>();
                long started = 0;
                long allocated = 0;
                void ObserveReplay(JournalStage stage)
                {
                    if (stage == JournalStage.ReplayStarted)
                    {
                        allocated = GC.GetAllocatedBytesForCurrentThread();
                        started = Stopwatch.GetTimestamp();
                    }
                    else if (stage == JournalStage.ReplayFinished)
                    {
                        replay.Add(new Sample(Stopwatch.GetElapsedTime(started).TotalMilliseconds,
                            GC.GetAllocatedBytesForCurrentThread() - allocated, 0));
                    }
                }

                for (int i = 0; i < 5; i++)
                {
                    using var store = new FileKeyValueStore(path, beforeSnapshotWrite: null, journalFault: ObserveReplay);
                }
                Print("replay", replay);
            }
            using var process = Process.GetCurrentProcess();
            long growth = journal ? new FileInfo(path).Length - initialLength : 0;
            Console.WriteLine(FormattableString.Invariant($"journal_growth={growth},peak_working_set={process.PeakWorkingSet64},reopen_minus_base_ms={Median(reopen.Select(x => x.Milliseconds)) - Median(clean.Select(x => x.Milliseconds)):F3}"));
            return 0;
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static BroilerConnection Open(string path, bool journal = false)
    {
        var connection = new BroilerConnection(new BroilerConnectionStringBuilder { DataSource = path, UseJournal = journal }.ConnectionString);
        connection.Open();
        return connection;
    }

    private static Sample Measure(Action action, string? path = null, bool journal = false)
    {
        long before = path == null ? 0 : new FileInfo(path).Length;
        long allocated = GC.GetAllocatedBytesForCurrentThread();
        long started = Stopwatch.GetTimestamp();
        action();
        double elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        long allocations = GC.GetAllocatedBytesForCurrentThread() - allocated;
        long bytes = path == null ? 0 : new FileInfo(path).Length - (journal ? before : 0);
        return new Sample(elapsed, allocations, bytes);
    }

    private static void Print(string operation, List<Sample> samples) =>
        Console.WriteLine(FormattableString.Invariant(
            $"operation={operation},ms={Median(samples.Select(x => x.Milliseconds)):F3},managed_bytes={Median(samples.Select(x => x.Allocations))},written_bytes={Median(samples.Select(x => x.Bytes))}"));

    private static T Median<T>(IEnumerable<T> values) => values.Order().ElementAt(2);

    private readonly record struct Sample(double Milliseconds, long Allocations, long Bytes);
}
