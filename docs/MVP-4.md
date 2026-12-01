# MVP-4 Specification: Secondary Indexes & Indexed Queries

## 1. Context, Preview Status, and Human Review

**Broiler.Data** is designed as a small, modular, fully managed database engine foundation for the Broiler platform, with a planned target application being an embedded storage engine in Broiler Mail.

> [!WARNING]
> **PREVIEW STATUS:** This project is under active development. All source code remains unreviewed by human maintainers. Broiler.Data is **not** claimed to be production-ready until an exhaustive human source-code review (HAIRS-based audit) has been performed.

### Human Review (HAIRS) Risk Register
1. **Concurrency and Thread Synchronization:** Secondary indexes utilize internal read/write synchronization locks; concurrent mutations across multiple threads must be validated for race conditions and lock contention.
2. **Rebuild Latency on Recovery:** In the event of an ungraceful shutdown or index corruption, indexes are rebuilt by scanning table records. For large datasets, startup rebuild time must be budgeted.
3. **Non-Transactional Storage Guarantees:** Because the underlying key-value stores do not support multi-key atomic transactions, a crash between a table mutation and an index metadata write may leave an index out-of-sync. Invalidation and rebuild logic mitigates this risk by falling back to full table scans.

---

## 2. Objective & Architecture

**MVP-4** introduces optional single-column secondary indexes via `Broiler.Data.Indexes` and integrates them into `Broiler.Data.Query`.

The dependency direction remains strictly one-way and acyclic:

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

## 3. Storage Design & Data Structures

Secondary indexes are implemented in-memory using standard .NET collections:

1. **Non-Null Values:** Backed by `System.Collections.Generic.SortedDictionary<object, SortedSet<long>>` with a typed `IndexKeyComparer` for deterministic ordering matching the column's `DataType`.
2. **Duplicate Values:** Multiple records with the same column value are stored in a `SortedSet<long>`, preserving record IDs in ascending order for deterministic retrieval.
3. **Null Values:** Records where the indexed column value is `null` are maintained in a dedicated `SortedSet<long> _nullRecordIds`.
4. **Range Lookups:** Supported efficiently via ordered iteration of `SortedDictionary.Keys` within lower and upper bounds.

---

## 4. Index Lifecycle & Maintenance

1. **Creation:** Scans all existing records in the table, populates the index data structures, and persists index metadata to `sys.index.{indexName}` and `sys.catalog.indexes`.
2. **Maintenance:**
   - **Insert:** The index receives the inserted record via `table.RecordInserted` and adds `record.Id` to the value's entry set.
   - **Update:** The index receives `(oldRecord, newRecord)` via `table.RecordUpdated`, removes `oldRecord.Id` from the old value set, and adds `newRecord.Id` to the new value set.
   - **Delete:** The index receives `oldRecord` via `table.RecordDeleted` and removes `oldRecord.Id` from the entry set.
3. **Rebuilding:** Indexes are treated as **rebuildable derived data**. Rebuilding clears the index and re-indexes all active records from `table.EnumerateRecords()`.
4. **Corruption & Fallback:** If an index is marked invalid (`!index.IsValid`) or corruption is detected, the query engine automatically falls back to a deterministic full table scan, ensuring queries never silently return incorrect data.

---

## 5. Query Engine Integration

When executing a query with `IndexManager` supplied:

1. **Index Candidate Selection:**
   - Equality predicate (`==`): selects the index matching the column.
   - Null predicate (`IsNull`): selects the index matching the column.
   - Range predicate (`<, <=, >, >=`): selects the index matching the column.
   - Compound `AND` predicate: evaluates whether any branch matches an available index.
2. **Index Lookup:** Obtains the matching candidate record IDs and retrieves the records via `table.Get(recordId)`.
3. **Full Scan Fallback:** If no suitable index exists or the index is invalid, the engine transparently executes a full table scan.
4. **Verification Mechanism:** `QueryResult.UsedIndexName` reveals which index was utilized (or `null` if full table scan occurred).

---

## 6. Usage Example

```csharp
using Broiler.Data.File;
using Broiler.Data.Indexes;
using Broiler.Data.Query;
using Broiler.Data.Tables;

// 1. Initialize store, database, and index manager
using var store = new FileKeyValueStore("data.bdf");
using var db = new TableDatabase(store);
using var indexManager = new IndexManager(db, store);

// 2. Create table and index
ITable users = db.CreateTable(new TableSchema("Users",
[
    new ColumnDefinition("Name", DataType.Text),
    new ColumnDefinition("Email", DataType.Text),
    new ColumnDefinition("Age", DataType.Integer)
]));

ISecondaryIndex emailIdx = indexManager.CreateIndex("idx_users_email", "Users", "Email");

// 3. Insert records
users.Insert(new Record("Alice", "alice@example.com", 30L));
users.Insert(new Record("Bob", "bob@example.com", 25L));

// 4. Execute query utilizing index
var query = Query.From("Users").Where("Email", ComparisonOperator.Equal, "alice@example.com");
QueryResult result = query.Execute(users, indexManager);

Console.WriteLine($"Used Index: {result.UsedIndexName}"); // "idx_users_email"
foreach (Record r in result)
{
    Console.WriteLine($"Found: {r.GetString(0)}");
}
```

---

## 7. Performance & Benchmark Results

A focused benchmark (`IndexBenchmarkTests.Benchmark_IndexedLookups_Vs_FullTableScans`) evaluates lookup performance over 2,000 records across 100 queries:

| Metric | Full Table Scan | Secondary Index Scan | Acceleration |
| :--- | :--- | :--- | :--- |
| **Total Duration** | 154.87 ms | 5.16 ms | **~30x faster** |
| **Latency per Op** | 1.5487 ms/op | 0.0516 ms/op | **~30x faster** |
| **Result Soundness** | Reference | 100% Identical | Verified |

