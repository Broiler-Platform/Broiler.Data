# Future Considerations: Broiler.Data

This document details design considerations, technical tradeoffs, and architectural extension strategies for capabilities beyond MVP-0.

---

## 1. Zero-Copy and Low-Allocation Optimizations

In MVP-0, `byte[]` defensive copying guarantees mutation isolation and data integrity at the cost of heap allocations. For high-throughput scenarios, future iterations can introduce zero-copy or buffer-pooled primitives:

### `ReadOnlyMemory<byte>` and `ReadOnlySpan<byte>`
- Exposing overloads accepting `ReadOnlyMemory<byte>` or `ReadOnlySpan<byte>` avoids array allocations when callers already hold slices of larger buffers.
- For retrieval, a dedicated `IMemoryOwner<byte>` or lease-based accessor can yield rented buffers from `ArrayPool<byte>.Shared` with explicit lifetime disposal.

### Immutable Byte Buffers
- Utilizing .NET's `ReadOnlyMemory<byte>` backed by frozen segments or unmanaged memory-mapped file regions allows reads without copying.

---

## 2. Persistent Storage Engine (`Broiler.Data.Persistent`)

Transitioning from an in-memory store to a durable, on-disk engine requires addressing disk I/O, durability, and crash recovery.

### Storage Architecture Candidates
1. **Append-Only Write-Ahead Log (WAL) with In-Memory Index (Bitcask-style):**
   - *Pros:* Extreme simplicity, sequential disk writes, easily fits within Broiler's "Asymptotic Simplicity" principle.
   - *Cons:* All keys must fit in RAM; requires background log compaction/merging.
2. **Log-Structured Merge-Tree (LSM-Tree):**
   - *Pros:* High write throughput, scales to datasets larger than RAM, efficient range scans.
   - *Cons:* Compaction complexity, write amplification, complex recovery logic.
3. **Copy-on-Write B-Tree (LMDB-style):**
   - *Pros:* Fast reads, zero-copy memory-mapped file pages, crash-proof single-writer multi-reader concurrency.
   - *Cons:* Write amplification under random inserts, page management overhead.

**Recommendation for Milestone 1:** Start with an Append-Only Log with an in-memory key directory (Bitcask model) to maintain Asymptotic Simplicity and Independent Comprehensibility.

---

## 3. Ordered Keys and Range Scans

The MVP-0 `IKeyValueStore` interface provides point lookups (`Get`, `Put`, `Delete`). Range queries and prefix scans require ordering:

- Introduce an optional composable interface `IOrderedKeyValueStore : IKeyValueStore`:
  ```csharp
  IEnumerable<KeyValuePair<string, byte[]>> Scan(string? startKey = null, string? endKey = null);
  IEnumerable<KeyValuePair<string, byte[]>> ScanPrefix(string prefix);
  ```
- In-memory implementation can leverage `System.Collections.Concurrent.ConcurrentSkipList` or a managed B-Tree.

---

## 4. Structured Records and Type Mapping (`Broiler.Data.Records`)

To support table-like records without dragging in heavyweight ORM abstractions:

- **Minimal Binary Encoding:** A lightweight, zero-dependency binary serializer (TLV or schema-driven compact binary format).
- **Row Identity:** Composing composite primary keys (`{table}:{id}`) into the string key namespace.
- **Typed Records:** Generic repository or table wrapper classes wrapping `IKeyValueStore`:
  ```csharp
  public class Table<TRecord>(IKeyValueStore store, IRecordSerializer<TRecord> serializer, string tableName)
  ```

---

## 5. Transactions and Concurrency Control

When multiple keys must be updated atomically:

- **Snapshot Isolation via MVCC:**
  - Store versioned values: `(key, timestamp/version) -> value`.
  - Readers read at an uncommitted transaction's start timestamp.
  - Writers buffer mutations in an isolated transaction workspace before committing atomically to the backing store.
- **Write-Ahead Logging (WAL):**
  - Group commits to disk with checksums for crash resilience.
  - Rollback capability by discarding uncommitted transaction buffers.

---

## 6. Query Engine and Minimal SQL

A lightweight SQL layer can be composed over ordered tables and secondary indexes:

- **Lexer & Parser:** Hand-crafted, zero-dependency recursive-descent parser producing an AST.
- **Plan Generation:** Logical plan (Scan -> Filter -> Project -> Sort) mapped to physical iterators.
- **Execution Model:** Volcano iterator model (`Open()`, `Next()`, `Close()`) or chunked vector execution.
- Maintain strict modular separation: SQL parser and planner reside in `Broiler.Data.Sql` and depend only on storage primitives, keeping `Broiler.Data.Core` completely decoupled.

---

## 7. ADO.NET and Standard Ecosystem Integration

To enable integration with existing .NET data tooling:

- Implement standard ADO.NET contracts (`DbConnection`, `DbCommand`, `DbDataReader`, `DbTransaction`).
- Provide an embedded connection string syntax (e.g., `Data Source=:memory:` or `Data Source=./data.db`).
- Keep the ADO.NET wrapper in a dedicated package `Broiler.Data.AdoNet` to avoid polluting the core engine.
