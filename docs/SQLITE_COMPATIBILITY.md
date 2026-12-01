# SQLite Compatibility Analysis & Broiler.Data Matrix

> [!WARNING]
> **PREVIEW SPECIFICATION — HAIRS NON-CERTIFIED**  
> Broiler.Data is a managed, preview database engine designed for asymptotic simplicity and modularity. It is not intended to be a drop-in 1:1 clone of SQLite, but rather a focused subset sufficient for Broiler applications.

---

## 1. Feature Compatibility Matrix

The table below contrasts SQLite (`Microsoft.Data.Sqlite` / SQLite 3.x) with the current implementation of **Broiler.Data** (MVP-0 through MVP-8).

| Capability | SQLite (3.x) | Broiler.Data (MVP-8) | Status / Notes |
| :--- | :--- | :--- | :--- |
| **Connection String** | `Data Source=path;Mode=...;Pooling=...` | `Data Source=path;` or `Data Source=:memory:;` | **Compatible**: Core `Data Source` property is fully supported. |
| **In-Memory Mode** | `Data Source=:memory:` | `Data Source=:memory:` | **Compatible**: Bypasses file I/O, runs entirely in RAM. |
| **Native Binaries** | Requires `e_sqlite3.dll` / `.so` / `.dylib` | **Zero native dependencies** | **Advantage**: Fully managed C# runtime. |
| **DDL: CREATE TABLE** | Full SQL-92 + SQLite column types | `CREATE TABLE tbl (col TYPE [NOT NULL], ...)` | **Compatible**: Supports `INTEGER`, `REAL`, `TEXT`, `BLOB`, `BOOLEAN`, `NOT NULL`. |
| **DDL: PRIMARY KEY** | Single or composite `PRIMARY KEY(a, b)` | Implicit auto-increment row ID; explicit primary keys planned for future MVP | **Partial**: Supported via unique secondary indexes or row IDs. |
| **DDL: CHECK Constraints** | `CHECK(col IN (0, 1))` | Not supported in SQL parser | **Workaround**: Enforced in managed domain model / table layer. |
| **DDL: CREATE INDEX** | `CREATE [UNIQUE] INDEX name ON tbl (col)` | `CREATE INDEX [IF NOT EXISTS] name ON tbl (col)` | **Compatible**: B-tree secondary indexes with index manager. |
| **DDL: DROP INDEX** | `DROP INDEX [IF EXISTS] name` | `DROP INDEX [IF EXISTS] name` | **Compatible**: Fully implemented. |
| **DML: INSERT** | Full positional & named column inserts | Positional and named column inserts | **Compatible**: Full parameter binding supported. |
| **DML: UPDATE** | Full expressions and assignments | `UPDATE tbl SET col = val WHERE condition` | **Compatible**: Index-accelerated condition filtering. |
| **DML: DELETE** | Full conditions | `DELETE FROM tbl WHERE condition` | **Compatible**: Index-accelerated condition filtering. |
| **DML: SELECT** | Full projections, expressions, joins | Projection, `WHERE`, `ORDER BY [ASC\|DESC]`, `LIMIT`, `OFFSET` | **Compatible**: Covers all CRUD query requirements. |
| **Upsert Syntax** | `ON CONFLICT(...) DO UPDATE / DO NOTHING` | Transactional check/delete + insert | **Alternative**: Transactional check-and-insert in single transaction. |
| **Joins** | Inner, left, cross joins | Planned for future query milestone | **Limitation**: Applications query tables individually or compose in memory. |
| **Aggregations** | `count(*)`, `sum()`, `avg()`, `min()`, `max()` | Query API supports record enumeration; SQL `count(*)` not yet parsed | **Limitation**: Evaluated via reader loop or table count. |
| **SQL Functions** | `length()`, `coalesce()`, `substr()`, `strftime()` | Not supported in SQL dialect | **Alternative**: Handled in managed C# callers. |
| **Custom Functions** | `connection.CreateFunction(...)` | Custom predicates in `Broiler.Data.Query` | **Alternative**: Domain logic in C#. |
| **Parameter Binding** | `$param`, `@param`, `:param` | `@param`, `$param`, `:param` | **Compatible**: Case-insensitive prefix-tolerant binding. |
| **Transactions** | `BEGIN`, `COMMIT`, `ROLLBACK` (WAL / Rollback Journal) | `BEGIN`, `COMMIT`, `ROLLBACK` (Single-writer journal) | **Compatible**: Atomic multi-statement transactions. |
| **Concurrency Model** | Multi-reader, single-writer (WAL) | Single-writer exclusive file lock (`.lock`) | **Compatible**: Matches Broiler.Mail's `_gate` concurrency model. |
| **PRAGMAs** | `user_version`, `application_id`, `page_size`, `max_page_count`, `synchronous` | Fixed binary header (magic bytes, version, metadata catalog) | **Difference**: Broiler.Data does not use SQLite pragma syntax. |
| **Full-Text Search** | FTS5 virtual tables (`docs MATCH ...`) | Basic text equality and substring in Query API | **Limitation**: Dedicated FTS inverted index planned for Mail M3. |

---

## 2. Broiler.Mail Persistence Analysis

### A. Core Mailbox and Message Persistence
- **Usage in Broiler.Mail:** `IMailCache` (`mailbox_heads`, `messages`).
- **Status:** **100% Implemented & Verified in `BroilerDataMailCache`**.
  - All operations (save summaries, read summaries, save body, read body, update flags, delete message, close/reopen) pass all integration tests.

### B. Header and Body Search
- **Usage in Broiler.Mail:** `SqliteMailCache.SearchIndex.cs` uses an external attached database (`search.db`) with an SQLite FTS virtual table:
  ```sql
  CREATE VIRTUAL TABLE docs USING fts5(account UNINDEXED, mailbox UNINDEXED, epoch UNINDEXED, uid UNINDEXED, preview, retained);
  ```
- **Current Broiler.Data Status:** Broiler.Data provides secondary B-tree indexes for exact column values, but does not yet include a BM25 full-text indexing engine or virtual table extension.
- **Path Forward:**
  - A managed inverted full-text index project (`Broiler.Data.Fts` or `Broiler.Search`) can be composed on top of `Broiler.Data.Core` and `Broiler.Data.Tables` without modifying the core engine.

### C. Mailbox Snapshots & Checkpoints
- **Usage in Broiler.Mail:** `SqliteMailCache.Snapshots.cs` maintains `mailbox_snapshots` and `mailbox_snapshot_uids` to record observed UID sets for detecting server deletions.
- **Current Broiler.Data Status:** Schema can be represented identically in Broiler.Data (`account TEXT, mailbox TEXT, epoch INTEGER, observed TEXT, uid_count INTEGER, uid_hash TEXT`).
- **Path Forward:** Adding snapshot persistence to `BroilerDataMailCache` requires only standard table DDL and insert/select statements.

### D. PRAGMAs & Storage Limits
- **Usage in Broiler.Mail:** `SqliteMailCache` relies on `PRAGMA max_page_count` to enforce profile quota limits (e.g. 256 MiB).
- **Current Broiler.Data Status:** Quotas in Broiler.Data can be enforced directly at the storage boundary (`FileKeyValueStore.MaximumBytes` or storage policy wrapper) without requiring SQLite page calculations.

---

## 3. Remaining Blockers for Full SQLite Replacement

1. **Full-Text Search (FTS):**
   - Broiler.Mail includes an offline search tab supporting header and message body queries (`IMailLocalSearch`, `IMailSearchIndex`). Replacing SQLite completely requires an inverted index for tokenized text search.
2. **Profile Storage & Remaining Cache Interfaces:**
   - `ProfileStorageService` and `Broiler.Mail.Windows/CompositionRoot.cs` currently take the concrete `SqliteMailCache` type (relying on `SqliteConnection`, SQLite online backup, `PRAGMA max_page_count`, and recovery/intent journals). Full replacement also requires implementing `IMailMoveCache`, `IMailMailboxSnapshotCache`, `IMailAttachmentStateCache`, and `IMailCacheRecovery` on `BroilerDataMailCache`.
3. **Composite Primary Keys & Unique Constraints:**
   - Enforcing unique `(account, mailbox, epoch, uid)` at the engine level rather than relying on application-level transaction checks.
4. **Multi-Reader Concurrency & Storage Quotas:**
   - While Broiler.Mail currently serializes cache access through an internal `SemaphoreSlim`, future multi-window or background sync scenarios will benefit from multi-reader concurrent transactions, and profile storage quotas need a managed quota boundary in `Broiler.Data.File`.
5. **Human Code Review (HAIRS):**
   - Both `Broiler.Data` and `BroilerDataMailCache` remain in **PREVIEW** status pending formal human review.

---

## 4. Feasibility Assessment & Conclusion

The first experimental integration of `Broiler.Data` into `Broiler.Mail` is verified for the core mail-cache workflow:
- `BroilerDataMailCache` and `MailCacheFactory` were built and validated against the core mail cache contracts (`IMailCache`, `IMailFolderCache`, `IMailReadStateCache`, `IMailStarStateCache`, `IMailDeleteCache`).
- All 10 integration test scenarios in `BroilerDataMailCacheTests` pass, verifying default SQLite selection, explicit Broiler.Data opt-in with separate `.bdb` files, complete CRUD/body/flag/delete workflows, cursor pagination, lock cleanup, and persistence across close/reopen.
- The SQLite backend remains the default and 100% intact (all 8 `SqliteMailCacheTests`, 28 `*CacheTests`, and 45 `StarCacheMigrationTests` + `ProfileStorage*` tests pass, alongside all 144 `Broiler.Data.slnx` tests).
- Source complexity remains minimal (`BroilerDataMailCache.cs` at 558 lines and `MailCacheFactory.cs` at 71 lines).

Broiler.Data remains **PREVIEW** pending formal human review, and has demonstrated that a fully managed, asymptotic-simplicity storage engine can support the core persistence requirements of Broiler.Mail.
