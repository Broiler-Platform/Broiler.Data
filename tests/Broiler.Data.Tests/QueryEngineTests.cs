namespace Broiler.Data.Tests;

using Broiler.Data.Core;
using Broiler.Data.File;
using Broiler.Data.Memory;
using Broiler.Data.Query;
using Broiler.Data.Tables;
using Xunit;
using File = System.IO.File;
using Record = Broiler.Data.Tables.Record;

public class QueryEngineTests : IDisposable
{
    private readonly string _tempDirectory;

    public QueryEngineTests()
    {
        _tempDirectory = Path.Combine(Path.GetTempPath(), "broiler_query_tests_" + Guid.NewGuid().ToString("N"));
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
                // Ignore transient cleanup errors
            }
        }
    }

    private string GetTempDbPath() =>
        Path.Combine(_tempDirectory, Guid.NewGuid().ToString("N") + ".bdf");

    private static ITable SetupUsersTable(IKeyValueStore store)
    {
        var db = new TableDatabase(store);
        var schema = new TableSchema("Users",
        [
            new ColumnDefinition("Name", DataType.Text),
            new ColumnDefinition("Age", DataType.Integer),
            new ColumnDefinition("Score", DataType.Real),
            new ColumnDefinition("Nickname", DataType.Text, isNullable: true),
            new ColumnDefinition("IsActive", DataType.Boolean)
        ]);

        ITable table = db.CreateTable(schema);
        table.Insert(new Record("Alice", 25L, 88.5, "Ali", true));
        table.Insert(new Record("Bob", 30L, 92.0, null, true));
        table.Insert(new Record("Charlie", 18L, 75.0, "Chuck", false));
        table.Insert(new Record("Dave", 40L, 65.5, null, false));
        table.Insert(new Record("Eve", 22L, 95.5, "Evie", true));
        return table;
    }

    [Fact]
    public void ComparisonOperators_AllWorkAsExpected()
    {
        using IKeyValueStore store = new MemoryKeyValueStore();
        ITable table = SetupUsersTable(store);

        // Equal
        var resEqual = Query.From("Users").Where("Age", ComparisonOperator.Equal, 30L).Execute(table).ToList();
        Assert.Single(resEqual);
        Assert.Equal("Bob", resEqual[0].GetString(0));

        // NotEqual
        var resNotEqual = Query.From("Users").Where("Age", ComparisonOperator.NotEqual, 30L).Execute(table).ToList();
        Assert.Equal(4, resNotEqual.Count);

        // LessThan
        var resLt = Query.From("Users").Where("Age", ComparisonOperator.LessThan, 25L).Execute(table).ToList();
        Assert.Equal(2, resLt.Count); // Charlie (18), Eve (22)

        // LessThanOrEqual
        var resLte = Query.From("Users").Where("Age", ComparisonOperator.LessThanOrEqual, 25L).Execute(table).ToList();
        Assert.Equal(3, resLte.Count); // Charlie (18), Eve (22), Alice (25)

        // GreaterThan
        var resGt = Query.From("Users").Where("Age", ComparisonOperator.GreaterThan, 30L).Execute(table).ToList();
        Assert.Single(resGt);
        Assert.Equal("Dave", resGt[0].GetString(0)); // Dave (40)

        // GreaterThanOrEqual
        var resGte = Query.From("Users").Where("Age", ComparisonOperator.GreaterThanOrEqual, 30L).Execute(table).ToList();
        Assert.Equal(2, resGte.Count); // Bob (30), Dave (40)
    }

    [Fact]
    public void LogicalOperators_And_Or_Not_EvaluateCorrectly()
    {
        using IKeyValueStore store = new MemoryKeyValueStore();
        ITable table = SetupUsersTable(store);

        // AND using & operator
        var andPred = FilterPredicate.GreaterThanOrEqual("Age", 25L) & FilterPredicate.Equal("IsActive", true);
        var resAnd = Query.From("Users").Where(andPred).Execute(table).ToList();
        Assert.Equal(2, resAnd.Count); // Alice (25, true), Bob (30, true)

        // OR using | operator
        var orPred = FilterPredicate.Equal("Name", "Alice") | FilterPredicate.Equal("Name", "Dave");
        var resOr = Query.From("Users").Where(orPred).Execute(table).ToList();
        Assert.Equal(2, resOr.Count);

        // NOT using ! operator
        var notPred = !FilterPredicate.Equal("IsActive", true);
        var resNot = Query.From("Users").Where(notPred).Execute(table).ToList();
        Assert.Equal(2, resNot.Count); // Charlie, Dave
    }

    [Fact]
    public void NullFiltering_NullAwarePredicates()
    {
        using IKeyValueStore store = new MemoryKeyValueStore();
        ITable table = SetupUsersTable(store);

        // IsNull
        var resNull = Query.From("Users").Where(FilterPredicate.IsNull("Nickname")).Execute(table).ToList();
        Assert.Equal(2, resNull.Count); // Bob, Dave
        Assert.All(resNull, r => Assert.True(r.IsNull(3)));

        // IsNotNull
        var resNotNull = Query.From("Users").Where(FilterPredicate.IsNotNull("Nickname")).Execute(table).ToList();
        Assert.Equal(3, resNotNull.Count); // Alice, Charlie, Eve

        // Equal with null
        var resEqualNull = Query.From("Users").Where("Nickname", ComparisonOperator.Equal, null).Execute(table).ToList();
        Assert.Equal(2, resEqualNull.Count);

        // NotEqual with null
        var resNotEqualNull = Query.From("Users").Where("Nickname", ComparisonOperator.NotEqual, null).Execute(table).ToList();
        Assert.Equal(3, resNotEqualNull.Count);

        // Relative comparison (<) on null column returns false
        var resRel = Query.From("Users").Where("Nickname", ComparisonOperator.LessThan, "Z").Execute(table).ToList();
        Assert.Equal(3, resRel.Count); // Only the 3 non-null records
    }

    [Fact]
    public void Sorting_AscendingAndDescending_WithEqualKeyTieBreaking()
    {
        using IKeyValueStore store = new MemoryKeyValueStore();
        var db = new TableDatabase(store);
        var schema = new TableSchema("Items",
        [
            new ColumnDefinition("Category", DataType.Text),
            new ColumnDefinition("Value", DataType.Integer)
        ]);
        ITable table = db.CreateTable(schema);

        table.Insert(new Record("B", 100L)); // id 1
        table.Insert(new Record("A", 200L)); // id 2
        table.Insert(new Record("A", 300L)); // id 3
        table.Insert(new Record("A", 100L)); // id 4

        // Order by Category ascending. Equal Category "A" records must be tie-broken by Id ascending
        var resAsc = Query.From("Items").OrderBy("Category", SortDirection.Ascending).Execute(table).ToList();
        Assert.Equal(4, resAsc.Count);
        Assert.Equal("A", resAsc[0].GetString(0));
        Assert.Equal(2L, resAsc[0].Id);
        Assert.Equal(3L, resAsc[1].Id);
        Assert.Equal(4L, resAsc[2].Id);
        Assert.Equal("B", resAsc[3].GetString(0));
        Assert.Equal(1L, resAsc[3].Id);

        // Multi-column sorting: Order by Category ASC, then Value DESC
        var resMulti = Query.From("Items")
            .OrderBy("Category", SortDirection.Ascending)
            .ThenByDescending("Value")
            .Execute(table)
            .ToList();

        Assert.Equal(300L, resMulti[0].GetInt64(1)); // A (300)
        Assert.Equal(200L, resMulti[1].GetInt64(1)); // A (200)
        Assert.Equal(100L, resMulti[2].GetInt64(1)); // A (100)
        Assert.Equal("B", resMulti[3].GetString(0));  // B (100)
    }

    [Fact]
    public void Projection_SelectsSubsetOfColumns()
    {
        using IKeyValueStore store = new MemoryKeyValueStore();
        ITable table = SetupUsersTable(store);

        var query = Query.From("Users")
            .Select("Score", "Name")
            .OrderBy("Score", SortDirection.Descending);

        QueryResult result = query.Execute(table);
        Assert.Equal(2, result.Schema.Columns.Count);
        Assert.Equal("Score", result.Schema.Columns[0].Name);
        Assert.Equal("Name", result.Schema.Columns[1].Name);

        var list = result.ToList();
        Assert.Equal(5, list.Count);
        Assert.Equal(95.5, list[0].GetDouble(0));
        Assert.Equal("Eve", list[0].GetString(1));
        Assert.True(list[0].Id > 0); // Original Id preserved
    }

    [Fact]
    public void LimitAndOffset_Pagination()
    {
        using IKeyValueStore store = new MemoryKeyValueStore();
        ITable table = SetupUsersTable(store);

        // Total 5 records: Alice (id 1), Bob (id 2), Charlie (id 3), Dave (id 4), Eve (id 5)
        var paged = Query.From("Users").OrderBy("Name").Offset(1).Limit(2).Execute(table).ToList();
        Assert.Equal(2, paged.Count);
        // Names sorted: Alice, Bob, Charlie, Dave, Eve
        // Offset 1, Limit 2 => Bob, Charlie
        Assert.Equal("Bob", paged[0].GetString(0));
        Assert.Equal("Charlie", paged[1].GetString(0));

        // Offset beyond total
        var emptyPaged = Query.From("Users").Offset(100).Execute(table).ToList();
        Assert.Empty(emptyPaged);

        // Negative values throw ArgumentOutOfRangeException
        Assert.Throws<ArgumentOutOfRangeException>(() => Query.From("Users").Limit(-1));
        Assert.Throws<ArgumentOutOfRangeException>(() => Query.From("Users").Offset(-1));
    }

    [Fact]
    public void EmptyResultSets_ReturnsEmptyEnumerable()
    {
        using IKeyValueStore store = new MemoryKeyValueStore();
        ITable table = SetupUsersTable(store);

        var query = Query.From("Users").Where("Age", ComparisonOperator.GreaterThan, 1000L);
        QueryResult result = query.Execute(table);

        Assert.Empty(result);
        Assert.Empty(result.ToList());
    }

    [Fact]
    public void InvalidColumns_ThrowArgumentException()
    {
        using IKeyValueStore store = new MemoryKeyValueStore();
        ITable table = SetupUsersTable(store);

        // Invalid column in Where
        var q1 = Query.From("Users").Where("NonExistent", ComparisonOperator.Equal, 1L);
        Assert.Throws<ArgumentException>(() => q1.Execute(table));

        // Invalid column in Select
        var q2 = Query.From("Users").Select("Name", "Missing");
        Assert.Throws<ArgumentException>(() => q2.Execute(table));

        // Invalid column in OrderBy
        var q3 = Query.From("Users").OrderBy("NonExistent");
        Assert.Throws<ArgumentException>(() => q3.Execute(table));
    }

    [Fact]
    public void TypeMismatches_ThrowArgumentException()
    {
        using IKeyValueStore store = new MemoryKeyValueStore();
        ITable table = SetupUsersTable(store);

        // Incompatible: String operand for Integer column
        var q1 = Query.From("Users").Where("Age", ComparisonOperator.GreaterThan, "twenty");
        Assert.Throws<ArgumentException>(() => q1.Execute(table));

        // Incompatible: Boolean operand for Real column
        var q2 = Query.From("Users").Where("Score", ComparisonOperator.Equal, true);
        Assert.Throws<ArgumentException>(() => q2.Execute(table));
    }

    [Fact]
    public void BlobComparisons_SequenceComparison()
    {
        using IKeyValueStore store = new MemoryKeyValueStore();
        var db = new TableDatabase(store);
        var schema = new TableSchema("Blobs",
        [
            new ColumnDefinition("Data", DataType.Blob)
        ]);
        ITable table = db.CreateTable(schema);

        table.Insert(new Record((object)new byte[] { 1, 2, 3 }));
        table.Insert(new Record((object)new byte[] { 1, 2, 4 }));
        table.Insert(new Record((object)new byte[] { 2, 0, 0 }));

        byte[] target = [1, 2, 3];
        var res = Query.From("Blobs").Where("Data", ComparisonOperator.Equal, target).Execute(table).ToList();
        Assert.Single(res);
        Assert.Equal(target, res[0].GetBlob(0));

        var resLt = Query.From("Blobs").Where("Data", ComparisonOperator.LessThan, new byte[] { 1, 2, 4 }).Execute(table).ToList();
        Assert.Single(resLt);
        Assert.Equal(target, resLt[0].GetBlob(0));
    }

    [Fact]
    public void FileBackedExecution_AfterReopening()
    {
        string path = GetTempDbPath();

        // 1. Populate table using FileKeyValueStore
        using (var store = new FileKeyValueStore(path))
        {
            ITable table = SetupUsersTable(store);
            Assert.Equal(5, table.Count);
        }

        // 2. Reopen store and execute query
        using (var store = new FileKeyValueStore(path))
        {
            var db = new TableDatabase(store);
            var query = Query.From("Users")
                .Where(FilterPredicate.GreaterThanOrEqual("Age", 25L) & FilterPredicate.Equal("IsActive", true))
                .Select("Name", "Age")
                .OrderBy("Age", SortDirection.Descending);

            QueryResult result = query.Execute(db);
            var list = result.ToList();

            Assert.Equal(2, list.Count);
            Assert.Equal("Bob", list[0].GetString(0));
            Assert.Equal(30L, list[0].GetInt64(1));
            Assert.Equal("Alice", list[1].GetString(0));
            Assert.Equal(25L, list[1].GetInt64(1));
        }
    }
}
