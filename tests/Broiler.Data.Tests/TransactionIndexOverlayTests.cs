namespace Broiler.Data.Tests;

using Broiler.Data.File;
using Broiler.Data.Indexes;
using Broiler.Data.Query;
using Broiler.Data.Tables;
using Xunit;
using Record = Broiler.Data.Tables.Record;

public sealed class TransactionIndexOverlayTests
{
    [Fact]
    public void OverlayMatchesScanAcrossStagedChangesAndRecovery()
    {
        string directory = Directory.CreateTempSubdirectory("broiler-index-overlay-").FullName;
        string path = Path.Combine(directory, "overlay.db");
        try
        {
            using (var store = new FileKeyValueStore(path, useJournal: true))
            using (var db = new TableDatabase(store))
            using (var indexes = new IndexManager(db, store))
            {
                var table = db.CreateTable(new TableSchema("rows", [
                    new ColumnDefinition("key", DataType.Integer), new ColumnDefinition("tag", DataType.Text)]));
                long first = table.Insert(new Record(2L, "keep"));
                long second = table.Insert(new Record(2L, "other"));
                long third = table.Insert(new Record(8L, "keep"));
                var index = indexes.CreateIndex("by_key", table.Name, "key");
                indexes.CreateIndex("by_tag", table.Name, "tag");

                using (var tx = db.BeginTransaction())
                {
                    ITable view = tx.GetTable(table.Name);
                    Compare(Equal(2), view, indexes);
                    for (int i = 0; i < 10; i++) Compare(Equal(99), view, indexes);
                    Assert.True(tx.Update(table.Name, first, new Record(9L, "keep")));
                    Compare(Equal(2), view, indexes);
                    Compare(Equal(9), view, indexes);
                    Assert.True(tx.Update(table.Name, first, new Record(5L, "keep")));
                    Compare(Equal(9), view, indexes);
                    Compare(Equal(5), view, indexes);
                    Assert.True(tx.Delete(table.Name, second));
                    Assert.True(tx.Update(table.Name, third, new Record(3L, "other")));
                    tx.Insert(table.Name, new Record(2L, "keep"));
                    tx.Insert(table.Name, new Record(3L, "keep"));
                    long canceled = tx.Insert(table.Name, new Record(2L, "keep"));
                    Assert.True(tx.Delete(table.Name, canceled));
                    Compare(Equal(2), view, indexes);
                    Compare(Range(), view, indexes);
                    Compare(Range().OrderBy("tag").OrderBy("key").Offset(1).Limit(2), view, indexes);
                    Compare(Range().Offset(1).Limit(2), view, indexes);
                    var compound = new AndPredicate(
                        new ComparisonPredicate("key", ComparisonOperator.GreaterThanOrEqual, 2L),
                        new ComparisonPredicate("tag", ComparisonOperator.Equal, "keep"));
                    Compare(Query.From("rows").Where(compound), view, indexes, expectedIndex: "by_tag");
                    var disjunction = new OrPredicate(compound, new ComparisonPredicate("tag", ComparisonOperator.Equal, "other"));
                    Compare(Query.From("rows").Where(disjunction), view, indexes, expectedIndex: null);
                    tx.Insert(table.Name, new Record(2L, "other"));
                    Compare(Query.From("rows").Where(new AndPredicate(
                        FilterPredicate.Equal("key", 2L), FilterPredicate.Equal("tag", "other"))),
                        view, indexes, expectedIndex: "by_tag");
                    tx.Rollback();
                }
                Assert.Equal(new[] { first, second }, index.FindEqual(2L));
                using (var tx = db.BeginTransaction())
                {
                    tx.Update(table.Name, first, new Record(9L, "keep"));
                    tx.Delete(table.Name, second);
                    tx.Commit();
                }
            }

            using var reopened = new FileKeyValueStore(path);
            using var recovered = new TableDatabase(reopened);
            using var recoveredIndexes = new IndexManager(recovered, reopened);
            using var read = recovered.BeginTransaction();
            ITable recoveredView = read.GetTable("rows");
            Compare(Equal(2), recoveredView, recoveredIndexes);
            Compare(Equal(9), recoveredView, recoveredIndexes);
            Compare(Range(), recoveredView, recoveredIndexes);
            Assert.Single(Equal(9).Execute(recoveredView, recoveredIndexes).ToList());
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    private static Query Equal(long value) => Query.From("rows").Where("key", ComparisonOperator.Equal, value);
    private static Query Range() => Query.From("rows").Where(new AndPredicate(
        new ComparisonPredicate("key", ComparisonOperator.GreaterThanOrEqual, 2L),
        new ComparisonPredicate("key", ComparisonOperator.LessThanOrEqual, 5L)));

    private static void Compare(Query query, ITable table, IndexManager indexes, string? expectedIndex = "by_key")
    {
        var baseline = query.Execute(table).ToList().Select(row => (row.Id, row.GetInt64(0), row.GetString(1)));
        var actual = query.Execute(table, indexes);
        Assert.Equal(expectedIndex, actual.UsedIndexName);
        Assert.Equal(baseline, actual.ToList().Select(row => (row.Id, row.GetInt64(0), row.GetString(1))));
    }
}
