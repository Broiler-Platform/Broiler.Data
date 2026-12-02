# Broiler.Data

[![License: Apache-2.0](https://img.shields.io/badge/License-Apache_2.0-blue.svg)](https://github.com/Broiler-Platform/Broiler.Data/blob/main/LICENSE)
[![.NET 10](https://img.shields.io/badge/.NET-10.0-purple.svg)](https://dotnet.microsoft.com/)
[![Status: Preview](https://img.shields.io/badge/Status-Preview_(Unreviewed)-orange.svg)](https://github.com/Broiler-Platform/Broiler.Data/blob/main/docs/MVP-4.md)

**Broiler.Data** is a minimal, modular, fully managed database engine foundation, developed as part of the [Broiler](https://github.com/Broiler-Platform) ecosystem.

> [!NOTE]
> **PREVIEW STATUS:** Broiler.Data is in active preview development. All code remains unreviewed by human maintainers and is not claimed to be production-ready until formal HAIRS-based human source-code audit.

---

## Core Philosophy

Broiler follows four architectural tenets:

1. **Asymptotic Simplicity:** Every component approaches the simplicity of a "Hello World" application.
2. **Independent Comprehensibility:** Individual projects are understandable without requiring knowledge of the entire ecosystem.
3. **Bounded Source Complexity:** Individual projects remain compact (well under 2.6 MB of human-authored source code).
4. **Local Reasoning:** Reading and changing code requires understanding as little unrelated code as possible.

Complexity emerges through **composition**, never unnecessary abstraction.

---

## Projects

| Project | Description | Dependencies |
| :--- | :--- | :--- |
| `src/Broiler.Data.Core` | Core storage contracts (`IKeyValueStore`) and fundamental primitives | Pure .NET BCL (`net10.0`) |
| `src/Broiler.Data.Memory` | Thread-safe, fully managed in-memory key-value store (`MemoryKeyValueStore`) | `Broiler.Data.Core` |
| `src/Broiler.Data.File` | Fully managed, persistent, file-backed key-value store (`FileKeyValueStore`) | `Broiler.Data.Core` |
| `src/Broiler.Data.Tables` | Structured table layer with typed schemas, validation, and records | `Broiler.Data.Core` |
| `src/Broiler.Data.Indexes` | Single-column secondary indexes with duplicate value, range, and null support | Core, Tables |
| `src/Broiler.Data.Query` | Strongly typed query engine with predicates, sorting, projection, and index acceleration | Tables, Indexes |
| `src/Broiler.Data.Sql` | Minimal SQL parser and execution engine with DDL, DML, DQL, and transactions | Core, Tables, Indexes, Query |
| `src/Broiler.Data.AdoNet` | Minimal ADO.NET (System.Data.Common) provider with connections, commands, readers, parameters, and transactions | Core, Memory, File, Tables, Indexes, Query, Sql |
| `tests/Broiler.Data.Tests` | Comprehensive unit test suite covering storage engines, persistence, tables, queries, indexes, transactions, SQL, and ADO.NET | xUnit (`xunit.v3`) |
| `tests/Broiler.Data.IntegrationTests` | End-to-end integration tests and failure resilience verification | xUnit (`xunit.v3`) |
| `tests/Broiler.Data.Benchmark` | Reproducible benchmark comparing Broiler.Data vs SQLite baseline | `Microsoft.Data.Sqlite` |

---

## Quick Start Examples

The packages target .NET 10. For the ADO.NET provider and its dependencies:

~~~sh
dotnet add package Broiler.Data.AdoNet --prerelease
~~~

### Standard ADO.NET Provider (`Broiler.Data.AdoNet`)

```csharp
using System.Data.Common;
using Broiler.Data.AdoNet;

// 1. Connect via standard ADO.NET factory
DbProviderFactory factory = BroilerFactory.Instance;
using DbConnection conn = factory.CreateConnection()!;
conn.ConnectionString = "Data Source=mailbox.bdb;";
conn.Open();

// 2. Execute DDL and parameterized statements
using (DbCommand cmd = conn.CreateCommand())
{
    cmd.CommandText = "CREATE TABLE Messages (Id INTEGER NOT NULL, Subject TEXT NOT NULL);";
    cmd.ExecuteNonQuery();

    cmd.CommandText = "INSERT INTO Messages (Id, Subject) VALUES (@id, @subject);";
    cmd.Parameters.Add(new BroilerParameter("@id", 1L));
    cmd.Parameters.Add(new BroilerParameter("@subject", "Welcome to Broiler.Data"));
    cmd.ExecuteNonQuery();
}

// 3. Read data via DbDataReader
using (DbCommand selectCmd = conn.CreateCommand())
{
    selectCmd.CommandText = "SELECT Id, Subject FROM Messages WHERE Id = @id;";
    selectCmd.Parameters.Add(new BroilerParameter("@id", 1L));

    using DbDataReader reader = selectCmd.ExecuteReader();
    while (reader.Read())
    {
        Console.WriteLine($"Message {reader.GetInt64(0)}: {reader.GetString(1)}");
    }
}
```

### SQL Execution & Dialect (`Broiler.Data.Sql`)

```csharp
using Broiler.Data.File;
using Broiler.Data.Indexes;
using Broiler.Data.Sql;
using Broiler.Data.Tables;

using var store = new FileKeyValueStore("mailbox.bdf");
using var db = new TableDatabase(store);
using var indexManager = new IndexManager(db, store);
using var sql = new SqlEngine(db, indexManager);

// DDL & Index creation
sql.Execute("CREATE TABLE Users (Id INTEGER NOT NULL, Name TEXT NOT NULL, Role TEXT);");
sql.Execute("CREATE INDEX idx_role ON Users (Role);");

// DML & Transactions
sql.Execute("BEGIN;");
sql.Execute("INSERT INTO Users VALUES (1, 'Alice', 'Admin');");
sql.Execute("INSERT INTO Users VALUES (2, 'Bob', 'Member');");
sql.Execute("COMMIT;");

// Query accelerated by secondary index
SqlResult result = sql.Execute("SELECT Name, Role FROM Users WHERE Role = 'Admin';");
Console.WriteLine($"Accelerated by index: {result.UsedIndexName}"); // "idx_role"
foreach (var record in result)
{
    Console.WriteLine($"User: {record.GetString(0)} ({record.GetString(1)})");
}
```

### Atomic Transactions & Crash Recovery (`Broiler.Data.Tables`)

```csharp
using Broiler.Data.File;
using Broiler.Data.Tables;

using var store = new FileKeyValueStore("data.bdf");
using var db = new TableDatabase(store);

// 1. Begin atomic transaction
using (ITableTransaction tx = db.BeginTransaction())
{
    tx.Insert("Users", new Record("Alice", 30L));
    tx.Insert("Users", new Record("Bob", 25L));

    // Read-your-own-writes inside transaction
    Record alice = tx.Get("Users", 1L);
    Console.WriteLine($"Staged: {alice.GetString(0)}");

    // Commit changes atomically to disk
    tx.Commit();
}
```

### Secondary Indexes & Indexed Queries (`Broiler.Data.Indexes` & `Broiler.Data.Query`)

```csharp
using Broiler.Data.File;
using Broiler.Data.Indexes;
using Broiler.Data.Query;
using Broiler.Data.Tables;

using var store = new FileKeyValueStore("shop.bdf");
using var db = new TableDatabase(store);
using var indexManager = new IndexManager(db, store);

// 1. Create table and index
ITable users = db.CreateTable(new TableSchema("Users",
[
    new ColumnDefinition("Name", DataType.Text),
    new ColumnDefinition("Email", DataType.Text),
    new ColumnDefinition("Age", DataType.Integer)
]));

indexManager.CreateIndex("idx_users_email", "Users", "Email");

// 2. Insert records
users.Insert(new Record("Alice", "alice@example.com", 30L));
users.Insert(new Record("Bob", "bob@example.com", 25L));

// 3. Query accelerated by index
var query = Query.From("Users").Where("Email", ComparisonOperator.Equal, "alice@example.com");
QueryResult results = query.Execute(users, indexManager);

Console.WriteLine($"Used Index: {results.UsedIndexName}"); // "idx_users_email"
foreach (Record r in results)
{
    Console.WriteLine($"Found user: {r.GetString(0)}");
}
```

### In-Memory Key-Value Storage (`Broiler.Data.Memory`)

```csharp
using Broiler.Data.Core;
using Broiler.Data.Memory;
using System.Text;

using IKeyValueStore store = new MemoryKeyValueStore();
byte[] data = Encoding.UTF8.GetBytes("Hello, In-Memory!");
store.Put("user:100", data);

byte[] retrieved = store.Get("user:100");
Console.WriteLine(Encoding.UTF8.GetString(retrieved));
```

---

## MVP Milestones

- **MVP-0 (In-Memory Key-Value Storage):** In-memory engine with ordinal key matching, binary-safe byte arrays, defensive mutation isolation, and clear missing-key semantics.
- **MVP-1 (Persistent Key-Value Storage):** File-backed storage with atomic snapshot replacement, SHA-256 corruption detection, single-writer file locking, and crash resilience.
- **MVP-2 (Tables & Typed Records):** Structured tables with explicit column definitions, primitive types (Integer, Real, Text, Blob, Boolean), nullability constraints, deterministic serialization, and record enumeration.
- **MVP-3 (Minimal Query Engine):** Strongly typed query builder and AST predicates, column projection, multi-column sorting, pagination, and deterministic full-table scans.
- **MVP-4 (Secondary Indexes & Indexed Queries):** Single-column secondary indexes with duplicate value support, range lookups, null handling, automatic maintenance, and query engine index acceleration.
- **MVP-5 (Minimal Transactions & Crash Recovery):** Single-writer transactions, read-your-own-writes isolation, atomic multi-table commit, secondary index consistency, and crash recovery with checksum validation.
- **MVP-6 (Minimal SQL Parser & Execution):** Hand-written SQL tokenizer and recursive-descent parser, schema definition (DDL), queries (DQL), modifications (DML), and transaction control (TCL).

---

## Documentation

- [Journal checkpoint and maintenance](docs/CHECKPOINT_MAINTENANCE.md) explains the explicit PREVIEW API, limits, and scheduling.
- [Phase C2 report](docs/C2_COMPLETION_REPORT.md) records format compatibility, recovery evidence, and measured checkpoint costs.

- [ARCHITECTURE.md](https://github.com/Broiler-Platform/Broiler.Data/blob/main/ARCHITECTURE.md) - Architectural design, storage engines, memory ownership, thread-safety, tradeoffs, and non-goals.
- [DESIGN_PRINCIPLES.md](https://github.com/Broiler-Platform/Broiler.Data/blob/main/DESIGN_PRINCIPLES.md) - Deep-dive into Broiler's architectural tenets.
- [ROADMAP.md](https://github.com/Broiler-Platform/Broiler.Data/blob/main/ROADMAP.md) - Future milestones (ADO.NET, SQL).
- [docs/MVP-0.md](https://github.com/Broiler-Platform/Broiler.Data/blob/main/docs/MVP-0.md) - MVP-0 specification (In-Memory Engine).
- [docs/MVP-1.md](https://github.com/Broiler-Platform/Broiler.Data/blob/main/docs/MVP-1.md) - MVP-1 specification (File Storage Engine).
- [docs/MVP-2.md](https://github.com/Broiler-Platform/Broiler.Data/blob/main/docs/MVP-2.md) - MVP-2 specification (Tables & Typed Records).
- [docs/MVP-3.md](https://github.com/Broiler-Platform/Broiler.Data/blob/main/docs/MVP-3.md) - MVP-3 specification (Minimal Query Engine).
- [docs/MVP-4.md](https://github.com/Broiler-Platform/Broiler.Data/blob/main/docs/MVP-4.md) - MVP-4 specification (Secondary Indexes, Maintenance, Preview Status).
- [docs/MVP-5.md](https://github.com/Broiler-Platform/Broiler.Data/blob/main/docs/MVP-5.md) - MVP-5 specification (Minimal Transactions, Crash Recovery, Preview Status).
- [docs/MVP-6.md](https://github.com/Broiler-Platform/Broiler.Data/blob/main/docs/MVP-6.md) - MVP-6 specification (Minimal SQL Parser & Execution, Preview Status).
- [docs/FUTURE_CONSIDERATIONS.md](https://github.com/Broiler-Platform/Broiler.Data/blob/main/docs/FUTURE_CONSIDERATIONS.md) - Extension strategies, persistence architectures, and zero-copy options.

---

## Building and Testing

Prerequisites: [.NET 10 SDK](https://dotnet.microsoft.com/)

```bash
# Build the solution
dotnet build Broiler.Data.slnx

# Run all unit tests
dotnet test Broiler.Data.slnx
```

For performance validation, see the [benchmark commands and methodology](docs/BENCHMARK_METHODOLOGY.md) and [measured results](docs/BENCHMARK_RESULTS.md).

---

## License

Licensed under the [Apache License, Version 2.0](https://github.com/Broiler-Platform/Broiler.Data/blob/main/LICENSE).
