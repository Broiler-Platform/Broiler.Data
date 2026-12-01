namespace Broiler.Data.Tests;

using System.Diagnostics;
using Broiler.Data.Core;
using Broiler.Data.Indexes;
using Broiler.Data.Memory;
using Broiler.Data.Query;
using Broiler.Data.Tables;
using Xunit;
using Record = Broiler.Data.Tables.Record;

public class IndexBenchmarkTests
{
    private readonly ITestOutputHelper? _output;

    public IndexBenchmarkTests(ITestOutputHelper? output = null)
    {
        _output = output;
    }

    [Fact]
    public void Benchmark_IndexedLookups_Vs_FullTableScans()
    {
        using IKeyValueStore store = new MemoryKeyValueStore();
        using var db = new TableDatabase(store);

        var schema = new TableSchema("Orders",
        [
            new ColumnDefinition("OrderId", DataType.Integer),
            new ColumnDefinition("CustomerId", DataType.Text),
            new ColumnDefinition("Amount", DataType.Real),
            new ColumnDefinition("Status", DataType.Integer)
        ]);

        ITable table = db.CreateTable(schema);

        const int recordCount = 2000;
        const int customerCount = 200;

        // Seed 2,000 records
        for (int i = 1; i <= recordCount; i++)
        {
            string customerId = $"cust_{i % customerCount}";
            table.Insert(new Record((long)i, customerId, (double)(i * 10.5), (long)(i % 5)));
        }

        using var indexManager = new IndexManager(db, store);
        indexManager.CreateIndex("idx_customer_id", "Orders", "CustomerId");

        const int queryIterations = 100;
        var targetCustomers = new List<string>(queryIterations);
        for (int i = 0; i < queryIterations; i++)
        {
            targetCustomers.Add($"cust_{(i * 7) % customerCount}");
        }

        // 1. Benchmark Full Table Scans (unindexed)
        var swScan = Stopwatch.StartNew();
        var scanResults = new List<List<Record>>(queryIterations);
        foreach (string target in targetCustomers)
        {
            var res = Query.From("Orders")
                .Where("CustomerId", ComparisonOperator.Equal, target)
                .Execute(db);

            Assert.Null(res.UsedIndexName);
            scanResults.Add([.. res]);
        }
        swScan.Stop();

        // 2. Benchmark Indexed Queries
        var swIndex = Stopwatch.StartNew();
        var indexResults = new List<List<Record>>(queryIterations);
        foreach (string target in targetCustomers)
        {
            var res = Query.From("Orders")
                .Where("CustomerId", ComparisonOperator.Equal, target)
                .Execute(db, indexManager);

            Assert.Equal("idx_customer_id", res.UsedIndexName);
            indexResults.Add([.. res]);
        }
        swIndex.Stop();

        // 3. Soundness Verification: verify identical results
        Assert.Equal(scanResults.Count, indexResults.Count);
        for (int i = 0; i < scanResults.Count; i++)
        {
            Assert.Equal(scanResults[i].Count, indexResults[i].Count);
            for (int j = 0; j < scanResults[i].Count; j++)
            {
                Assert.Equal(scanResults[i][j].Id, indexResults[i][j].Id);
                Assert.Equal(scanResults[i][j].Values[0], indexResults[i][j].Values[0]);
                Assert.Equal(scanResults[i][j].Values[1], indexResults[i][j].Values[1]);
            }
        }

        _output?.WriteLine($"[Benchmark Results: {recordCount} records, {queryIterations} queries]");
        _output?.WriteLine($"  Full Table Scan Total Time: {swScan.Elapsed.TotalMilliseconds:F2} ms ({swScan.Elapsed.TotalMilliseconds / queryIterations:F4} ms/op)");
        _output?.WriteLine($"  Indexed Lookup Total Time:  {swIndex.Elapsed.TotalMilliseconds:F2} ms ({swIndex.Elapsed.TotalMilliseconds / queryIterations:F4} ms/op)");
        if (swIndex.Elapsed.TotalMilliseconds > 0)
        {
            double speedup = swScan.Elapsed.TotalMilliseconds / swIndex.Elapsed.TotalMilliseconds;
            _output?.WriteLine($"  Relative Acceleration:      {speedup:F2}x faster");
        }
    }
}
