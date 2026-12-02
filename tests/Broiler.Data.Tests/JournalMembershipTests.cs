namespace Broiler.Data.Tests;

using Broiler.Data.File;
using Broiler.Data.Indexes;
using Broiler.Data.Tables;
using Xunit;
using Record = Broiler.Data.Tables.Record;

public sealed class JournalMembershipTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("broiler-membership-");
    private string DatabasePath => Path.Combine(_directory.FullName, "membership.db");
    private const string SchemaKey = "sys.table.rows";
    private const string RetiredPayload = "data.rows.rec.90";

    [Fact]
    public void MixedHistoryMigratesOnlyChangedTablesAndRetainsRecordIds()
    {
        SeedLegacy();
        using (var snapshot = new FileKeyValueStore(DatabasePath))
        using (var db = new TableDatabase(snapshot))
        {
            Assert.Equal(new long[] { 1, 2 }, db.GetTable("rows").GetRecordIds());
            Assert.True(snapshot.Get(SchemaKey).AsSpan().StartsWith("SCH1"u8));
        }

        using (var history = new FileKeyValueStore(DatabasePath, useJournal: true))
        using (var db = new TableDatabase(history))
        {
            var table = db.GetTable("rows");
            Assert.True(table.Update(1, new Record("legacy journal update")));
            Assert.True(history.Get(SchemaKey).AsSpan().StartsWith("SCH1"u8));
        }

        using (var store = new FileKeyValueStore(DatabasePath))
        using (var db = new TableDatabase(store))
        {
            var table = db.GetTable("rows");
            using (var tx = db.BeginTransaction())
            {
                Assert.Equal("legacy journal update", tx.Get(table.Name, 1).GetString(0));
                Assert.True(tx.Update(table.Name, 1, new Record("changed")));
                Assert.True(tx.Delete(table.Name, 2));
                Assert.Equal(3, tx.Insert(table.Name, new Record("new")));
                long canceled = tx.Insert(table.Name, new Record("canceled"));
                Assert.Equal(4, canceled);
                Assert.True(tx.Delete(table.Name, canceled));
                tx.Commit();
            }

            Assert.Equal(new long[] { 1, 3 }, table.GetRecordIds());
            Assert.True(store.Get(SchemaKey).AsSpan().StartsWith("SCH2"u8));
            Assert.False(store.Contains(RetiredPayload));
            Assert.True(store.Get("sys.table.rows.rec.8").AsSpan().StartsWith("SCH1"u8));
            Assert.Equal("different table", db.GetTable("rows.rec.8").Get(1).GetString(0));
            long before = new FileInfo(DatabasePath).Length;
            using (var empty = db.BeginTransaction()) empty.Commit();
            using (var rollback = db.BeginTransaction())
            {
                Assert.Equal(5, rollback.Insert(table.Name, new Record("rolled back")));
                Assert.True(rollback.Delete(table.Name, 1));
                rollback.Rollback();
            }
            Assert.Equal(before, new FileInfo(DatabasePath).Length);
        }

        for (int i = 0; i < 2; i++)
        {
            using var store = new FileKeyValueStore(DatabasePath);
            using var db = new TableDatabase(store);
            using var indexes = new IndexManager(db, store);
            var table = db.GetTable("rows");
            Assert.Equal(new long[] { 1, 3 }, table.GetRecordIds());
            Assert.Equal("changed", table.Get(1).GetString(0));
            Assert.Equal("new", table.Get(3).GetString(0));
            Assert.Equal(new long[] { 1 }, indexes.GetIndex("by_value").FindEqual("changed"));
            if (i == 1) Assert.Equal(5, table.Insert(new Record("after reopen")));
        }
    }

    [Theory]
    [InlineData("PartialPayloadWritten", false)]
    [InlineData("BeforeFlush", true)]
    [InlineData("BeforePublish", true)]
    public void MigrationAndRowsAreOneRecoveryUnit(string faultAt, bool committed)
    {
        SeedLegacy();
        using (var upgrade = new FileKeyValueStore(DatabasePath, useJournal: true)) { }
        JournalStage target = Enum.Parse<JournalStage>(faultAt);
        using (var store = new FileKeyValueStore(DatabasePath, beforeSnapshotWrite: null, journalFault: stage =>
        {
            if (stage == target) throw new IOException("injected membership migration failure");
        }))
        using (var db = new TableDatabase(store))
        {
            using var tx = db.BeginTransaction();
            Assert.True(tx.Delete("rows", 1));
            Assert.Equal(3, tx.Insert("rows", new Record("new")));
            Assert.Throws<IOException>(tx.Commit);
            Assert.Throws<InvalidOperationException>(() => db.GetTable("rows").GetRecordIds());
        }

        using var recovered = new FileKeyValueStore(DatabasePath);
        using var database = new TableDatabase(recovered);
        using var indexes = new IndexManager(database, recovered);
        var table = database.GetTable("rows");
        Assert.Equal(committed ? new long[] { 2, 3 } : [1, 2], table.GetRecordIds());
        Assert.Equal(!committed, recovered.Contains(RetiredPayload));
        Assert.True(recovered.Get(SchemaKey).AsSpan().StartsWith(committed ? "SCH2"u8 : "SCH1"u8));
        Assert.Equal(committed ? new long[] { 3 } : [], indexes.GetIndex("by_value").FindEqual("new"));
        Assert.Equal(committed ? 4 : 3, table.Insert(new Record("after failure")));
    }

    [Fact]
    public void JournalMembershipStaysSmallAndRebuildsLargeTable()
    {
        const int count = 10_000;
        using (var store = new FileKeyValueStore(DatabasePath, useJournal: true))
        using (var db = new TableDatabase(store))
        {
            store.Put(RetiredPayload, [9]);
            var table = db.CreateTable(Schema("rows"));
            Assert.False(store.Contains(RetiredPayload));
            using (var tx = db.BeginTransaction())
            {
                for (int i = 0; i < count; i++) tx.Insert(table.Name, new Record("sample"));
                tx.Commit();
            }

            long beforeInsert = new FileInfo(DatabasePath).Length;
            Assert.Equal(count + 1, table.Insert(new Record("extra")));
            long beforeDelete = new FileInfo(DatabasePath).Length;
            Assert.True(table.Delete(2));
            Assert.InRange(beforeDelete - beforeInsert, 1, 512);
            Assert.InRange(new FileInfo(DatabasePath).Length - beforeDelete, 1, 512);
        }

        using var reopened = new FileKeyValueStore(DatabasePath);
        using var recovered = new TableDatabase(reopened);
        var records = recovered.GetTable("rows");
        Assert.Equal(count, records.Count);
        Assert.Equal(Enumerable.Range(1, count + 1).Where(id => id != 2).Select(id => (long)id), records.GetRecordIds());
        Assert.Equal(count + 2, records.Insert(new Record("next")));
    }

    private void SeedLegacy()
    {
        using var store = new FileKeyValueStore(DatabasePath);
        using var db = new TableDatabase(store);
        using var indexes = new IndexManager(db, store);
        var table = db.CreateTable(Schema("rows"));
        table.Insert(new Record("first"));
        table.Insert(new Record("second"));
        db.CreateTable(Schema("rows.rec.8")).Insert(new Record("different table"));
        indexes.CreateIndex("by_value", table.Name, "value");
        store.Put("data.rows.rec.3", [3]);
        store.Put(RetiredPayload, [9]);
    }

    private static TableSchema Schema(string name) => new(name, [new ColumnDefinition("value", DataType.Text)]);
    public void Dispose() => _directory.Delete(recursive: true);
}
