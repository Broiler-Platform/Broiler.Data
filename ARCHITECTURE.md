# Architecture: Broiler.Data

Broiler.Data provides a minimal, fully managed, zero-dependency storage foundation for the Broiler platform, targeting .NET 10.

> [!NOTE]
> **PREVIEW STATUS:** Broiler.Data is in active preview development. All AI-generated code remains unreviewed by human maintainers. It is not production-ready until formal HAIRS-based human audit.

---

## 1. Project Responsibilities and Dependency Direction

The solution is divided into focused, single-purpose projects with a strictly one-way, acyclic dependency graph:

```
                          [Broiler.Data.Tests]
               ┌───────────────────┴───────────────────┐
               ▼                                       │
     [Broiler.Data.AdoNet]                             │
               │                                       │
               ▼                                       │
      [Broiler.Data.Sql]                               │
               │                                       │
               ▼                                       │
     [Broiler.Data.Query]                              │
               │                                       │
               ▼                                       │
    [Broiler.Data.Indexes]                             │
               │           │                  │        │
               ▼           ▼                  ▼        │
     [Broiler.Data.Tables] [Broiler.Data.Memory] [Broiler.Data.File]
               │                  │                  │
               └──────────────────┴──────────────────┘
                                  │
                                  ▼
                         [Broiler.Data.Core]
```

### `Broiler.Data.Core`
- **Responsibility:** Defines the fundamental key-value contracts, transactional storage contracts, and basic lifecycle definitions.
- **Dependencies:** Pure .NET BCL (`net10.0`). Zero external dependencies.
- **Key Types:**
  - `IKeyValueStore`: Core abstraction for key-value storage engines.
  - `ITransactionalStore`: Single-writer transactional key-value store abstraction.
  - `IStoreTransaction`: Contract for staged key-value transactions.
  - `StagedStoreTransaction`: Reusable in-memory staged transaction implementation with read-your-own-writes isolation.

### `Broiler.Data.Memory`
- **Responsibility:** Provides a fully managed, thread-safe, in-memory implementation of `ITransactionalStore`.
- **Dependencies:** References `Broiler.Data.Core`. Zero external dependencies.
- **Key Types:**
  - `MemoryKeyValueStore`: Backed by `System.Collections.Concurrent.ConcurrentDictionary<string, byte[]>`, supporting atomic single-writer transactions.

### `Broiler.Data.File`
- **Responsibility:** Provides a fully managed, persistent, file-backed implementation of `ITransactionalStore`.
- **Dependencies:** References `Broiler.Data.Core`. Zero external dependencies.
- **Key Types:**
  - `FileKeyValueStore`: Backed by deterministic on-disk binary format with SHA-256 integrity checks, atomic snapshot replacement, and single-writer file locking with transactional staging.

### `Broiler.Data.Tables`
- **Responsibility:** Provides a structured, table-oriented data layer with explicit schemas, typed columns, nullable values, deterministic serialization, and multi-table atomic transactions.
- **Dependencies:** References `Broiler.Data.Core`. Decoupled from concrete storage implementations.
- **Key Types:**
  - `TableDatabase`: Manages named tables, catalog metadata, and single-writer transactions.
  - `ITable`: Performs typed CRUD operations and record enumeration; publishes mutation events.
  - `ITableTransaction`: Single-writer transaction contract across multiple tables.
  - `TableTransaction`: Transaction implementation with staged mutations and read-your-own-writes isolation.
  - `TransactionalTable`: Transactional view of `ITable` for direct queries and record operations.

### `Broiler.Data.Indexes`
- **Responsibility:** Implements optional secondary indexes for tables, supporting duplicate values, equality lookups, range lookups, and null handling.
- **Dependencies:** References `Broiler.Data.Tables` and `Broiler.Data.Core`.
- **Key Types:**
  - `IndexManager`: Manages the lifecycle, persistence, and recovery of secondary indexes.
  - `ISecondaryIndex`: Contract for single-column secondary indexes.
  - `SecondaryIndex`: Backed by `SortedDictionary<object, SortedSet<long>>` and `SortedSet<long> _nullRecordIds`.

### `Broiler.Data.Query`
- **Responsibility:** Strongly typed query engine supporting filtering, column projection, sorting, pagination, and transparent secondary index acceleration.
- **Dependencies:** References `Broiler.Data.Indexes`, `Broiler.Data.Tables`, and `Broiler.Data.Core`.
- **Key Types:**
  - `Query`: Explicit query definition and fluent builder.
  - `FilterPredicate`: Composable AST for predicates (`Equal`, `LessThan`, `And`, `Or`, `Not`, `IsNull`, etc.).
  - `QueryResult`: Enumerable query results with index execution telemetry (`UsedIndexName`).

### `Broiler.Data.Sql`
- **Responsibility:** Minimal, deterministic SQL parser and execution engine translating SQL statements into table, query, index, and transaction operations.
- **Dependencies:** References `Broiler.Data.Query`, `Broiler.Data.Indexes`, `Broiler.Data.Tables`, and `Broiler.Data.Core`.
- **Key Types:**
  - `SqlEngine`: Top-level SQL execution engine.
  - `SqlParser`: Hand-written recursive-descent SQL parser.
  - `SqlTokenizer`: Zero-dependency lexical tokenizer.
  - `SqlResult`: Strongly typed result set encapsulating records, affected rows, and index telemetry.

### `Broiler.Data.AdoNet`
- **Responsibility:** Standard ADO.NET data provider implementing `System.Data.Common` base classes for seamless .NET database interoperability.
- **Dependencies:** References `Broiler.Data.Sql`, `Broiler.Data.Query`, `Broiler.Data.Indexes`, `Broiler.Data.Tables`, `Broiler.Data.File`, `Broiler.Data.Memory`, and `Broiler.Data.Core`.
- **Key Types:**
  - `BroilerConnection`: Managed `DbConnection` supporting `:memory:` and persistent `.bdb` files.
  - `BroilerCommand`: `DbCommand` executing parameterized SQL against `SqlEngine`.
  - `BroilerDataReader`: Forward-only `DbDataReader` streaming typed column values.
  - `BroilerParameter`: `DbParameter` supporting automatic type inference and `DBNull`.
  - `BroilerParameterCollection`: `DbParameterCollection` with `@` prefix tolerance.
  - `BroilerTransaction`: `DbTransaction` coordinating single-writer atomic transactions.
  - `BroilerConnectionStringBuilder`: `DbConnectionStringBuilder` parsing connection strings.
  - `BroilerFactory`: `DbProviderFactory` singleton creating provider components.

### `Broiler.Data.Tests`
- **Responsibility:** Rigorous unit test suite verifying storage correctness, determinism, persistence, corruption detection, isolation, schemas, queries, secondary indexes, SQL parsing, and ADO.NET compliance.

---

## 2. Public API Design

### Core Key-Value Storage API (`Broiler.Data.Core`)
```csharp
namespace Broiler.Data.Core;

public interface IKeyValueStore : IDisposable
{
    void Put(string key, byte[] value);
    byte[] Get(string key);
    bool TryGet(string key, [NotNullWhen(true)] out byte[]? value);
    bool Contains(string key);
    bool Delete(string key);
    int Count { get; }
}
```

### Table Layer API (`Broiler.Data.Tables`)
```csharp
namespace Broiler.Data.Tables;

public enum DataType { Integer = 1, Real = 2, Text = 3, Blob = 4, Boolean = 5 }

public sealed class ColumnDefinition(string name, DataType dataType, bool isNullable = false);
public sealed class TableSchema(string tableName, IEnumerable<ColumnDefinition> columns);
public sealed class Record(params object?[] values);

public interface ITable
{
    string Name { get; }
    TableSchema Schema { get; }
    long Count { get; }

    long Insert(Record record);
    Record Get(long recordId);
    bool TryGet(long recordId, [NotNullWhen(true)] out Record? record);
    bool Update(long recordId, Record record);
    bool Delete(long recordId);
    bool Contains(long recordId);
    IEnumerable<Record> EnumerateRecords();
    IEnumerable<long> GetRecordIds();

    event Action<Record>? RecordInserted;
    event Action<Record, Record>? RecordUpdated;
    event Action<Record>? RecordDeleted;
}

public sealed class TableDatabase(IKeyValueStore store) : IDisposable;
```

### Secondary Indexes API (`Broiler.Data.Indexes`)
```csharp
namespace Broiler.Data.Indexes;

public interface ISecondaryIndex
{
    string Name { get; }
    string TableName { get; }
    string ColumnName { get; }
    bool IsValid { get; }

    IReadOnlyCollection<long> FindEqual(object? value);
    IReadOnlyCollection<long> FindRange(object? lowerBound, bool includeLower, object? upperBound, bool includeUpper);
    IReadOnlyCollection<long> FindNull();
    IReadOnlyCollection<long> FindNotNull();

    void Rebuild(ITable table);
    void Invalidate();
}

public sealed class IndexManager(TableDatabase database, IKeyValueStore store) : IDisposable
{
    public ISecondaryIndex CreateIndex(string indexName, string tableName, string columnName);
    public ISecondaryIndex GetIndex(string indexName);
    public bool TryGetIndex(string indexName, [NotNullWhen(true)] out ISecondaryIndex? index);
    public bool DropIndex(string indexName);
    public IReadOnlyList<ISecondaryIndex> GetIndexesForTable(string tableName);
}
```

### Query Engine API (`Broiler.Data.Query`)
```csharp
namespace Broiler.Data.Query;

public sealed class Query
{
    public static Query From(string tableName);
    public Query Where(FilterPredicate predicate);
    public Query Select(params string[] columnNames);
    public Query OrderBy(string columnName, SortDirection direction = SortDirection.Ascending);
    public Query OrderByDescending(string columnName);
    public Query ThenBy(string columnName, SortDirection direction = SortDirection.Ascending);
    public Query ThenByDescending(string columnName);
    public Query Limit(int count);
    public Query Offset(int count);

    public QueryResult Execute(TableDatabase database, IndexManager? indexManager = null);
    public QueryResult Execute(ITable table, IndexManager? indexManager = null);
}
```

---

## 3. Secondary Index Architecture & Lifecycle

1. **Storage Data Structures:**
   - Non-null keys: `SortedDictionary<object, SortedSet<long>>` with type-aware `IndexKeyComparer`.
   - Null keys: dedicated `SortedSet<long> _nullRecordIds`.
   - Guaranteed ascending record ID ordering per key entry.
2. **Maintenance via Events:**
   - Indexes subscribe directly to `ITable.RecordInserted`, `ITable.RecordUpdated`, and `ITable.RecordDeleted`.
   - Table layers remain decoupled from index internals.
3. **Rebuildable Derived Data:**
   - Secondary indexes are strictly derived data. If corruption, truncation, or inconsistency is detected, the index is marked invalid (`IsValid = false`) and queries automatically fall back to full table scans.
   - Rebuilding (`index.Rebuild(table)`) iterates table records and reconstructs index structures cleanly.

---

## 4. Transaction Architecture & Crash Recovery

1. **Staged Memory Buffering:** All uncommitted table and record mutations are held in-memory within `TableTransaction` and `StagedStoreTransaction`.
2. **Atomic Commit Pipeline:**
   - Schema metadata for all modified tables is serialized into the transaction.
   - The storage layer (`FileKeyValueStore`) writes a single full snapshot into a `.tmp` file, flushes data to physical disk (`flushToDisk: true`), and atomically moves it to the target file.
   - Secondary index event notifications (`RecordInserted`, `RecordUpdated`, `RecordDeleted`) are fired only after storage commit succeeds.
3. **Crash Resilience:**
   - Any process termination prior to commit results in zero file changes.
   - Truncated or corrupted recovery data is detected by SHA-256 validation on startup.

---

## 5. SQL Parser & Execution Engine

1. **Tokenizer & Parser:** Zero-dependency lexical tokenizer and recursive-descent parser producing strongly typed AST statements (`CreateTableStatement`, `InsertStatement`, `UpdateStatement`, `DeleteStatement`, `SelectStatement`, `BeginStatement`, `CommitStatement`, `RollbackStatement`).
2. **Reuse through Composition:**
   - DDL translates to `TableDatabase.CreateTable` and `IndexManager.CreateIndex`/`DropIndex`.
   - DQL (`SELECT`) translates directly to `Broiler.Data.Query.Query` builder and executes with secondary index acceleration.
   - DML (`INSERT`, `UPDATE`, `DELETE`) operates through `ITable` or `ITableTransaction`.
   - TCL (`BEGIN`, `COMMIT`, `ROLLBACK`) manages transactional sessions on `TableDatabase`.

---

## 6. Criteria for Considering MVP-6 Complete

MVP-6 is complete when:
1. `Broiler.Data.Sql` compiles with zero warnings under .NET 10.
2. Supports parsing and executing DDL (`CREATE TABLE`, `CREATE INDEX`, `DROP INDEX`).
3. Supports parsing and executing DML (`INSERT INTO`, `UPDATE ... SET ... WHERE`, `DELETE FROM ... WHERE`).
4. Supports parsing and executing DQL (`SELECT` with `WHERE`, `ORDER BY`, `LIMIT`, `OFFSET`).
5. Supports parsing and executing TCL (`BEGIN`, `COMMIT`, `ROLLBACK`).
6. Handles escaped single quotes (`''`), binary hex literals (`X'...'`), and boolean/NULL literals.
7. Reuses existing query, table, index, and transaction engines without duplication.
8. Full test suite passes across Debug and Release configurations.
9. Documentation and specifications (`MVP-6.md`, `ARCHITECTURE.md`, `ROADMAP.md`, `README.md`) are updated.
