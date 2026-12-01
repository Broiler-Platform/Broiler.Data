# MVP-5 Specification: Minimal Transactions & Crash Recovery

## 1. Context, Preview Status, and Human Review

**Broiler.Data** is designed as a small, modular, fully managed database engine foundation for the Broiler platform, with a planned target application being an embedded storage engine in Broiler Mail.

> [!WARNING]
> **PREVIEW STATUS:** This project is under active development. All source code remains unreviewed by human maintainers. Broiler.Data is **not** claimed to be production-ready until an exhaustive human source-code review (HAIRS-based audit) has been performed.

### Human Review (HAIRS) Risk Register
1. **Single-Writer Lock Scope:** `TableDatabase` and `ITransactionalStore` enforce single-writer concurrency using internal locks. If an unmanaged or deadlocked transaction fails to dispose, subsequent write transactions will be blocked until the process or transaction is explicitly aborted.
2. **Volatile Write Cache Durability Boundaries:** While `FileKeyValueStore` invokes `flushToDisk: true` (`FlushFileBuffers` on Windows, `fsync` on POSIX) and atomic file moves prior to completing a commit, physical disk controllers with unbuffered or volatile write caches may delay writing cache blocks to persistent flash media. Power-loss immunity is therefore bounded by hardware controller flushing semantics.
3. **Derived Index Invalidation:** If an index listener encounters an error during post-commit event replay, the index automatically invalidates itself (`IsValid = false`) and subsequent queries fall back to full table scans. While safe, operators should monitor index invalidation logs.

---

## 2. Architecture & Design Decision

### Lowest Suitable Layer
Atomic multi-operation commit is implemented at the storage layer via `ITransactionalStore` and `IStoreTransaction` in `Broiler.Data.Core`, and coordinated across tables via `TableDatabase` and `TableTransaction` in `Broiler.Data.Tables`.

### Project Boundary Decision
A separate `Broiler.Data.Transactions` project was evaluated and **rejected** as unjustified:
- Placing low-level staged atomic commits in `Broiler.Data.Core` / `Broiler.Data.File` / `Broiler.Data.Memory` ensures atomic persistence at the storage foundation.
- Placing `ITableTransaction` in `Broiler.Data.Tables` enables intuitive ergonomics (`db.BeginTransaction()`) without adding artificial assembly layers or unnecessary abstractions.
- Project source sizes remain well below 2.6 MB per project (~140 KB total).

### Component Hierarchy (Zero Circular Dependencies)

```
                       [Broiler.Data.Tests]
            ┌───────────┬───────┴──────────┬──────────┐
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

## 3. Transaction Semantics & Isolation

1. **Explicit Single-Writer:** Only one active transaction is allowed per database instance. Attempting to begin a second transaction throws `InvalidOperationException`.
2. **Read-Your-Own-Writes Isolation:** Within a transaction, newly inserted, updated, and deleted records are immediately visible through `tx.Get(...)`, `tx.TryGet(...)`, `tx.Contains(...)`, `tx.EnumerateRecords(...)`, and transactional table views `tx.GetTable(...)`.
3. **Atomic Visibility:** Readers outside the transaction observe only committed data. Uncommitted records are never visible to concurrent readers.
4. **Direct Mutation Prohibition:** While a transaction is active, direct autocommit mutations on `Table` (`Insert`, `Update`, `Delete`) or schema operations (`CreateTable`, `DropTable`) throw `InvalidOperationException`.
5. **Rollback & Disposal Semantics:** Uncommitted changes are held in-memory and discarded upon `Rollback()` or `Dispose()`, executing zero file I/O operations.

---

## 4. Persistence & Crash Recovery

### Mechanism: Atomic Snapshot Replacement with Staged Transaction Buffer
1. **Uncommitted Staging:** During an active transaction, all key-value mutations are staged in memory. The database file on disk is untouched.
2. **Commit Phase:**
   - Updated table schema metadata is serialized into the staged buffer.
   - The storage engine writes a complete snapshot into a temporary file (`.bdf.<guid>.tmp`).
   - The SHA-256 checksum is computed over the entire payload and appended to the footer.
   - The temporary file stream is flushed with `flushToDisk: true`.
   - The temporary file atomically replaces the destination file via `File.Move(..., overwrite: true)`.
3. **Crash Failure Scenarios & Guarantees:**
   - **Process Crash before Commit:** Staged memory vanishes. The original `.bdf` file remains untouched and completely valid. Zero partial data written.
   - **Process Crash during Commit (`.tmp` write):** The incomplete temporary file is abandoned; the original `.bdf` file is untouched.
   - **Process Crash during Atomic Move:** The filesystem directory swap is atomic (NTFS / POSIX); the file either points to the pre-transaction snapshot or the newly committed snapshot.
   - **Corrupted / Truncated Recovery Data:** On startup, `LoadFromFile()` verifies the magic header, version, entry lengths, end marker, and 32-byte SHA-256 checksum. If corrupted or truncated, `InvalidDataException` is raised immediately. Partial commits are never accepted.
   - **Operating System Crash:** `flushToDisk: true` ensures file data reached storage drivers prior to directory entry swap.
   - **Power Loss:** Durability against sudden power loss is bounded by the hardware storage controller's write-cache flush guarantees.

---

## 5. Secondary Index Consistency

1. **Derived Data Model:** Secondary indexes are derived, rebuildable data.
2. **Zero Phantom Entries on Rollback:** While a transaction is uncommitted, table mutation events (`RecordInserted`, `RecordUpdated`, `RecordDeleted`) are **not** dispatched. If rolled back, secondary indexes remain completely untainted.
3. **Atomic Replay on Commit:** After storage commit succeeds, mutation events are dispatched in order to update in-memory indexes.
4. **Safe Invalidation on Failure:** If an index listener encounters an unexpected failure, the secondary index marks itself invalid (`IsValid = false`). Subsequent queries transparently fall back to full table scans, guaranteeing sound results.

---

## 6. Usage Example

```csharp
using Broiler.Data.File;
using Broiler.Data.Indexes;
using Broiler.Data.Query;
using Broiler.Data.Tables;

// 1. Initialize store and database
using var store = new FileKeyValueStore("data.bdf");
using var db = new TableDatabase(store);
using var indexManager = new IndexManager(db, store);

// 2. Define schema and table
ITable users = db.CreateTable(new TableSchema("Users",
[
    new ColumnDefinition("Name", DataType.Text),
    new ColumnDefinition("Age", DataType.Integer)
]));
indexManager.CreateIndex("idx_users_age", "Users", "Age");

// 3. Execute atomic transaction
using (ITableTransaction tx = db.BeginTransaction())
{
    long id1 = tx.Insert("Users", new Record("Alice", 30L));
    long id2 = tx.Insert("Users", new Record("Bob", 25L));

    // Read-your-own-writes inside transaction
    Record alice = tx.Get("Users", id1);
    Console.WriteLine($"Staged: {alice.GetString(0)}");

    // Commit changes atomically to disk
    tx.Commit();
}

// 4. Query committed data
var queryResult = Query.From("Users")
    .Where("Age", ComparisonOperator.Equal, 30L)
    .Execute(db, indexManager);

Console.WriteLine($"Found {queryResult.ToList().Count} records using {queryResult.UsedIndexName}");
```
