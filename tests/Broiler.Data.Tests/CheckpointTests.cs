namespace Broiler.Data.Tests;

using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Broiler.Data.AdoNet;
using Broiler.Data.Core;
using Broiler.Data.File;
using Broiler.Data.Indexes;
using Broiler.Data.Tables;
using Xunit;
using Record = Broiler.Data.Tables.Record;
using File = System.IO.File;

public sealed class CheckpointTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("broiler-checkpoint-");
    private string DatabasePath => Path.Combine(_directory.FullName, "db");
    private string CandidatePath
    {
        get
        {
            using var raw = new FileStream(DatabasePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return FileKeyValueStore.GetCheckpointCandidatePath(DatabasePath, TransactionJournal.ReadHeader(raw));
        }
    }

    [Theory]
    [InlineData("Requested", false)]
    [InlineData("RemovingOrphan", false)]
    [InlineData("OrphanRemoved", false)]
    [InlineData("SnapshotCreated", false)]
    [InlineData("SnapshotSerializing", false)]
    [InlineData("SnapshotWriting", false)]
    [InlineData("SnapshotWritten", false)]
    [InlineData("SnapshotFlushed", false)]
    [InlineData("CandidateVerified", false)]
    [InlineData("BeforeInstall", false)]
    [InlineData("Installing", false)]
    [InlineData("Installed", true)]
    [InlineData("BeforeTransition", true)]
    [InlineData("Transitioning", true)]
    [InlineData("Transitioned", true)]
    [InlineData("Cleanup", true)]
    [InlineData("SnapshotFlushed", false, true)]
    [InlineData("Installed", true, true)]
    public async Task ProcessTerminationPreservesCommittedStateAtEveryBoundary(string boundary, bool installed, bool large = false)
    {
        Seed(large);
        if (boundary is "RemovingOrphan" or "OrphanRemoved") File.WriteAllBytes(CandidatePath, [1, 2, 3]);
        byte[] before = LogicalChecksum();
        await KillAt(boundary);
        Assert.Equal(large ? 3u : installed ? 2u : 1u, ReadVersion());
        Assert.Equal(before, LogicalChecksum());
        Assert.Equal(before, LogicalChecksum());
        using (var store = new FileKeyValueStore(DatabasePath))
        using (var db = new TableDatabase(store))
        {
            long next = db.GetTable("Rows").Insert(new Record("after crash"));
            Assert.Equal(4, next);
        }
        using var last = new FileKeyValueStore(DatabasePath);
        using var reopened = new TableDatabase(last);
        Assert.Equal("after crash", reopened.GetTable("Rows").Get(4).GetString(0));
    }

    [Theory]
    [InlineData("SnapshotCreated")]
    [InlineData("SnapshotSerializing")]
    [InlineData("SnapshotWriting")]
    [InlineData("SnapshotFlushed")]
    [InlineData("BeforeInstall")]
    [InlineData("Installing")]
    public void PrepublicationFailurePreservesFileAndLiveWriter(string boundary)
    {
        Seed();
        var target = Enum.Parse<CheckpointStage>(boundary);
        using (var store = new FileKeyValueStore(DatabasePath))
        {
            long before = new FileInfo(DatabasePath).Length;
            Assert.Throws<IOException>(() => store.Checkpoint(at =>
            {
                if (at == target) throw new IOException("injected checkpoint failure");
            }));
            Assert.Equal(before, new FileInfo(DatabasePath).Length);
            Assert.False(File.Exists(CandidatePath));
            store.Put("later", [42]);
        }

        using var reopened = new FileKeyValueStore(DatabasePath);
        Assert.Equal(new byte[] { 42 }, reopened.Get("later"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReplacementExceptionIsReconciledBeforeFurtherWrites(bool installFirst)
    {
        Seed();
        using (var store = new FileKeyValueStore(DatabasePath, beforeSnapshotWrite: null, replaceSnapshot: (a, b, replace) =>
        {
            if (installFirst) File.Move(a, b, replace);
            throw new IOException("injected replacement result");
        }))
        {
            if (installFirst) store.Checkpoint();
            else Assert.Throws<IOException>(() => store.Checkpoint());
            store.Put("later", [42]);
        }
        Assert.Equal(installFirst ? 2u : 1u, ReadVersion());
        using var reopened = new FileKeyValueStore(DatabasePath);
        Assert.Equal(new byte[] { 42 }, reopened.Get("later"));
    }

    [Fact]
    public void CheckpointPreservesRawPayloadsAndNextFrameSequence()
    {
        Seed();
        byte[] before = LogicalChecksum();
        ulong cut;
        using (var store = new FileKeyValueStore(DatabasePath))
        {
            using (var pending = store.BeginTransaction())
            {
                pending.Put("uncommitted", [8]);
                Assert.Throws<InvalidOperationException>(() => store.Checkpoint());
                pending.Rollback();
            }
            store.Checkpoint();
        }
        Assert.Equal(before, LogicalChecksum());
        using (FileStream raw = File.OpenRead(DatabasePath))
        {
            var header = TransactionJournal.ReadHeader(raw);
            cut = header.CheckpointSequence;
            Assert.True(cut > 0);
            Assert.Equal(raw.Length, raw.Position + header.SnapshotLength);
        }

        using (var store = new FileKeyValueStore(DatabasePath))
        {
            Assert.False(store.Contains("uncommitted"));
            store.Put("next", [9]);
        }
        using (FileStream raw = File.OpenRead(DatabasePath))
        {
            var header = TransactionJournal.ReadHeader(raw);
            raw.Position += header.SnapshotLength;
            Span<byte> frame = stackalloc byte[12];
            raw.ReadExactly(frame);
            Assert.Equal(cut + 1, BinaryPrimitives.ReadUInt64LittleEndian(frame[4..]));
        }
    }

    [Theory]
    [InlineData("PartialCommitMarkerWritten", false)]
    [InlineData("BeforePublish", true)]
    public async Task FirstAppendAfterRotationRecoversACompletePrefix(string boundary, bool committed)
    {
        using (var store = new FileKeyValueStore(DatabasePath, useJournal: true))
        {
            store.Put("first", [1]);
            store.Put("old", [3]);
            Assert.True(store.Checkpoint());
        }

        await KillAt(boundary, operation: "journal");
        using (var recovered = new FileKeyValueStore(DatabasePath))
        {
            Assert.Equal(new byte[] { committed ? (byte)2 : (byte)1 }, recovered.Get("first"));
            Assert.Equal(!committed, recovered.Contains("old"));
            Assert.Equal(committed ? 1 : 2, recovered.Count);
            recovered.Put("next", [4]);
        }

        using var last = new FileKeyValueStore(DatabasePath);
        Assert.Equal(new byte[] { 4 }, last.Get("next"));
        Assert.Equal(committed ? 2 : 3, last.Count);
    }

    [Fact]
    public void RotationReclaimsHistoryAndPreservesChecksumsAcrossThreeGenerations()
    {
        Seed();
        byte[] binary = new byte[5 * 1024 * 1024];
        new Random(41).NextBytes(binary);
        ulong previousCut = 0;
        byte[]? previousGeneration = null;
        for (int cycle = 0; cycle < 3; cycle++)
        {
            byte[] expected;
            using (var store = new FileKeyValueStore(DatabasePath))
            {
                if (cycle == 0) store.Put("blob", binary);
                for (int i = 0; i < 700; i++) store.Put("counter", BitConverter.GetBytes(cycle * 700 + i));
                string stale = CandidatePath;
                File.WriteAllBytes(stale, [1, 2, 3]);
                expected = Digest(store);
                long before = new FileInfo(DatabasePath).Length;
                Assert.True(store.Checkpoint());
                Assert.True(new FileInfo(DatabasePath).Length < before);
                Assert.False(store.Checkpoint());
                Assert.False(File.Exists(stale));
            }
            using (var raw = File.OpenRead(DatabasePath))
            {
                JournalHeader header = TransactionJournal.ReadHeader(raw);
                if (cycle > 0) Assert.Equal(previousCut + 700, header.CheckpointSequence);
                Assert.False(header.Generation.AsSpan().SequenceEqual(previousGeneration));
                previousCut = header.CheckpointSequence;
                previousGeneration = header.Generation;
                Assert.Equal(raw.Length, raw.Position + header.SnapshotLength);
            }
            using var reopened = new FileKeyValueStore(DatabasePath);
            Assert.Equal(expected, Digest(reopened));
            Assert.Equal(SHA256.HashData(binary), SHA256.HashData(reopened.Get("blob")));
            using var db = new TableDatabase(reopened);
            using var indexes = new IndexManager(db, reopened);
            Assert.Equal(new long[] { 2 }, indexes.GetIndex("by_value").FindEqual("committed"));
        }
    }

    [Fact]
    public void EmptyHistoryDoesNotRewriteOrUpgradeTheContainer()
    {
        using var store = new FileKeyValueStore(DatabasePath, useJournal: true);
        long length = new FileInfo(DatabasePath).Length;
        Assert.False(store.Checkpoint());
        Assert.Equal(length, new FileInfo(DatabasePath).Length);
    }

    [Fact]
    public void ExplicitByteThresholdBoundsHistoryBetweenSuccessfulCalls()
    {
        const long threshold = 1024;
        using var store = new FileKeyValueStore(DatabasePath, useJournal: true);
        long baseBytes = new FileInfo(DatabasePath).Length;
        int rotations = 0;
        for (int i = 0; i < 40; i++)
        {
            store.Put("changing", BitConverter.GetBytes(i));
            long original = new FileInfo(DatabasePath).Length;
            bool due = original - baseBytes >= threshold;
            Assert.Equal(due, store.Checkpoint(threshold, maximumTemporaryBytes: 512));
            if (due)
            {
                baseBytes = new FileInfo(DatabasePath).Length;
                Assert.True(baseBytes < original);
                rotations++;
            }
            else
            {
                Assert.Equal(original, new FileInfo(DatabasePath).Length);
            }
        }
        Assert.True(rotations >= 3);
        Assert.Equal(39, BitConverter.ToInt32(store.Get("changing")));
    }

    [Fact]
    public void ByteLimitRefusesBeforeCreationAndActualFlushFailurePreservesHistory()
    {
        Seed();
        using (var store = new FileKeyValueStore(DatabasePath, beforeSnapshotWrite: null, flushSnapshot:
            _ => throw new IOException("injected snapshot flush failure")))
        {
            Assert.False(store.Checkpoint(long.MaxValue, maximumTemporaryBytes: 0));
            Assert.Throws<ArgumentOutOfRangeException>(() => store.Checkpoint(-1));
            Assert.Throws<ArgumentOutOfRangeException>(() => store.Checkpoint(maximumTemporaryBytes: -1));
            var budget = Assert.Throws<IOException>(() => store.Checkpoint(maximumTemporaryBytes: 1));
            Assert.Contains("temporary bytes", budget.Message);
            Assert.False(File.Exists(CandidatePath));
            var flush = Assert.Throws<IOException>(() => store.Checkpoint());
            Assert.Contains("injected snapshot flush failure", flush.Message);
            Assert.False(File.Exists(CandidatePath));
            store.Put("after failures", [6]);
        }
        using var reopened = new FileKeyValueStore(DatabasePath);
        Assert.Equal(new byte[] { 6 }, reopened.Get("after failures"));
        Assert.True(reopened.Checkpoint());
    }

    [Fact]
    public async Task RecordObserversAndNestedStoreCallbacksCannotReenterMaintenance()
    {
        using var store = new FileKeyValueStore(DatabasePath, useJournal: true);
        using var db = new TableDatabase(store);
        ITable table = db.CreateTable(Schema("Rows"));
        Exception? observerError = null;
        Task<Exception?>? task = null;
        table.RecordInserted += _ =>
        {
            observerError = Xunit.Record.Exception(() => store.Checkpoint());
            task = Task.Run(() => Xunit.Record.Exception(() => store.Checkpoint()));
        };
        Assert.Equal(1, table.Insert(new Record("committed")));
        Assert.IsType<InvalidOperationException>(observerError);
        Assert.NotNull(task);
        Assert.IsType<InvalidOperationException>(await task);
        Assert.True(store.TryRead("data.Rows.rec.1", store,
            static (_, state) => Xunit.Record.Exception(() => state.Checkpoint()), out Exception? callbackError));
        Assert.IsType<InvalidOperationException>(callbackError);
        Assert.True(store.Checkpoint());
    }

    [Fact]
    public void FaultedCommitSessionCannotEnterMaintenance()
    {
        Seed();
        using (var store = new FileKeyValueStore(DatabasePath, beforeSnapshotWrite: null, journalFault: stage =>
        {
            if (stage == JournalStage.PartialPayloadWritten) throw new IOException("injected journal failure");
        }))
        {
            Assert.Throws<IOException>(() => store.Put("uncertain", [1]));
            Assert.Throws<InvalidOperationException>(() => store.Checkpoint());
            Assert.False(File.Exists(CandidatePath));
        }
        using var reopened = new FileKeyValueStore(DatabasePath);
        Assert.False(reopened.Contains("uncertain"));
        Assert.True(reopened.Checkpoint());
    }

    [Fact]
    public void AdoNetExposesMaintenanceBetweenTransactionsAndPreservesSnapshotOnlyBehavior()
    {
        using (var snapshot = new BroilerConnection($"Data Source={DatabasePath}"))
        {
            snapshot.Open();
            Assert.Throws<InvalidOperationException>(() => snapshot.Checkpoint());
        }

        using (var connection = new BroilerConnection($"Data Source={DatabasePath};Journal=true"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "CREATE TABLE T (val INTEGER); CREATE INDEX ix ON T (val); INSERT INTO T VALUES (7);";
            command.ExecuteNonQuery();
            using (var transaction = connection.BeginTransaction())
            {
                Assert.Throws<InvalidOperationException>(() => connection.Checkpoint());
                transaction.Rollback();
            }
            Assert.True(connection.Checkpoint());
            command.CommandText = "INSERT INTO T VALUES (8);";
            command.ExecuteNonQuery();
        }

        using var reopened = new BroilerConnection($"Data Source={DatabasePath}");
        reopened.Open();
        using var select = reopened.CreateCommand();
        select.CommandText = "SELECT val FROM T WHERE val = 8";
        Assert.Equal(8L, select.ExecuteScalar());
    }

    [Fact]
    public void ADeletionFailureLeavesTheOriginalGenerationWritable()
    {
        Seed();
        Directory.CreateDirectory(CandidatePath);
        using (var store = new FileKeyValueStore(DatabasePath))
        {
            Exception? error = Xunit.Record.Exception(() => store.Checkpoint());
            Assert.True(error is IOException or UnauthorizedAccessException);
            store.Put("after cleanup failure", [1]);
        }
        Directory.Delete(CandidatePath);
        using var reopened = new FileKeyValueStore(DatabasePath);
        Assert.Equal(new byte[] { 1 }, reopened.Get("after cleanup failure"));
    }

    [Fact]
    public void CandidateChecksumFailureDoesNotReplaceTheCommittedFile()
    {
        Seed();
        byte[] expected = File.ReadAllBytes(DatabasePath);
        using (var store = new FileKeyValueStore(DatabasePath, beforeSnapshotWrite: null, flushSnapshot: stream =>
        {
            stream.Position = TransactionJournal.CheckpointHeaderSize + 16;
            int current = stream.ReadByte();
            stream.Position--;
            stream.WriteByte((byte)(current ^ 1));
            stream.Flush(flushToDisk: true);
        }))
        {
            Assert.Throws<InvalidDataException>(() => store.Checkpoint());
            Assert.Equal(expected.Length, new FileInfo(DatabasePath).Length);
            store.Put("after invalid candidate", [3]);
        }
        using var reopened = new FileKeyValueStore(DatabasePath);
        Assert.Equal(new byte[] { 3 }, reopened.Get("after invalid candidate"));
    }

    [Fact]
    public void MissingAuthorityDoesNotPromoteOrDestroyAnUnpublishedCandidate()
    {
        Seed();
        string held = DatabasePath + ".hold";
        string candidatePath = CandidatePath;
        using (var store = new FileKeyValueStore(DatabasePath, beforeSnapshotWrite: null, replaceSnapshot: (_, target, _) =>
        {
            File.Move(target, held);
            throw new IOException("injected removal of the authoritative path");
        }))
        {
            var failure = Assert.Throws<IOException>(() => store.Checkpoint());
            Assert.Contains("uncertain", failure.Message);
            Assert.Throws<InvalidOperationException>(() => store.Put("later", [42]));
        }
        Assert.False(File.Exists(DatabasePath));
        byte[] candidate = File.ReadAllBytes(candidatePath);
        Assert.Throws<InvalidDataException>(() => new FileKeyValueStore(DatabasePath));
        Assert.Equal(candidate, File.ReadAllBytes(candidatePath));
        File.Move(held, DatabasePath);
        Assert.NotEmpty(LogicalChecksum());
    }

    [Fact]
    public void RotationDoesNotDeleteASeparateDatabaseWithACandidateLikeName()
    {
        Seed();
        string neighbor = DatabasePath + "." + Guid.NewGuid().ToString("N") + ".checkpoint.tmp";
        using (var independent = new FileKeyValueStore(neighbor)) independent.Put("unrelated", [6]);
        using (var database = new FileKeyValueStore(DatabasePath)) Assert.True(database.Checkpoint());
        using var reopened = new FileKeyValueStore(neighbor);
        Assert.Equal(new byte[] { 6 }, reopened.Get("unrelated"));
    }

    [Theory]
    [InlineData("snapshot")]
    [InlineData("truncated-snapshot")]
    [InlineData("journal")]
    [InlineData("sequence-gap")]
    [InlineData("duplicate")]
    [InlineData("foreign-generation")]
    [InlineData("future-version")]
    public void PublishedCorruptionNeverFallsBackToAnOlderCandidate(string damage)
    {
        CreateRotated(DatabasePath);
        byte[] good = File.ReadAllBytes(DatabasePath);
        int baseEnd = TransactionJournal.CheckpointHeaderSize + (int)BinaryPrimitives.ReadInt64LittleEndian(good.AsSpan(8, 8));
        string oldCandidate = CandidatePath;
        File.WriteAllBytes(oldCandidate, good[..baseEnd]);
        switch (damage)
        {
            case "snapshot":
                good[TransactionJournal.CheckpointHeaderSize + 16] ^= 1;
                break;
            case "truncated-snapshot":
                good = good[..(baseEnd - 1)];
                break;
            case "journal":
                good[^5] ^= 1;
                break;
            case "sequence-gap":
                good[baseEnd + 4] += 2;
                break;
            case "duplicate":
                good = [.. good, .. good[baseEnd..]];
                break;
            case "foreign-generation":
                string foreign = DatabasePath + ".foreign";
                CreateRotated(foreign);
                byte[] other = File.ReadAllBytes(foreign);
                Assert.Equal(good.Length, other.Length);
                good = [.. good[..baseEnd], .. other[baseEnd..]];
                break;
            case "future-version":
                good[4] = 3;
                break;
        }
        File.WriteAllBytes(DatabasePath, good);
        Assert.Throws<InvalidDataException>(() => new FileKeyValueStore(DatabasePath));
        Assert.Equal(good, File.ReadAllBytes(DatabasePath));
        Assert.True(File.Exists(oldCandidate));

        static void CreateRotated(string path)
        {
            using var store = new FileKeyValueStore(path, useJournal: true);
            store.Put("before", [1, 2]);
            Assert.True(store.Checkpoint());
            store.Put("after", [3]);
        }
    }

    private void Seed(bool large = false)
    {
        using (var snapshot = new FileKeyValueStore(DatabasePath))
        using (var db = new TableDatabase(snapshot))
        {
            db.CreateTable(Schema("Legacy")).Insert(new Record("legacy"));
            db.CreateTable(Schema("Rows")).Insert(new Record("delete"));
        }
        using var store = new FileKeyValueStore(DatabasePath, useJournal: true, useLargeJournal: large);
        using var tables = new TableDatabase(store);
        using var indexes = new IndexManager(tables, store);
        var rows = tables.GetTable("Rows");
        indexes.CreateIndex("by_value", rows.Name, "value");
        using (var tx = tables.BeginTransaction())
        {
            tx.Delete(rows.Name, 1);
            tx.Insert(rows.Name, new Record("committed"));
            long canceled = tx.Insert(rows.Name, new Record("canceled"));
            tx.Delete(rows.Name, canceled);
            tx.Commit();
        }
        store.Put("large", Enumerable.Range(0, 4096).Select(i => (byte)i).ToArray());
    }

    private byte[] LogicalChecksum()
    {
        using var store = new FileKeyValueStore(DatabasePath);
        using var db = new TableDatabase(store);
        using var indexes = new IndexManager(db, store);
        Assert.Equal(new long[] { 2 }, db.GetTable("Rows").GetRecordIds());
        Assert.Equal(new long[] { 2 }, indexes.GetIndex("by_value").FindEqual("committed"));
        Assert.Empty(indexes.GetIndex("by_value").FindEqual("delete"));
        Assert.Equal("legacy", db.GetTable("Legacy").Get(1).GetString(0));
        return Digest(store);
    }

    private static byte[] Digest(FileKeyValueStore store)
    {
        using var checksum = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var records = ((IDerivedTableMembershipStore)store).GetCommittedKeys("");
        foreach (string key in records.Order(StringComparer.Ordinal))
        {
            byte[] encodedKey = Encoding.UTF8.GetBytes(key);
            Assert.True(store.TryGetImmutablePayload(key, out byte[]? value));
            checksum.AppendData(BitConverter.GetBytes(encodedKey.Length));
            checksum.AppendData(encodedKey);
            checksum.AppendData(BitConverter.GetBytes(value.Length));
            checksum.AppendData(value);
        }
        return checksum.GetHashAndReset();
    }

    private uint ReadVersion()
    {
        using var cursor = File.OpenRead(DatabasePath);
        Span<byte> prefix = stackalloc byte[8];
        cursor.ReadExactly(prefix);
        return BinaryPrimitives.ReadUInt32LittleEndian(prefix[4..]);
    }

    private async Task KillAt(string boundary, string operation = "checkpoint")
    {
        string configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name;
        string child = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../Broiler.Data.CrashTest/bin",
            configuration, "net10.0/Broiler.Data.CrashTest.dll"));
        var info = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardInput = true
        };
        info.ArgumentList.Add(child);
        info.ArgumentList.Add(DatabasePath);
        info.ArgumentList.Add(operation + "-" + boundary);
        using var process = Process.Start(info)!;
        try
        {
            var token = TestContext.Current.CancellationToken;
            Assert.Equal(boundary, await process.StandardOutput.ReadLineAsync(token).AsTask().WaitAsync(TimeSpan.FromSeconds(15), token));
        }
        finally
        {
            if (!process.HasExited) process.Kill();
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
        }

        long start = Stopwatch.GetTimestamp();
        while (true)
        {
            try
            {
                using var owner = File.Open(DatabasePath + ".lock", FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                using var main = File.Open(DatabasePath, FileMode.Open, FileAccess.Read, FileShare.None);
                return;
            }
            catch (IOException error) when (OperatingSystem.IsWindows() && (error.HResult & 0xFFFF) == 32 &&
                Stopwatch.GetElapsedTime(start) < TimeSpan.FromSeconds(5))
            {
                await Task.Delay(25, TestContext.Current.CancellationToken);
            }
        }
    }

    private static TableSchema Schema(string name) => new(name, [new ColumnDefinition("value", DataType.Text)]);
    public void Dispose() => _directory.Delete(recursive: true);
}
