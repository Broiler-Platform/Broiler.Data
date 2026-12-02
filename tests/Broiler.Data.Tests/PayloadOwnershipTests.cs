namespace Broiler.Data.Tests;

using System.Security.Cryptography;
using Broiler.Data.File;
using Broiler.Data.Indexes;
using Broiler.Data.Query;
using Broiler.Data.Tables;
using Xunit;
using Record = Broiler.Data.Tables.Record;

public sealed class PayloadOwnershipTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("broiler-payload-ownership-");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CallerAndReturnedArraysDoNotChangeStagedOrCommittedPayload(bool journal)
    {
        string path = Path.Combine(_directory.FullName, "payload.db");
        byte[] first = Payload(3);
        byte[] last = Payload(7);
        byte[] expected = SHA256.HashData(last);
        long id;
        using (var store = new FileKeyValueStore(path, useJournal: journal))
        using (var db = new TableDatabase(store))
        using (var indexes = new IndexManager(db, store))
        {
            var table = db.CreateTable(new TableSchema("rows", [
                new ColumnDefinition("key", DataType.Integer),
                new ColumnDefinition("body", DataType.Blob, isNullable: true),
                new ColumnDefinition("flag", DataType.Boolean, isNullable: true)]));
            indexes.CreateIndex("by_key", table.Name, "key");
            var bodyIndex = indexes.CreateIndex("by_body", table.Name, "body");
            table.Insert(new Record(0L, null, null));
            table.Insert(new Record(4L, new byte[] { 1, 2 }, true));
            var seen = false;
            table.RecordInserted += record =>
            {
                record.GetBlob(1)[0] ^= 0xFF;
                record.Values[0] = -100L;
                seen = true;
            };
            using (var tx = db.BeginTransaction())
            {
                byte[] caller = (byte[])first.Clone();
                id = tx.Insert(table.Name, new Record(1L, caller, null));
                caller.AsSpan().Fill(0);
                Record read = tx.Get(table.Name, id);
                read.GetBlob(1).AsSpan().Fill(0);
                read.Values[0] = -1L;
                var view = tx.GetTable(table.Name);
                var result = Query.From(table.Name).Select("body").Where("key", ComparisonOperator.Equal, 1L)
                    .Execute(view, indexes);
                Assert.Equal("by_key", result.UsedIndexName);
                Assert.Single(result.ToList()).GetBlob(0).AsSpan().Fill(0);
                Assert.Equal(SHA256.HashData(first), SHA256.HashData(tx.Get(table.Name, id).GetBlob(1)));
                tx.Commit();
            }
            Assert.True(seen);
            Assert.Equal(new[] { id }, bodyIndex.FindEqual(first));
            Assert.Equal(SHA256.HashData(first), SHA256.HashData(table.Get(id).GetBlob(1)));

            using (var tx = db.BeginTransaction())
            {
                byte[] intermediate = Payload(5);
                Assert.True(tx.Update(table.Name, id, new Record(2L, intermediate, false)));
                intermediate.AsSpan().Fill(0);
                var caller = (byte[])last.Clone();
                Assert.True(tx.Update(table.Name, id, new Record(2L, caller, true)));
                caller.AsSpan().Fill(0);
                Assert.Equal(expected, SHA256.HashData(tx.Get(table.Name, id).GetBlob(1)));
                tx.Commit();
            }
            Assert.Empty(bodyIndex.FindEqual(first));
            Assert.Equal(new[] { id }, bodyIndex.FindEqual(last));
            Assert.True(table.Update(id, new Record(2L, last, false)));
            Assert.Equal(new[] { id }, bodyIndex.FindEqual(last));
            using (var rollback = db.BeginTransaction())
            {
                Assert.True(rollback.Update(table.Name, id, new Record(6L, Payload(11), null)));
                rollback.Rollback();
            }
            Assert.Equal(expected, SHA256.HashData(table.Get(id).GetBlob(1)));
        }

        using var reopened = new FileKeyValueStore(path);
        using var recovered = new TableDatabase(reopened);
        using var recoveredIndexes = new IndexManager(recovered, reopened);
        var records = recovered.GetTable("rows");
        Assert.Equal(3, records.Count);
        Assert.True(records.Get(1).IsNull(1));
        Assert.True(records.Get(1).IsNull(2));
        Assert.Equal(new byte[] { 1, 2 }, records.Get(2).GetBlob(1));
        Assert.Equal(expected, SHA256.HashData(records.Get(id).GetBlob(1)));
        Assert.False(records.Get(id).GetBoolean(2));
        Assert.Equal(new[] { id }, recoveredIndexes.GetIndex("by_key").FindEqual(2L));
        Assert.Empty(recoveredIndexes.GetIndex("by_key").FindEqual(6L));
        Assert.Equal(new[] { id }, recoveredIndexes.GetIndex("by_body").FindEqual(last));
    }

    [Theory]
    [InlineData("PartialPayloadWritten", false)]
    [InlineData("BeforePublish", true)]
    public void InterruptedLargeUpdateRecoversTheExpectedPayload(string faultAt, bool committed)
    {
        string path = Path.Combine(_directory.FullName, "fault.db");
        byte[] before = Payload(3);
        byte[] after = Payload(7);
        using (var seed = new FileKeyValueStore(path, useJournal: true))
        using (var db = new TableDatabase(seed))
        {
            var table = db.CreateTable(new TableSchema("rows", [new ColumnDefinition("body", DataType.Blob)]));
            Assert.Equal(1, table.Insert(new Record(before)));
        }

        JournalStage target = Enum.Parse<JournalStage>(faultAt);
        using (var store = new FileKeyValueStore(path, beforeSnapshotWrite: null, journalFault: stage =>
        {
            if (stage == target) throw new IOException("injected large payload failure");
        }))
        using (var db = new TableDatabase(store))
        {
            var table = db.GetTable("rows");
            Assert.Throws<IOException>(() => table.Update(1, new Record(after)));
            Assert.Throws<InvalidOperationException>(() => table.Get(1));
        }

        using var recovered = new FileKeyValueStore(path);
        using var recoveredDb = new TableDatabase(recovered);
        var records = recoveredDb.GetTable("rows");
        Assert.Equal(1, records.Count);
        Assert.Equal(SHA256.HashData(committed ? after : before), SHA256.HashData(records.Get(1).GetBlob(0)));
    }

    private static byte[] Payload(int seed)
    {
        byte[] bytes = new byte[1024 * 1024];
        new Random(seed).NextBytes(bytes);
        return bytes;
    }

    public void Dispose() => _directory.Delete(recursive: true);
}
