namespace Broiler.Data.Benchmark;

using System.Diagnostics;
using System.Globalization;
using Broiler.Data.AdoNet;
using Microsoft.Data.Sqlite;

public static class Program
{
    private const int RecordCount = 1000;
    private const int WarmupIterations = 1;
    private const int MeasuredIterations = 7;

    public record BenchmarkResult(
        string Engine,
        double CreateMs,
        long CreateAllocBytes,
        double InsertMs,
        long InsertAllocBytes,
        double PointLookupMs,
        long PointLookupAllocBytes,
        double IndexedLookupMs,
        long IndexedLookupAllocBytes,
        double UpdateMs,
        long UpdateAllocBytes,
        double DeleteMs,
        long DeleteAllocBytes,
        double ReopenMs,
        long ReopenAllocBytes,
        long FileSizeBytes,
        long PeakWorkingSetBytes,
        long ManagedHeapBytes);

    public static int Main(string[] args)
    {
        if (args is ["--optimization", string optimizationWork, string optimizationOutput])
        {
            return OptimizationProbe.Run(optimizationWork, optimizationOutput);
        }

        if (args is ["--payload", ..])
        {
            return PayloadBenchmark.Run(args[1..]);
        }

        if (args is ["--large-journal-capacity", string recordsText])
        {
            return LargeJournalCapacityProbe.Run(int.Parse(recordsText, CultureInfo.InvariantCulture));
        }

        if (args is ["--large-checkpoint-pause", string pauseWork])
        {
            return LargeCheckpointPauseProbe.Run(pauseWork);
        }

        if (args is ["--checkpoint-matrix", string checkpointWork, string checkpointOutput, string rows, string shape])
        {
            return CheckpointProbe.Run(checkpointWork, checkpointOutput,
                int.Parse(rows, System.Globalization.CultureInfo.InvariantCulture), shape);
        }

        if (args is ["--recovery-matrix", string child, string report, string directory])
        {
            return RecoveryMatrix.Run(child, report, directory);
        }

        if (args is ["--benchmark-startup", string engine, string startupPath])
        {
            return MatrixFixture.Startup(engine, startupPath);
        }

        if (args is ["--matrix", ..])
        {
            return BenchmarkMatrix.Run(args[1..]);
        }

        if (args is ["--journal-c1", string format, string records])
        {
            return JournalBenchmark.Run(format, int.Parse(records, CultureInfo.InvariantCulture));
        }

        int iterations = MeasuredIterations;
        string mode = "both";
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--iterations" && i + 1 < args.Length && int.TryParse(args[i + 1], out int parsed) && parsed >= 1)
            {
                iterations = parsed;
                i++;
            }
            else if (args[i] == "--engine" && i + 1 < args.Length)
            {
                mode = args[i + 1].ToLowerInvariant();
                i++;
            }
            else if (args[i] == "--profile-reopen")
            {
                mode = "profile-reopen";
            }
            else if (args[i] == "--mail-workload")
            {
                mode = "mail-workload";
            }
            else if (args[i] == "--scalability")
            {
                mode = "scalability";
            }
            else if (args[i] == "--alloc-profile")
            {
                mode = "alloc-profile";
            }
            else if (args[i] == "--sqlite-variants")
            {
                mode = "sqlite-variants";
            }
        }

        if (mode == "profile-reopen")
        {
            return RunReopenProfile();
        }

        if (mode == "mail-workload")
        {
            return RunMailWorkloadBenchmark(iterations);
        }

        if (mode == "scalability")
        {
            return RunScalabilityBenchmark();
        }

        if (mode == "alloc-profile")
        {
            return RunAllocationProfile();
        }

        if (mode == "sqlite-variants")
        {
            return RunSqliteVariantsBenchmark(iterations);
        }

        Console.WriteLine("============================================================================");
        Console.WriteLine("Broiler.Data vs SQLite Fair Baseline Benchmark (Release, Multi-Iteration)");
        Console.WriteLine("============================================================================");
        Console.WriteLine($"Platform: {Environment.OSVersion} | .NET: {Environment.Version}");
        Console.WriteLine($"Records: {RecordCount} | Warmup: {WarmupIterations} | Measured: {iterations} (reporting median)");
        Console.WriteLine("Parity: Pooling=False, PRAGMA synchronous=FULL, journal_mode=DELETE, 2 indexes (Id, Sender)");
        Console.WriteLine();

        string tempDir = Path.Combine(Path.GetTempPath(), "broiler_benchmarks_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);

        try
        {
            BenchmarkResult? broilerMedian = null;
            BenchmarkResult? sqliteMedian = null;

            if (mode is "both" or "broiler")
            {
                for (int w = 0; w < WarmupIterations; w++)
                {
                    string path = Path.Combine(tempDir, $"warm_broiler_{w}.bdb");
                    _ = RunBroilerIteration(path);
                }

                var broilerRuns = new List<BenchmarkResult>(iterations);
                for (int i = 0; i < iterations; i++)
                {
                    string path = Path.Combine(tempDir, $"bench_broiler_{i}.bdb");
                    broilerRuns.Add(RunBroilerIteration(path));
                }
                broilerMedian = ComputeMedian("Broiler.Data", broilerRuns);
            }

            if (mode is "both" or "sqlite")
            {
                for (int w = 0; w < WarmupIterations; w++)
                {
                    string path = Path.Combine(tempDir, $"warm_sqlite_{w}.db");
                    _ = RunSqliteIteration(path);
                }

                var sqliteRuns = new List<BenchmarkResult>(iterations);
                for (int i = 0; i < iterations; i++)
                {
                    string path = Path.Combine(tempDir, $"bench_sqlite_{i}.db");
                    sqliteRuns.Add(RunSqliteIteration(path));
                }
                sqliteMedian = ComputeMedian("SQLite", sqliteRuns);
            }

            if (broilerMedian != null && sqliteMedian != null)
            {
                PrintComparison(broilerMedian, sqliteMedian);
            }
            else if (broilerMedian != null)
            {
                PrintSingle(broilerMedian);
            }
            else if (sqliteMedian != null)
            {
                PrintSingle(sqliteMedian);
            }

            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Benchmark failed: {ex}");
            return 1;
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }
    }

    private static BenchmarkResult RunBroilerIteration(string dbPath)
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        // 1. Creation (single transaction or DDL script)
        long memBefore = GC.GetTotalAllocatedBytes(precise: true);
        long sw = Stopwatch.GetTimestamp();

        using var conn = new BroilerConnection($"Data Source={dbPath};");
        conn.Open();

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = @"
                CREATE TABLE Messages (
                    Id INTEGER NOT NULL,
                    FolderId INTEGER NOT NULL,
                    Sender TEXT NOT NULL,
                    Subject TEXT NOT NULL,
                    Body TEXT,
                    IsRead BOOLEAN NOT NULL,
                    ReceivedTimestamp INTEGER NOT NULL
                );
                CREATE INDEX idx_msg_id ON Messages (Id);
                CREATE INDEX idx_msg_sender ON Messages (Sender);";
            cmd.ExecuteNonQuery();
        }

        double createMs = Stopwatch.GetElapsedTime(sw).TotalMilliseconds;
        long createAlloc = GC.GetTotalAllocatedBytes(precise: true) - memBefore;

        // 2. Inserts in transaction
        memBefore = GC.GetTotalAllocatedBytes(precise: true);
        sw = Stopwatch.GetTimestamp();

        using (var tx = conn.BeginTransaction())
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = @"
                INSERT INTO Messages (Id, FolderId, Sender, Subject, Body, IsRead, ReceivedTimestamp)
                VALUES (@id, @f, @s, @sub, @b, @r, @ts);";

            var pId = cmd.Parameters.Add(new BroilerParameter("@id", 0L));
            var pF = cmd.Parameters.Add(new BroilerParameter("@f", 0L));
            var pS = cmd.Parameters.Add(new BroilerParameter("@s", ""));
            var pSub = cmd.Parameters.Add(new BroilerParameter("@sub", ""));
            var pB = cmd.Parameters.Add(new BroilerParameter("@b", ""));
            var pR = cmd.Parameters.Add(new BroilerParameter("@r", false));
            var pTs = cmd.Parameters.Add(new BroilerParameter("@ts", 0L));

            for (int i = 1; i <= RecordCount; i++)
            {
                pId.Value = (long)i;
                pF.Value = (long)(i % 5 + 1);
                pS.Value = $"user{i % 20}@example.com";
                pSub.Value = $"Email Subject #{i}: Work update and project notes";
                pB.Value = (i % 5 == 0) ? DBNull.Value : (object)$"Body content for message {i} with some details.";
                pR.Value = (i % 2 == 0);
                pTs.Value = 1700000000L + i;

                cmd.ExecuteNonQuery();
            }

            tx.Commit();
        }

        double insertMs = Stopwatch.GetElapsedTime(sw).TotalMilliseconds;
        long insertAlloc = GC.GetTotalAllocatedBytes(precise: true) - memBefore;

        // 3. Point Lookups (1,000 queries)
        memBefore = GC.GetTotalAllocatedBytes(precise: true);
        sw = Stopwatch.GetTimestamp();

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT Subject, Sender FROM Messages WHERE Id = @id;";
            var pId = cmd.Parameters.Add(new BroilerParameter("@id", 0L));

            for (int i = 1; i <= RecordCount; i++)
            {
                pId.Value = (long)i;
                using var reader = cmd.ExecuteReader();
                if (!reader.Read()) throw new InvalidOperationException($"Missing Id {i}");
                _ = reader.GetString(0);
                _ = reader.GetString(1);
            }
        }

        double pointLookupMs = Stopwatch.GetElapsedTime(sw).TotalMilliseconds;
        long pointLookupAlloc = GC.GetTotalAllocatedBytes(precise: true) - memBefore;

        // 4. Indexed Lookups (1,000 queries x 50 rows = 50,000 rows returned)
        memBefore = GC.GetTotalAllocatedBytes(precise: true);
        sw = Stopwatch.GetTimestamp();

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT Id, Subject FROM Messages WHERE Sender = @s;";
            var pS = cmd.Parameters.Add(new BroilerParameter("@s", ""));

            long count = 0;
            for (int i = 1; i <= RecordCount; i++)
            {
                pS.Value = $"user{i % 20}@example.com";
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    _ = reader.GetInt64(0);
                    count++;
                }
            }
            if (count != RecordCount * 50) throw new InvalidOperationException($"Expected {RecordCount * 50} rows, got {count}");
        }

        double indexedLookupMs = Stopwatch.GetElapsedTime(sw).TotalMilliseconds;
        long indexedLookupAlloc = GC.GetTotalAllocatedBytes(precise: true) - memBefore;

        // 5. Updates (1,000 rows, 1 tx)
        memBefore = GC.GetTotalAllocatedBytes(precise: true);
        sw = Stopwatch.GetTimestamp();

        using (var tx = conn.BeginTransaction())
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "UPDATE Messages SET IsRead = @read WHERE Id = @id;";
            var pRead = cmd.Parameters.Add(new BroilerParameter("@read", true));
            var pId = cmd.Parameters.Add(new BroilerParameter("@id", 0L));

            for (int i = 1; i <= RecordCount; i++)
            {
                pId.Value = (long)i;
                pRead.Value = (i % 2 != 0);
                cmd.ExecuteNonQuery();
            }

            tx.Commit();
        }

        double updateMs = Stopwatch.GetElapsedTime(sw).TotalMilliseconds;
        long updateAlloc = GC.GetTotalAllocatedBytes(precise: true) - memBefore;

        // 6. Deletes (250 rows, 1 tx)
        memBefore = GC.GetTotalAllocatedBytes(precise: true);
        sw = Stopwatch.GetTimestamp();

        using (var tx = conn.BeginTransaction())
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "DELETE FROM Messages WHERE Id = @id;";
            var pId = cmd.Parameters.Add(new BroilerParameter("@id", 0L));

            for (int i = 1; i <= RecordCount / 4; i++)
            {
                pId.Value = (long)i;
                cmd.ExecuteNonQuery();
            }

            tx.Commit();
        }

        double deleteMs = Stopwatch.GetElapsedTime(sw).TotalMilliseconds;
        long deleteAlloc = GC.GetTotalAllocatedBytes(precise: true) - memBefore;

        conn.Close();

        long fileSizeBytes = new FileInfo(dbPath).Length;

        // 7. Reopening (fresh connection from disk + single query)
        memBefore = GC.GetTotalAllocatedBytes(precise: true);
        sw = Stopwatch.GetTimestamp();

        using (var conn2 = new BroilerConnection($"Data Source={dbPath};"))
        {
            conn2.Open();
            using var cmd = conn2.CreateCommand();
            cmd.CommandText = "SELECT Subject FROM Messages WHERE Id = @id;";
            cmd.Parameters.Add(new BroilerParameter("@id", (long)(RecordCount / 2)));
            using var reader = cmd.ExecuteReader();
            if (!reader.Read()) throw new InvalidOperationException("Missing row after reopen");
            _ = reader.GetString(0);
            conn2.Close();
        }

        double reopenMs = Stopwatch.GetElapsedTime(sw).TotalMilliseconds;
        long reopenAlloc = GC.GetTotalAllocatedBytes(precise: true) - memBefore;

        using var proc = Process.GetCurrentProcess();
        long peakWs = proc.PeakWorkingSet64;
        long managedHeap = GC.GetTotalMemory(forceFullCollection: false);

        return new BenchmarkResult(
            "Broiler.Data",
            createMs, createAlloc,
            insertMs, insertAlloc,
            pointLookupMs, pointLookupAlloc,
            indexedLookupMs, indexedLookupAlloc,
            updateMs, updateAlloc,
            deleteMs, deleteAlloc,
            reopenMs, reopenAlloc,
            fileSizeBytes,
            peakWs,
            managedHeap);
    }

    private static BenchmarkResult RunSqliteIteration(string dbPath)
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        // Pooling=False ensures Close() and reopen actually close and reopen the file handle.
        string cs = new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString();

        // 1. Creation (equivalent FULL durability & DELETE journal mode)
        long memBefore = GC.GetTotalAllocatedBytes(precise: true);
        long sw = Stopwatch.GetTimestamp();

        using var conn = new SqliteConnection(cs);
        conn.Open();

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "PRAGMA synchronous = FULL; PRAGMA journal_mode = DELETE;";
            cmd.ExecuteNonQuery();

            cmd.CommandText = @"
                CREATE TABLE Messages (
                    Id INTEGER NOT NULL PRIMARY KEY,
                    FolderId INTEGER NOT NULL,
                    Sender TEXT NOT NULL,
                    Subject TEXT NOT NULL,
                    Body TEXT,
                    IsRead BOOLEAN NOT NULL,
                    ReceivedTimestamp INTEGER NOT NULL
                );
                CREATE INDEX idx_msg_sender ON Messages (Sender);";
            cmd.ExecuteNonQuery();
        }

        double createMs = Stopwatch.GetElapsedTime(sw).TotalMilliseconds;
        long createAlloc = GC.GetTotalAllocatedBytes(precise: true) - memBefore;

        // 2. Inserts in transaction
        memBefore = GC.GetTotalAllocatedBytes(precise: true);
        sw = Stopwatch.GetTimestamp();

        using (var tx = conn.BeginTransaction())
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = @"
                INSERT INTO Messages (Id, FolderId, Sender, Subject, Body, IsRead, ReceivedTimestamp)
                VALUES (@id, @f, @s, @sub, @b, @r, @ts);";

            var pId = cmd.Parameters.Add(new SqliteParameter("@id", 0L));
            var pF = cmd.Parameters.Add(new SqliteParameter("@f", 0L));
            var pS = cmd.Parameters.Add(new SqliteParameter("@s", ""));
            var pSub = cmd.Parameters.Add(new SqliteParameter("@sub", ""));
            var pB = cmd.Parameters.Add(new SqliteParameter("@b", ""));
            var pR = cmd.Parameters.Add(new SqliteParameter("@r", false));
            var pTs = cmd.Parameters.Add(new SqliteParameter("@ts", 0L));

            for (int i = 1; i <= RecordCount; i++)
            {
                pId.Value = (long)i;
                pF.Value = (long)(i % 5 + 1);
                pS.Value = $"user{i % 20}@example.com";
                pSub.Value = $"Email Subject #{i}: Work update and project notes";
                pB.Value = (i % 5 == 0) ? DBNull.Value : (object)$"Body content for message {i} with some details.";
                pR.Value = (i % 2 == 0);
                pTs.Value = 1700000000L + i;

                cmd.ExecuteNonQuery();
            }

            tx.Commit();
        }

        double insertMs = Stopwatch.GetElapsedTime(sw).TotalMilliseconds;
        long insertAlloc = GC.GetTotalAllocatedBytes(precise: true) - memBefore;

        // 3. Point Lookups
        memBefore = GC.GetTotalAllocatedBytes(precise: true);
        sw = Stopwatch.GetTimestamp();

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT Subject, Sender FROM Messages WHERE Id = @id;";
            var pId = cmd.Parameters.Add(new SqliteParameter("@id", 0L));

            for (int i = 1; i <= RecordCount; i++)
            {
                pId.Value = (long)i;
                using var reader = cmd.ExecuteReader();
                if (!reader.Read()) throw new InvalidOperationException($"Missing Id {i}");
                _ = reader.GetString(0);
                _ = reader.GetString(1);
            }
        }

        double pointLookupMs = Stopwatch.GetElapsedTime(sw).TotalMilliseconds;
        long pointLookupAlloc = GC.GetTotalAllocatedBytes(precise: true) - memBefore;

        // 4. Indexed Lookups
        memBefore = GC.GetTotalAllocatedBytes(precise: true);
        sw = Stopwatch.GetTimestamp();

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT Id, Subject FROM Messages WHERE Sender = @s;";
            var pS = cmd.Parameters.Add(new SqliteParameter("@s", ""));

            long count = 0;
            for (int i = 1; i <= RecordCount; i++)
            {
                pS.Value = $"user{i % 20}@example.com";
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    _ = reader.GetInt64(0);
                    count++;
                }
            }
            if (count != RecordCount * 50) throw new InvalidOperationException($"Expected {RecordCount * 50} rows, got {count}");
        }

        double indexedLookupMs = Stopwatch.GetElapsedTime(sw).TotalMilliseconds;
        long indexedLookupAlloc = GC.GetTotalAllocatedBytes(precise: true) - memBefore;

        // 5. Updates
        memBefore = GC.GetTotalAllocatedBytes(precise: true);
        sw = Stopwatch.GetTimestamp();

        using (var tx = conn.BeginTransaction())
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "UPDATE Messages SET IsRead = @read WHERE Id = @id;";
            var pRead = cmd.Parameters.Add(new SqliteParameter("@read", true));
            var pId = cmd.Parameters.Add(new SqliteParameter("@id", 0L));

            for (int i = 1; i <= RecordCount; i++)
            {
                pId.Value = (long)i;
                pRead.Value = (i % 2 != 0);
                cmd.ExecuteNonQuery();
            }

            tx.Commit();
        }

        double updateMs = Stopwatch.GetElapsedTime(sw).TotalMilliseconds;
        long updateAlloc = GC.GetTotalAllocatedBytes(precise: true) - memBefore;

        // 6. Deletes
        memBefore = GC.GetTotalAllocatedBytes(precise: true);
        sw = Stopwatch.GetTimestamp();

        using (var tx = conn.BeginTransaction())
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "DELETE FROM Messages WHERE Id = @id;";
            var pId = cmd.Parameters.Add(new SqliteParameter("@id", 0L));

            for (int i = 1; i <= RecordCount / 4; i++)
            {
                pId.Value = (long)i;
                cmd.ExecuteNonQuery();
            }

            tx.Commit();
        }

        double deleteMs = Stopwatch.GetElapsedTime(sw).TotalMilliseconds;
        long deleteAlloc = GC.GetTotalAllocatedBytes(precise: true) - memBefore;

        conn.Close();

        long fileSizeBytes = new FileInfo(dbPath).Length;

        // 7. Reopening (real unpooled open from disk + query)
        memBefore = GC.GetTotalAllocatedBytes(precise: true);
        sw = Stopwatch.GetTimestamp();

        using (var conn2 = new SqliteConnection(cs))
        {
            conn2.Open();
            using var cmd = conn2.CreateCommand();
            cmd.CommandText = "SELECT Subject FROM Messages WHERE Id = @id;";
            cmd.Parameters.Add(new SqliteParameter("@id", (long)(RecordCount / 2)));
            using var reader = cmd.ExecuteReader();
            if (!reader.Read()) throw new InvalidOperationException("Missing row after reopen");
            _ = reader.GetString(0);
            conn2.Close();
        }

        double reopenMs = Stopwatch.GetElapsedTime(sw).TotalMilliseconds;
        long reopenAlloc = GC.GetTotalAllocatedBytes(precise: true) - memBefore;

        using var proc = Process.GetCurrentProcess();
        long peakWs = proc.PeakWorkingSet64;
        long managedHeap = GC.GetTotalMemory(forceFullCollection: false);

        return new BenchmarkResult(
            "SQLite",
            createMs, createAlloc,
            insertMs, insertAlloc,
            pointLookupMs, pointLookupAlloc,
            indexedLookupMs, indexedLookupAlloc,
            updateMs, updateAlloc,
            deleteMs, deleteAlloc,
            reopenMs, reopenAlloc,
            fileSizeBytes,
            peakWs,
            managedHeap);
    }

    private static BenchmarkResult ComputeMedian(string engine, List<BenchmarkResult> runs) => new(
        engine,
        Median(runs.Select(r => r.CreateMs)),
        Median(runs.Select(r => r.CreateAllocBytes)),
        Median(runs.Select(r => r.InsertMs)),
        Median(runs.Select(r => r.InsertAllocBytes)),
        Median(runs.Select(r => r.PointLookupMs)),
        Median(runs.Select(r => r.PointLookupAllocBytes)),
        Median(runs.Select(r => r.IndexedLookupMs)),
        Median(runs.Select(r => r.IndexedLookupAllocBytes)),
        Median(runs.Select(r => r.UpdateMs)),
        Median(runs.Select(r => r.UpdateAllocBytes)),
        Median(runs.Select(r => r.DeleteMs)),
        Median(runs.Select(r => r.DeleteAllocBytes)),
        Median(runs.Select(r => r.ReopenMs)),
        Median(runs.Select(r => r.ReopenAllocBytes)),
        Median(runs.Select(r => r.FileSizeBytes)),
        runs.Max(r => r.PeakWorkingSetBytes),
        Median(runs.Select(r => r.ManagedHeapBytes)));

    private static double Median(IEnumerable<double> values)
    {
        double[] sorted = values.OrderBy(v => v).ToArray();
        int mid = sorted.Length / 2;
        return sorted.Length % 2 == 1 ? sorted[mid] : (sorted[mid - 1] + sorted[mid]) / 2.0;
    }

    private static long Median(IEnumerable<long> values)
    {
        long[] sorted = values.OrderBy(v => v).ToArray();
        int mid = sorted.Length / 2;
        return sorted.Length % 2 == 1 ? sorted[mid] : (sorted[mid - 1] + sorted[mid]) / 2;
    }

    private static void PrintComparison(BenchmarkResult b, BenchmarkResult s)
    {
        Console.WriteLine("| Operation | Broiler.Data (Median) | SQLite (Median) | Broiler.Data (Managed Alloc) | SQLite (Managed Alloc) |");
        Console.WriteLine("| :--- | ---: | ---: | ---: | ---: |");
        Console.WriteLine(FormatRow("Database Creation (DDL + Indexes)", b.CreateMs, s.CreateMs, b.CreateAllocBytes, s.CreateAllocBytes));
        Console.WriteLine(FormatRow($"Batch Insert ({RecordCount} rows, 1 tx)", b.InsertMs, s.InsertMs, b.InsertAllocBytes, s.InsertAllocBytes));
        Console.WriteLine(FormatRow($"Point Lookups ({RecordCount} queries)", b.PointLookupMs, s.PointLookupMs, b.PointLookupAllocBytes, s.PointLookupAllocBytes));
        Console.WriteLine(FormatRow($"Indexed Lookups ({RecordCount} queries)", b.IndexedLookupMs, s.IndexedLookupMs, b.IndexedLookupAllocBytes, s.IndexedLookupAllocBytes));
        Console.WriteLine(FormatRow($"Updates ({RecordCount} rows, 1 tx)", b.UpdateMs, s.UpdateMs, b.UpdateAllocBytes, s.UpdateAllocBytes));
        Console.WriteLine(FormatRow($"Deletes ({RecordCount / 4} rows, 1 tx)", b.DeleteMs, s.DeleteMs, b.DeleteAllocBytes, s.DeleteAllocBytes));
        Console.WriteLine(FormatRow("Database Reopen & Query (unpooled)", b.ReopenMs, s.ReopenMs, b.ReopenAllocBytes, s.ReopenAllocBytes));
        Console.WriteLine();
        Console.WriteLine("Database File Size on Disk:");
        Console.WriteLine($"- Broiler.Data: {b.FileSizeBytes.ToString("N0", CultureInfo.InvariantCulture)} bytes ({(b.FileSizeBytes / 1024.0).ToString("F1", CultureInfo.InvariantCulture)} KB)");
        Console.WriteLine($"- SQLite:       {s.FileSizeBytes.ToString("N0", CultureInfo.InvariantCulture)} bytes ({(s.FileSizeBytes / 1024.0).ToString("F1", CultureInfo.InvariantCulture)} KB)");
        Console.WriteLine();
        Console.WriteLine("Process vs Managed Memory (note: SQLite native C heap is excluded from Managed Alloc):");
        Console.WriteLine($"- Peak Process Working Set: {FormatBytes(Math.Max(b.PeakWorkingSetBytes, s.PeakWorkingSetBytes))}");
        Console.WriteLine($"- Live Managed Heap (Broiler.Data phase): {FormatBytes(b.ManagedHeapBytes)}");
        Console.WriteLine($"- Live Managed Heap (SQLite phase):       {FormatBytes(s.ManagedHeapBytes)}");
    }

    private static void PrintSingle(BenchmarkResult r)
    {
        Console.WriteLine($"Engine: {r.Engine}");
        Console.WriteLine($"- Create:         {r.CreateMs.ToString("F2", CultureInfo.InvariantCulture)} ms | {FormatBytes(r.CreateAllocBytes)}");
        Console.WriteLine($"- Batch Insert:   {r.InsertMs.ToString("F2", CultureInfo.InvariantCulture)} ms | {FormatBytes(r.InsertAllocBytes)}");
        Console.WriteLine($"- Point Lookup:   {r.PointLookupMs.ToString("F2", CultureInfo.InvariantCulture)} ms | {FormatBytes(r.PointLookupAllocBytes)}");
        Console.WriteLine($"- Indexed Lookup: {r.IndexedLookupMs.ToString("F2", CultureInfo.InvariantCulture)} ms | {FormatBytes(r.IndexedLookupAllocBytes)}");
        Console.WriteLine($"- Updates:        {r.UpdateMs.ToString("F2", CultureInfo.InvariantCulture)} ms | {FormatBytes(r.UpdateAllocBytes)}");
        Console.WriteLine($"- Deletes:        {r.DeleteMs.ToString("F2", CultureInfo.InvariantCulture)} ms | {FormatBytes(r.DeleteAllocBytes)}");
        Console.WriteLine($"- Reopen & Query: {r.ReopenMs.ToString("F2", CultureInfo.InvariantCulture)} ms | {FormatBytes(r.ReopenAllocBytes)}");
        Console.WriteLine($"- File Size:      {r.FileSizeBytes.ToString("N0", CultureInfo.InvariantCulture)} bytes");
        Console.WriteLine($"- Peak WorkingSet:{FormatBytes(r.PeakWorkingSetBytes)} | Managed Heap: {FormatBytes(r.ManagedHeapBytes)}");
    }

    private static int RunReopenProfile()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "broiler_reopen_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string dbPath = Path.Combine(tempDir, "reopen.bdb");
            _ = RunBroilerIteration(dbPath); // creates populated 750-row DB with 2 indexes

            // Warmup once
            using (var s = new Broiler.Data.File.FileKeyValueStore(dbPath))
            using (var db = new Broiler.Data.Tables.TableDatabase(s))
            using (var idx = new Broiler.Data.Indexes.IndexManager(db, s))
            {
            }

            double[] storeMs = new double[7], dbMs = new double[7], idxMs = new double[7], queryMs = new double[7], closeMs = new double[7];
            long[] storeAlloc = new long[7], dbAlloc = new long[7], idxAlloc = new long[7], queryAlloc = new long[7];

            for (int i = 0; i < 7; i++)
            {
                long a0 = GC.GetTotalAllocatedBytes(true);
                long t0 = Stopwatch.GetTimestamp();
                var store = new Broiler.Data.File.FileKeyValueStore(dbPath);
                long t1 = Stopwatch.GetTimestamp();
                long a1 = GC.GetTotalAllocatedBytes(true);

                var db = new Broiler.Data.Tables.TableDatabase(store);
                long t2 = Stopwatch.GetTimestamp();
                long a2 = GC.GetTotalAllocatedBytes(true);

                var idx = new Broiler.Data.Indexes.IndexManager(db, store);
                long t3 = Stopwatch.GetTimestamp();
                long a3 = GC.GetTotalAllocatedBytes(true);

                using (var conn = new BroilerConnection(db, idx))
                {
                    conn.Open();
                    using var cmd = conn.CreateCommand();
                    cmd.CommandText = "SELECT Subject FROM Messages WHERE Id = @id;";
                    cmd.Parameters.Add(new BroilerParameter("@id", (long)(RecordCount / 2)));
                    using var reader = cmd.ExecuteReader();
                    reader.Read();
                    _ = reader.GetString(0);
                }
                long t4 = Stopwatch.GetTimestamp();
                long a4 = GC.GetTotalAllocatedBytes(true);

                idx.Dispose();
                db.Dispose();
                store.Dispose();
                long t5 = Stopwatch.GetTimestamp();

                storeMs[i] = Stopwatch.GetElapsedTime(t0, t1).TotalMilliseconds;
                dbMs[i] = Stopwatch.GetElapsedTime(t1, t2).TotalMilliseconds;
                idxMs[i] = Stopwatch.GetElapsedTime(t2, t3).TotalMilliseconds;
                queryMs[i] = Stopwatch.GetElapsedTime(t3, t4).TotalMilliseconds;
                closeMs[i] = Stopwatch.GetElapsedTime(t4, t5).TotalMilliseconds;
                storeAlloc[i] = a1 - a0;
                dbAlloc[i] = a2 - a1;
                idxAlloc[i] = a3 - a2;
                queryAlloc[i] = a4 - a3;
            }

            Console.WriteLine("Reopen Breakdown (median of 7 runs):");
            Console.WriteLine($"  1. FileKeyValueStore(open+load+SHA256): {Median(storeMs):F3} ms | {FormatBytes(Median(storeAlloc))}");
            Console.WriteLine($"  2. TableDatabase(load schema+keys):     {Median(dbMs):F3} ms | {FormatBytes(Median(dbAlloc))}");
            Console.WriteLine($"  3. IndexManager(rebuild 2 indexes):     {Median(idxMs):F3} ms | {FormatBytes(Median(idxAlloc))}");
            Console.WriteLine($"  4. Single SELECT query:                 {Median(queryMs):F3} ms | {FormatBytes(Median(queryAlloc))}");
            Console.WriteLine($"  5. Close & delete .lock:                {Median(closeMs):F3} ms");
            return 0;
        }
        finally
        {
            if (Directory.Exists(tempDir)) try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    private record MailWorkloadResult(
        double Store1000Ms, long Store1000Alloc,
        double RetrieveByIdMs, long RetrieveByIdAlloc,
        double ListFolderMs, long ListFolderAlloc,
        double SortByDateMs, long SortByDateAlloc,
        double UpdateReadMs, long UpdateReadAlloc,
        double MoveFolderMs, long MoveFolderAlloc,
        double DeleteMs, long DeleteAlloc,
        double ReopenMs, long ReopenAlloc,
        long FileSizeBytes);

    private static int RunMailWorkloadBenchmark(int iterations)
    {
        Console.WriteLine("============================================================================");
        Console.WriteLine("Phase 4: Broiler.Mail Representative Workload Benchmark (Release, Median)");
        Console.WriteLine("============================================================================");
        Console.WriteLine($"Platform: {Environment.OSVersion} | .NET: {Environment.Version}");
        Console.WriteLine($"Dataset: 1,000 mail messages across 4 folders (20% with 2 KB body BLOBs) | Iterations: {iterations}");
        Console.WriteLine();

        string tempDir = Path.Combine(Path.GetTempPath(), "broiler_mail_bench_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);

        try
        {
            // Warmup both engines
            _ = RunMailWorkloadSingle(Path.Combine(tempDir, "warm_b.bdb"), useSqlite: false);
            _ = RunMailWorkloadSingle(Path.Combine(tempDir, "warm_s.db"), useSqlite: true);

            var bRuns = new List<MailWorkloadResult>(iterations);
            var sRuns = new List<MailWorkloadResult>(iterations);

            for (int i = 0; i < iterations; i++)
            {
                bRuns.Add(RunMailWorkloadSingle(Path.Combine(tempDir, $"mail_b_{i}.bdb"), useSqlite: false));
                sRuns.Add(RunMailWorkloadSingle(Path.Combine(tempDir, $"mail_s_{i}.db"), useSqlite: true));
            }

            MailWorkloadResult b = MedianMail(bRuns);
            MailWorkloadResult s = MedianMail(sRuns);

            Console.WriteLine("| Broiler.Mail Operation | Broiler.Data (Median) | SQLite (Median) | Broiler.Data (Alloc) | SQLite (Alloc) |");
            Console.WriteLine("| :--- | ---: | ---: | ---: | ---: |");
            Console.WriteLine(FormatRow("Store 1,000 messages (2x500 tx)", b.Store1000Ms, s.Store1000Ms, b.Store1000Alloc, s.Store1000Alloc));
            Console.WriteLine(FormatRow("Retrieve message by UID (100x)", b.RetrieveByIdMs, s.RetrieveByIdMs, b.RetrieveByIdAlloc, s.RetrieveByIdAlloc));
            Console.WriteLine(FormatRow("List messages in folder (50x)", b.ListFolderMs, s.ListFolderMs, b.ListFolderAlloc, s.ListFolderAlloc));
            Console.WriteLine(FormatRow("Sort folder by date DESC (50x)", b.SortByDateMs, s.SortByDateMs, b.SortByDateAlloc, s.SortByDateAlloc));
            Console.WriteLine(FormatRow("Update read/unread (100x, 1 tx)", b.UpdateReadMs, s.UpdateReadMs, b.UpdateReadAlloc, s.UpdateReadAlloc));
            Console.WriteLine(FormatRow("Move between folders (50x, 1 tx)", b.MoveFolderMs, s.MoveFolderMs, b.MoveFolderAlloc, s.MoveFolderAlloc));
            Console.WriteLine(FormatRow("Delete messages (100x, 1 tx)", b.DeleteMs, s.DeleteMs, b.DeleteAlloc, s.DeleteAlloc));
            Console.WriteLine(FormatRow("Close & reopen + query (unpooled)", b.ReopenMs, s.ReopenMs, b.ReopenAlloc, s.ReopenAlloc));
            Console.WriteLine();
            Console.WriteLine($"Mail Database Size: Broiler.Data = {b.FileSizeBytes.ToString("N0", CultureInfo.InvariantCulture)} B | SQLite = {s.FileSizeBytes.ToString("N0", CultureInfo.InvariantCulture)} B");
            return 0;
        }
        finally
        {
            if (Directory.Exists(tempDir)) try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    private static MailWorkloadResult RunMailWorkloadSingle(string dbPath, bool useSqlite)
    {
        string[] folders = ["INBOX", "Sent", "Archive", "Projects"];
        string account = "11111111-2222-3333-4444-555555555555";
        byte[] sampleBody = new byte[2048];
        Array.Fill(sampleBody, (byte)'M');

        System.Data.Common.DbConnection OpenConn()
        {
            if (useSqlite)
            {
                string cs = new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString();
                var c = new SqliteConnection(cs);
                c.Open();
                using var p = c.CreateCommand();
                p.CommandText = "PRAGMA synchronous = FULL; PRAGMA journal_mode = DELETE;";
                p.ExecuteNonQuery();
                return c;
            }
            else
            {
                var c = new BroilerConnection($"Data Source={dbPath};");
                c.Open();
                return c;
            }
        }

        static System.Data.Common.DbParameter AddParam(System.Data.Common.DbCommand cmd, string name, object value)
        {
            var p = cmd.CreateParameter();
            p.ParameterName = name;
            p.Value = value;
            cmd.Parameters.Add(p);
            return p;
        }

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        using var conn = OpenConn();

        // Schema creation (identical columns & secondary indexes on mailbox and uid)
        using (var ddl = conn.CreateCommand())
        {
            ddl.CommandText = """
                CREATE TABLE messages (
                    account TEXT NOT NULL,
                    mailbox TEXT NOT NULL,
                    epoch INTEGER NOT NULL,
                    uid INTEGER NOT NULL,
                    sender TEXT NOT NULL,
                    subject TEXT NOT NULL,
                    received TEXT NOT NULL,
                    is_read BOOLEAN NOT NULL,
                    is_starred BOOLEAN NOT NULL,
                    is_body_cached BOOLEAN NOT NULL,
                    body BLOB
                );
                CREATE INDEX idx_mail_mailbox ON messages (mailbox);
                CREATE INDEX idx_mail_uid ON messages (uid);
                """;
            ddl.ExecuteNonQuery();
        }

        // 1. Store 1,000 messages (2 batches of 500, matching IMailCache 500-row batch bound)
        long a0 = GC.GetTotalAllocatedBytes(true);
        long t0 = Stopwatch.GetTimestamp();
        for (int batch = 0; batch < 2; batch++)
        {
            using var tx = conn.BeginTransaction();
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "INSERT INTO messages (account, mailbox, epoch, uid, sender, subject, received, is_read, is_starred, is_body_cached, body) VALUES (@a, @m, @e, @uid, @s, @sub, @r, @read, @star, @cached, @body);";
            AddParam(cmd, "@a", account);
            var pM = AddParam(cmd, "@m", "");
            AddParam(cmd, "@e", 1L);
            var pUid = AddParam(cmd, "@uid", 0L);
            var pS = AddParam(cmd, "@s", "");
            var pSub = AddParam(cmd, "@sub", "");
            var pR = AddParam(cmd, "@r", "");
            var pRead = AddParam(cmd, "@read", false);
            var pStar = AddParam(cmd, "@star", false);
            var pCached = AddParam(cmd, "@cached", false);
            var pBody = AddParam(cmd, "@body", DBNull.Value);

            for (int k = 1; k <= 500; k++)
            {
                int i = batch * 500 + k;
                bool hasBody = (i % 5 == 0);
                pM.Value = folders[i % folders.Length];
                pUid.Value = (long)i;
                pS.Value = $"colleague{i % 25}@broiler.test";
                pSub.Value = $"Re: Quarterly review item #{i}";
                pR.Value = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero).AddMinutes(i).ToString("O", CultureInfo.InvariantCulture);
                pRead.Value = (i % 3 == 0);
                pStar.Value = (i % 10 == 0);
                pCached.Value = hasBody;
                pBody.Value = hasBody ? sampleBody : DBNull.Value;
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
        }
        double storeMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
        long storeAlloc = GC.GetTotalAllocatedBytes(true) - a0;

        // 2. Retrieve a message by ID (100 lookups including cached body BLOBs)
        a0 = GC.GetTotalAllocatedBytes(true);
        t0 = Stopwatch.GetTimestamp();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT sender, subject, is_read, body FROM messages WHERE uid = @uid;";
            var pUid = AddParam(cmd, "@uid", 0L);
            for (int i = 1; i <= 100; i++)
            {
                pUid.Value = (long)(i * 5); // messages with body BLOBs
                using var reader = cmd.ExecuteReader();
                if (!reader.Read()) throw new InvalidOperationException();
                _ = reader.GetString(0);
                _ = reader.GetString(1);
                _ = reader.GetBoolean(2);
                _ = (byte[])reader.GetValue(3);
            }
        }
        double retrieveMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
        long retrieveAlloc = GC.GetTotalAllocatedBytes(true) - a0;

        // 3. List messages in a folder (50 queries, 50 rows each)
        a0 = GC.GetTotalAllocatedBytes(true);
        t0 = Stopwatch.GetTimestamp();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT uid, sender, subject, received, is_read, is_starred, is_body_cached FROM messages WHERE mailbox = @m LIMIT 50;";
            var pM = AddParam(cmd, "@m", "INBOX");
            for (int i = 0; i < 50; i++)
            {
                pM.Value = folders[i % folders.Length];
                using var reader = cmd.ExecuteReader();
                int rows = 0;
                while (reader.Read())
                {
                    _ = reader.GetInt64(0);
                    _ = reader.GetString(2);
                    rows++;
                }
                if (rows != 50) throw new InvalidOperationException($"Expected 50 rows, got {rows}");
            }
        }
        double listMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
        long listAlloc = GC.GetTotalAllocatedBytes(true) - a0;

        // 4. Sort messages by date DESC in folder (50 queries)
        a0 = GC.GetTotalAllocatedBytes(true);
        t0 = Stopwatch.GetTimestamp();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT uid, sender, subject, received, is_read FROM messages WHERE mailbox = @m ORDER BY received DESC LIMIT 50;";
            var pM = AddParam(cmd, "@m", "INBOX");
            for (int i = 0; i < 50; i++)
            {
                pM.Value = folders[i % folders.Length];
                using var reader = cmd.ExecuteReader();
                int rows = 0;
                while (reader.Read())
                {
                    _ = reader.GetInt64(0);
                    _ = reader.GetString(3);
                    rows++;
                }
                if (rows != 50) throw new InvalidOperationException($"Expected 50 sorted rows, got {rows}");
            }
        }
        double sortMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
        long sortAlloc = GC.GetTotalAllocatedBytes(true) - a0;

        // 5. Update read/unread status (100 messages in 1 tx)
        a0 = GC.GetTotalAllocatedBytes(true);
        t0 = Stopwatch.GetTimestamp();
        using (var tx = conn.BeginTransaction())
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "UPDATE messages SET is_read = @read WHERE uid = @uid;";
            var pRead = AddParam(cmd, "@read", true);
            var pUid = AddParam(cmd, "@uid", 0L);
            for (int i = 1; i <= 100; i++)
            {
                pUid.Value = (long)i;
                pRead.Value = (i % 2 == 0);
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
        }
        double updateReadMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
        long updateReadAlloc = GC.GetTotalAllocatedBytes(true) - a0;

        // 6. Move 50 messages between folders (updates indexed mailbox column, 1 tx)
        a0 = GC.GetTotalAllocatedBytes(true);
        t0 = Stopwatch.GetTimestamp();
        using (var tx = conn.BeginTransaction())
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "UPDATE messages SET mailbox = @dest WHERE uid = @uid;";
            var pDest = AddParam(cmd, "@dest", "Archive");
            var pUid = AddParam(cmd, "@uid", 0L);
            for (int i = 1; i <= 50; i++)
            {
                pUid.Value = (long)(i * 4); // INBOX messages -> Archive
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
        }
        double moveMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
        long moveAlloc = GC.GetTotalAllocatedBytes(true) - a0;

        // 7. Delete 100 messages (1 tx)
        a0 = GC.GetTotalAllocatedBytes(true);
        t0 = Stopwatch.GetTimestamp();
        using (var tx = conn.BeginTransaction())
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "DELETE FROM messages WHERE uid = @uid;";
            var pUid = AddParam(cmd, "@uid", 0L);
            for (int i = 1; i <= 100; i++)
            {
                pUid.Value = (long)(900 + i);
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
        }
        double deleteMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
        long deleteAlloc = GC.GetTotalAllocatedBytes(true) - a0;

        conn.Close();
        long fileSize = new FileInfo(dbPath).Length;

        // 8. Close and reopen database + verify moved message
        a0 = GC.GetTotalAllocatedBytes(true);
        t0 = Stopwatch.GetTimestamp();
        using (var conn2 = OpenConn())
        {
            using var cmd = conn2.CreateCommand();
            cmd.CommandText = "SELECT mailbox, subject FROM messages WHERE uid = @uid;";
            AddParam(cmd, "@uid", 4L);
            using var reader = cmd.ExecuteReader();
            if (!reader.Read() || reader.GetString(0) != "Archive")
            {
                throw new InvalidOperationException("Moved message did not persist across reopen.");
            }
            conn2.Close();
        }
        double reopenMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
        long reopenAlloc = GC.GetTotalAllocatedBytes(true) - a0;

        return new MailWorkloadResult(
            storeMs, storeAlloc,
            retrieveMs, retrieveAlloc,
            listMs, listAlloc,
            sortMs, sortAlloc,
            updateReadMs, updateReadAlloc,
            moveMs, moveAlloc,
            deleteMs, deleteAlloc,
            reopenMs, reopenAlloc,
            fileSize);
    }

    private static MailWorkloadResult MedianMail(List<MailWorkloadResult> runs) => new(
        Median(runs.Select(r => r.Store1000Ms)), Median(runs.Select(r => r.Store1000Alloc)),
        Median(runs.Select(r => r.RetrieveByIdMs)), Median(runs.Select(r => r.RetrieveByIdAlloc)),
        Median(runs.Select(r => r.ListFolderMs)), Median(runs.Select(r => r.ListFolderAlloc)),
        Median(runs.Select(r => r.SortByDateMs)), Median(runs.Select(r => r.SortByDateAlloc)),
        Median(runs.Select(r => r.UpdateReadMs)), Median(runs.Select(r => r.UpdateReadAlloc)),
        Median(runs.Select(r => r.MoveFolderMs)), Median(runs.Select(r => r.MoveFolderAlloc)),
        Median(runs.Select(r => r.DeleteMs)), Median(runs.Select(r => r.DeleteAlloc)),
        Median(runs.Select(r => r.ReopenMs)), Median(runs.Select(r => r.ReopenAlloc)),
        Median(runs.Select(r => r.FileSizeBytes)));

    private static int RunAllocationProfile()
    {
        Console.WriteLine("============================================================================");
        Console.WriteLine("Phase 2: Detailed Allocation & Layer Profiling (1,000 rows, Release)");
        Console.WriteLine("============================================================================");

        string tempDir = Path.Combine(Path.GetTempPath(), "broiler_alloc_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string dbPath = Path.Combine(tempDir, "alloc.bdb");
            using var conn = new BroilerConnection($"Data Source={dbPath};");
            conn.Open();

            using (var ddl = conn.CreateCommand())
            {
                ddl.CommandText = """
                    CREATE TABLE Messages (
                        Id INTEGER NOT NULL,
                        FolderId INTEGER NOT NULL,
                        Sender TEXT NOT NULL,
                        Subject TEXT NOT NULL,
                        Body TEXT,
                        IsRead BOOLEAN NOT NULL,
                        ReceivedTimestamp INTEGER NOT NULL
                    );
                    CREATE INDEX idx_msg_id ON Messages (Id);
                    CREATE INDEX idx_msg_sender ON Messages (Sender);
                    """;
                ddl.ExecuteNonQuery();
            }

            using (var tx = conn.BeginTransaction())
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = "INSERT INTO Messages (Id, FolderId, Sender, Subject, Body, IsRead, ReceivedTimestamp) VALUES (@id, @f, @s, @sub, @b, @r, @ts);";
                var pId = cmd.Parameters.Add(new BroilerParameter("@id", 0L));
                var pF = cmd.Parameters.Add(new BroilerParameter("@f", 0L));
                var pS = cmd.Parameters.Add(new BroilerParameter("@s", ""));
                var pSub = cmd.Parameters.Add(new BroilerParameter("@sub", ""));
                var pB = cmd.Parameters.Add(new BroilerParameter("@b", ""));
                var pR = cmd.Parameters.Add(new BroilerParameter("@r", false));
                var pTs = cmd.Parameters.Add(new BroilerParameter("@ts", 0L));
                for (int i = 1; i <= 1000; i++)
                {
                    pId.Value = (long)i;
                    pF.Value = (long)(i % 5 + 1);
                    pS.Value = $"user{i % 20}@example.com";
                    pSub.Value = $"Email Subject #{i}: Work update and project notes";
                    pB.Value = (i % 5 == 0) ? DBNull.Value : (object)$"Body content for message {i} with some details.";
                    pR.Value = (i % 2 == 0);
                    pTs.Value = 1700000000L + i;
                    cmd.ExecuteNonQuery();
                }
                tx.Commit();
            }

            string[] senders = Enumerable.Range(0, 20).Select(i => $"user{i}@example.com").ToArray();
            var idxSender = conn.IndexManager.GetIndex("idx_msg_sender");
            var idxId = conn.IndexManager.GetIndex("idx_msg_id");
            var table = conn.TableDatabase.GetTable("Messages");

            // Warmup all paths
            for (int i = 0; i < 20; i++) _ = idxSender.FindEqual(senders[i]);

            static void Measure(string label, Action action)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
                long a0 = GC.GetTotalAllocatedBytes(true);
                long t0 = Stopwatch.GetTimestamp();
                action();
                double ms = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
                long alloc = GC.GetTotalAllocatedBytes(true) - a0;
                Console.WriteLine(string.Format(CultureInfo.InvariantCulture, "  {0,-48} {1,8:F2} ms | {2,10}", label, ms, FormatBytes(alloc)));
            }

            Measure("1. SecondaryIndex.FindEqual (1,000x, 50 ids)", () =>
            {
                for (int i = 0; i < 1000; i++) _ = idxSender.FindEqual(senders[i % 20]);
            });

            Measure("2. SecondaryIndex.FindEqual (1,000x, 1 id)", () =>
            {
                for (int i = 1; i <= 1000; i++) _ = idxId.FindEqual((long)i);
            });

            var parsedSelect = new Broiler.Data.Sql.SqlParser("SELECT Id, Subject FROM Messages WHERE Sender = @s;").ParseStatement();
            var paramDict = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase) { ["@s"] = senders[0] };
            Measure("3. ParameterBinder.Bind (1,000x SELECT)", () =>
            {
                for (int i = 0; i < 1000; i++)
                {
                    paramDict["@s"] = senders[i % 20];
                    _ = parsedSelect.BindParameters(paramDict);
                }
            });

            Measure("4. TableSchema(projected 2 cols) (1,000x)", () =>
            {
                var c0 = table.Schema.Columns[0];
                var c3 = table.Schema.Columns[3];
                for (int i = 0; i < 1000; i++) _ = new Broiler.Data.Tables.TableSchema("Messages", [c0, c3]);
            });

            Measure("5. Query.Execute (1,000x Sender, 50k rows)", () =>
            {
                for (int i = 0; i < 1000; i++)
                {
                    var q = Broiler.Data.Query.Query.From("Messages")
                        .Select("Id", "Subject")
                        .Where(Broiler.Data.Query.FilterPredicate.Equal("Sender", senders[i % 20]));
                    _ = q.Execute(table, conn.IndexManager).ToList();
                }
            });

            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT Id, Subject FROM Messages WHERE Sender = @s;";
                var pS = cmd.Parameters.Add(new BroilerParameter("@s", ""));
                Measure("6. ADO.NET Indexed Lookup (read col 0 only)", () =>
                {
                    for (int i = 0; i < 1000; i++)
                    {
                        pS.Value = senders[i % 20];
                        using var r = cmd.ExecuteReader();
                        while (r.Read()) _ = r.GetInt64(0);
                    }
                });

                Measure("7. ADO.NET Indexed Lookup (read col 0 & 1)", () =>
                {
                    for (int i = 0; i < 1000; i++)
                    {
                        pS.Value = senders[i % 20];
                        using var r = cmd.ExecuteReader();
                        while (r.Read()) { _ = r.GetInt64(0); _ = r.GetString(1); }
                    }
                });
            }

            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT Subject, Sender FROM Messages WHERE Id = @id;";
                var pId = cmd.Parameters.Add(new BroilerParameter("@id", 0L));
                Measure("8. ADO.NET Point Lookup (1,000x, 2 strings)", () =>
                {
                    for (int i = 1; i <= 1000; i++)
                    {
                        pId.Value = (long)i;
                        using var r = cmd.ExecuteReader();
                        r.Read();
                        _ = r.GetString(0);
                        _ = r.GetString(1);
                    }
                });
            }

            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT Id, Subject, ReceivedTimestamp FROM Messages WHERE Sender = @s ORDER BY ReceivedTimestamp DESC LIMIT 10;";
                var pS = cmd.Parameters.Add(new BroilerParameter("@s", ""));
                Measure("9. ADO.NET Sort+Limit (200x, 50->10 rows)", () =>
                {
                    for (int i = 0; i < 200; i++)
                    {
                        pS.Value = senders[i % 20];
                        using var r = cmd.ExecuteReader();
                        while (r.Read()) { _ = r.GetInt64(0); _ = r.GetString(1); }
                    }
                });
            }

            return 0;
        }
        finally
        {
            if (Directory.Exists(tempDir)) try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    private static int RunScalabilityBenchmark()
    {
        Console.WriteLine("============================================================================");
        Console.WriteLine("Phase 3: Algorithmic Scalability Benchmark (1,000 / 10,000 / 100,000 rows)");
        Console.WriteLine("============================================================================");
        Console.WriteLine($"Platform: {Environment.OSVersion} | .NET: {Environment.Version}");
        Console.WriteLine();

        int[] scales = [1_000, 10_000, 100_000];
        string tempDir = Path.Combine(Path.GetTempPath(), "broiler_scale_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);

        try
        {
            // Warmup on tiny 200-row DB
            RunScaleOnce(Path.Combine(tempDir, "warm.bdb"), 200, print: false);

            Console.WriteLine("| Scale | Insert (ms / rows/s) | Point 1000x (ms / us) | IdxEq 200x50 (ms) | RangeTail 100x20 (ms) | RangeBound 100x20 (ms) | Update 500x (ms) | File Size | Peak WS |");
            Console.WriteLine("| ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |");

            foreach (int n in scales)
            {
                RunScaleOnce(Path.Combine(tempDir, $"scale_{n}.bdb"), n, print: true);
            }

            return 0;
        }
        finally
        {
            if (Directory.Exists(tempDir)) try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    private static void RunScaleOnce(string dbPath, int n, bool print)
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        using var conn = new BroilerConnection($"Data Source={dbPath};");
        conn.Open();

        using (var ddl = conn.CreateCommand())
        {
            ddl.CommandText = """
                CREATE TABLE Messages (
                    Id INTEGER NOT NULL,
                    FolderId INTEGER NOT NULL,
                    Sender TEXT NOT NULL,
                    Subject TEXT NOT NULL,
                    IsRead BOOLEAN NOT NULL,
                    ReceivedTimestamp INTEGER NOT NULL
                );
                CREATE INDEX idx_msg_id ON Messages (Id);
                CREATE INDEX idx_msg_sender ON Messages (Sender);
                """;
            ddl.ExecuteNonQuery();
        }

        // Keep sender bucket size ~50 across all scales so indexed equality selectivity is constant!
        int distinctSenders = Math.Max(1, n / 50);

        // 1. Batch Insert N rows in 1 tx
        long t0 = Stopwatch.GetTimestamp();
        using (var tx = conn.BeginTransaction())
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "INSERT INTO Messages (Id, FolderId, Sender, Subject, IsRead, ReceivedTimestamp) VALUES (@id, @f, @s, @sub, @r, @ts);";
            var pId = cmd.Parameters.Add(new BroilerParameter("@id", 0L));
            var pF = cmd.Parameters.Add(new BroilerParameter("@f", 0L));
            var pS = cmd.Parameters.Add(new BroilerParameter("@s", ""));
            var pSub = cmd.Parameters.Add(new BroilerParameter("@sub", ""));
            var pR = cmd.Parameters.Add(new BroilerParameter("@r", false));
            var pTs = cmd.Parameters.Add(new BroilerParameter("@ts", 0L));
            for (int i = 1; i <= n; i++)
            {
                pId.Value = (long)i;
                pF.Value = (long)(i % 5 + 1);
                pS.Value = $"user{i % distinctSenders}@example.com";
                pSub.Value = $"Subject #{i}";
                pR.Value = (i % 2 == 0);
                pTs.Value = 1700000000L + i;
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
        }
        double insertMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;

        // 2. Point Lookups (1,000 queries distributed across full range)
        t0 = Stopwatch.GetTimestamp();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT Subject, Sender FROM Messages WHERE Id = @id;";
            var pId = cmd.Parameters.Add(new BroilerParameter("@id", 0L));
            int step = Math.Max(1, n / 1000);
            for (int q = 0; q < 1000; q++)
            {
                pId.Value = (long)(((q * step) % n) + 1);
                using var r = cmd.ExecuteReader();
                if (!r.Read()) throw new InvalidOperationException();
                _ = r.GetString(0);
            }
        }
        double pointMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;

        // 3. Indexed Equality Lookups (200 queries, ~50 rows each)
        t0 = Stopwatch.GetTimestamp();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT Id, Subject FROM Messages WHERE Sender = @s;";
            var pS = cmd.Parameters.Add(new BroilerParameter("@s", ""));
            for (int q = 0; q < 200; q++)
            {
                pS.Value = $"user{q % distinctSenders}@example.com";
                using var r = cmd.ExecuteReader();
                while (r.Read()) _ = r.GetInt64(0);
            }
        }
        double idxEqMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;

        // 4. Tail Range Query: WHERE Id > N - 20 (returns 20 rows near max key â€” exposes O(N) scan!)
        t0 = Stopwatch.GetTimestamp();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT Id, Subject FROM Messages WHERE Id > @lo;";
            var pLo = cmd.Parameters.Add(new BroilerParameter("@lo", (long)(n - 20)));
            for (int q = 0; q < 100; q++)
            {
                using var r = cmd.ExecuteReader();
                int count = 0;
                while (r.Read()) { _ = r.GetInt64(0); count++; }
                if (count != 20) throw new InvalidOperationException($"Expected 20 tail rows, got {count}");
            }
        }
        double rangeTailMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;

        // 5. Bounded Range Query: WHERE Id >= lo AND Id <= hi (20 rows in middle of keyspace!)
        t0 = Stopwatch.GetTimestamp();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT Id, Subject FROM Messages WHERE Id >= @lo AND Id <= @hi;";
            long mid = n / 2;
            cmd.Parameters.Add(new BroilerParameter("@lo", mid));
            cmd.Parameters.Add(new BroilerParameter("@hi", mid + 19));
            for (int q = 0; q < 100; q++)
            {
                using var r = cmd.ExecuteReader();
                int count = 0;
                while (r.Read()) { _ = r.GetInt64(0); count++; }
                if (count != 20) throw new InvalidOperationException($"Expected 20 bounded rows, got {count}");
            }
        }
        double rangeBoundMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;

        // 6. Updates (500 rows in 1 tx)
        t0 = Stopwatch.GetTimestamp();
        using (var tx = conn.BeginTransaction())
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "UPDATE Messages SET IsRead = @read WHERE Id = @id;";
            var pRead = cmd.Parameters.Add(new BroilerParameter("@read", true));
            var pId = cmd.Parameters.Add(new BroilerParameter("@id", 0L));
            int step = Math.Max(1, n / 500);
            for (int u = 0; u < 500; u++)
            {
                pId.Value = (long)(((u * step) % n) + 1);
                pRead.Value = (u % 2 == 0);
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
        }
        double updateMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;

        conn.Close();
        long fileSize = new FileInfo(dbPath).Length;
        using var proc = Process.GetCurrentProcess();
        long peakWs = proc.PeakWorkingSet64;

        if (print)
        {
            double rowsPerSec = n / (insertMs / 1000.0);
            Console.WriteLine(string.Format(
                CultureInfo.InvariantCulture,
                "| {0:N0} | {1:F1} ms ({2:N0}/s) | {3:F2} ms ({4:F1} us) | {5:F2} ms | {6:F2} ms | {7:F2} ms | {8:F2} ms | {9} | {10} |",
                n, insertMs, rowsPerSec, pointMs, pointMs, idxEqMs, rangeTailMs, rangeBoundMs, updateMs, FormatBytes(fileSize), FormatBytes(peakWs)));
        }
    }

    private static int RunSqliteVariantsBenchmark(int iterations)
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "broiler_sqlite_variants_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            using (var verConn = new SqliteConnection("Data Source=:memory:"))
            {
                verConn.Open();
                using var vc = verConn.CreateCommand();
                vc.CommandText = "SELECT sqlite_version();";
                string ver = (string)vc.ExecuteScalar()!;
                vc.CommandText = "SELECT count(*) FROM pragma_compile_options;";
                long optCount = (long)vc.ExecuteScalar()!;
                Console.WriteLine($"Microsoft.Data.Sqlite â€” SQLite Version: {ver} | Compile Options Count: {optCount}");
            }

            RunSqliteVariant("Variant A (New Command Per Query)", tempDir, reusePrepared: false, iterations);
            RunSqliteVariant("Variant B (Reused Prepared Commands)", tempDir, reusePrepared: true, iterations);
            return 0;
        }
        finally
        {
            if (Directory.Exists(tempDir)) try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    private static void RunSqliteVariant(string label, string tempDir, bool reusePrepared, int iterations)
    {
        _ = RunSqliteVariantIteration(Path.Combine(tempDir, $"warm_{reusePrepared}.db"), reusePrepared);

        var runs = new List<BenchmarkResult>(iterations);
        for (int i = 0; i < iterations; i++)
        {
            runs.Add(RunSqliteVariantIteration(Path.Combine(tempDir, $"run_{reusePrepared}_{i}.db"), reusePrepared));
        }

        BenchmarkResult m = ComputeMedian("Microsoft.Data.Sqlite", runs);
        Console.WriteLine();
        Console.WriteLine($"=== Microsoft.Data.Sqlite (.NET 10 Release) â€” {label} (median of {iterations} runs) ===");
        Console.WriteLine(string.Format(CultureInfo.InvariantCulture, "Create (DDL + Index):   {0,8:F3} ms | {1}", m.CreateMs, FormatBytes(m.CreateAllocBytes)));
        Console.WriteLine(string.Format(CultureInfo.InvariantCulture, "Batch Insert (1000):    {0,8:F3} ms | {1}", m.InsertMs, FormatBytes(m.InsertAllocBytes)));
        Console.WriteLine(string.Format(CultureInfo.InvariantCulture, "Point Lookups (1000):   {0,8:F3} ms | {1}", m.PointLookupMs, FormatBytes(m.PointLookupAllocBytes)));
        Console.WriteLine(string.Format(CultureInfo.InvariantCulture, "Indexed Lookups (1000): {0,8:F3} ms | {1}", m.IndexedLookupMs, FormatBytes(m.IndexedLookupAllocBytes)));
        Console.WriteLine(string.Format(CultureInfo.InvariantCulture, "Updates (1000, 1 tx):   {0,8:F3} ms | {1}", m.UpdateMs, FormatBytes(m.UpdateAllocBytes)));
        Console.WriteLine(string.Format(CultureInfo.InvariantCulture, "Deletes (250, 1 tx):    {0,8:F3} ms | {1}", m.DeleteMs, FormatBytes(m.DeleteAllocBytes)));
        Console.WriteLine(string.Format(CultureInfo.InvariantCulture, "Reopen & Query:         {0,8:F3} ms | {1}", m.ReopenMs, FormatBytes(m.ReopenAllocBytes)));
        Console.WriteLine(string.Format(CultureInfo.InvariantCulture, "File Size on Disk:      {0} bytes ({1:F1} KB)", m.FileSizeBytes, m.FileSizeBytes / 1024.0));
        Console.WriteLine($"Peak Working Set:       {FormatBytes(m.PeakWorkingSetBytes)}");
    }

    private static BenchmarkResult RunSqliteVariantIteration(string dbPath, bool reusePrepared)
    {
        if (System.IO.File.Exists(dbPath)) System.IO.File.Delete(dbPath);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        string cs = new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString();

        // 1. Creation
        long a0 = GC.GetTotalAllocatedBytes(true);
        long t0 = Stopwatch.GetTimestamp();
        using var conn = new SqliteConnection(cs);
        conn.Open();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "PRAGMA synchronous = FULL; PRAGMA journal_mode = DELETE;";
            cmd.ExecuteNonQuery();
            cmd.CommandText = """
                CREATE TABLE Messages (
                    Id INTEGER NOT NULL PRIMARY KEY,
                    FolderId INTEGER NOT NULL,
                    Sender TEXT NOT NULL,
                    Subject TEXT NOT NULL,
                    Body TEXT,
                    IsRead BOOLEAN NOT NULL,
                    ReceivedTimestamp INTEGER NOT NULL
                );
                CREATE INDEX idx_msg_sender ON Messages (Sender);
                """;
            cmd.ExecuteNonQuery();
        }
        double createMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
        long createAlloc = GC.GetTotalAllocatedBytes(true) - a0;

        // 2. Batch Insert
        const string sqlInsert = "INSERT INTO Messages (Id, FolderId, Sender, Subject, Body, IsRead, ReceivedTimestamp) VALUES (@id, @f, @s, @sub, @b, @r, @ts);";
        a0 = GC.GetTotalAllocatedBytes(true);
        t0 = Stopwatch.GetTimestamp();
        using (var tx = conn.BeginTransaction())
        {
            if (reusePrepared)
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = sqlInsert;
                var pId = cmd.Parameters.Add(new SqliteParameter("@id", 0L));
                var pF = cmd.Parameters.Add(new SqliteParameter("@f", 0L));
                var pS = cmd.Parameters.Add(new SqliteParameter("@s", ""));
                var pSub = cmd.Parameters.Add(new SqliteParameter("@sub", ""));
                var pB = cmd.Parameters.Add(new SqliteParameter("@b", ""));
                var pR = cmd.Parameters.Add(new SqliteParameter("@r", false));
                var pTs = cmd.Parameters.Add(new SqliteParameter("@ts", 0L));
                cmd.Prepare();
                for (int i = 1; i <= RecordCount; i++)
                {
                    pId.Value = (long)i;
                    pF.Value = (long)(i % 5 + 1);
                    pS.Value = $"user{i % 20}@example.com";
                    pSub.Value = $"Email Subject #{i}: Work update and project notes";
                    pB.Value = (i % 5 == 0) ? DBNull.Value : (object)$"Body content for message {i} with some details.";
                    pR.Value = (i % 2 == 0);
                    pTs.Value = 1700000000L + i;
                    cmd.ExecuteNonQuery();
                }
            }
            else
            {
                for (int i = 1; i <= RecordCount; i++)
                {
                    using var cmd = conn.CreateCommand();
                    cmd.Transaction = tx;
                    cmd.CommandText = sqlInsert;
                    cmd.Parameters.Add(new SqliteParameter("@id", (long)i));
                    cmd.Parameters.Add(new SqliteParameter("@f", (long)(i % 5 + 1)));
                    cmd.Parameters.Add(new SqliteParameter("@s", $"user{i % 20}@example.com"));
                    cmd.Parameters.Add(new SqliteParameter("@sub", $"Email Subject #{i}: Work update and project notes"));
                    cmd.Parameters.Add(new SqliteParameter("@b", (i % 5 == 0) ? DBNull.Value : (object)$"Body content for message {i} with some details."));
                    cmd.Parameters.Add(new SqliteParameter("@r", i % 2 == 0));
                    cmd.Parameters.Add(new SqliteParameter("@ts", 1700000000L + i));
                    cmd.ExecuteNonQuery();
                }
            }
            tx.Commit();
        }
        double insertMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
        long insertAlloc = GC.GetTotalAllocatedBytes(true) - a0;

        // 3. Point Lookups
        const string sqlPoint = "SELECT Subject, Sender FROM Messages WHERE Id = @id;";
        long textLen = 0;
        a0 = GC.GetTotalAllocatedBytes(true);
        t0 = Stopwatch.GetTimestamp();
        if (reusePrepared)
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = sqlPoint;
            var pId = cmd.Parameters.Add(new SqliteParameter("@id", 0L));
            cmd.Prepare();
            for (int i = 1; i <= RecordCount; i++)
            {
                pId.Value = (long)i;
                using var reader = cmd.ExecuteReader();
                if (!reader.Read()) throw new InvalidOperationException();
                textLen += reader.GetString(0).Length + reader.GetString(1).Length;
            }
        }
        else
        {
            for (int i = 1; i <= RecordCount; i++)
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = sqlPoint;
                cmd.Parameters.Add(new SqliteParameter("@id", (long)i));
                using var reader = cmd.ExecuteReader();
                if (!reader.Read()) throw new InvalidOperationException();
                textLen += reader.GetString(0).Length + reader.GetString(1).Length;
            }
        }
        double pointMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
        long pointAlloc = GC.GetTotalAllocatedBytes(true) - a0;
        if (textLen <= 0) throw new InvalidOperationException();

        // 4. Indexed Lookups
        const string sqlIndexed = "SELECT Id, Subject FROM Messages WHERE Sender = @s;";
        long rowCount = 0;
        long idSum = 0;
        a0 = GC.GetTotalAllocatedBytes(true);
        t0 = Stopwatch.GetTimestamp();
        if (reusePrepared)
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = sqlIndexed;
            var pS = cmd.Parameters.Add(new SqliteParameter("@s", ""));
            cmd.Prepare();
            for (int i = 1; i <= RecordCount; i++)
            {
                pS.Value = $"user{i % 20}@example.com";
                using var reader = cmd.ExecuteReader();
                while (reader.Read()) { idSum += reader.GetInt64(0); rowCount++; }
            }
        }
        else
        {
            for (int i = 1; i <= RecordCount; i++)
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = sqlIndexed;
                cmd.Parameters.Add(new SqliteParameter("@s", $"user{i % 20}@example.com"));
                using var reader = cmd.ExecuteReader();
                while (reader.Read()) { idSum += reader.GetInt64(0); rowCount++; }
            }
        }
        double indexedMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
        long indexedAlloc = GC.GetTotalAllocatedBytes(true) - a0;
        if (rowCount != RecordCount * 50 || idSum != 25025000L)
            throw new InvalidOperationException($"SQLite indexed verification mismatch: count={rowCount}, sum={idSum}");

        // 5. Updates
        const string sqlUpdate = "UPDATE Messages SET IsRead = @read WHERE Id = @id;";
        a0 = GC.GetTotalAllocatedBytes(true);
        t0 = Stopwatch.GetTimestamp();
        using (var tx = conn.BeginTransaction())
        {
            if (reusePrepared)
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = sqlUpdate;
                var pRead = cmd.Parameters.Add(new SqliteParameter("@read", true));
                var pId = cmd.Parameters.Add(new SqliteParameter("@id", 0L));
                cmd.Prepare();
                for (int i = 1; i <= RecordCount; i++)
                {
                    pId.Value = (long)i;
                    pRead.Value = (i % 2 != 0);
                    cmd.ExecuteNonQuery();
                }
            }
            else
            {
                for (int i = 1; i <= RecordCount; i++)
                {
                    using var cmd = conn.CreateCommand();
                    cmd.Transaction = tx;
                    cmd.CommandText = sqlUpdate;
                    cmd.Parameters.Add(new SqliteParameter("@read", i % 2 != 0));
                    cmd.Parameters.Add(new SqliteParameter("@id", (long)i));
                    cmd.ExecuteNonQuery();
                }
            }
            tx.Commit();
        }
        double updateMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
        long updateAlloc = GC.GetTotalAllocatedBytes(true) - a0;

        // 6. Deletes
        const string sqlDelete = "DELETE FROM Messages WHERE Id = @id;";
        a0 = GC.GetTotalAllocatedBytes(true);
        t0 = Stopwatch.GetTimestamp();
        using (var tx = conn.BeginTransaction())
        {
            if (reusePrepared)
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = sqlDelete;
                var pId = cmd.Parameters.Add(new SqliteParameter("@id", 0L));
                cmd.Prepare();
                for (int i = 1; i <= RecordCount / 4; i++)
                {
                    pId.Value = (long)i;
                    cmd.ExecuteNonQuery();
                }
            }
            else
            {
                for (int i = 1; i <= RecordCount / 4; i++)
                {
                    using var cmd = conn.CreateCommand();
                    cmd.Transaction = tx;
                    cmd.CommandText = sqlDelete;
                    cmd.Parameters.Add(new SqliteParameter("@id", (long)i));
                    cmd.ExecuteNonQuery();
                }
            }
            tx.Commit();
        }
        double deleteMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
        long deleteAlloc = GC.GetTotalAllocatedBytes(true) - a0;

        conn.Close();
        long fileSizeBytes = new FileInfo(dbPath).Length;

        // 7. Reopen & Query
        a0 = GC.GetTotalAllocatedBytes(true);
        t0 = Stopwatch.GetTimestamp();
        using (var conn2 = new SqliteConnection(cs))
        {
            conn2.Open();
            using var cmd = conn2.CreateCommand();
            cmd.CommandText = "SELECT Subject FROM Messages WHERE Id = @id;";
            cmd.Parameters.Add(new SqliteParameter("@id", (long)(RecordCount / 2)));
            using var reader = cmd.ExecuteReader();
            if (!reader.Read() || reader.GetString(0) != "Email Subject #500: Work update and project notes")
                throw new InvalidOperationException("SQLite reopen verification failed!");
            conn2.Close();
        }
        double reopenMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
        long reopenAlloc = GC.GetTotalAllocatedBytes(true) - a0;

        using var proc = Process.GetCurrentProcess();
        long peakWs = proc.PeakWorkingSet64;
        long managedHeap = GC.GetTotalMemory(false);
        if (System.IO.File.Exists(dbPath)) System.IO.File.Delete(dbPath);

        return new BenchmarkResult(
            "Microsoft.Data.Sqlite",
            createMs, createAlloc,
            insertMs, insertAlloc,
            pointMs, pointAlloc,
            indexedMs, indexedAlloc,
            updateMs, updateAlloc,
            deleteMs, deleteAlloc,
            reopenMs, reopenAlloc,
            fileSizeBytes,
            peakWs,
            managedHeap);
    }

    private static string FormatRow(string name, double ms1, double ms2, long bytes1, long bytes2) =>
        string.Format(
            CultureInfo.InvariantCulture,
            "| {0} | {1:F2} ms | {2:F2} ms | {3} | {4} |",
            name, ms1, ms2, FormatBytes(bytes1), FormatBytes(bytes2));

    private static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return string.Format(CultureInfo.InvariantCulture, "{0:F1} KB", bytes / 1024.0);
        return string.Format(CultureInfo.InvariantCulture, "{0:F2} MB", bytes / (1024.0 * 1024.0));
    }
}
