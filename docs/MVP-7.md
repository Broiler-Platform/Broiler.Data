# MVP-7 Specification: Minimal ADO.NET Provider

## 1. Context, Preview Status, and Human Review

**Broiler.Data** is designed as a small, modular, fully managed database engine foundation for the Broiler platform, with a planned target application being an embedded storage engine in Broiler Mail as an alternative to SQLite.

> [!WARNING]
> **PREVIEW STATUS:** This project is under active development. All source code remains unreviewed by human maintainers. Broiler.Data is **not** claimed to be production-ready until an exhaustive human source-code review (HAIRS-based audit) has been performed.

### Human Review (HAIRS) Risk Register
1. **Connection String Escaping:** Connection strings are parsed via `DbConnectionStringBuilder`. File paths with special characters (semicolons, quotation marks) rely on standard key-value delimiter escaping rules.
2. **Transaction Scope Binding:** A `BroilerCommand` requires its `Transaction` property to be assigned when the connection has an active transaction (standard ADO.NET rule). Disposing a transaction without calling `Commit()` automatically rolls back all uncommitted mutations.
3. **Synchronous Execution:** All I/O and query operations are synchronous in Broiler.Data. Standard `DbConnection` async APIs inherit base class default behavior; no fake asynchronous thread transitions are introduced.
4. **Parameter Lifetime & DBNull:** Parameters with `DBNull.Value` are mapped to SQL `NULL`. Unbound parameters in queries cause an explicit exception rather than silent conversion to empty values.

---

## 2. Architecture & Design Principles

`Broiler.Data.AdoNet` provides a standard .NET database interface based on `System.Data.Common` without introducing external dependencies or native SQLite binaries:
- **Standard Abstractions:** Implements `DbConnection`, `DbCommand`, `DbDataReader`, `DbParameter`, `DbParameterCollection`, `DbTransaction`, and `DbProviderFactory`.
- **Pure Managed Composition:** Reuses `Broiler.Data.Sql` for SQL parsing and execution, `Broiler.Data.Tables` for tabular records, `Broiler.Data.Indexes` for secondary indexing, and `Broiler.Data.File` / `Broiler.Data.Memory` for persistence.
- **Typed Parameter Binding:** Replaces parameter tokens (`@name`, `@param`) in the parsed AST directly with strongly typed CLR values, strictly avoiding string interpolation or SQL injection vulnerabilities.

### Component Dependency Hierarchy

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
    [Broiler.Data.Indexes]   [Broiler.Data.Memory] [Broiler.Data.File]
               │                      │                 │
               ▼                      │                 │
     [Broiler.Data.Tables]            │                 │
               │                      │                 │
               └──────────────────────┴─────────────────┘
                                      │
                                      ▼
                             [Broiler.Data.Core]
```

---

## 3. ADO.NET Feature Matrix

| ADO.NET Interface / Class | Concrete Implementation | Status & Capabilities |
| :--- | :--- | :--- |
| `DbConnection` | `BroilerConnection` | `Open()`, `Close()`, `BeginTransaction()`, `CreateCommand()`, state tracking, connection string parsing. |
| `DbCommand` | `BroilerCommand` | `ExecuteNonQuery()`, `ExecuteScalar()`, `ExecuteReader()`, parameters collection, command timeout, prepare. |
| `DbDataReader` | `BroilerDataReader` | Forward-only reader, typed getters (`GetInt64`, `GetDouble`, `GetString`, `GetBoolean`, `GetFieldValue<T>`), `IsDBNull`, `GetValues`. |
| `DbParameter` | `BroilerParameter` | Named parameter binding, automatic `DbType` inference, `DBNull` support, direction, nullable. |
| `DbParameterCollection` | `BroilerParameterCollection` | Parameter storage, indexed and named access, `@` prefix tolerance (`@name` or `name`), `AddWithValue`. |
| `DbTransaction` | `BroilerTransaction` | Transaction isolation (`ReadCommitted`), `Commit()`, `Rollback()`, automatic rollback on `Dispose()`. |
| `DbConnectionStringBuilder` | `BroilerConnectionStringBuilder` | Parses `Data Source=<path>`, supports `:memory:` and file paths, case-insensitive keyword aliases. |
| `DbProviderFactory` | `BroilerFactory` | Factory singleton (`BroilerFactory.Instance`) creating connections, commands, parameters, and connection string builders. |

---

## 4. Connection String Specification

Broiler connection strings support the following formats:

| Format | Description | Storage Backend |
| :--- | :--- | :--- |
| `Data Source=:memory:` | In-memory transient database | `MemoryKeyValueStore` |
| `Data Source=mydb.bdb;` | Persistent file database | `FileKeyValueStore` |
| `Filename=mydb.bdb` | Alias for persistent file | `FileKeyValueStore` |
| `DataSource=mydb.bdb` | Alias for persistent file | `FileKeyValueStore` |

---

## 5. Parameter Types & Type Coercion

Broiler ADO.NET parameters are strongly typed and coerced defensively according to column schema definitions:

| CLR Parameter Type | Broiler.Data Column Type | Coercion Behavior |
| :--- | :--- | :--- |
| `System.Int64` (`long`) | `DataType.Integer` | Exact match. |
| `System.Int32` (`int`) | `DataType.Integer` | Widened to `long`. |
| `System.Int16` / `System.Byte` | `DataType.Integer` | Widened to `long`. |
| `System.Double` (`double`) | `DataType.Real` | Exact match. |
| `System.Single` (`float`) | `DataType.Real` | Widened to `double`. |
| `System.Int32` / `System.Int64` | `DataType.Real` | Converted to `double` for Real columns. |
| `System.String` (`string`) | `DataType.Text` | Exact match. |
| `System.Byte[]` (`byte[]`) | `DataType.Blob` | Exact match. |
| `System.Boolean` (`bool`) | `DataType.Boolean` | Exact match. |
| `System.DBNull.Value` / `null` | Any Nullable Column | Stored as SQL `NULL`. |

---

## 6. Differences from Microsoft.Data.Sqlite

Broiler.Data is intentionally tailored for asymptotic simplicity, bounded source complexity, and local reasoning:
- **No Native Binaries:** Pure 100% managed C# targeting .NET 10. No P/Invoke, `sqlite3.dll`, or platform-specific native dependencies.
- **Single-Writer Simplicity:** Atomic commits using single-writer file-backed write-replace durability with SHA-256 data validation and file-level locking.
- **Zero Third-Party Runtime Dependencies:** Relies solely on the .NET 10 BCL (`System.Data.Common`).
- **Storage Format:** Uses Broiler's native binary format (`.bdb`), not the SQLite page-based format.

---

## 7. Explicit Non-Goals for MVP-7

- Entity Framework Core provider (EF Core).
- Connection pooling (`DbConnectionPool`).
- Schema introspection / catalog metadata tables (`DbConnection.GetSchema()`).
- Fake async I/O wrappers.
- Stored procedures or multiple active result sets (MARS).

---

## 8. Usage Example

```csharp
using System.Data.Common;
using Broiler.Data.AdoNet;

// 1. Initialize connection via factory
DbProviderFactory factory = BroilerFactory.Instance;
using DbConnection conn = factory.CreateConnection()!;
conn.ConnectionString = "Data Source=mailbox.bdb;";
conn.Open();

// 2. Create tables using DDL
using (DbCommand cmd = conn.CreateCommand())
{
    cmd.CommandText = @"
        CREATE TABLE Messages (
            Id INTEGER NOT NULL,
            Sender TEXT NOT NULL,
            Subject TEXT NOT NULL,
            Body TEXT,
            ReceivedAt INTEGER NOT NULL,
            IsRead BOOLEAN NOT NULL
        );
        CREATE INDEX idx_messages_sender ON Messages (Sender);";
    cmd.ExecuteNonQuery();
}

// 3. Insert records with transaction and typed parameters
using (DbTransaction tx = conn.BeginTransaction())
{
    using DbCommand insertCmd = conn.CreateCommand();
    insertCmd.Transaction = tx;
    insertCmd.CommandText = @"
        INSERT INTO Messages (Id, Sender, Subject, Body, ReceivedAt, IsRead)
        VALUES (@id, @sender, @subject, @body, @receivedAt, @isRead);";

    insertCmd.Parameters.Add(new BroilerParameter("@id", 1L));
    insertCmd.Parameters.Add(new BroilerParameter("@sender", "alice@example.com"));
    insertCmd.Parameters.Add(new BroilerParameter("@subject", "Hello Broiler"));
    insertCmd.Parameters.Add(new BroilerParameter("@body", "Welcome to Broiler.Data!"));
    insertCmd.Parameters.Add(new BroilerParameter("@receivedAt", DateTimeOffset.UtcNow.ToUnixTimeSeconds()));
    insertCmd.Parameters.Add(new BroilerParameter("@isRead", false));

    insertCmd.ExecuteNonQuery();
    tx.Commit();
}

// 4. Query data using DbDataReader
using (DbCommand selectCmd = conn.CreateCommand())
{
    selectCmd.CommandText = "SELECT Sender, Subject, IsRead FROM Messages WHERE Id = @id;";
    selectCmd.Parameters.Add(new BroilerParameter("@id", 1L));

    using DbDataReader reader = selectCmd.ExecuteReader();
    while (reader.Read())
    {
        string sender = reader.GetString(0);
        string subject = reader.GetString(1);
        bool isRead = reader.GetBoolean(2);
        Console.WriteLine($"[{sender}] {subject} (Read: {isRead})");
    }
}
```
