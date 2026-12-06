namespace Broiler.Data.Tests;

using System.Buffers.Binary;
using Broiler.Data.File;
using Xunit;
using File = System.IO.File;

public sealed class LargeJournalTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AWriterCanEnterDuringCopyAndOnlyACommitInvalidatesTheCandidate(bool commit)
    {
        var root = Directory.CreateTempSubdirectory("broiler-large-online-");
        var token = TestContext.Current.CancellationToken;
        try
        {
            string path = Path.Combine(root.FullName, "mail.bdb");
            using var store = new FileKeyValueStore(path, useJournal: true, useLargeJournal: true);
            store.Put("value", [1]);
            using var copying = new ManualResetEventSlim();
            using var resume = new ManualResetEventSlim();
            Task<bool> checkpoint = Task.Run(() => store.Checkpoint(stage =>
            {
                if (stage != CheckpointStage.SnapshotWriting) return;
                copying.Set();
                if (!resume.Wait(TimeSpan.FromSeconds(10), token))
                    throw new TimeoutException("The concurrent writer could not complete.");
            }), token);

            try
            {
                Assert.True(copying.Wait(TimeSpan.FromSeconds(10), token));
                Assert.False(store.Checkpoint());
                using var writer = store.BeginTransaction();
                writer.Put("value", [2]);
                if (commit) writer.Commit();
                else writer.Rollback();
            }
            finally { resume.Set(); }

            Assert.Equal(!commit, await checkpoint.WaitAsync(TimeSpan.FromSeconds(10), token));
            Assert.Equal(new byte[] { commit ? (byte)2 : (byte)1 }, store.Get("value"));
            Assert.Empty(root.GetFiles("*.checkpoint.tmp"));
            if (commit) Assert.True(store.Checkpoint());
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task DisposeKeepsThePathLeasedUntilTheCandidateIsDiscarded()
    {
        var root = Directory.CreateTempSubdirectory("broiler-large-dispose-");
        var token = TestContext.Current.CancellationToken;
        try
        {
            string path = Path.Combine(root.FullName, "mail.bdb");
            using var store = new FileKeyValueStore(path, useJournal: true, useLargeJournal: true);
            store.Put("value", [1]);
            using var copying = new ManualResetEventSlim();
            using var resume = new ManualResetEventSlim();
            Task<bool> checkpoint = Task.Run(() => store.Checkpoint(stage =>
            {
                if (stage != CheckpointStage.SnapshotWriting) return;
                copying.Set();
                if (!resume.Wait(TimeSpan.FromSeconds(10), token)) throw new TimeoutException();
            }), token);

            try
            {
                Assert.True(copying.Wait(TimeSpan.FromSeconds(10), token));
                store.Dispose();
                Assert.Throws<IOException>(() =>
                {
                    using var competing = new FileKeyValueStore(path);
                });
            }
            finally { resume.Set(); }

            await Assert.ThrowsAsync<ObjectDisposedException>(() => checkpoint.WaitAsync(TimeSpan.FromSeconds(10), token));
            using var reopened = new FileKeyValueStore(path);
            Assert.Equal(new byte[] { 1 }, reopened.Get("value"));
            Assert.Empty(root.GetFiles("*.checkpoint.tmp"));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void ReadsCommittedOffsetsAcrossCheckpointAndExport(int replaceFailure)
    {
        var root = Directory.CreateTempSubdirectory("broiler-large-journal-");
        try
        {
            string path = Path.Combine(root.FullName, "mail.bdb");
            string backup = Path.Combine(root.FullName, "backup.bdb");
            bool injectFailure = false;
            using (var store = new FileKeyValueStore(path, beforeSnapshotWrite: null, useLargeJournal: true,
                replaceSnapshot: (source, destination, overwrite) =>
                {
                    if (injectFailure && replaceFailure == 1) throw new IOException("Injected pre-install failure.");
                    File.Move(source, destination, overwrite);
                    if (injectFailure && replaceFailure == 2) throw new IOException("Injected post-install failure.");
                }))
            {
                store.Put("unicode-é", [1, 2, 3]);
                store.Put("empty", []);
                using (var tx = store.BeginTransaction())
                {
                    tx.Put("unicode-é", [4, 5]);
                    tx.Put("second", [8, 9]);
                    tx.Delete("empty");
                    tx.Commit();
                }

                if (replaceFailure == 1)
                {
                    injectFailure = true;
                    Assert.Throws<IOException>(() => store.Checkpoint());
                    Assert.Equal(new byte[] { 4, 5 }, store.Get("unicode-é"));
                    injectFailure = false;
                }

                injectFailure = replaceFailure == 2;
                Assert.True(store.Checkpoint());
                Assert.Equal(new byte[] { 4, 5 }, store.Get("unicode-é"));
                Assert.Equal(new byte[] { 8, 9 }, store.Get("second"));
                Assert.False(store.Contains("empty"));
                store.ExportSnapshot(backup, cancellationToken: TestContext.Current.CancellationToken);
                store.Put("second", [10]);
                Assert.Equal(new byte[] { 10 }, store.Get("second"));
            }

            Assert.Equal(3u, BinaryPrimitives.ReadUInt32LittleEndian(File.ReadAllBytes(path).AsSpan(4, 4)));
            using var reopened = new FileKeyValueStore(path);
            Assert.Equal(new byte[] { 10 }, reopened.Get("second"));
            using var restored = new FileKeyValueStore(backup);
            Assert.Equal(new byte[] { 8, 9 }, restored.Get("second"));
            Assert.Equal(new byte[] { 4, 5 }, restored.Get("unicode-é"));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }
}
