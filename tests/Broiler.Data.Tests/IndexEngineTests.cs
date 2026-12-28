namespace Broiler.Data.Tests;

using Broiler.Data.Core;
using Broiler.Data.File;
using Broiler.Data.Indexes;
using Broiler.Data.Memory;
using Broiler.Data.Query;
using Broiler.Data.Tables;
using Xunit;
using File = System.IO.File;
using Record = Broiler.Data.Tables.Record;

public class IndexEngineTests : IDisposable
{
    private readonly string _tempDirectory;

    public IndexEngineTests()
    {
        _tempDirectory = Path.Combine(Path.GetTempPath(), "broiler_index_tests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDirectory);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDirectory))
        {
            try
            {
                Directory.Delete(_tempDirectory, recursive: true);
            }
            catch
            {
                // Transient test cleanup
            }
        }
    }

    private string GetTempDbPath() =>
        Path.Combine(_tempDirectory, Guid.NewGuid().ToString("N") + ".bdf");

    private static TableSchema CreateUsersSchema() =>
        new("Users",
        [
            new ColumnDefinition("UserId", DataType.Integer),
            new ColumnDefinition("Username", DataType.Text),
            new ColumnDefinition("Age", DataType.Integer),
            new ColumnDefinition("Score", DataType.Real, isNullable: true)
        ]);

    [Fact]
    public void CreateIndex_OnEmptyTable_SucceedsAndAppearsInCatalog()
    {
        using IKeyValueStore store = new MemoryKeyValueStore();
        using var db = new TableDatabase(store);
        db.CreateTable(CreateUsersSchema());

        using var indexManager = new IndexManager(db, store);
        ISecondaryIndex idx = indexManager.CreateIndex("idx_users_username", "Users", "Username");

        Assert.NotNull(idx);
        Assert.Equal("idx_users_username", idx.Name);
        Assert.Equal("Users", idx.TableName);
        Assert.Equal("Username", idx.ColumnName);
        Assert.True(idx.IsValid);

        Assert.Contains("idx_users_username", indexManager.GetIndexNames());
        Assert.Single(indexManager.GetIndexesForTable("Users"));
    }

    [Fact]
    public void CreateIndex_OnTableWithExistingRecords_PopulatesIndex()
    {
        using IKeyValueStore store = new MemoryKeyValueStore();
        using var db = new TableDatabase(store);
        ITable table = db.CreateTable(CreateUsersSchema());

        long id1 = table.Insert(new Record(1L, "alice", 30L, 95.5));
        long id2 = table.Insert(new Record(2L, "bob", 25L, 88.0));
        long id3 = table.Insert(new Record(3L, "carol", 30L, null));

        using var indexManager = new IndexManager(db, store);
        ISecondaryIndex ageIndex = indexManager.CreateIndex("idx_age", "Users", "Age");

        var age30 = ageIndex.FindEqual(30L);
        Assert.Equal(2, age30.Count);
        Assert.Contains(id1, age30);
        Assert.Contains(id3, age30);

        var age25 = ageIndex.FindEqual(25L);
        Assert.Single(age25);
        Assert.Contains(id2, age25);
    }

    [Fact]
    public void CreateIndex_DuplicateIndexName_ThrowsInvalidOperationException()
    {
        using IKeyValueStore store = new MemoryKeyValueStore();
        using var db = new TableDatabase(store);
        db.CreateTable(CreateUsersSchema());

        using var indexManager = new IndexManager(db, store);
        indexManager.CreateIndex("idx_dup", "Users", "Username");

        Assert.Throws<InvalidOperationException>(() =>
            indexManager.CreateIndex("idx_dup", "Users", "Age"));
    }

    [Fact]
    public void CreateIndex_NonExistentColumn_ThrowsArgumentException()
    {
        using IKeyValueStore store = new MemoryKeyValueStore();
        using var db = new TableDatabase(store);
        db.CreateTable(CreateUsersSchema());

        using var indexManager = new IndexManager(db, store);

        Assert.Throws<ArgumentException>(() =>
            indexManager.CreateIndex("idx_missing", "Users", "NonExistentColumn"));
    }

    [Fact]
    public void FindEqual_ReturnsMatchingRecordIds_AndHandlesDuplicates()
    {
        using IKeyValueStore store = new MemoryKeyValueStore();
        using var db = new TableDatabase(store);
        ITable table = db.CreateTable(CreateUsersSchema());

        using var indexManager = new IndexManager(db, store);
        ISecondaryIndex idx = indexManager.CreateIndex("idx_age", "Users", "Age");

        long id1 = table.Insert(new Record(100L, "u1", 20L, 10.0));
        long id2 = table.Insert(new Record(200L, "u2", 20L, 20.0));
        long id3 = table.Insert(new Record(300L, "u3", 20L, 30.0));
        long id4 = table.Insert(new Record(400L, "u4", 25L, 40.0));

        var ids20 = idx.FindEqual(20L);
        Assert.Equal(3, ids20.Count);
        Assert.Equal([id1, id2, id3], ids20);

        var idsMissing = idx.FindEqual(99L);
        Assert.Empty(idsMissing);
    }

    [Fact]
    public void FindRange_Integer_ReturnsMatchingBounds()
    {
        using IKeyValueStore store = new MemoryKeyValueStore();
        using var db = new TableDatabase(store);
        ITable table = db.CreateTable(CreateUsersSchema());

        using var indexManager = new IndexManager(db, store);
        ISecondaryIndex idx = indexManager.CreateIndex("idx_age", "Users", "Age");

        long id1 = table.Insert(new Record(1L, "u1", 10L, 1.0));
        long id2 = table.Insert(new Record(2L, "u2", 20L, 2.0));
        long id3 = table.Insert(new Record(3L, "u3", 30L, 3.0));
        long id4 = table.Insert(new Record(4L, "u4", 40L, 4.0));
        long id5 = table.Insert(new Record(5L, "u5", 50L, 5.0));

        // Inclusive 20 to 40
        var rangeInc = idx.FindRange(lowerBound: 20L, includeLower: true, upperBound: 40L, includeUpper: true);
        Assert.Equal([id2, id3, id4], rangeInc);

        // Exclusive 20 to 40
        var rangeExc = idx.FindRange(lowerBound: 20L, includeLower: false, upperBound: 40L, includeUpper: false);
        Assert.Equal([id3], rangeExc);

        // Open lower bound (< 30)
        var rangeOpenLower = idx.FindRange(lowerBound: null, includeLower: false, upperBound: 30L, includeUpper: false);
        Assert.Equal([id1, id2], rangeOpenLower);

        // Open upper bound (>= 40)
        var rangeOpenUpper = idx.FindRange(lowerBound: 40L, includeLower: true, upperBound: null, includeUpper: false);
        Assert.Equal([id4, id5], rangeOpenUpper);
    }

    [Fact]
    public void NullHandling_FindNull_And_FindNotNull_AreAccurate()
    {
        using IKeyValueStore store = new MemoryKeyValueStore();
        using var db = new TableDatabase(store);
        ITable table = db.CreateTable(CreateUsersSchema());

        using var indexManager = new IndexManager(db, store);
        ISecondaryIndex scoreIdx = indexManager.CreateIndex("idx_score", "Users", "Score");

        long id1 = table.Insert(new Record(1L, "u1", 20L, 10.5));
        long id2 = table.Insert(new Record(2L, "u2", 22L, null));
        long id3 = table.Insert(new Record(3L, "u3", 25L, 15.0));
        long id4 = table.Insert(new Record(4L, "u4", 28L, null));

        var nullIds = scoreIdx.FindNull();
        Assert.Equal(2, nullIds.Count);
        Assert.Equal([id2, id4], nullIds);

        var notNullIds = scoreIdx.FindNotNull();
        Assert.Equal(2, notNullIds.Count);
        Assert.Equal([id1, id3], notNullIds);

        // FindEqual(null) matches FindNull()
        Assert.Equal(nullIds, scoreIdx.FindEqual(null));
    }

    [Fact]
    public void Maintenance_RecordInserted_UpdatesIndex()
    {
        using IKeyValueStore store = new MemoryKeyValueStore();
        using var db = new TableDatabase(store);
        ITable table = db.CreateTable(CreateUsersSchema());

        using var indexManager = new IndexManager(db, store);
        ISecondaryIndex idx = indexManager.CreateIndex("idx_username", "Users", "Username");

        Assert.Empty(idx.FindEqual("dave"));

        long id = table.Insert(new Record(10L, "dave", 40L, 77.0));

        var matches = idx.FindEqual("dave");
        Assert.Single(matches);
        Assert.Contains(id, matches);
    }

    [Fact]
    public void Maintenance_RecordUpdated_UpdatesIndexCorrectly()
    {
        using IKeyValueStore store = new MemoryKeyValueStore();
        using var db = new TableDatabase(store);
        ITable table = db.CreateTable(CreateUsersSchema());

        using var indexManager = new IndexManager(db, store);
        ISecondaryIndex idx = indexManager.CreateIndex("idx_age", "Users", "Age");

        long id = table.Insert(new Record(1L, "alice", 30L, 90.0));
        Assert.Single(idx.FindEqual(30L));
        Assert.Empty(idx.FindEqual(31L));

        // Update age from 30 to 31
        table.Update(id, new Record(1L, "alice", 31L, 90.0));

        Assert.Empty(idx.FindEqual(30L));
        var updatedMatches = idx.FindEqual(31L);
        Assert.Single(updatedMatches);
        Assert.Contains(id, updatedMatches);
    }

    [Fact]
    public void Maintenance_RecordDeleted_RemovesFromIndex()
    {
        using IKeyValueStore store = new MemoryKeyValueStore();
        using var db = new TableDatabase(store);
        ITable table = db.CreateTable(CreateUsersSchema());

        using var indexManager = new IndexManager(db, store);
        ISecondaryIndex idx = indexManager.CreateIndex("idx_username", "Users", "Username");

        long id = table.Insert(new Record(5L, "eve", 28L, 99.0));
        Assert.Single(idx.FindEqual("eve"));

        table.Delete(id);

        Assert.Empty(idx.FindEqual("eve"));
    }

    [Fact]
    public void DropIndex_RemovesFromCatalog_AndUnsubscribesEvents()
    {
        using IKeyValueStore store = new MemoryKeyValueStore();
        using var db = new TableDatabase(store);
        ITable table = db.CreateTable(CreateUsersSchema());

        using var indexManager = new IndexManager(db, store);
        ISecondaryIndex idx = indexManager.CreateIndex("idx_temp", "Users", "Username");

        Assert.True(indexManager.TryGetIndex("idx_temp", out _));

        bool dropped = indexManager.DropIndex("idx_temp");
        Assert.True(dropped);
        Assert.False(indexManager.TryGetIndex("idx_temp", out _));
        Assert.False(idx.IsValid);

        // Subsequent insertions don't fail or maintain the dropped index
        table.Insert(new Record(10L, "frank", 35L, 80.0));
        Assert.Empty(idx.FindEqual("frank"));
    }

    [Fact]
    public void Rebuild_RestoresValidState_FromTable()
    {
        using IKeyValueStore store = new MemoryKeyValueStore();
        using var db = new TableDatabase(store);
        ITable table = db.CreateTable(CreateUsersSchema());

        long id1 = table.Insert(new Record(1L, "a", 10L, 1.0));
        long id2 = table.Insert(new Record(2L, "b", 20L, 2.0));

        using var indexManager = new IndexManager(db, store);
        ISecondaryIndex idx = indexManager.CreateIndex("idx_age", "Users", "Age");

        idx.Invalidate();
        Assert.False(idx.IsValid);
        Assert.Empty(idx.FindEqual(10L));

        idx.Rebuild(table);
        Assert.True(idx.IsValid);
        Assert.Equal([id1], idx.FindEqual(10L));
        Assert.Equal([id2], idx.FindEqual(20L));
    }

    [Fact]
    public void Query_WithIndex_ReturnsUsedIndexName_AndMatchesFullScanResults()
    {
        using IKeyValueStore store = new MemoryKeyValueStore();
        using var db = new TableDatabase(store);
        ITable table = db.CreateTable(CreateUsersSchema());

        for (int i = 1; i <= 20; i++)
        {
            table.Insert(new Record((long)i, $"user_{i}", (long)(20 + (i % 5)), (double)i * 1.5));
        }

        using var indexManager = new IndexManager(db, store);
        indexManager.CreateIndex("idx_user_age", "Users", "Age");

        // Query with index manager
        var indexedResult = Query.From("Users")
            .Where("Age", ComparisonOperator.Equal, 22L)
            .Execute(db, indexManager);

        Assert.Equal("idx_user_age", indexedResult.UsedIndexName);

        // Query without index manager (full scan fallback)
        var unindexedResult = Query.From("Users")
            .Where("Age", ComparisonOperator.Equal, 22L)
            .Execute(db);

        Assert.Null(unindexedResult.UsedIndexName);

        // Soundness: both executions must produce identical results
        var indexedList = indexedResult.ToList();
        var unindexedList = unindexedResult.ToList();

        Assert.Equal(unindexedList.Count, indexedList.Count);
        Assert.NotEmpty(indexedList);
        for (int i = 0; i < indexedList.Count; i++)
        {
            Assert.Equal(unindexedList[i].Id, indexedList[i].Id);
            Assert.Equal(unindexedList[i].Values, indexedList[i].Values);
        }
    }

    [Fact]
    public void Query_WithoutIndex_UsesFullScan_UsedIndexNameIsNull()
    {
        using IKeyValueStore store = new MemoryKeyValueStore();
        using var db = new TableDatabase(store);
        ITable table = db.CreateTable(CreateUsersSchema());

        table.Insert(new Record(1L, "alice", 30L, 95.0));

        using var indexManager = new IndexManager(db, store);
        // Index is on "Age", but query filters on "Username"
        indexManager.CreateIndex("idx_age", "Users", "Age");

        var result = Query.From("Users")
            .Where("Username", ComparisonOperator.Equal, "alice")
            .Execute(db, indexManager);

        Assert.Null(result.UsedIndexName);
        var rec = Assert.Single(result);
        Assert.Equal("alice", rec.Values[1]);
    }

    [Fact]
    public void Query_WithAndPredicate_AcceleratesMatchingClause()
    {
        using IKeyValueStore store = new MemoryKeyValueStore();
        using var db = new TableDatabase(store);
        ITable table = db.CreateTable(CreateUsersSchema());

        table.Insert(new Record(1L, "alice", 30L, 90.0));
        table.Insert(new Record(2L, "bob", 30L, 80.0));
        table.Insert(new Record(3L, "carol", 25L, 85.0));

        using var indexManager = new IndexManager(db, store);
        indexManager.CreateIndex("idx_age", "Users", "Age");

        // Where Age == 30 AND Username == 'bob'
        var result = Query.From("Users")
            .Where("Age", ComparisonOperator.Equal, 30L)
            .Where("Username", ComparisonOperator.Equal, "bob")
            .Execute(db, indexManager);

        Assert.Equal("idx_age", result.UsedIndexName);
        var rec = Assert.Single(result);
        Assert.Equal("bob", rec.Values[1]);
    }

    [Fact]
    public void Query_WithRangePredicate_AcceleratesUsingRangeScan()
    {
        using IKeyValueStore store = new MemoryKeyValueStore();
        using var db = new TableDatabase(store);
        ITable table = db.CreateTable(CreateUsersSchema());

        for (int i = 1; i <= 10; i++)
        {
            table.Insert(new Record((long)i, $"u{i}", (long)(i * 10), (double)i));
        }

        using var indexManager = new IndexManager(db, store);
        indexManager.CreateIndex("idx_age", "Users", "Age");

        var result = Query.From("Users")
            .Where("Age", ComparisonOperator.GreaterThan, 60L)
            .Execute(db, indexManager);

        Assert.Equal("idx_age", result.UsedIndexName);
        var list = result.ToList();
        Assert.Equal(4, list.Count); // 70, 80, 90, 100
    }

    [Fact]
    public void Query_WithNullPredicate_AcceleratesUsingNullIndex()
    {
        using IKeyValueStore store = new MemoryKeyValueStore();
        using var db = new TableDatabase(store);
        ITable table = db.CreateTable(CreateUsersSchema());

        table.Insert(new Record(1L, "u1", 20L, 10.0));
        table.Insert(new Record(2L, "u2", 22L, null));
        table.Insert(new Record(3L, "u3", 24L, null));

        using var indexManager = new IndexManager(db, store);
        indexManager.CreateIndex("idx_score", "Users", "Score");

        var result = Query.From("Users")
            .Where(FilterPredicate.IsNull("Score"))
            .Execute(db, indexManager);

        Assert.Equal("idx_score", result.UsedIndexName);
        var list = result.ToList();
        Assert.Equal(2, list.Count);
    }

    [Fact]
    public void Query_WithOrPredicate_TransparentlyFallsBackToFullScan()
    {
        using IKeyValueStore store = new MemoryKeyValueStore();
        using var db = new TableDatabase(store);
        ITable table = db.CreateTable(CreateUsersSchema());

        table.Insert(new Record(1L, "alice", 30L, 90.0));
        table.Insert(new Record(2L, "bob", 25L, 80.0));
        table.Insert(new Record(3L, "carol", 40L, 85.0));

        using var indexManager = new IndexManager(db, store);
        indexManager.CreateIndex("idx_age", "Users", "Age");

        var orFilter = FilterPredicate.Or(
            FilterPredicate.Equal("Age", 30L),
            FilterPredicate.Equal("Username", "bob"));

        var result = Query.From("Users")
            .Where(orFilter)
            .Execute(db, indexManager);

        // Or predicates cannot be safely satisfied by a single single-column index scan without full scan fallback
        Assert.Null(result.UsedIndexName);
        var list = result.ToList();
        Assert.Equal(2, list.Count);
    }

    [Fact]
    public void Persistence_IndexesSurviveStoreReopening_WithFileKeyValueStore()
    {
        string dbPath = GetTempDbPath();

        // 1. Create table, index, and initial records
        using (IKeyValueStore store = new FileKeyValueStore(dbPath))
        {
            using var db = new TableDatabase(store);
            ITable table = db.CreateTable(CreateUsersSchema());
            table.Insert(new Record(1L, "alice", 30L, 90.0));
            table.Insert(new Record(2L, "bob", 25L, 85.0));

            using var indexManager = new IndexManager(db, store);
            indexManager.CreateIndex("idx_persisted_age", "Users", "Age");
        }

        // 2. Reopen store and database with a new IndexManager
        using (IKeyValueStore store = new FileKeyValueStore(dbPath))
        {
            using var db = new TableDatabase(store);
            using var indexManager = new IndexManager(db, store);

            Assert.Contains("idx_persisted_age", indexManager.GetIndexNames());
            ISecondaryIndex idx = indexManager.GetIndex("idx_persisted_age");
            Assert.True(idx.IsValid);

            // Verify index is immediately queryable and populated
            var age30 = idx.FindEqual(30L);
            Assert.Single(age30);

            // Execute query using reopened index
            var queryResult = Query.From("Users")
                .Where("Age", ComparisonOperator.Equal, 30L)
                .Execute(db, indexManager);

            Assert.Equal("idx_persisted_age", queryResult.UsedIndexName);
            var rec = Assert.Single(queryResult);
            Assert.Equal("alice", rec.Values[1]);
        }
    }

    [Fact]
    public void CorruptIndexMetadata_HandledGracefully_FallsBackSafely()
    {
        using IKeyValueStore store = new MemoryKeyValueStore();
        using var db = new TableDatabase(store);
        db.CreateTable(CreateUsersSchema());

        // Corrupt catalog entry in store
        store.Put("sys.catalog.indexes", [0xFF, 0xFE, 0xFD]);

        // Creating index manager should not throw; should omit corrupt index
        using var indexManager = new IndexManager(db, store);
        Assert.Empty(indexManager.GetIndexNames());
        Assert.Contains("catalog", Assert.Single(indexManager.LoadProblems));
    }

    [Fact]
    public void DamagedIndexIsReportedWithoutAffectingOthers()
    {
        using IKeyValueStore store = new MemoryKeyValueStore();
        using var db = new TableDatabase(store);
        db.CreateTable(CreateUsersSchema());
        using (var original = new IndexManager(db, store))
        {
            Assert.Empty(original.LoadProblems);
            original.CreateIndex("idx_damaged", "Users", "Age");
            original.CreateIndex("idx_missing", "Users", "Age");
            original.CreateIndex("idx_healthy", "Users", "Age");
        }
        store.Put("sys.index.idx_damaged", [0, 1, 2]);
        store.Delete("sys.index.idx_missing");

        using var reopened = new IndexManager(db, store);
        Assert.Equal(["idx_healthy"], reopened.GetIndexNames());
        Assert.Equal(2, reopened.LoadProblems.Count);
        Assert.Contains("idx_damaged", reopened.LoadProblems[0]);
        Assert.Contains("idx_missing", reopened.LoadProblems[1]);

        reopened.CreateIndex("idx_damaged", "Users", "Age");
        using var repaired = new IndexManager(db, store);
        Assert.Empty(repaired.LoadProblems);
        Assert.Equal(2, repaired.GetIndexNames().Count);
    }
}
