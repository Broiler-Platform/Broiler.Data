namespace Broiler.Data.Tests;

using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;
using Broiler.Data.AdoNet;
using Broiler.Data.File;
using Broiler.Data.Indexes;
using Broiler.Data.Tables;
using Xunit;
using File = System.IO.File;
using Record = Broiler.Data.Tables.Record;

public sealed class JournalTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"broiler-journal-{Guid.NewGuid():N}");
    private string Pathname => Path.Combine(_directory, "journal.bdb");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LargeBinaryRecordAndIndexSurviveReopenAndRollback(bool journal)
    {
        byte[] binary = new byte[5 * 1024 * 1024];
        new Random(1729).NextBytes(binary);
        byte[] digest = SHA256.HashData(binary);
        var connectionString = $"Data Source={Pathname};Journal={journal}";
        using (var connection = new BroilerConnection(connectionString))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "CREATE TABLE T (uid INTEGER, body BLOB); CREATE INDEX ix ON T (uid);";
            command.ExecuteNonQuery();
            command.CommandText = "INSERT INTO T VALUES (7, @body)";
            command.Parameters.AddWithValue("@body", binary);
            Assert.Equal(1, command.ExecuteNonQuery());

            using var tx = connection.BeginTransaction();
            command.Transaction = tx;
            command.CommandText = "UPDATE T SET uid=8, body=@body WHERE uid=7";
            binary[^1] ^= 0x80;
            Assert.Equal(1, command.ExecuteNonQuery());
            command.CommandText = "SELECT body FROM T WHERE uid=8";
            Assert.Equal(SHA256.HashData(binary), SHA256.HashData((byte[])command.ExecuteScalar()!));
            tx.Rollback();
        }

        using var reopened = new BroilerConnection($"Data Source={Pathname}");
        reopened.Open();
        using var query = reopened.CreateCommand();
        query.CommandText = "SELECT body FROM T WHERE uid=7";
        byte[] restored = Assert.IsType<byte[]>(query.ExecuteScalar());
        Assert.Equal(binary.Length, restored.Length);
        Assert.Equal(digest, SHA256.HashData(restored));
        query.CommandText = "SELECT uid FROM T WHERE uid=8";
        Assert.Null(query.ExecuteScalar());
    }

    [Fact]
    public void UpgradePreservesV1BytesAndCommitsOnlyAppend()
    {
        using (var snapshot = new FileKeyValueStore(Pathname))
        {
            snapshot.Put("first", [1]);
            snapshot.Put("old", [3]);
        }
        byte[] v1 = ReadFile();
        byte[] initial;
        using (var journal = new FileKeyValueStore(Pathname, useJournal: true))
        {
            initial = ReadFile();
            Assert.Equal(v1, initial[TransactionJournal.HeaderSize..]);
            using (var empty = journal.BeginTransaction()) empty.Commit();
            using (var rolledBack = journal.BeginTransaction())
            {
                rolledBack.Put("uncommitted", [4]);
                rolledBack.Rollback();
            }
            Assert.Equal(initial, ReadFile());
            using var batch = journal.BeginTransaction();
            batch.Put("first", [2]);
            batch.Put("new", [5]);
            batch.Delete("old");
            batch.Commit();
        }
        Assert.Equal(initial, ReadFile()[..initial.Length]);
        using (var reopened = new FileKeyValueStore(Pathname))
        {
            Assert.Equal(new byte[] { 2 }, reopened.Get("first"));
            Assert.Equal(new byte[] { 5 }, reopened.Get("new"));
            Assert.False(reopened.Contains("old"));
            Assert.False(reopened.Contains("uncommitted"));
            reopened.Delete("new");
        }
        using var again = new FileKeyValueStore(Pathname);
        Assert.Equal(1, again.Count);
    }

    [Theory]
    [InlineData("BeforeCreate")]
    [InlineData("HeaderWritten")]
    [InlineData("BasePublished")]
    public void FailedProvisioningPreservesCommittedSnapshot(string faultAt)
    {
        using (var snapshot = new FileKeyValueStore(Pathname)) snapshot.Put("first", [1]);
        Assert.Throws<IOException>(() => OpenWithFailure(faultAt, useJournal: true));
        using var reopened = new FileKeyValueStore(Pathname);
        Assert.Equal(new byte[] { 1 }, reopened.Get("first"));
    }

    [Theory]
    [InlineData("FrameHeaderWritten", false)]
    [InlineData("PartialPayloadWritten", false)]
    [InlineData("PartialCommitMarkerWritten", false)]
    [InlineData("BeforeFlush", true)]
    [InlineData("BeforePublish", true)]
    public void AppendFailureFaultsSessionAndRecoveryResolvesOutcome(string faultAt, bool committed)
    {
        using (var initial = new FileKeyValueStore(Pathname, useJournal: true)) initial.Put("first", [1]);
        using (var store = OpenWithFailure(faultAt))
        {
            using var batch = store.BeginTransaction();
            batch.Put("first", [2]);
            batch.Put("second", [3]);
            Assert.Contains("outcome is unknown", Assert.Throws<IOException>(batch.Commit).Message);
            Assert.Throws<InvalidOperationException>(() => store.Get("first"));
            Assert.Throws<InvalidOperationException>(() => store.Put("later", [4]));
        }
        using var recovered = new FileKeyValueStore(Pathname);
        Assert.Equal(new byte[] { committed ? (byte)2 : (byte)1 }, recovered.Get("first"));
        Assert.Equal(committed, recovered.Contains("second"));
        recovered.Put("later", [4]);
    }

    [Fact]
    public void OversizeOperationFailsBeforeAppendAndDoesNotFaultSession()
    {
        using var journal = new FileKeyValueStore(Pathname, useJournal: true);
        long before = new FileInfo(Pathname).Length;
        Assert.Throws<InvalidOperationException>(() => journal.Put(new string('a', 65_537), [1]));
        Assert.Equal(before, new FileInfo(Pathname).Length);
        journal.Put("", []);
        Assert.Empty(journal.Get(""));
    }

    [Fact]
    public void EveryTruncatedFramePrefixIsDiscardedAfterValidCommit()
    {
        byte[] complete;
        int prefix;
        using (var journal = new FileKeyValueStore(Pathname, useJournal: true))
        {
            journal.Put("first", [1]);
            prefix = checked((int)new FileInfo(Pathname).Length);
            using var batch = journal.BeginTransaction();
            batch.Delete("first");
            batch.Put("second", [2, 3, 4]);
            batch.Commit();
            complete = ReadFile();
        }

        for (int length = prefix + 1; length < complete.Length; length++)
        {
            File.WriteAllBytes(Pathname, complete[..length]);
            using var recovered = new FileKeyValueStore(Pathname);
            Assert.Equal(new byte[] { 1 }, recovered.Get("first"));
            Assert.False(recovered.Contains("second"));
            Assert.Equal(prefix, new FileInfo(Pathname).Length);
        }
        using var again = new FileKeyValueStore(Pathname);
        again.Put("third", [3]);
    }

    [Theory]
    [InlineData("header")]
    [InlineData("version")]
    [InlineData("identity")]
    [InlineData("checksum")]
    [InlineData("marker")]
    [InlineData("duplicate")]
    [InlineData("gap")]
    [InlineData("oversized")]
    [InlineData("invalid-tail-length")]
    [InlineData("invalid-tail-count")]
    public void CorruptionIsRejectedAndFileIsPreserved(string corruption)
    {
        using (var journal = new FileKeyValueStore(Pathname, useJournal: true))
        {
            journal.Put("first", [1]);
            journal.Put("second", [2]);
        }

        byte[] bytes = ReadFile();
        int start = TransactionJournal.HeaderSize + checked((int)BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(8, 8)));
        int next = start + TransactionJournal.FrameHeaderSize + BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(start + 12, 4)) + TransactionJournal.FooterSize;
        switch (corruption)
        {
            case "header":
                bytes = bytes[..30];
                break;
            case "version":
                bytes[4]++;
                break;
            case "identity":
                bytes[16]++;
                SHA256.HashData(bytes.AsSpan(0, 64), bytes.AsSpan(64, 32));
                break;
            case "checksum":
                bytes[next - 5] ^= 0x80;
                break;
            case "marker":
                bytes[next - 1] ^= 0x80;
                break;
            case "duplicate":
                BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(next + 4), 1);
                break;
            case "gap":
                BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(next + 4), 3);
                break;
            case "oversized":
                BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(start + 12), int.MaxValue);
                SHA256.HashData(bytes.AsSpan(start, 20), bytes.AsSpan(start + 20, 32));
                break;
            case "invalid-tail-length":
                BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(next + 12), -1);
                bytes = bytes[..(next + 16)];
                break;
            case "invalid-tail-count":
                bytes[next + 16] = byte.MaxValue;
                bytes = bytes[..(next + 17)];
                break;
        }

        File.WriteAllBytes(Pathname, bytes);
        Assert.Throws<InvalidDataException>(() => new FileKeyValueStore(Pathname));
        Assert.Equal(bytes, ReadFile());
    }

    [Fact]
    public void FramesFromAnotherGenerationCannotBeReplayedOnIdenticalSnapshot()
    {
        string other = Path.Combine(_directory, "other.bdb");
        using (var journal = new FileKeyValueStore(Pathname, useJournal: true)) journal.Put("first", [1]);
        using (var journal = new FileKeyValueStore(other, useJournal: true)) { }
        byte[] source = ReadFile();
        int baseEnd = checked(TransactionJournal.HeaderSize + (int)BinaryPrimitives.ReadInt64LittleEndian(source.AsSpan(8, 8)));
        using (var file = File.Open(other, FileMode.Append))
            file.Write(source.AsSpan(baseEnd));
        Assert.Throws<InvalidDataException>(() => new FileKeyValueStore(other));
    }

    [Fact]
    public void RecoveryFailureDoesNotPublishOrConsumeCommit()
    {
        using (var journal = new FileKeyValueStore(Pathname, useJournal: true)) journal.Put("first", [1]);
        byte[] before = ReadFile();
        Assert.Throws<IOException>(() => OpenWithFailure("BeforeReplay"));
        Assert.Equal(before, ReadFile());
        using var recovered = new FileKeyValueStore(Pathname);
        Assert.Equal(new byte[] { 1 }, recovered.Get("first"));
    }

    [Theory]
    [InlineData("HeaderWritten", false, 0)]
    [InlineData("BasePublished", false, 0)]
    [InlineData("FrameHeaderWritten", false, 0)]
    [InlineData("PartialPayloadWritten", false, 0)]
    [InlineData("PartialCommitMarkerWritten", false, 0)]
    [InlineData("BeforePublish", true, 0)]
    [InlineData("PartialPayloadWritten", false, 5 * 1024 * 1024)]
    [InlineData("PartialCommitMarkerWritten", false, 5 * 1024 * 1024)]
    [InlineData("BeforePublish", true, 5 * 1024 * 1024)]
    public async Task ProcessTerminationRecoversExactlyOneCommitPrefix(string boundary, bool committed, int payloadBytes)
    {
        using (var store = new FileKeyValueStore(Pathname))
        {
            store.Put("first", [1]);
            store.Put("old", [3]);
        }

        string configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name;
        string child = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../Broiler.Data.CrashTest/bin", configuration, "net10.0/Broiler.Data.CrashTest.dll"));
        Assert.True(File.Exists(child), $"Crash child missing: {child}");
        var info = new ProcessStartInfo("dotnet") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardInput = true };
        info.ArgumentList.Add(child);
        info.ArgumentList.Add(Pathname);
        info.ArgumentList.Add("journal-" + boundary);
        if (payloadBytes != 0) info.ArgumentList.Add(payloadBytes.ToString(System.Globalization.CultureInfo.InvariantCulture));
        using var process = Process.Start(info)!;
        CancellationToken token = TestContext.Current.CancellationToken;
        try
        {
            Assert.Equal(boundary, await process.StandardOutput.ReadLineAsync(token).AsTask().WaitAsync(TimeSpan.FromSeconds(15), token));
        }
        finally
        {
            if (!process.HasExited) process.Kill();
            await process.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(15), CancellationToken.None);
        }

        // Windows process termination can be observable before file-share cleanup completes.
        TimeSpan waitLimit = TimeSpan.FromSeconds(5);
        long start = Stopwatch.GetTimestamp();
        while (true)
        {
            try
            {
                using var handle = File.Open(Pathname + ".lock", FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                using var database = File.Open(Pathname, FileMode.Open, FileAccess.Read, FileShare.None);
                break;
            }
            catch (IOException ex) when (OperatingSystem.IsWindows() && (ex.HResult & 0xFFFF) == 32 &&
                Stopwatch.GetElapsedTime(start) < waitLimit)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(25), token);
            }
        }

        using var recovered = new FileKeyValueStore(Pathname);
        Assert.Equal(new byte[] { committed ? (byte)2 : (byte)1 }, recovered.Get("first"));
        Assert.Equal(!committed, recovered.Contains("old"));
        Assert.Equal(committed && payloadBytes != 0, recovered.Contains("large"));
        if (committed && payloadBytes != 0)
        {
            byte[] binary = recovered.Get("large");
            Assert.Equal(payloadBytes, binary.Length);
            byte[] expected = Enumerable.Range(0, payloadBytes).Select(i => (byte)(i % 251)).ToArray();
            Assert.Equal(SHA256.HashData(expected), SHA256.HashData(binary));
        }
    }

    [Fact]
    public void SqlRecoveryRebuildsIndexesFromCommittedRows()
    {
        using (var conn = new BroilerConnection($"Data Source={Pathname};Journal=true"))
        {
            conn.Open();
            using var command = conn.CreateCommand();
            command.CommandText = "CREATE TABLE T (val TEXT); CREATE INDEX ix ON T (val); INSERT INTO T VALUES ('old');";
            command.ExecuteNonQuery();
            using var transaction = conn.BeginTransaction();
            command.Transaction = transaction;
            command.CommandText = "UPDATE T SET val = 'new' WHERE val = 'old'; INSERT INTO T VALUES ('keep');";
            command.ExecuteNonQuery();
            transaction.Commit();
            using var rollback = conn.BeginTransaction();
            command.Transaction = rollback;
            command.CommandText = "DELETE FROM T WHERE val = 'new';";
            command.ExecuteNonQuery();
            rollback.Rollback();
        }

        using var reopened = new BroilerConnection($"Data Source={Pathname}");
        reopened.Open();
        using var query = reopened.CreateCommand();
        query.CommandText = "SELECT val FROM T WHERE val = 'old';";
        Assert.Null(query.ExecuteScalar());
        query.CommandText = "SELECT val FROM T WHERE val = 'new';";
        Assert.Equal("new", query.ExecuteScalar());
        query.CommandText = "SELECT val FROM T ORDER BY val;";
        using var reader = query.ExecuteReader();
        Assert.True(reader.Read());
        Assert.Equal("keep", reader.GetString(0));
        Assert.True(reader.Read());
        Assert.Equal("new", reader.GetString(0));
        Assert.False(reader.Read());
    }

    [Theory]
    [InlineData("PartialPayloadWritten", "old")]
    [InlineData("BeforePublish", "new")]
    public void FailedTableCommitFaultsIndexedReadsAndDefersObservers(string faultAt, string recoveredValue)
    {
        using (var seed = new FileKeyValueStore(Pathname, useJournal: true))
        using (var database = new TableDatabase(seed))
        using (var indexes = new IndexManager(database, seed))
        {
            var table = database.CreateTable(new TableSchema("T", [new ColumnDefinition("val", DataType.Text)]));
            table.Insert(new Record("old"));
            indexes.CreateIndex("ix", "T", "val");
        }

        using (var store = OpenWithFailure(faultAt))
        using (var database = new TableDatabase(store))
        using (var indexes = new IndexManager(database, store))
        {
            var table = database.GetTable("T");
            var index = indexes.GetIndex("ix");
            Assert.Equal(new long[] { 1 }, index.FindEqual("old"));
            bool notified = false;
            table.RecordUpdated += (_, _) => notified = true;
            Assert.Throws<IOException>(() => table.Update(1, new Record("new")));
            Assert.False(notified);
            Assert.Throws<InvalidOperationException>(() => table.Get(1));
            Assert.Throws<InvalidOperationException>(() => index.FindEqual("old"));
        }

        using var recovered = new FileKeyValueStore(Pathname);
        using var recoveredDatabase = new TableDatabase(recovered);
        using var recoveredIndexes = new IndexManager(recoveredDatabase, recovered);
        Assert.Equal(recoveredValue, recoveredDatabase.GetTable("T").Get(1).GetString(0));
        Assert.Equal(new long[] { 1 }, recoveredIndexes.GetIndex("ix").FindEqual(recoveredValue));
    }

    [Fact]
    public void OpenReaderRetainsImmutableRowAcrossJournalCommit()
    {
        using var connection = new BroilerConnection($"Data Source={Pathname};Journal=true");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "CREATE TABLE T (val TEXT); INSERT INTO T VALUES ('old');";
        command.ExecuteNonQuery();
        command.CommandText = "SELECT val FROM T;";
        using var reader = command.ExecuteReader();
        using var writer = connection.CreateCommand();
        writer.CommandText = "UPDATE T SET val = 'new';";
        Assert.Equal(1, writer.ExecuteNonQuery());
        Assert.True(reader.Read());
        Assert.Equal("old", reader.GetString(0));
        Assert.Equal("new", command.ExecuteScalar());
    }

    private byte[] ReadFile()
    {
        using var source = new FileStream(Pathname, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var bytes = new byte[checked((int)source.Length)];
        source.ReadExactly(bytes);
        return bytes;
    }

    private FileKeyValueStore OpenWithFailure(string name, bool useJournal = false)
    {
        var target = Enum.Parse<JournalStage>(name);
        return new FileKeyValueStore(Pathname, beforeSnapshotWrite: null, useJournal: useJournal, journalFault: stage =>
        {
            if (stage == target) throw new IOException($"Injected journal failure at {stage}.");
        });
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
    }
}
