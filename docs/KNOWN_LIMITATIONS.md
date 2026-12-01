# Known Limitations & Design Boundaries (Broiler.Data MVP-8)

## 1. Overview & Severity Classification

This document catalogues all known architectural constraints, design boundaries, and deliberate non-goals in Broiler.Data as of MVP-8.

### Severity Summary

| Severity | Count | Status | Description |
| :--- | :--- | :--- | :--- |
| **Critical** | 0 | None Open | No data loss, silent corruption, or integrity defects identified. |
| **High** | 0 | None Open | Multi-statement SQL script truncation defect was corrected and verified. |
| **Medium** | 3 | Documented | Snapshot rewrite cost on huge stores, unindexed scan cost, single-writer limit. |
| **Low** | 3 | Documented | Catalog load on open, lack of relational JOINs/aggregations, synchronous I/O. |

---

## 2. Medium-Severity Architectural Characteristics

### 1. Snapshot-Based Durability Write Amplification
- **Description:** `FileKeyValueStore` persists state using atomic snapshot write-replace (writing full state to `.tmp`, flushing to disk with SHA-256 integrity checksum, and atomically moving over target file).
- **Impact:** Outstanding write performance and simplicity for stores up to ~50–100 MB (ideal for local mailboxes, client databases, and settings). For multi-gigabyte append-heavy databases, snapshot rewrite overhead scales with total database size.
- **Mitigation / Workaround:** Group bulk operations into explicit transactions (`using var tx = conn.BeginTransaction()`). Transactional batches perform only 1 snapshot rewrite on `Commit()`.

### 2. Full Table Scans for Unindexed Query Predicates
- **Description:** Filtering on columns without an explicit secondary index (`CREATE INDEX`) evaluates every record in the table.
- **Impact:** Query latency scales linearly $O(N)$ with row count for unindexed columns.
- **Mitigation / Workaround:** Create secondary indexes for columns frequently queried in `WHERE` clauses (`CREATE INDEX idx_col ON Table (Col)`). Indexed lookups perform in $O(\log N)$ time.

### 3. Single-Writer Process Concurrency
- **Description:** Broiler.Data uses single-writer exclusive file locking (`.lock`). If a process opens a `.bdb` database file, other processes attempting to open it receive an `IOException`.
- **Impact:** Not intended as a multi-process distributed server database (such as PostgreSQL or SQL Server).
- **Mitigation / Workaround:** Designed strictly for embedded client applications (e.g. Broiler.Mail) where each local profile or account accesses an isolated local database file.

---

## 3. Low-Severity Boundaries & Non-Goals

### 1. Eager Catalog & Index Loading on Reopen
- **Description:** When `BroilerConnection.Open()` is invoked on a persistent file, `TableDatabase` and `IndexManager` deserialize table schemas, catalog headers, and secondary index structures into managed memory.
- **Mitigation:** Keeps subsequent queries and transactions purely in memory without disk seeks.

### 2. Deliberately Omitted Complex SQL Features
- **Description:** The SQL engine prioritizes asymptotic simplicity (< 2.6 MB source code). The following features are non-goals for Broiler.Data:
  - Multi-table `JOIN` operations (joins are performed via client-side composition).
  - Aggregations (`GROUP BY`, `HAVING`, `SUM`, `AVG`).
  - Subqueries and nested `SELECT`.
  - Schema migration tools or Entity Framework Core providers.
- **Mitigation:** Broiler components compose smaller, specialized tables or handle relational assembly in application logic.

### 3. Synchronous I/O Primitives
- **Description:** All storage engine operations are purely synchronous and single-threaded per connection. Async ADO.NET methods (`OpenAsync`, `ExecuteNonQueryAsync`, `ReadAsync`) inherit default task wrappers.
- **Mitigation:** Avoids threading deadlocks, thread-pool thrashing, and unnecessary state machine overhead in embedded client runtimes.
