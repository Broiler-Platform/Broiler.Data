namespace Broiler.Data.AotBenchmark;

using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using Broiler.Data.AdoNet;
using Broiler.Data.File;

public static class Program
{
    private const int RecordCount = 1000;

    public static int Main(string[] args)
    {
        if (args is ["--checkpoint"])
        {
            DirectoryInfo directory = Directory.CreateTempSubdirectory("broiler-aot-checkpoint-");
            try
            {
                string path = Path.Combine(directory.FullName, "data.db");
                using (var store = new FileKeyValueStore(path, useJournal: true))
                {
                    store.Put("one", [1]);
                    store.Checkpoint();
                    store.Put("two", [2]);
                }
                using var reopened = new FileKeyValueStore(path);
                if (reopened.Count != 2 || !reopened.Get("one").AsSpan().SequenceEqual(new byte[] { 1 }) ||
                    !reopened.Get("two").AsSpan().SequenceEqual(new byte[] { 2 }))
                    return 2;
                Console.WriteLine("CHECKPOINT_OK");
                return 0;
            }
            finally { directory.Delete(recursive: true); }
        }

        bool coldOnly = args.Contains("--cold");
        bool journal = args.Contains("--journal");
        int iterations = 7;
        string variant = "B";
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (args[i] == "--iterations" && int.TryParse(args[i + 1], out int parsed) && parsed >= 1)
            {
                iterations = parsed;
            }
            else if (args[i] == "--variant")
            {
                variant = args[i + 1].ToUpperInvariant();
            }
        }

        if (coldOnly)
        {
            long t0 = Stopwatch.GetTimestamp();
            using var conn = new BroilerConnection("Data Source=:memory:;");
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "CREATE TABLE Ping (Id INTEGER NOT NULL, Msg TEXT NOT NULL); INSERT INTO Ping VALUES (1, 'ok'); SELECT Msg FROM Ping WHERE Id = 1;";
            using var reader = cmd.ExecuteReader();
            reader.NextResult();
            reader.NextResult();
            if (!reader.Read() || reader.GetString(0) != "ok")
            {
                return 2;
            }
            double internalMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
            using var proc = Process.GetCurrentProcess();
            Console.WriteLine(string.Format(
                CultureInfo.InvariantCulture,
                "COLD_OK internalMs={0:F3} peakWsBytes={1} allocBytes={2} isDynamicCode={3}",
                internalMs,
                proc.PeakWorkingSet64,
                GC.GetTotalAllocatedBytes(precise: true),
                RuntimeFeature.IsDynamicCodeSupported));
            return 0;
        }

        string tempDir = Path.Combine(Path.GetTempPath(), "broiler_aot_bench_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);

        try
        {
            if (variant is "A" or "BOTH")
            {
                RunVariant("Variant A (New Command Per Query)", tempDir, reusePrepared: false, iterations, journal);
            }
            if (variant is "B" or "BOTH")
            {
                RunVariant("Variant B (Reused Prepared Commands)", tempDir, reusePrepared: true, iterations, journal);
            }
            return 0;
        }
        finally
        {
            if (Directory.Exists(tempDir)) try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    private static void RunVariant(string label, string tempDir, bool reusePrepared, int iterations, bool journal)
    {
        // Warmup
        _ = RunIteration(Path.Combine(tempDir, $"warm_{reusePrepared}.bdb"), reusePrepared, journal);

        var createMs = new double[iterations];
        var insertMs = new double[iterations];
        var pointMs = new double[iterations];
        var indexedMs = new double[iterations];
        var updateMs = new double[iterations];
        var deleteMs = new double[iterations];
        var reopenMs = new double[iterations];

        var createAlloc = new long[iterations];
        var insertAlloc = new long[iterations];
        var pointAlloc = new long[iterations];
        var indexedAlloc = new long[iterations];
        var updateAlloc = new long[iterations];
        var deleteAlloc = new long[iterations];
        var reopenAlloc = new long[iterations];

        long peakWs = 0;
        long fileSize = 0;

        for (int i = 0; i < iterations; i++)
        {
            var r = RunIteration(Path.Combine(tempDir, $"run_{reusePrepared}_{i}.bdb"), reusePrepared, journal);
            createMs[i] = r.CreateMs; createAlloc[i] = r.CreateAlloc;
            insertMs[i] = r.InsertMs; insertAlloc[i] = r.InsertAlloc;
            pointMs[i] = r.PointMs; pointAlloc[i] = r.PointAlloc;
            indexedMs[i] = r.IndexedMs; indexedAlloc[i] = r.IndexedAlloc;
            updateMs[i] = r.UpdateMs; updateAlloc[i] = r.UpdateAlloc;
            deleteMs[i] = r.DeleteMs; deleteAlloc[i] = r.DeleteAlloc;
            reopenMs[i] = r.ReopenMs; reopenAlloc[i] = r.ReopenAlloc;
            fileSize = r.FileSizeBytes;
            if (r.PeakWs > peakWs) peakWs = r.PeakWs;
        }

        string runtimeMode = RuntimeFeature.IsDynamicCodeSupported ? "JIT (.NET 10 Release)" : "NativeAOT (.NET 10 Release)";
        Console.WriteLine();
        Console.WriteLine($"=== Broiler.Data {runtimeMode} — {label} (median of {iterations} runs) ===");
        Console.WriteLine(string.Format(CultureInfo.InvariantCulture, "Create (DDL + Indexes): {0,8:F3} ms | {1}", Median(createMs), FormatBytes(Median(createAlloc))));
        Console.WriteLine(string.Format(CultureInfo.InvariantCulture, "Batch Insert (1000):    {0,8:F3} ms | {1}", Median(insertMs), FormatBytes(Median(insertAlloc))));
        Console.WriteLine(string.Format(CultureInfo.InvariantCulture, "Point Lookups (1000):   {0,8:F3} ms | {1}", Median(pointMs), FormatBytes(Median(pointAlloc))));
        Console.WriteLine(string.Format(CultureInfo.InvariantCulture, "Indexed Lookups (1000): {0,8:F3} ms | {1}", Median(indexedMs), FormatBytes(Median(indexedAlloc))));
        Console.WriteLine(string.Format(CultureInfo.InvariantCulture, "Updates (1000, 1 tx):   {0,8:F3} ms | {1}", Median(updateMs), FormatBytes(Median(updateAlloc))));
        Console.WriteLine(string.Format(CultureInfo.InvariantCulture, "Deletes (250, 1 tx):    {0,8:F3} ms | {1}", Median(deleteMs), FormatBytes(Median(deleteAlloc))));
        Console.WriteLine(string.Format(CultureInfo.InvariantCulture, "Reopen & Query:         {0,8:F3} ms | {1}", Median(reopenMs), FormatBytes(Median(reopenAlloc))));
        Console.WriteLine(string.Format(CultureInfo.InvariantCulture, "File Size on Disk:      {0} bytes ({1:F1} KB)", fileSize, fileSize / 1024.0));
        Console.WriteLine($"Peak Working Set:       {FormatBytes(peakWs)}");
    }

    private record RunMetrics(
        double CreateMs, long CreateAlloc,
        double InsertMs, long InsertAlloc,
        double PointMs, long PointAlloc,
        double IndexedMs, long IndexedAlloc,
        double UpdateMs, long UpdateAlloc,
        double DeleteMs, long DeleteAlloc,
        double ReopenMs, long ReopenAlloc,
        long FileSizeBytes,
        long PeakWs);

    private static RunMetrics RunIteration(string dbPath, bool reusePrepared, bool journal)
    {
        if (System.IO.File.Exists(dbPath)) System.IO.File.Delete(dbPath);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        long a0 = GC.GetTotalAllocatedBytes(true);
        long t0 = Stopwatch.GetTimestamp();
        using var conn = new BroilerConnection($"Data Source={dbPath};Journal={journal}");
        conn.Open();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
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
            cmd.ExecuteNonQuery();
        }
        double createMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
        long createAlloc = GC.GetTotalAllocatedBytes(true) - a0;

        // 2. Batch Insert (1,000 rows, 1 tx)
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
                var pId = cmd.Parameters.Add(new BroilerParameter("@id", 0L));
                var pF = cmd.Parameters.Add(new BroilerParameter("@f", 0L));
                var pS = cmd.Parameters.Add(new BroilerParameter("@s", ""));
                var pSub = cmd.Parameters.Add(new BroilerParameter("@sub", ""));
                var pB = cmd.Parameters.Add(new BroilerParameter("@b", ""));
                var pR = cmd.Parameters.Add(new BroilerParameter("@r", false));
                var pTs = cmd.Parameters.Add(new BroilerParameter("@ts", 0L));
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
                    cmd.Parameters.Add(new BroilerParameter("@id", (long)i));
                    cmd.Parameters.Add(new BroilerParameter("@f", (long)(i % 5 + 1)));
                    cmd.Parameters.Add(new BroilerParameter("@s", $"user{i % 20}@example.com"));
                    cmd.Parameters.Add(new BroilerParameter("@sub", $"Email Subject #{i}: Work update and project notes"));
                    cmd.Parameters.Add(new BroilerParameter("@b", (i % 5 == 0) ? DBNull.Value : (object)$"Body content for message {i} with some details."));
                    cmd.Parameters.Add(new BroilerParameter("@r", i % 2 == 0));
                    cmd.Parameters.Add(new BroilerParameter("@ts", 1700000000L + i));
                    cmd.ExecuteNonQuery();
                }
            }
            tx.Commit();
        }
        double insertMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
        long insertAlloc = GC.GetTotalAllocatedBytes(true) - a0;

        // 3. Point Lookups (1,000 queries)
        const string sqlPoint = "SELECT Subject, Sender FROM Messages WHERE Id = @id;";
        long totalTextLen = 0;
        a0 = GC.GetTotalAllocatedBytes(true);
        t0 = Stopwatch.GetTimestamp();
        if (reusePrepared)
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = sqlPoint;
            var pId = cmd.Parameters.Add(new BroilerParameter("@id", 0L));
            cmd.Prepare();
            for (int i = 1; i <= RecordCount; i++)
            {
                pId.Value = (long)i;
                using var reader = cmd.ExecuteReader();
                if (!reader.Read()) throw new InvalidOperationException();
                totalTextLen += reader.GetString(0).Length + reader.GetString(1).Length;
            }
        }
        else
        {
            for (int i = 1; i <= RecordCount; i++)
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = sqlPoint;
                cmd.Parameters.Add(new BroilerParameter("@id", (long)i));
                using var reader = cmd.ExecuteReader();
                if (!reader.Read()) throw new InvalidOperationException();
                totalTextLen += reader.GetString(0).Length + reader.GetString(1).Length;
            }
        }
        double pointMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
        long pointAlloc = GC.GetTotalAllocatedBytes(true) - a0;
        if (totalTextLen <= 0) throw new InvalidOperationException();

        // 4. Indexed Lookups (1,000 queries x 50 rows = 50,000 rows)
        const string sqlIndexed = "SELECT Id, Subject FROM Messages WHERE Sender = @s;";
        long rowCount = 0;
        long idSum = 0;
        a0 = GC.GetTotalAllocatedBytes(true);
        t0 = Stopwatch.GetTimestamp();
        if (reusePrepared)
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = sqlIndexed;
            var pS = cmd.Parameters.Add(new BroilerParameter("@s", ""));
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
                cmd.Parameters.Add(new BroilerParameter("@s", $"user{i % 20}@example.com"));
                using var reader = cmd.ExecuteReader();
                while (reader.Read()) { idSum += reader.GetInt64(0); rowCount++; }
            }
        }
        double indexedMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
        long indexedAlloc = GC.GetTotalAllocatedBytes(true) - a0;
        if (rowCount != RecordCount * 50 || idSum != 25025000L)
            throw new InvalidOperationException($"Indexed verification mismatch: count={rowCount}, sum={idSum}");

        // 5. Updates (1,000 rows, 1 tx)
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
                var pRead = cmd.Parameters.Add(new BroilerParameter("@read", true));
                var pId = cmd.Parameters.Add(new BroilerParameter("@id", 0L));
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
                    cmd.Parameters.Add(new BroilerParameter("@read", i % 2 != 0));
                    cmd.Parameters.Add(new BroilerParameter("@id", (long)i));
                    cmd.ExecuteNonQuery();
                }
            }
            tx.Commit();
        }
        double updateMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
        long updateAlloc = GC.GetTotalAllocatedBytes(true) - a0;

        // 6. Deletes (250 rows, 1 tx)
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
                var pId = cmd.Parameters.Add(new BroilerParameter("@id", 0L));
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
                    cmd.Parameters.Add(new BroilerParameter("@id", (long)i));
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
        using (var conn2 = new BroilerConnection($"Data Source={dbPath};"))
        {
            conn2.Open();
            using var cmd = conn2.CreateCommand();
            cmd.CommandText = "SELECT Subject FROM Messages WHERE Id = @id;";
            cmd.Parameters.Add(new BroilerParameter("@id", (long)(RecordCount / 2)));
            using var reader = cmd.ExecuteReader();
            if (!reader.Read() || reader.GetString(0) != "Email Subject #500: Work update and project notes")
                throw new InvalidOperationException("Reopen verification failed!");
            conn2.Close();
        }
        double reopenMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
        long reopenAlloc = GC.GetTotalAllocatedBytes(true) - a0;

        using var proc = Process.GetCurrentProcess();
        long peakWs = proc.PeakWorkingSet64;
        if (System.IO.File.Exists(dbPath)) System.IO.File.Delete(dbPath);

        return new RunMetrics(
            createMs, createAlloc,
            insertMs, insertAlloc,
            pointMs, pointAlloc,
            indexedMs, indexedAlloc,
            updateMs, updateAlloc,
            deleteMs, deleteAlloc,
            reopenMs, reopenAlloc,
            fileSizeBytes,
            peakWs);
    }

    private static double Median(double[] values)
    {
        Array.Sort(values);
        int mid = values.Length / 2;
        return values.Length % 2 == 1 ? values[mid] : (values[mid - 1] + values[mid]) / 2.0;
    }

    private static long Median(long[] values)
    {
        Array.Sort(values);
        int mid = values.Length / 2;
        return values.Length % 2 == 1 ? values[mid] : (values[mid - 1] + values[mid]) / 2;
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return string.Format(CultureInfo.InvariantCulture, "{0:F1} KB", bytes / 1024.0);
        return string.Format(CultureInfo.InvariantCulture, "{0:F2} MB", bytes / (1024.0 * 1024.0));
    }
}
