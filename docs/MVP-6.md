# MVP-6 Specification: Minimal SQL Parser & Execution

## 1. Context, Preview Status, and Human Review

**Broiler.Data** is designed as a small, modular, fully managed database engine foundation for the Broiler platform, with a planned target application being an embedded storage engine in Broiler Mail as an alternative to SQLite.

> [!WARNING]
> **PREVIEW STATUS:** This project is under active development. All source code remains unreviewed by human maintainers. Broiler.Data is **not** claimed to be production-ready until an exhaustive human source-code review (HAIRS-based audit) has been performed.

### Human Review (HAIRS) Risk Register
1. **Parser Recursion Depth:** The recursive-descent expression parser processes nested boolean and comparison expressions. Very deeply nested parenthesized expressions could cause stack pressure; an explicit recursion depth limit should be budgeted during security auditing.
2. **String Escaping & Quoting:** Single quotes within strings are escaped via standard SQL doubling (`''`). Ensure raw byte inputs or multi-byte Unicode strings with surrogate pairs are audited for injection-safety.
3. **Transaction Session State:** `SqlEngine` holds an active `ITableTransaction` across sequential SQL statements between `BEGIN` and `COMMIT`/`ROLLBACK`. If a caller fails to commit or roll back, the single-writer lock remains held until the engine is disposed or reset.

---

## 2. Architecture & Design Principles

`Broiler.Data.Sql` implements a minimal, deterministic SQL dialect by composing existing Broiler.Data components:
- **Lexical Analysis:** Hand-written [SqlTokenizer](file:///d:/Broiler/Broiler.Data/src/Broiler.Data.Sql/SqlTokenizer.cs) producing strongly typed tokens with zero regex shortcuts.
- **Syntactic Analysis:** Recursive-descent [SqlParser](file:///d:/Broiler/Broiler.Data/src/Broiler.Data.Sql/SqlParser.cs) generating an explicit, typed AST ([SqlStatement](file:///d:/Broiler/Broiler.Data/src/Broiler.Data.Sql/SqlStatements.cs)).
- **Execution:** [SqlEngine](file:///d:/Broiler/Broiler.Data/src/Broiler.Data.Sql/SqlEngine.cs) translates parsed AST statements directly into:
  - Schema operations on `TableDatabase`.
  - Secondary index creation and drops on `IndexManager`.
  - Queries on `Broiler.Data.Query.Query` (with transparent secondary index acceleration).
  - Record mutations on `ITable` / `ITableTransaction`.
  - Transaction lifecycle on `TableDatabase.BeginTransaction()`.

Zero duplicate query execution engines or storage layers are introduced.

### Component Dependency Hierarchy

```
                       [Broiler.Data.Tests]
            ┌───────────┬───────┴──────────┬──────────┐
            ▼           │                  │          │
    [Broiler.Data.Sql]  │                  │          │
            │           │                  │          │
            ▼           │                  │          │
   [Broiler.Data.Query] │                  │          │
            │           │                  │          │
            ▼           ▼                  ▼          │
   [Broiler.Data.Indexes] [Broiler.Data.Memory] [Broiler.Data.File]
            │                  │                  │
            ▼                  │                  │
   [Broiler.Data.Tables]       │                  │
            │                  │                  │
            └──────────────────┴──────────────────┘
                               │
                               ▼
                      [Broiler.Data.Core]
```

---

## 3. Supported SQL Grammar

### Schema Definition (DDL)
- `CREATE TABLE <table_name> ( <col_name> <type> [NOT NULL | NULL], ... )`
- `CREATE INDEX [IF NOT EXISTS] <index_name> ON <table_name> ( <col_name> )`
- `DROP INDEX [IF EXISTS] <index_name>`

### Data Manipulation (DML)
- `INSERT INTO <table_name> [ ( <col_name>, ... ) ] VALUES ( <literal_value>, ... )`
- `UPDATE <table_name> SET <col_name> = <literal_value>, ... [ WHERE <predicate> ]`
- `DELETE FROM <table_name> [ WHERE <predicate> ]`

### Query Operations (DQL)
- `SELECT * | <col_name>, ... FROM <table_name> [ WHERE <predicate> ] [ ORDER BY <col_name> [ASC | DESC], ... ] [ LIMIT <int> ] [ OFFSET <int> ]`

### Transaction Control (TCL)
- `BEGIN [TRANSACTION]`
- `COMMIT [TRANSACTION]`
- `ROLLBACK [TRANSACTION]`

### Predicate Expressions (WHERE)
- Binary comparisons: `=`, `!=`, `<>`, `<`, `<=`, `>`, `>=`
- Null checking: `IS NULL`, `IS NOT NULL`
- Boolean composition: `AND`, `OR`, `NOT`
- Parentheses for grouping: `( ... )`

---

## 4. SQL Type Mappings

| SQL Type Name | Broiler.Data DataType | Target CLR Type |
| :--- | :--- | :--- |
| `INTEGER`, `INT`, `BIGINT`, `SMALLINT`, `TINYINT` | `DataType.Integer` | `System.Int64` |
| `REAL`, `FLOAT`, `DOUBLE` | `DataType.Real` | `System.Double` |
| `TEXT`, `VARCHAR`, `STRING`, `CHAR` | `DataType.Text` | `System.String` |
| `BLOB`, `BINARY`, `BYTES` | `DataType.Blob` | `System.Byte[]` |
| `BOOLEAN`, `BOOL` | `DataType.Boolean` | `System.Boolean` |

---

## 5. Explicit Non-Goals & Unsupported Features

The following are explicit non-goals for MVP-6:
- Multi-table `JOIN`
- Aggregations (`GROUP BY`, `HAVING`, `COUNT(*)`, `SUM()`)
- Subqueries and nested `SELECT`
- Views, Triggers, and Stored Procedures
- SQL Functions (`LOWER()`, `SUBSTR()`, `NOW()`)
- SQLite file format compatibility (Broiler uses `.bdf` format)
- ADO.NET `IDbConnection` (scheduled for MVP-7)

---

## 6. Usage Example

```csharp
using Broiler.Data.File;
using Broiler.Data.Indexes;
using Broiler.Data.Sql;
using Broiler.Data.Tables;

// 1. Initialize underlying database and index manager
using var store = new FileKeyValueStore("mailbox.bdf");
using var db = new TableDatabase(store);
using var indexManager = new IndexManager(db, store);

// 2. Initialize SQL Engine
using var sql = new SqlEngine(db, indexManager);

// 3. Execute DDL script
sql.ExecuteScript("""
    CREATE TABLE Messages (
        Id INTEGER NOT NULL,
        Subject TEXT NOT NULL,
        Sender TEXT NOT NULL,
        ReceivedAt INTEGER NOT NULL,
        IsRead BOOLEAN NOT NULL
    );
    CREATE INDEX idx_msg_sender ON Messages (Sender);
""");

// 4. Execute atomic transaction
sql.Execute("BEGIN TRANSACTION;");
sql.Execute("INSERT INTO Messages VALUES (1, 'Welcome to Broiler', 'team@broiler.org', 1700000000, FALSE);");
sql.Execute("INSERT INTO Messages VALUES (2, 'Security Notice', 'security@broiler.org', 1700001000, FALSE);");
sql.Execute("COMMIT;");

// 5. Query accelerated by secondary index
SqlResult result = sql.Execute("SELECT Subject, Sender FROM Messages WHERE Sender = 'team@broiler.org' AND IsRead = FALSE;");

Console.WriteLine($"Accelerated by index: {result.UsedIndexName}"); // "idx_msg_sender"
foreach (var record in result)
{
    Console.WriteLine($"Message: {record.GetString(0)} from {record.GetString(1)}");
}
```
