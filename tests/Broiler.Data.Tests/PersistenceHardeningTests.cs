namespace Broiler.Data.Tests;

using Broiler.Data.AdoNet;
using Broiler.Data.File;
using Broiler.Data.Indexes;
using Broiler.Data.Sql;
using Broiler.Data.Tables;
using Xunit;
using File = System.IO.File;
using Record = Broiler.Data.Tables.Record;

public sealed class PersistenceHardeningTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"broiler-hardening-{Guid.NewGuid():N}", "data.bdf");

    [Fact]
    public void IndexedPredicatesSeeStagedInsertsAndUpdates()
    {
        using var connection = new BroilerConnection($"Data Source={_path}");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "CREATE TABLE T (val TEXT); CREATE INDEX ix ON T (val); INSERT INTO T VALUES ('before');";
        command.ExecuteNonQuery();

        using var tx = connection.BeginTransaction();
        command.Transaction = tx;
        command.CommandText = "INSERT INTO T VALUES ('staged'); UPDATE T SET val = 'changed' WHERE val = 'before';";
        command.ExecuteNonQuery();
        command.CommandText = "SELECT val FROM T WHERE val = 'staged';";
        Assert.Equal("staged", command.ExecuteScalar());
        command.CommandText = "DELETE FROM T WHERE val = 'changed';";
        Assert.Equal(1, command.ExecuteNonQuery());
        command.CommandText = "UPDATE T SET val = 'updated' WHERE val = 'staged';";
        Assert.Equal(1, command.ExecuteNonQuery());
        tx.Rollback();
        command.Transaction = null;
        command.CommandText = "SELECT val FROM T WHERE val = 'before';";
        Assert.Equal("before", command.ExecuteScalar());
    }

    [Fact]
    public void FailedReplacementDoesNotExposeOrLaterPersistFailedPut()
    {
        // Windows file sharing prevents replacement while this non-delete-sharing handle is open.
        if (!OperatingSystem.IsWindows()) return;

        using (var store = new FileKeyValueStore(_path))
        {
            store.Put("existing", [1]);
            using (var blocker = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                Exception? failure = Xunit.Record.Exception(() => store.Put("existing", [2]));
                Assert.True(failure is IOException or UnauthorizedAccessException, failure?.ToString());
                Assert.Equal(new byte[] { 1 }, store.Get("existing"));
            }
            store.Put("another", [3]);
        }

        using var reopened = new FileKeyValueStore(_path);
        Assert.Equal(new byte[] { 1 }, reopened.Get("existing"));
        Assert.Equal(new byte[] { 3 }, reopened.Get("another"));
    }

    [Fact]
    public void ThrowingObserverDoesNotFailCommitOrSkipIndexAndTablePublication()
    {
        using (var store = new FileKeyValueStore(_path))
        using (var database = new TableDatabase(store))
        using (var indexes = new IndexManager(database, store))
        {
            var first = database.CreateTable(new TableSchema("First", [new ColumnDefinition("val", DataType.Text)]));
            var second = database.CreateTable(new TableSchema("Second", [new ColumnDefinition("val", DataType.Text)]));
            first.RecordInserted += _ => throw new InvalidOperationException("observer failed");
            var index = indexes.CreateIndex("ix", "First", "val");
            long secondCountAtNotification = -1;
            first.RecordInserted += _ => secondCountAtNotification = second.Count;

            using var tx = database.BeginTransaction();
            long id = tx.Insert("First", new Record("committed"));
            tx.Insert("Second", new Record("also committed"));
            tx.Commit();

            Assert.Equal(1, secondCountAtNotification);
            Assert.Equal(new[] { id }, index.FindEqual("committed"));
        }

        using var reopened = new FileKeyValueStore(_path);
        using var reopenedDatabase = new TableDatabase(reopened);
        Assert.Equal("committed", reopenedDatabase.GetTable("First").Get(1).GetString(0));
        Assert.Equal("also committed", reopenedDatabase.GetTable("Second").Get(1).GetString(0));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WriteOrFlushErrorLeavesRowsMetadataAndIndexesAtLastCommit(bool failDuringFlush)
    {
        bool fail = false;
        using (var store = new FileKeyValueStore(_path, beforeSnapshotWrite: stream =>
        {
            if (fail && !failDuringFlush)
            {
                stream.WriteByte(0x42);
                throw new IOException("Injected partial snapshot write.");
            }
        }, flushSnapshot: stream =>
        {
            if (fail && failDuringFlush)
            {
                throw new IOException("Injected snapshot flush error.");
            }
            stream.Flush(flushToDisk: true);
        }))
        using (var database = new TableDatabase(store))
        using (var indexes = new IndexManager(database, store))
        {
            var table = database.CreateTable(new TableSchema("T", [new ColumnDefinition("val", DataType.Text)]));
            long first = table.Insert(new Record("before"));
            var index = indexes.CreateIndex("ix", "T", "val");
            byte[] before = File.ReadAllBytes(_path);

            fail = true;
            using (var tx = database.BeginTransaction())
            {
                tx.Delete("T", first);
                tx.Insert("T", new Record("failed"));
                Assert.Throws<IOException>(tx.Commit);
            }
            Assert.Throws<IOException>(() => table.Delete(first));
            Assert.Throws<IOException>(() => table.Insert(new Record("failed")));
            Assert.Equal(before, File.ReadAllBytes(_path));
            Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(_path)!, "*.tmp"));
            Assert.Equal(new[] { first }, table.GetRecordIds());
            Assert.Equal(new[] { first }, index.FindEqual("before"));
            Assert.Empty(index.FindEqual("failed"));

            fail = false;
            Assert.Equal(first + 1, table.Insert(new Record("after")));
        }

        using var reopened = new FileKeyValueStore(_path);
        using var reopenedDatabase = new TableDatabase(reopened);
        Assert.Equal(new[] { "before", "after" },
            reopenedDatabase.GetTable("T").EnumerateRecords().OrderBy(row => row.Id).Select(row => row.GetString(0)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ReplacementErrorReconcilesNewImageOrRequiresReopen(bool readable)
    {
        bool fail = false;
        using (var store = new FileKeyValueStore(_path, beforeSnapshotWrite: null, replaceSnapshot: (temp, path, overwrite) =>
        {
            File.Move(temp, path, overwrite);
            if (fail)
            {
                if (!readable) File.WriteAllBytes(path, [0x42]);
                throw new IOException("Injected replacement error after publication.");
            }
        }))
        using (var database = new TableDatabase(store))
        using (var indexes = new IndexManager(database, store))
        {
            var table = database.CreateTable(new TableSchema("T", [new ColumnDefinition("val", DataType.Text)]));
            var index = indexes.CreateIndex("ix", "T", "val");
            fail = true;
            if (readable)
            {
                Assert.Equal(1, table.Insert(new Record("committed")));
                Assert.Equal(1, table.Count);
            }
            else
            {
                Assert.Contains("outcome is unknown", Assert.Throws<IOException>(() => table.Insert(new Record("uncertain"))).Message);
                Assert.Throws<InvalidOperationException>(() => _ = table.Count);
                Assert.Throws<InvalidOperationException>(() => _ = store.Count);
                Assert.Throws<InvalidOperationException>(() => database.BeginTransaction());
                Assert.Throws<InvalidOperationException>(() => index.FindEqual("uncertain"));
            }
        }
        if (readable)
        {
            using var reopened = new FileKeyValueStore(_path);
            using var database = new TableDatabase(reopened);
            Assert.Equal("committed", database.GetTable("T").Get(1).GetString(0));
        }
        else
        {
            Assert.Throws<InvalidDataException>(() => new FileKeyValueStore(_path));
        }
    }

    [Fact]
    public void SchemaWritesPublishCatalogsOnlyAfterSnapshotSucceeds()
    {
        int snapshots = 0;
        bool fail = false;
        using (var store = new FileKeyValueStore(_path, beforeSnapshotWrite: _ =>
        {
            snapshots++;
            if (fail) throw new IOException("Injected schema snapshot error.");
        }))
        using (var database = new TableDatabase(store))
        using (var indexes = new IndexManager(database, store))
        {
            var schema = new TableSchema("T", [new ColumnDefinition("val", DataType.Text)]);
            var table = database.CreateTable(schema);
            Assert.Equal(2, snapshots); // Initial image and table creation.
            long id = table.Insert(new Record("before"));
            fail = true;
            Assert.Throws<IOException>(() => database.CreateTable(new TableSchema("Other", schema.Columns)));
            Assert.False(database.TableExists("Other"));
            Assert.Throws<IOException>(() => indexes.CreateIndex("Ix", "T", "val"));
            Assert.False(indexes.TryGetIndex("Ix", out _));
            Assert.Throws<IOException>(() => database.DropTable("T"));
            Assert.Equal("before", table.Get(id).GetString(0));
            fail = false;

            int beforeCreate = snapshots;
            var index = indexes.CreateIndex("Ix", "T", "val");
            Assert.Equal(beforeCreate + 1, snapshots);
            fail = true;
            Assert.Throws<IOException>(() => indexes.DropIndex("ix"));
            Assert.Equal(new[] { id }, index.FindEqual("before"));
        }

        using var reopened = new FileKeyValueStore(_path);
        using var reopenedDatabase = new TableDatabase(reopened);
        using var reopenedIndexes = new IndexManager(reopenedDatabase, reopened);
        Assert.False(reopenedDatabase.TableExists("Other"));
        Assert.Equal("before", reopenedDatabase.GetTable("T").Get(1).GetString(0));
        Assert.Equal(new long[] { 1 }, reopenedIndexes.GetIndex("Ix").FindEqual("before"));
        Assert.True(reopenedIndexes.DropIndex("ix"));
        Assert.False(reopened.Contains("sys.index.Ix"));
        Assert.True(reopenedDatabase.DropTable("T"));
        Assert.False(reopened.Contains("data.T.rec.1"));
    }

    [Fact]
    public void LogicalWritesHaveOneSnapshotBoundaryAndEmptyCommitHasNone()
    {
        int snapshots = 0;
        using var store = new FileKeyValueStore(_path, beforeSnapshotWrite: _ => snapshots++);
        Assert.Equal(1, snapshots);
        using var database = new TableDatabase(store);
        using var sql = new SqlEngine(database);
        var table = database.CreateTable(new TableSchema("T", [new ColumnDefinition("val", DataType.Text)]));
        int CountSnapshots(Action action)
        {
            int before = snapshots;
            action();
            return snapshots - before;
        }
        long id = 0;
        int insert = CountSnapshots(() => id = table.Insert(new Record("initial")));
        int update = CountSnapshots(() => table.Update(id, new Record("updated")));
        int delete = CountSnapshots(() => table.Delete(id));
        int commit = CountSnapshots(() =>
        {
            using var tx = database.BeginTransaction();
            tx.Insert("T", new Record("a"));
            tx.Insert("T", new Record("b"));
            tx.Commit();
        });
        int empty = CountSnapshots(() => { using var tx = database.BeginTransaction(); tx.Commit(); });
        int rollback = CountSnapshots(() => { using var tx = database.BeginTransaction(); tx.Insert("T", new Record("discard")); tx.Rollback(); });
        Assert.Equal(new[] { 1, 1, 1, 1, 0, 0 }, new[] { insert, update, delete, commit, empty, rollback });
        Assert.Equal(1, CountSnapshots(() => Assert.Equal(2, sql.Execute("UPDATE T SET val = 'updated';").RowsAffected)));
        Assert.Equal(1, CountSnapshots(() => Assert.Equal(2, sql.Execute("DELETE FROM T;").RowsAffected)));
        Assert.Equal(0, CountSnapshots(() => Assert.Equal(0, sql.Execute("DELETE FROM T;").RowsAffected)));
    }

    public void Dispose()
    {
        if (Directory.Exists(Path.GetDirectoryName(_path)))
            Directory.Delete(Path.GetDirectoryName(_path)!, recursive: true);
    }
}
