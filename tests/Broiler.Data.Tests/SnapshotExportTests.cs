namespace Broiler.Data.Tests;

using System.IO;
using Broiler.Data.AdoNet;
using Broiler.Data.File;
using Xunit;
using File = System.IO.File;

public sealed class SnapshotExportTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExportPreservesCommittedStateAndDoesNotOverwrite(bool journal)
    {
        using var directory = new TestDirectory();
        string source = directory.PathFor("source.bdb");
        string destination = directory.PathFor("backup.bdb");
        var token = TestContext.Current.CancellationToken;
        using var store = new FileKeyValueStore(source, journal);
        store.Put("value", [1]);

        using (var transaction = store.BeginTransaction())
        {
            transaction.Put("value", [2]);
            Assert.Throws<InvalidOperationException>(() => store.ExportSnapshot(destination, cancellationToken: token));
            transaction.Rollback();
        }
        Assert.Throws<IOException>(() => store.ExportSnapshot(destination, maximumBytes: 1, cancellationToken: token));
        Assert.Throws<OperationCanceledException>(() => store.ExportSnapshot(destination, cancellationToken: new(true)));
        Assert.False(File.Exists(destination));

        store.ExportSnapshot(destination, cancellationToken: token);
        store.Put("value", [3]);
        Assert.Throws<IOException>(() => store.ExportSnapshot(destination, cancellationToken: token));
        Assert.Throws<IOException>(() => store.ExportSnapshot(source, cancellationToken: token));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(source)!, "*.export.tmp"));

        using var exported = new FileKeyValueStore(destination);
        Assert.Equal(new byte[] { 1 }, exported.Get("value"));
        Assert.Equal(new byte[] { 3 }, store.Get("value"));
    }

    [Fact]
    public void ExportRejectsADamagedCandidateAndKeepsTheWriterUsable()
    {
        using var directory = new TestDirectory();
        string destination = directory.PathFor("backup.bdb");
        bool damage = false;
        using var store = new FileKeyValueStore(directory.PathFor("source.bdb"), beforeSnapshotWrite: null,
            flushSnapshot: file =>
            {
                if (damage)
                {
                    file.Position = 0;
                    file.WriteByte(0);
                }
                file.Flush(flushToDisk: true);
            });
        store.Put("value", [1]);
        damage = true;
        Assert.Throws<InvalidDataException>(() => store.ExportSnapshot(destination,
            cancellationToken: TestContext.Current.CancellationToken));
        Assert.False(File.Exists(destination));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(destination)!, "*.export.tmp"));

        damage = false;
        store.Put("value", [2]);
        Assert.Equal(new byte[] { 2 }, store.Get("value"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FileBudgetRejectsBeforePublicationAndCanBeRaised(bool journal)
    {
        using var directory = new TestDirectory();
        string source = directory.PathFor("source.bdb");
        using var store = new FileKeyValueStore(source, journal);
        store.Put("committed", [1]);
        byte[] before = ReadShared(source);
        store.MaximumFileBytes = before.Length;
        using (var transaction = store.BeginTransaction())
        {
            transaction.Put("too-large", new byte[4096]);
            Assert.Throws<IOException>(() => transaction.Commit());
        }

        Assert.Equal(before, ReadShared(source));
        Assert.Equal(new byte[] { 1 }, store.Get("committed"));
        store.MaximumFileBytes += 8192;
        store.Put("next", [2]);
        Assert.Equal(new byte[] { 2 }, store.Get("next"));
    }

    private static byte[] ReadShared(string path)
    {
        using var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        byte[] content = new byte[checked((int)source.Length)];
        source.ReadExactly(content);
        return content;
    }

    [Fact]
    public void AdoNetExportsAReopenableDatabaseAndEnforcesItsCurrentFileLimit()
    {
        using var directory = new TestDirectory();
        string source = directory.PathFor("source.bdb");
        string destination = directory.PathFor("backup.bdb");
        using var connection = Open(source, true);
        using var command = connection.CreateCommand();
        command.CommandText = "CREATE TABLE items (id INTEGER); INSERT INTO items VALUES (1)";
        command.ExecuteNonQuery();
        connection.SetMaximumFileBytes(new FileInfo(source).Length);
        command.CommandText = "INSERT INTO items VALUES (2)";
        Assert.Throws<IOException>(() => command.ExecuteNonQuery());

        connection.ExportSnapshot(destination, cancellationToken: TestContext.Current.CancellationToken);
        using var backup = Open(destination, false);
        using var read = backup.CreateCommand();
        read.CommandText = "SELECT id FROM items";
        using var rows = read.ExecuteReader();
        Assert.True(rows.Read());
        Assert.Equal(1L, rows.GetInt64(0));
        Assert.False(rows.Read());
    }

    private static BroilerConnection Open(string path, bool journal)
    {
        var connection = new BroilerConnection(new BroilerConnectionStringBuilder
        {
            DataSource = path,
            UseJournal = journal
        }.ConnectionString);
        connection.Open();
        return connection;
    }

    private sealed class TestDirectory : IDisposable
    {
        private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("broiler-export-");
        public string PathFor(string name) => Path.Combine(_root.FullName, name);
        public void Dispose() => _root.Delete(recursive: true);
    }
}
