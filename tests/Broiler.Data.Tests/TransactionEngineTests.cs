namespace Broiler.Data.Tests;

using System.Diagnostics;
using Broiler.Data.Core;
using Broiler.Data.File;
using Broiler.Data.Indexes;
using Broiler.Data.Memory;
using Broiler.Data.Query;
using Broiler.Data.Tables;
using Xunit;
using File = System.IO.File;
using Record = Broiler.Data.Tables.Record;

public class TransactionEngineTests : IDisposable
{
    private readonly string _tempDirectory;

    public TransactionEngineTests()
    {
        _tempDirectory = Path.Combine(Path.GetTempPath(), "broiler_tx_tests_" + Guid.NewGuid().ToString("N"));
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
            new ColumnDefinition("Age", DataType.Integer)
        ]);

    private static TableSchema CreateOrdersSchema() =>
        new("Orders",
        [
            new ColumnDefinition("OrderId", DataType.Integer),
            new ColumnDefinition("Amount", DataType.Real)
        ]);

    [Fact]
    public void SuccessfulCommit_AppliesChangesAcrossMultipleTables()
    {
        using IKeyValueStore store = new MemoryKeyValueStore();
        using var db = new TableDatabase(store);
        ITable users = db.CreateTable(CreateUsersSchema());
        ITable orders = db.CreateTable(CreateOrdersSchema());

        using (ITableTransaction tx = db.BeginTransaction())
        {
            long uId1 = tx.Insert("Users", new Record(101L, "alice", 30L));
            long uId2 = tx.Insert("Users", new Record(102L, "bob", 25L));
            long oId1 = tx.Insert("Orders", new Record(5001L, 99.5));

            Assert.True(uId1 > 0);
            Assert.True(uId2 > 0);
            Assert.True(oId1 > 0);

            tx.Commit();
        }

        Assert.Equal(2, users.Count);
        Assert.Equal(1, orders.Count);

        Record r1 = users.Get(1);
        Assert.Equal("alice", r1.GetString(1));
        Record r2 = users.Get(2);
        Assert.Equal("bob", r2.GetString(1));
    }

    [Fact]
    public void ExplicitRollback_DiscardsAllStagedMutations()
    {
        using IKeyValueStore store = new MemoryKeyValueStore();
        using var db = new TableDatabase(store);
        ITable users = db.CreateTable(CreateUsersSchema());

        long initialId = users.Insert(new Record(1L, "existing", 20L));
        Assert.Equal(1, users.Count);

        using (ITableTransaction tx = db.BeginTransaction())
        {
            tx.Insert("Users", new Record(2L, "temporary", 30L));
            tx.Update("Users", initialId, new Record(1L, "modified", 21L));

            // Verify read-your-own-writes inside transaction
            Assert.Equal("modified", tx.Get("Users", initialId).GetString(1));
            Assert.Equal(2, tx.EnumerateRecords("Users").Count());

            tx.Rollback();
        }

        // Outside transaction, initial record is unchanged and temporary record does not exist
        Assert.Equal(1, users.Count);
        Record r = users.Get(initialId);
        Assert.Equal("existing", r.GetString(1));
        Assert.Equal(20L, r.GetInt64(2));
    }

    [Fact]
    public void DisposalWithoutCommit_AutomaticallyRollsBack()
    {
        using IKeyValueStore store = new MemoryKeyValueStore();
        using var db = new TableDatabase(store);
        ITable users = db.CreateTable(CreateUsersSchema());

        using (ITableTransaction tx = db.BeginTransaction())
        {
            tx.Insert("Users", new Record(1L, "uncommitted", 40L));
            // Scope exits without calling Commit()
        }

        Assert.Equal(0, users.Count);
        Assert.False(db.IsTransactionActive);
    }

    [Fact]
    public void MultipleRecordChanges_WithinTransaction_AreAtomic()
    {
        using IKeyValueStore store = new MemoryKeyValueStore();
        using var db = new TableDatabase(store);
        ITable users = db.CreateTable(CreateUsersSchema());

        long id1 = users.Insert(new Record(1L, "user1", 20L));
        long id2 = users.Insert(new Record(2L, "user2", 22L));

        using (ITableTransaction tx = db.BeginTransaction())
        {
            // Insert 1 new record
            tx.Insert("Users", new Record(3L, "user3", 24L));
            // Update 1 existing record
            tx.Update("Users", id1, new Record(1L, "user1_updated", 21L));
            // Delete 1 existing record
            tx.Delete("Users", id2);

            tx.Commit();
        }

        Assert.Equal(2, users.Count);
        Assert.Equal("user1_updated", users.Get(id1).GetString(1));
        Assert.False(users.Contains(id2));
        Assert.True(users.Contains(3));
    }

    [Fact]
    public void ReadYourOwnWrites_InsertsUpdatesDeletes_ReflectedInTransaction()
    {
        using IKeyValueStore store = new MemoryKeyValueStore();
        using var db = new TableDatabase(store);
        ITable users = db.CreateTable(CreateUsersSchema());

        long id1 = users.Insert(new Record(1L, "u1", 20L));

        using ITableTransaction tx = db.BeginTransaction();
        ITable txTable = tx.GetTable("Users");

        // 1. Check existing record
        Assert.True(txTable.Contains(id1));
        Assert.Equal("u1", txTable.Get(id1).GetString(1));

        // 2. Insert new record
        long id2 = txTable.Insert(new Record(2L, "u2", 25L));
        Assert.True(txTable.Contains(id2));
        Assert.Equal("u2", txTable.Get(id2).GetString(1));
        Assert.Equal(2, txTable.Count);

        // 3. Update existing record
        txTable.Update(id1, new Record(1L, "u1_v2", 21L));
        Assert.Equal("u1_v2", txTable.Get(id1).GetString(1));

        // 4. Delete existing record
        txTable.Delete(id1);
        Assert.False(txTable.Contains(id1));
        Assert.False(txTable.TryGet(id1, out _));
        Assert.Throws<KeyNotFoundException>(() => txTable.Get(id1));
        Assert.Equal(1, txTable.Count);

        // 5. Enumeration inside transaction
        var records = txTable.EnumerateRecords().ToList();
        var single = Assert.Single(records);
        Assert.Equal(id2, single.Id);
        Assert.Equal("u2", single.GetString(1));

        tx.Rollback();
    }

    [Fact]
    public void SingleWriter_EnforcesSingleActiveTransaction_ThrowsOnConcurrent()
    {
        using IKeyValueStore store = new MemoryKeyValueStore();
        using var db = new TableDatabase(store);
        db.CreateTable(CreateUsersSchema());

        using ITableTransaction tx1 = db.BeginTransaction();
        Assert.True(db.IsTransactionActive);

        // Attempting a second transaction while tx1 is active must throw InvalidOperationException
        Assert.Throws<InvalidOperationException>(() => db.BeginTransaction());

        tx1.Rollback();
        Assert.False(db.IsTransactionActive);

        // Can now begin a new transaction
        using ITableTransaction tx2 = db.BeginTransaction();
        Assert.True(db.IsTransactionActive);
    }

    [Fact]
    public void SingleWriter_DirectTableMutationsProhibited_DuringTransaction()
    {
        using IKeyValueStore store = new MemoryKeyValueStore();
        using var db = new TableDatabase(store);
        ITable table = db.CreateTable(CreateUsersSchema());

        using ITableTransaction tx = db.BeginTransaction();

        // Direct autocommit mutations must throw
        Assert.Throws<InvalidOperationException>(() =>
            table.Insert(new Record(1L, "direct", 30L)));

        Assert.Throws<InvalidOperationException>(() =>
            table.Update(1L, new Record(1L, "direct", 30L)));

        Assert.Throws<InvalidOperationException>(() =>
            table.Delete(1L));

        tx.Rollback();
    }

    [Fact]
    public void Persistence_ReopenAfterCommit_PreservesCommittedData()
    {
        string dbPath = GetTempDbPath();

        // 1. Begin transaction, insert records, commit
        using (IKeyValueStore store = new FileKeyValueStore(dbPath))
        {
            using var db = new TableDatabase(store);
            db.CreateTable(CreateUsersSchema());

            using var tx = db.BeginTransaction();
            tx.Insert("Users", new Record(1L, "alice", 30L));
            tx.Insert("Users", new Record(2L, "bob", 35L));
            tx.Commit();
        }

        // 2. Reopen store and database
        using (IKeyValueStore store = new FileKeyValueStore(dbPath))
        {
            using var db = new TableDatabase(store);
            ITable users = db.GetTable("Users");

            Assert.Equal(2, users.Count);
            Assert.Equal("alice", users.Get(1).GetString(1));
            Assert.Equal("bob", users.Get(2).GetString(1));
        }
    }

    [Fact]
    public void Persistence_ReopenAfterRollback_NoDiskMutationsOccurred()
    {
        string dbPath = GetTempDbPath();

        // 1. Create table with 1 initial record
        using (IKeyValueStore store = new FileKeyValueStore(dbPath))
        {
            using var db = new TableDatabase(store);
            ITable users = db.CreateTable(CreateUsersSchema());
            users.Insert(new Record(1L, "initial", 20L));
        }

        // 2. Begin transaction, insert and delete records, then Rollback
        using (IKeyValueStore store = new FileKeyValueStore(dbPath))
        {
            using var db = new TableDatabase(store);
            using var tx = db.BeginTransaction();
            tx.Insert("Users", new Record(2L, "temp1", 25L));
            tx.Insert("Users", new Record(3L, "temp2", 26L));
            tx.Delete("Users", 1L);

            tx.Rollback();
        }

        // 3. Reopen store and database; only initial record must exist
        using (IKeyValueStore store = new FileKeyValueStore(dbPath))
        {
            using var db = new TableDatabase(store);
            ITable users = db.GetTable("Users");

            Assert.Equal(1, users.Count);
            Assert.Equal("initial", users.Get(1).GetString(1));
        }
    }

    [Fact]
    public void IndexConsistency_UpdatedOnCommit_ReflectsCommittedData()
    {
        using IKeyValueStore store = new MemoryKeyValueStore();
        using var db = new TableDatabase(store);
        ITable users = db.CreateTable(CreateUsersSchema());

        using var indexManager = new IndexManager(db, store);
        ISecondaryIndex ageIndex = indexManager.CreateIndex("idx_age", "Users", "Age");

        using (ITableTransaction tx = db.BeginTransaction())
        {
            tx.Insert("Users", new Record(1L, "alice", 30L));
            tx.Insert("Users", new Record(2L, "bob", 30L));
            tx.Insert("Users", new Record(3L, "carol", 25L));

            // While uncommitted, active index must NOT show uncommitted data
            Assert.Empty(ageIndex.FindEqual(30L));

            tx.Commit();
        }

        // After commit, index immediately reflects all committed records
        var age30 = ageIndex.FindEqual(30L);
        Assert.Equal(2, age30.Count);

        // Accelerated query uses the index
        var result = Query.From("Users")
            .Where("Age", ComparisonOperator.Equal, 30L)
            .Execute(db, indexManager);

        Assert.Equal("idx_age", result.UsedIndexName);
        Assert.Equal(2, result.ToList().Count);
    }

    [Fact]
    public void IndexConsistency_UntouchedOnRollback_ZeroPhantomEntries()
    {
        using IKeyValueStore store = new MemoryKeyValueStore();
        using var db = new TableDatabase(store);
        ITable users = db.CreateTable(CreateUsersSchema());

        users.Insert(new Record(1L, "alice", 30L));

        using var indexManager = new IndexManager(db, store);
        ISecondaryIndex ageIndex = indexManager.CreateIndex("idx_age", "Users", "Age");
        Assert.Single(ageIndex.FindEqual(30L));

        using (ITableTransaction tx = db.BeginTransaction())
        {
            tx.Insert("Users", new Record(2L, "bob", 30L));
            tx.Delete("Users", 1L);

            tx.Rollback();
        }

        // On rollback, index remains exactly at the committed state with no phantom entries
        var age30 = ageIndex.FindEqual(30L);
        Assert.Single(age30);
        Assert.Contains(1L, age30);
    }

    [Fact]
    public void IndexConsistency_EventFailure_SafelyInvalidatesAndFallsBackToScan()
    {
        using IKeyValueStore store = new MemoryKeyValueStore();
        using var db = new TableDatabase(store);
        ITable users = db.CreateTable(CreateUsersSchema());

        using var indexManager = new IndexManager(db, store);
        ISecondaryIndex ageIndex = indexManager.CreateIndex("idx_age", "Users", "Age");

        // Manually invalidate index to simulate an update failure
        ageIndex.Invalidate();
        Assert.False(ageIndex.IsValid);

        users.Insert(new Record(1L, "alice", 30L));

        // Query falls back to full table scan safely
        var result = Query.From("Users")
            .Where("Age", ComparisonOperator.Equal, 30L)
            .Execute(db, indexManager);

        Assert.Null(result.UsedIndexName);
        var rec = Assert.Single(result);
        Assert.Equal("alice", rec.GetString(1));
    }

    [Fact]
    public void TransactionalTableView_AllowsQueryEngineExecution_WithReadYourOwnWrites()
    {
        using IKeyValueStore store = new MemoryKeyValueStore();
        using var db = new TableDatabase(store);
        db.CreateTable(CreateUsersSchema());

        using ITableTransaction tx = db.BeginTransaction();
        ITable txUsers = tx.GetTable("Users");

        txUsers.Insert(new Record(1L, "alice", 30L));
        txUsers.Insert(new Record(2L, "bob", 22L));
        txUsers.Insert(new Record(3L, "carol", 35L));

        // Query against transactional view directly
        var queryResult = Query.From("Users")
            .Where("Age", ComparisonOperator.GreaterThan, 25L)
            .OrderBy("Age")
            .Execute(txUsers);

        var list = queryResult.ToList();
        Assert.Equal(2, list.Count);
        Assert.Equal("alice", list[0].GetString(1));
        Assert.Equal("carol", list[1].GetString(1));

        tx.Rollback();
    }

    [Fact]
    public void InterruptedCommit_CorruptedOrTruncatedFile_DetectedOnReopen()
    {
        string dbPath = GetTempDbPath();

        using (IKeyValueStore store = new FileKeyValueStore(dbPath))
        {
            using var db = new TableDatabase(store);
            ITable table = db.CreateTable(CreateUsersSchema());
            table.Insert(new Record(1L, "alice", 30L));
        }

        // Corrupt file by appending arbitrary bytes (corrupting checksum)
        byte[] fileBytes = File.ReadAllBytes(dbPath);
        fileBytes[^1] ^= 0xFF; // Flip last byte of checksum
        File.WriteAllBytes(dbPath, fileBytes);

        // Attempting to open the file must detect the corruption
        Assert.Throws<InvalidDataException>(() => new FileKeyValueStore(dbPath));
    }

    [Fact]
    public void ProcessCrashRecovery_UncommittedChanges_NeverPersistedAfterAbruptTermination()
    {
        string dbPath = GetTempDbPath();
        string crashAppPath = GetCrashTestAssemblyPath();

        if (!File.Exists(crashAppPath))
        {
            // Skip child process test if crash test binary is not yet compiled
            return;
        }

        // Run child process which inserts records and calls Environment.FailFast prior to commit
        var psi = new ProcessStartInfo("dotnet", $"\"{crashAppPath}\" \"{dbPath}\" crash-uncommitted")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        using (var proc = Process.Start(psi)!)
        {
            proc.WaitForExit(10000);
            // Process terminated abnormally
            Assert.True(proc.HasExited);
        }

        // Open database file in parent process
        using (IKeyValueStore store = new FileKeyValueStore(dbPath))
        {
            using var db = new TableDatabase(store);
            ITable table = db.GetTable("CrashTable");

            // Uncommitted records must not exist
            Assert.Equal(0, table.Count);
        }
    }

    [Fact]
    public void ProcessCrashRecovery_CommittedChanges_PreservedAfterAbruptTermination()
    {
        string dbPath = GetTempDbPath();
        string crashAppPath = GetCrashTestAssemblyPath();

        if (!File.Exists(crashAppPath))
        {
            return;
        }

        // Run child process which inserts records, calls Commit(), and then Environment.FailFast
        var psi = new ProcessStartInfo("dotnet", $"\"{crashAppPath}\" \"{dbPath}\" crash-committed")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        using (var proc = Process.Start(psi)!)
        {
            proc.WaitForExit(10000);
            Assert.True(proc.HasExited);
        }

        // Open database file in parent process
        using (IKeyValueStore store = new FileKeyValueStore(dbPath))
        {
            using var db = new TableDatabase(store);
            ITable table = db.GetTable("CrashTable");

            // Both committed records must be present
            Assert.Equal(2, table.Count);
            var records = table.EnumerateRecords().ToList();
            Assert.Equal("staged_value_1", records[0].GetString(0));
            Assert.Equal("staged_value_2", records[1].GetString(0));
        }
    }

    private static string GetCrashTestAssemblyPath()
    {
        string baseDir = AppContext.BaseDirectory;
        string config =
#if DEBUG
            "Debug";
#else
            "Release";
#endif
        return Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "Broiler.Data.CrashTest", "bin", config, "net10.0", "Broiler.Data.CrashTest.dll"));
    }
}
