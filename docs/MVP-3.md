# MVP-3 Specification: Minimal Query Engine

## 1. Overview and Objective

**MVP-3** introduces a strongly typed, deterministic query engine to `Broiler.Data` via `Broiler.Data.Query`. It composes on top of the table layer (`Broiler.Data.Tables`) without depending on or coupling to concrete storage backends (`MemoryKeyValueStore` or `FileKeyValueStore`).

The query engine provides an explicit query representation (small AST), column projections, filtering, ordering, pagination, and deterministic full-table scan execution.

---

## 2. Core Concepts and Public API

### Comparison Operators (`ComparisonOperator` enum)
- `Equal` (`==`)
- `NotEqual` (`!=`)
- `LessThan` (`<`)
- `LessThanOrEqual` (`<=`)
- `GreaterThan` (`>`)
- `GreaterThanOrEqual` (`>=`)

### Sort Direction (`SortDirection` enum)
- `Ascending` (default)
- `Descending`

### Filter Predicates (AST)
```csharp
namespace Broiler.Data.Query;

public abstract class FilterPredicate
{
    public abstract bool Evaluate(Record record, TableSchema schema);

    // Factory methods
    public static FilterPredicate Equal(string column, object? value);
    public static FilterPredicate NotEqual(string column, object? value);
    public static FilterPredicate LessThan(string column, object value);
    public static FilterPredicate LessThanOrEqual(string column, object value);
    public static FilterPredicate GreaterThan(string column, object value);
    public static FilterPredicate GreaterThanOrEqual(string column, object value);
    public static FilterPredicate IsNull(string column);
    public static FilterPredicate IsNotNull(string column);
    public static FilterPredicate And(FilterPredicate left, FilterPredicate right);
    public static FilterPredicate Or(FilterPredicate left, FilterPredicate right);
    public static FilterPredicate Not(FilterPredicate inner);

    // Operator overloads
    public static FilterPredicate operator &(FilterPredicate left, FilterPredicate right);
    public static FilterPredicate operator |(FilterPredicate left, FilterPredicate right);
    public static FilterPredicate operator !(FilterPredicate inner);
}
```

### Fluent Query Builder & Query Class
```csharp
namespace Broiler.Data.Query;

public sealed class Query
{
    public string TableName { get; }
    public FilterPredicate? Predicate { get; }
    public IReadOnlyList<string>? ProjectedColumns { get; }
    public IReadOnlyList<OrderByClause> Orderings { get; }
    public int? LimitCount { get; }
    public int? OffsetCount { get; }

    public static Query From(string tableName);
    public Query Where(FilterPredicate predicate);
    public Query Where(string columnName, ComparisonOperator op, object? value);
    public Query Select(params string[] columnNames);
    public Query OrderBy(string columnName, SortDirection direction = SortDirection.Ascending);
    public Query OrderByDescending(string columnName);
    public Query ThenBy(string columnName, SortDirection direction = SortDirection.Ascending);
    public Query ThenByDescending(string columnName);
    public Query Limit(int count);
    public Query Offset(int count);

    public QueryResult Execute(TableDatabase database);
    public QueryResult Execute(ITable table);
}
```

### Query Result
```csharp
namespace Broiler.Data.Query;

public sealed class QueryResult : IEnumerable<Record>
{
    public TableSchema Schema { get; }
    public IReadOnlyList<Record> Records { get; }
    public int Count => Records.Count;

    public IEnumerator<Record> GetEnumerator();
}
```

---

## 3. Query Semantics and Type Evaluation Rules

### Numeric Comparisons
- `DataType.Integer` (`long`): Operands convertible to `long` (e.g. `int`, `short`, `byte`) are accepted. Floating point values throw `ArgumentException`.
- `DataType.Real` (`double`): Operands convertible to `double` (e.g. `float`) are accepted. Non-numeric operands throw `ArgumentException`.

### Text Comparisons
- `DataType.Text` (`string`): Evaluated using strict ordinal comparison (`StringComparer.Ordinal.Compare`).

### Boolean Comparisons
- `DataType.Boolean` (`bool`): Ordered as `false < true`.

### Binary (Blob) Comparisons
- `DataType.Blob` (`byte[]`): Lexicographically compared byte-by-byte using `ReadOnlySpan<byte>.SequenceCompareTo`. Equal if identical byte sequences; shorter sequence is smaller if prefixes match.

### Null Semantics
- `IsNull(col)` returns `true` if column value is `null`; `false` otherwise.
- `IsNotNull(col)` returns `true` if column value is not `null`; `false` otherwise.
- `Equal(col, null)` evaluates to `true` if column value is `null`.
- `NotEqual(col, null)` evaluates to `true` if column value is not `null`.
- In relative comparisons (`<`, `<=`, `>`, `>=`), if either the column value or the operand is `null`, the comparison evaluates to `false`.
- In sorting: `null` values sort first in ascending order, and last in descending order.

### Validation & Error Handling
- **Missing Columns:** If a column referenced in a predicate, sort clause, or projection does not exist in the table schema, `ArgumentException` is thrown.
- **Type Mismatches:** If an operand type is incompatible with the column's data type, `ArgumentException` is thrown. Silent type coercion is strictly rejected.
- **Negative Limit / Offset:** Passing negative values to `Limit` or `Offset` throws `ArgumentOutOfRangeException`.

### Deterministic Ordering
- For sorted queries: Records are sorted by specified sort clauses. If all sort keys are equal, `Record.Id` (ascending) is used as the definitive secondary tie-breaker.
- For unsorted queries: Records are streamed in table enumeration order (by `Record.Id` ascending), guaranteeing reproducible, deterministic output.

---

## 4. Execution Pipeline

1. **Schema Validation:** Validates table name, projection columns, filter columns, sort columns, and operand types before execution.
2. **Scan:** Reads records from `table.EnumerateRecords()`.
3. **Filter:** Applies `Predicate.Evaluate(record, schema)`.
4. **Sort (if requested):** Materializes matching records into a list and sorts using a deterministic multi-key comparer with `Record.Id` tie-breaker.
5. **Pagination:** Applies `Offset` and `Limit`.
6. **Projection:** If specific columns are requested, constructs a projected `Record` with only the requested column values and the original `Record.Id`.
7. **Streaming:** When no sorting is requested, records are yielded lazily during enumeration without pre-allocating an intermediate list.

---

## 5. Usage Example

```csharp
using Broiler.Data.File;
using Broiler.Data.Query;
using Broiler.Data.Tables;

// 1. Setup table and data
using var store = new FileKeyValueStore("shop.bdf");
using var db = new TableDatabase(store);

// 2. Build and execute query
var query = Query.From("Products")
    .Where(FilterPredicate.GreaterThanOrEqual("Price", 25.0) & FilterPredicate.Equal("InStock", true))
    .Select("Name", "Price")
    .OrderBy("Price", SortDirection.Ascending)
    .Limit(10);

QueryResult results = query.Execute(db);

// 3. Process results
foreach (Record record in results)
{
    Console.WriteLine($"Product: {record.GetString(0)}, Price: {record.GetDouble(1)}");
}
```
