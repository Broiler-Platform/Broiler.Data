namespace Broiler.Data.Tests;

using Broiler.Data.AdoNet;
using Xunit;

public sealed class Pass2OptimizationCorrectnessTests
{
    [Fact]
    public void DataReader_SnapshotRemainsConsistentIfRowsMutatedAfterExecuteReader()
    {
        using var conn = new BroilerConnection("Data Source=:memory:;");
        conn.Open();

        using (var ddl = conn.CreateCommand())
        {
            ddl.CommandText = """
                CREATE TABLE Items (Id INTEGER NOT NULL, Name TEXT NOT NULL, Score REAL, Active BOOLEAN NOT NULL);
                CREATE INDEX idx_items_id ON Items (Id);
                INSERT INTO Items VALUES (1, 'alpha', 1.5, true);
                INSERT INTO Items VALUES (2, 'beta', NULL, false);
                """;
            ddl.ExecuteNonQuery();
        }

        using var readCmd = conn.CreateCommand();
        readCmd.CommandText = "SELECT Id, Name, Score, Active FROM Items WHERE Id = @id;";
        readCmd.Parameters.AddWithValue("@id", 1L);

        // Open reader on immutable raw payload snapshot
        using var reader = readCmd.ExecuteReader();

        // Mutate the underlying row while the reader is still open
        using (var upd = conn.CreateCommand())
        {
            upd.CommandText = "UPDATE Items SET Name = 'mutated', Active = false WHERE Id = 1;";
            Assert.Equal(1, upd.ExecuteNonQuery());
        }

        // Open reader must still see its original immutable snapshot safely
        Assert.True(reader.Read());
        Assert.Equal(1L, reader.GetInt64(0));
        Assert.Equal("alpha", reader.GetString(1));
        Assert.Equal(1.5, reader.GetDouble(2));
        Assert.True(reader.GetBoolean(3));
        Assert.False(reader.IsDBNull(2));
        Assert.False(reader.Read());
    }

    [Fact]
    public void CombinedRangeQueries_AndEmptyIntervals_ReturnExactResults()
    {
        using var conn = new BroilerConnection("Data Source=:memory:;");
        conn.Open();

        using (var ddl = conn.CreateCommand())
        {
            ddl.CommandText = """
                CREATE TABLE Numbers (Id INTEGER NOT NULL, Even BOOLEAN NOT NULL, Label TEXT NOT NULL);
                CREATE INDEX idx_num_id ON Numbers (Id);
                """;
            ddl.ExecuteNonQuery();
        }

        using (var tx = conn.BeginTransaction())
        {
            using var ins = conn.CreateCommand();
            ins.Transaction = tx;
            ins.CommandText = "INSERT INTO Numbers VALUES (@id, @even, @lbl);";
            var pId = ins.Parameters.AddWithValue("@id", 0L);
            var pEven = ins.Parameters.AddWithValue("@even", false);
            var pLbl = ins.Parameters.AddWithValue("@lbl", "");
            for (int i = 1; i <= 50; i++)
            {
                pId.Value = (long)i;
                pEven.Value = (i % 2 == 0);
                pLbl.Value = $"n{i}";
                ins.ExecuteNonQuery();
            }
            tx.Commit();
        }

        // 1. Inclusive bounded range
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT Id FROM Numbers WHERE Id >= 10 AND Id <= 15;";
            using var r = cmd.ExecuteReader();
            var ids = new List<long>();
            while (r.Read()) ids.Add(r.GetInt64(0));
            Assert.Equal([10L, 11L, 12L, 13L, 14L, 15L], ids);
        }

        // 2. Exclusive bounded range
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT Id FROM Numbers WHERE Id > 10 AND Id < 15;";
            using var r = cmd.ExecuteReader();
            var ids = new List<long>();
            while (r.Read()) ids.Add(r.GetInt64(0));
            Assert.Equal([11L, 12L, 13L, 14L], ids);
        }

        // 3. Inverted empty interval (must return 0 rows, not throw)
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT Id FROM Numbers WHERE Id >= 20 AND Id <= 10;";
            using var r = cmd.ExecuteReader();
            Assert.False(r.Read());
        }

        // 4. Exclusive equal-bounds empty interval (Id > 10 AND Id < 10)
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT Id FROM Numbers WHERE Id > 10 AND Id < 10;";
            using var r = cmd.ExecuteReader();
            Assert.False(r.Read());
        }

        // 5. Combined range + extra non-indexed predicate
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT Id, Label FROM Numbers WHERE Id >= 10 AND Id <= 15 AND Even = true;";
            using var r = cmd.ExecuteReader();
            var ids = new List<long>();
            while (r.Read()) ids.Add(r.GetInt64(0));
            Assert.Equal([10L, 12L, 14L], ids);
        }
    }

    [Fact]
    public void LateMaterializationSortWithLimitAndOffset_PreservesOrderAndTieBreaking()
    {
        using var conn = new BroilerConnection("Data Source=:memory:;");
        conn.Open();

        using (var ddl = conn.CreateCommand())
        {
            ddl.CommandText = """
                CREATE TABLE Events (Id INTEGER NOT NULL, Bucket TEXT NOT NULL, Priority INTEGER NOT NULL, Payload TEXT NOT NULL);
                CREATE INDEX idx_ev_bucket ON Events (Bucket);
                """;
            ddl.ExecuteNonQuery();
        }

        using (var tx = conn.BeginTransaction())
        {
            using var ins = conn.CreateCommand();
            ins.Transaction = tx;
            ins.CommandText = "INSERT INTO Events VALUES (@id, @b, @p, @pay);";
            var pId = ins.Parameters.AddWithValue("@id", 0L);
            var pB = ins.Parameters.AddWithValue("@b", "A");
            var pP = ins.Parameters.AddWithValue("@p", 0L);
            var pPay = ins.Parameters.AddWithValue("@pay", "");
            for (int i = 1; i <= 30; i++)
            {
                pId.Value = (long)i;
                pB.Value = (i % 2 == 0) ? "A" : "B";
                pP.Value = (long)(i % 5); // intentional ties
                pPay.Value = $"payload-{i}";
                ins.ExecuteNonQuery();
            }
            tx.Commit();
        }

        // Bucket A has 15 rows (Id = 2, 4, ..., 30). Sort Priority DESC, take OFFSET 2 LIMIT 4.
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT Id, Payload FROM Events WHERE Bucket = 'A' ORDER BY Priority DESC LIMIT 4 OFFSET 2;";
        using var r = cmd.ExecuteReader();
        var results = new List<(long Id, string Payload)>();
        while (r.Read())
        {
            results.Add((r.GetInt64(0), r.GetString(1)));
        }

        // Expected Priority=4 in A: 4, 14, 24; Priority=3 in A: 8, 18, 28 (tie-breaker: Record.Id ASC)
        // Full sorted top 6: (4,p4), (14,p4), (24,p4), (8,p3), (18,p3), (28,p3)
        // OFFSET 2 LIMIT 4 -> 24, 8, 18, 28
        Assert.Equal([(24L, "payload-24"), (8L, "payload-8"), (18L, "payload-18"), (28L, "payload-28")], results);
    }
}
