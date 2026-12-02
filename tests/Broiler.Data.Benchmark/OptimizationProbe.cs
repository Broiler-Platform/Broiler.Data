namespace Broiler.Data.Benchmark;

using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using Broiler.Data.File;
using Broiler.Data.Indexes;
using Broiler.Data.Query;
using Broiler.Data.Tables;

internal static class OptimizationProbe
{
    internal static int Run(string work, string output)
    {
        using var export = new StreamWriter(new FileStream(output, FileMode.CreateNew, FileAccess.Write)) { AutoFlush = true };
        foreach (int size in new[] { 100, 1_000, 10_000, 100_000 })
        {
            string path = Path.Combine(work, $"{size}.db");
            using (var store = new FileKeyValueStore(path, useJournal: true))
            using (var db = new TableDatabase(store))
            using (var indexes = new IndexManager(db, store))
            {
                var table = db.CreateTable(new TableSchema("records", [new ColumnDefinition("key", DataType.Integer)]));
                using (var seed = db.BeginTransaction())
                {
                    for (int i = 1; i <= size; i++) seed.Insert(table.Name, new Record((long)i));
                    seed.Commit();
                }
                indexes.CreateIndex("by_key", table.Name, "key");
                Query hit = Build(size), miss = Build(-1);
                QuerySample("committed_hit", hit, table, 1, size, 1);
                QuerySample("committed_miss", miss, table, 0, size, 0);
                using (var tx = db.BeginTransaction())
                {
                    var view = tx.GetTable(table.Name);
                    QuerySample("transaction_hit", hit, view, 1, size, 1);
                    QuerySample("transaction_miss", miss, view, 0, size, 0);
                    tx.Insert(table.Name, new Record(-2L));
                    QuerySample("staged_insert_hit", Build(-2), view, 1, size + 1, 1);
                    tx.Update(table.Name, size, new Record(-3L));
                    QuerySample("staged_update_hit", Build(-3), view, 1, size + 1, 2);
                    QuerySample("staged_miss", miss, view, 0, size + 1, 2);
                    tx.Rollback();
                }

                for (int i = -1; i < BenchmarkMatrix.Samples; i++)
                {
                    long id = 0;
                    Mutate("insert_commit", tx => id = tx.Insert(table.Name, new Record(-4L)));
                    if (!table.Contains(id)) throw new InvalidDataException("Insert missing.");
                    Mutate("delete_commit", tx => { if (!tx.Delete(table.Name, id)) throw new InvalidDataException("Delete missing."); });
                    if (table.Contains(id) || table.Count != size) throw new InvalidDataException("Delete failed.");

                    void Mutate(string phase, Action<ITableTransaction> stage)
                    {
                        using var tx = db.BeginTransaction();
                        stage(tx);
                        long length = new FileInfo(path).Length;
                        long bytes = GC.GetAllocatedBytesForCurrentThread(), start = Stopwatch.GetTimestamp();
                        tx.Commit();
                        double time = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                        long allocated = GC.GetAllocatedBytesForCurrentThread() - bytes;
                        if (i >= 0) Write(new OptimizationSample(size, phase, i, time, allocated, null, new FileInfo(path).Length - length));
                    }
                }

                void QuerySample(string phase, Query query, ITable view, int expected, int scanRows, int candidates)
                {
                    for (int i = -1; i < BenchmarkMatrix.Samples; i++)
                    {
                        long bytes = GC.GetAllocatedBytesForCurrentThread(), start = Stopwatch.GetTimestamp();
                        QueryResult result = query.Execute(view, indexes);
                        int count = result.ToList().Count;
                        double time = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                        long allocated = GC.GetAllocatedBytesForCurrentThread() - bytes;
                        if (count != expected) throw new InvalidDataException($"Invalid result for {phase}.");
                        if (i >= 0) Write(new OptimizationSample(size, phase, i, time, allocated,
                            result.UsedIndexName == null ? scanRows : candidates, 0));
                    }
                }
            }

            for (int i = -1; i < BenchmarkMatrix.Samples; i++)
            {
                long bytes = GC.GetAllocatedBytesForCurrentThread(), start = Stopwatch.GetTimestamp();
                using var store = new FileKeyValueStore(path);
                using var db = new TableDatabase(store);
                double time = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                long allocated = GC.GetAllocatedBytesForCurrentThread() - bytes;
                ITable table = db.GetTable("records");
                if (table.Count != size) throw new InvalidDataException("Reopened count differs.");
                if (i >= 0) Write(new OptimizationSample(size, "reopen", i, time, allocated, null, 0));
                bytes = GC.GetAllocatedBytesForCurrentThread();
                start = Stopwatch.GetTimestamp();
                int count = 0;
                foreach (long _ in table.GetRecordIds()) count++;
                time = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                allocated = GC.GetAllocatedBytesForCurrentThread() - bytes;
                if (count != size) throw new InvalidDataException("Enumerated count differs.");
                if (i >= 0) Write(new OptimizationSample(size, "enumerate", i, time, allocated, size, 0));
            }
        }
        return 0;

        void Write(OptimizationSample sample) => export.WriteLine(JsonSerializer.Serialize(sample, OptimizationJson.Default.OptimizationSample));
    }

    private static Query Build(long value) => Query.From("records").Where("key", ComparisonOperator.Equal, value);
}

internal sealed record OptimizationSample(int Rows, string Phase, int Trial, double Ms, long AllocatedBytes, int? CandidateRows, long JournalBytes);
[JsonSerializable(typeof(OptimizationSample))]
internal partial class OptimizationJson : JsonSerializerContext;
