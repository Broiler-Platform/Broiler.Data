# Roadmap: Broiler.Data

This roadmap outlines the evolution of Broiler.Data from its initial minimal in-memory key-value foundation to a full-featured, managed storage engine ecosystem.

Each milestone strictly preserves the core Broiler principles:
- **Asymptotic Simplicity**
- **Independent Comprehensibility**
- **Bounded Source Complexity**
- **Local Reasoning**

---

## Milestone 0: In-Memory Key-Value Foundation (MVP-0) - Completed

- [x] Minimal `IKeyValueStore` interface in `Broiler.Data.Core`.
- [x] Fully managed, thread-safe `MemoryKeyValueStore` in `Broiler.Data.Memory`.
- [x] Binary-safe values and ordinal string keys.
- [x] Strict defensive mutation isolation on read and write.
- [x] Clear missing-key and lifecycle semantics.
- [x] Focused test suite in `Broiler.Data.Tests`.
- [x] Zero third-party runtime dependencies.

---

## Milestone 1: Persistent File Storage Engine (`Broiler.Data.File`) (MVP-1) - Completed

- [x] Fully managed `FileKeyValueStore` in `Broiler.Data.File` implementing `IKeyValueStore`.
- [x] Deterministic binary on-disk format (`.bdf`) with header, entries, end marker, and SHA-256 checksum.
- [x] Atomic file replacement via temporary snapshot file and `File.Move(..., overwrite: true)`.
- [x] Durability via `FileStream.Flush(flushToDisk: true)`.
- [x] Detection of truncated or malformed files (`InvalidDataException`).
- [x] Single-writer exclusive file locking (`.lock`) preventing concurrent access collisions.
- [x] Data persistence and isolation tests in `Broiler.Data.Tests`.

---

## Milestone 2: Structured Tables & Typed Records (`Broiler.Data.Tables`) (MVP-2) - Completed

- [x] Named tables and explicit column definitions with `TableSchema`.
- [x] Primitive types: `Integer` (Int64), `Real` (Double), `Text` (String), `Blob` (byte[]), and `Boolean` (bool).
- [x] Nullable and non-nullable column constraints.
- [x] CRUD operations: `Insert`, `Get`, `Update`, `Delete`, `Contains`.
- [x] Stable record identifiers (`long Id`).
- [x] Deterministic binary record format (`REC1`) with null bitmaps.
- [x] System catalog (`CAT1`) and table schema metadata (`SCH1`).
- [x] Table and record enumeration (`GetTableNames`, `EnumerateTables`, `EnumerateRecords`, `GetRecordIds`).
- [x] Works over both `MemoryKeyValueStore` and `FileKeyValueStore` without coupling.

---

## Milestone 3: Minimal Query Engine (`Broiler.Data.Query`) (MVP-3) - Completed

- [x] Strongly typed query builder (`Query.From("Table")`) and AST predicates.
- [x] Comparison operators (`==, !=, <, <=, >, >=`) across all supported primitive types.
- [x] Logical composition (`AND, OR, NOT`) with `&, |, !` operator support.
- [x] Null-aware filtering (`IsNull`, `IsNotNull`).
- [x] Column projection and schema synthesis.
- [x] Multi-column ascending and descending sorting with stable `Record.Id` tie-breaker.
- [x] Pagination via `Limit` and `Offset`.
- [x] Streaming execution for unsorted queries and full table scans.

---

## Milestone 4: Secondary Indexes & Indexed Queries (`Broiler.Data.Indexes`) (MVP-4) - Completed

- [x] Single-column secondary indexes with duplicate value support.
- [x] Backed by standard `SortedDictionary` and `SortedSet` with typed comparers.
- [x] Equality, range, and null-aware index lookups.
- [x] Automatic index maintenance on record insert, update, and delete.
- [x] Index rebuilding and derivation from table records.
- [x] Query engine index acceleration with transparent fallback to full table scans.
- [x] Verification mechanism via `QueryResult.UsedIndexName`.

---

## Milestone 5: Minimal Transactions & Crash Recovery (MVP-5) - Completed

- [x] Storage-layer transaction contract: `ITransactionalStore`, `IStoreTransaction`, and `StagedStoreTransaction`.
- [x] Table-layer transaction coordinator: `TableDatabase.BeginTransaction()`, `ITableTransaction`, and `TransactionalTable`.
- [x] Single-writer concurrency enforcement preventing concurrent write transactions or colliding autocommit mutations.
- [x] Full read-your-own-writes isolation for inserts, updates, deletes, record counts, and queries.
- [x] Atomic snapshot replacement persistence with checksum verification and atomic file moves.
- [x] Secondary index consistency: mutation events dispatched only upon successful commit; zero phantom entries on rollback.
- [x] Automatic index safe invalidation on event failure, transparently falling back to full table scans.
- [x] Real crash recovery verified via child process execution abruptly terminated prior to commit (`Environment.FailFast`).

---

## Milestone 6: Minimal SQL Parser & Execution (`Broiler.Data.Sql`) (MVP-6) - Completed

- [x] Zero-dependency SQL tokenizer and recursive-descent parser producing typed AST statements.
- [x] Schema DDL: `CREATE TABLE`, `CREATE INDEX`, `DROP INDEX`.
- [x] Data modification DML: `INSERT INTO`, `UPDATE ... SET ... WHERE`, `DELETE FROM ... WHERE`.
- [x] Query DQL: `SELECT ... FROM ... WHERE ... ORDER BY ... LIMIT ... OFFSET`.
- [x] Transaction TCL: `BEGIN`, `COMMIT`, `ROLLBACK`.
- [x] Literal support: strings with escaped quotes (`''`), hex blobs (`X'...'`), numbers, boolean, and NULL.
- [x] Compositional execution reusing table, query, index, and transaction engines.
- [x] Multi-statement script execution separated by semicolons.

---

## Milestone 7: Minimal ADO.NET Provider (`Broiler.Data.AdoNet`) (MVP-7) - Completed

- [x] Standard `System.Data.Common` provider implementation: `BroilerConnection`, `BroilerCommand`, `BroilerDataReader`, `BroilerParameter`, `BroilerParameterCollection`, `BroilerTransaction`, `BroilerFactory`.
- [x] Connection strings supporting `Data Source=:memory:`, `Data Source=path.bdb;`, and aliases (`DataSource`, `Filename`).
- [x] Typed parameter binding in SQL AST (`@name`), strictly avoiding naive string interpolation or SQL injection.
- [x] Full support for parameter types: `Int64`, `Double`, `String`, `Boolean`, `Byte[]`, and `DBNull.Value` (with numeric widening).
- [x] Command execution: `ExecuteNonQuery`, `ExecuteScalar`, and `ExecuteReader`.
- [x] Forward-only `BroilerDataReader` with typed getters (`GetInt64`, `GetDouble`, `GetString`, `GetBoolean`, `GetFieldValue<T>`, `IsDBNull`, `GetValues`).
- [x] Transaction integration: `BroilerConnection.BeginTransaction()` wrapping `ITableTransaction`, single-writer isolation, and automatic rollback on uncommitted disposal.
- [x] Comprehensive test suite covering concrete classes and polymorphic `DbConnection` / `DbCommand` usage.
- [x] Zero third-party runtime dependencies and zero native binary dependencies.

---

## Milestone 8: Integration Readiness, End-to-End Validation & SQLite Baseline (MVP-8) - Completed

- [x] Dedicated integration test suite in `tests/Broiler.Data.IntegrationTests`.
- [x] Full database lifecycle validation through standard ADO.NET interfaces (creation, DDL, parameterized DML, indexed queries, transactions, commit, rollback, reopen, and resource cleanup).
- [x] Verification of Unicode strings (Japanese, Cyrillic, emoji), binary data (blobs), and null handling.
- [x] Failure resilience testing: invalid SQL, invalid schemas, missing tables, truncated files, corrupted magic headers, checksum mismatches, lock contention, and active transaction disposal.
- [x] Corrected high-severity multi-statement script execution defect in `BroilerCommand` and added multi-result `NextResult()` support in `BroilerDataReader`.
- [x] Index-accelerated `UPDATE` and `DELETE` execution via `Query` composition in `SqlEngine`.
- [x] SQLite baseline benchmark suite in `tests/Broiler.Data.Benchmark` measuring creation, inserts, point lookups, indexed lookups, updates, deletes, reopening, file size, and allocations.
- [x] Integration readiness report published in `docs/INTEGRATION_READINESS.md`.
- [x] SQLite baseline comparison published in `docs/SQLITE_COMPARISON.md`.
- [x] Known limitations and architectural characteristics cataloged in `docs/KNOWN_LIMITATIONS.md`.

---

## Future Considerations & Beyond MVP-8

- **Broiler.Mail Pilot:** Integrate Broiler.Data as an alternative storage backend in Broiler.Mail test pipelines.
- **Formal HAIRS Audit:** Human source-code security and crash-safety audit before production deployment.
- **Micro-ORM Interoperability:** Validate standard object-mapping scenarios with lightweight tools (e.g. Dapper).
- **Primary Key Constraint Automation:** Automatic primary key index derivation in table schemas.
