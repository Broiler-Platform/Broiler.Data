namespace Broiler.Data.Tests;

using Broiler.Data.File;
using Broiler.Data.Indexes;
using Broiler.Data.Memory;
using Broiler.Data.Query;
using Broiler.Data.Sql;
using Broiler.Data.Tables;
using Xunit;
using Record = Broiler.Data.Tables.Record;

public sealed class BoundedResultTests
{
    [Theory]
    [InlineData("SELECT * FROM T LIMIT 0;")]
    [InlineData("SELECT * FROM T LIMIT 0 OFFSET 2;")]
    [InlineData("SELECT V FROM T LIMIT 0;")]
    [InlineData("SELECT * FROM T WHERE S = 'a' LIMIT 0;")]
    [InlineData("SELECT V FROM T WHERE S = 'a' LIMIT 0;")]
    [InlineData("SELECT * FROM T WHERE V = 1 LIMIT 0;")]
    [InlineData("SELECT * FROM T WHERE V = 1 AND S = 'a' LIMIT 0;")]
    [InlineData("SELECT * FROM T ORDER BY V LIMIT 0;")]
    public void LimitZeroReturnsNoRows(string sql)
    {
        using var store = new MemoryKeyValueStore();
        using var db = new TableDatabase(store);
        using var indexes = new IndexManager(db, store);
        using var engine = new SqlEngine(db, indexes);
        engine.Execute("CREATE TABLE T (V INTEGER, S TEXT);");
        engine.Execute("CREATE INDEX idx_v ON T (V);");
        for (int i = 0; i < 5; i++) engine.Execute($"INSERT INTO T VALUES ({i}, 'a');");

        Assert.Empty(engine.Execute(sql).Records);
        engine.Execute("BEGIN;");
        Assert.Empty(engine.Execute(sql).Records);
        engine.Execute("ROLLBACK;");
    }

    [Fact]
    public void QueryLimitZeroReturnsNoRowsButStillValidates()
    {
        using var store = new MemoryKeyValueStore();
        using var db = CreateRows(store, 5);

        Assert.Empty(Query.From("T").Limit(0).Execute(db));
        Assert.Empty(Query.From("T").Select("V").Limit(0).Execute(db));
        Assert.Throws<ArgumentException>(() => Query.From("T").Select("Missing").Limit(0).Execute(db));
    }

    [Theory]
    [InlineData(1, 0)]
    [InlineData(10, 3)]
    [InlineData(127, 1)]
    [InlineData(200, 50)]
    [InlineData(1000, 0)]
    [InlineData(5, 5000)]
    [InlineData(int.MaxValue, 10)]
    public void SortedLimitMatchesFullSort(int limit, int offset)
    {
        using var store = new MemoryKeyValueStore();
        using var db = CreateRows(store, 2000);
        foreach (SortDirection direction in Enum.GetValues<SortDirection>())
        {
            // Many equal keys: the ID tie-break must survive trimming.
            long[] expected = Query.From("T").OrderBy("V", direction).Execute(db)
                .Skip(offset).Take(limit).Select(r => r.Id).ToArray();

            Assert.Equal(expected, Query.From("T").OrderBy("V", direction).Limit(limit).Offset(offset)
                .Execute(db).Select(r => r.Id));
            Assert.Equal(expected, Query.From("T").Select("S").OrderBy("V", direction).Limit(limit).Offset(offset)
                .Execute(db).Select(r => r.Id));
        }
    }

    [Theory]
    [InlineData("memory")]
    [InlineData("snapshot")]
    [InlineData("journal")]
    public void ScanOrderFollowsIdsAcrossInsertsDeletesAndReopen(string mode)
    {
        DirectoryInfo directory = Directory.CreateTempSubdirectory("broiler-order-");
        try
        {
            string path = Path.Combine(directory.FullName, "order.db");
            using (Core.IKeyValueStore store = mode == "memory"
                ? new MemoryKeyValueStore()
                : new FileKeyValueStore(path, useJournal: mode == "journal"))
            {
                using var db = CreateRows(store, 6);
                ITable table = db.GetTable("T");
                table.Delete(2);
                table.Delete(4);
                table.Insert(new Record(1L, "x"));
                table.Insert(new Record(1L, "y"));
                using (ITableTransaction tx = db.BeginTransaction())
                {
                    long canceled = tx.Insert("T", new Record(1L, "canceled"));
                    tx.Insert("T", new Record(1L, "z"));
                    tx.Delete("T", canceled);
                    tx.Commit();
                }
                table.Insert(new Record(1L, "last"));
                Check(db);

                // A second database over the same store must recover the same membership.
                using var second = new TableDatabase(store);
                Check(second);
            }

            if (mode != "memory")
            {
                using var reopened = new FileKeyValueStore(path);
                using var db = new TableDatabase(reopened);
                Check(db);
            }
        }
        finally
        {
            directory.Delete(recursive: true);
        }

        static void Check(TableDatabase db)
        {
            Assert.Equal(new long[] { 1, 3, 5, 6, 7, 8, 10, 11 }, db.GetTable("T").GetRecordIds());
            using var engine = new SqlEngine(db);
            Assert.Equal(new long[] { 5, 6, 7 },
                engine.Execute("SELECT * FROM T LIMIT 3 OFFSET 2;").Records.Select(r => r.Id));
        }
    }

    private static TableDatabase CreateRows(Core.IKeyValueStore store, int count)
    {
        var db = new TableDatabase(store);
        db.CreateTable(new TableSchema("T",
            [new ColumnDefinition("V", DataType.Integer, false), new ColumnDefinition("S", DataType.Text, false)]));
        using ITableTransaction tx = db.BeginTransaction();
        for (int i = 0; i < count; i++) tx.Insert("T", new Record((long)(i * 7919 % 37), "s" + i));
        tx.Commit();
        return db;
    }
}
