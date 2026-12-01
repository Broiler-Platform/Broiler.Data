namespace Broiler.Data.AotBenchmark;

using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using Broiler.Data.AdoNet;

public static class Program
{
    private const int RecordCount = 1000;

    public static int Main(string[] args)
    {
        bool coldOnly = args.Contains("--cold");
        int iterations = 7;
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (args[i] == "--iterations" && int.TryParse(args[i + 1], out int parsed) && parsed >= 1)
            {
                iterations = parsed;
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
            // Advance to SELECT result (3rd statement)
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
            // Warmup
            _ = RunIteration(Path.Combine(tempDir, "warm.bdb"));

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

            for (int i = 0; i < iterations; i++)
            {
                var r = RunIteration(Path.Combine(tempDir, $"run_{i}.bdb"));
                createMs[i] = r.CreateMs; createAlloc[i] = r.CreateAlloc;
                insertMs[i] = r.InsertMs; insertAlloc[i] = r.InsertAlloc;
                pointMs[i] = r.PointMs; pointAlloc[i] = r.PointAlloc;
                indexedMs[i] = r.IndexedMs; indexedAlloc[i] = r.IndexedAlloc;
                updateMs[i] = r.UpdateMs; updateAlloc[i] = r.UpdateAlloc;
                deleteMs[i] = r.DeleteMs; deleteAlloc[i] = r.DeleteAlloc;
                reopenMs[i] = r.ReopenMs; reopenAlloc[i] = r.ReopenAlloc;
                if (r.PeakWs > peakWs) peakWs = r.PeakWs;
            }

            string runtimeMode = RuntimeFeature.IsDynamicCodeSupported ? "JIT (.NET 10 Release)" : "NativeAOT (.NET 10 Release)";
            Console.WriteLine($"Mode: {runtimeMode} | Records: {RecordCount} | Median of {iterations} runs");
            Console.WriteLine(string.Format(CultureInfo.InvariantCulture, "Create:         {0:F2} ms | {1}", Median(createMs), FormatBytes(Median(createAlloc))));
            Console.WriteLine(string.Format(CultureInfo.InvariantCulture, "Batch Insert:   {0:F2} ms | {1}", Median(insertMs), FormatBytes(Median(insertAlloc))));
            Console.WriteLine(string.Format(CultureInfo.InvariantCulture, "Point Lookup:   {0:F2} ms | {1}", Median(pointMs), FormatBytes(Median(pointAlloc))));
            Console.WriteLine(string.Format(CultureInfo.InvariantCulture, "Indexed Lookup: {0:F2} ms | {1}", Median(indexedMs), FormatBytes(Median(indexedAlloc))));
            Console.WriteLine(string.Format(CultureInfo.InvariantCulture, "Updates:        {0:F2} ms | {1}", Median(updateMs), FormatBytes(Median(updateAlloc))));
            Console.WriteLine(string.Format(CultureInfo.InvariantCulture, "Deletes:        {0:F2} ms | {1}", Median(deleteMs), FormatBytes(Median(deleteAlloc))));
            Console.WriteLine(string.Format(CultureInfo.InvariantCulture, "Reopen & Query: {0:F2} ms | {1}", Median(reopenMs), FormatBytes(Median(reopenAlloc))));
            Console.WriteLine($"Peak WorkingSet: {FormatBytes(peakWs)}");
            return 0;
        }
        finally
        {
            if (Directory.Exists(tempDir)) try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    private record RunMetrics(
        double CreateMs, long CreateAlloc,
        double InsertMs, long InsertAlloc,
        double PointMs, long PointAlloc,
        double IndexedMs, long IndexedAlloc,
        double UpdateMs, long UpdateAlloc,
        double DeleteMs, long DeleteAlloc,
        double ReopenMs, long ReopenAlloc,
        long PeakWs);

    private static RunMetrics RunIteration(string dbPath)
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        long a0 = GC.GetTotalAllocatedBytes(true);
        long t0 = Stopwatch.GetTimestamp();
        using var conn = new BroilerConnection($"Data Source={dbPath};");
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

        a0 = GC.GetTotalAllocatedBytes(true);
        t0 = Stopwatch.GetTimestamp();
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
        double insertMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
        long insertAlloc = GC.GetTotalAllocatedBytes(true) - a0;

        a0 = GC.GetTotalAllocatedBytes(true);
        t0 = Stopwatch.GetTimestamp();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT Subject, Sender FROM Messages WHERE Id = @id;";
            var pId = cmd.Parameters.Add(new BroilerParameter("@id", 0L));
            for (int i = 1; i <= RecordCount; i++)
            {
                pId.Value = (long)i;
                using var reader = cmd.ExecuteReader();
                if (!reader.Read()) throw new InvalidOperationException();
                _ = reader.GetString(0);
                _ = reader.GetString(1);
            }
        }
        double pointMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
        long pointAlloc = GC.GetTotalAllocatedBytes(true) - a0;

        a0 = GC.GetTotalAllocatedBytes(true);
        t0 = Stopwatch.GetTimestamp();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT Id, Subject FROM Messages WHERE Sender = @s;";
            var pS = cmd.Parameters.Add(new BroilerParameter("@s", ""));
            for (int i = 1; i <= RecordCount; i++)
            {
                pS.Value = $"user{i % 20}@example.com";
                using var reader = cmd.ExecuteReader();
                while (reader.Read()) _ = reader.GetInt64(0);
            }
        }
        double indexedMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
        long indexedAlloc = GC.GetTotalAllocatedBytes(true) - a0;

        a0 = GC.GetTotalAllocatedBytes(true);
        t0 = Stopwatch.GetTimestamp();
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
        double updateMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
        long updateAlloc = GC.GetTotalAllocatedBytes(true) - a0;

        a0 = GC.GetTotalAllocatedBytes(true);
        t0 = Stopwatch.GetTimestamp();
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
        double deleteMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
        long deleteAlloc = GC.GetTotalAllocatedBytes(true) - a0;

        conn.Close();

        a0 = GC.GetTotalAllocatedBytes(true);
        t0 = Stopwatch.GetTimestamp();
        using (var conn2 = new BroilerConnection($"Data Source={dbPath};"))
        {
            conn2.Open();
            using var cmd = conn2.CreateCommand();
            cmd.CommandText = "SELECT Subject FROM Messages WHERE Id = @id;";
            cmd.Parameters.Add(new BroilerParameter("@id", (long)(RecordCount / 2)));
            using var reader = cmd.ExecuteReader();
            if (!reader.Read()) throw new InvalidOperationException();
            _ = reader.GetString(0);
            conn2.Close();
        }
        double reopenMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
        long reopenAlloc = GC.GetTotalAllocatedBytes(true) - a0;

        using var proc = Process.GetCurrentProcess();
        return new RunMetrics(
            createMs, createAlloc,
            insertMs, insertAlloc,
            pointMs, pointAlloc,
            indexedMs, indexedAlloc,
            updateMs, updateAlloc,
            deleteMs, deleteAlloc,
            reopenMs, reopenAlloc,
            proc.PeakWorkingSet64);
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
