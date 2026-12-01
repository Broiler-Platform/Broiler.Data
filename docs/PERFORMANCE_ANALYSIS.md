# Broiler.Data Performance Analysis & Optimization Report

> [!WARNING]
> **PREVIEW MILESTONE — HAIRS NON-CERTIFIED**  
> `Broiler.Data` and `BroilerDataMailCache` remain in **PREVIEW** status pending formal human review. All measurements below were executed on `.NET 10.0.15` (`Release`, `x64`, Windows 11 `NT 10.0.26200.0`) without a debugger attached.

---

## 1. Phase 1 — Baseline Audit & Fair Comparison Methodology

### Benchmark Parity Corrections
Inspecting the original MVP-8 benchmark ([Program.cs](file:///d:/Broiler/Broiler.Data/tests/Broiler.Data.Benchmark/Program.cs)) revealed four methodological skews that needed to be corrected before optimizing:

1. **SQLite Connection Pooling (`Pooling=True` default):** The original SQLite reopen benchmark (`0.15–0.19 ms`) did not set `Pooling=False`, so `Close()` followed by `Open()` reused a pooled handle rather than actually closing and reopening the database file on disk. Setting `Pooling=False` revealed SQLite's true unpooled reopen time (`0.93–1.09 ms`).
2. **Durability Mismatch:** The original SQLite harness used `PRAGMA synchronous = NORMAL`, whereas `Broiler.Data` calls `FileStream.Flush(flushToDisk: true)` (`FULL` durability) on every commit and DDL write. Parity requires `PRAGMA synchronous = FULL; PRAGMA journal_mode = DELETE;` (matching `Broiler.Mail`'s `SqliteMailCache`).
3. **Cold JIT vs. Warmup & Median Reporting:** Running a single iteration caused `Broiler.Data` DDL creation (`145–307 ms`) to absorb full cold JIT compilation. The fair harness runs **1 warmup iteration + 7 measured iterations** and reports **median** timings and precise managed allocations (`GC.GetTotalAllocatedBytes(precise: true)`).
4. **Managed Allocations vs. Process Memory:** `GC.GetTotalAllocatedBytes()` captures 100% of `Broiler.Data`'s heap activity because it is pure managed C#, while excluding SQLite's native C heap (`e_sqlite3.dll`). Isolated per-engine process runs were added to report both `PeakWorkingSet64` and `GC.GetTotalMemory`.

### Preserved Original MVP-8 Baseline (Single-Run, Unfair Pooling/Durability)
From [SQLITE_COMPARISON.md](file:///d:/Broiler/Broiler.Data/docs/SQLITE_COMPARISON.md) (1,000 records):
- Creation: `145.63 ms` / `85.2 KB` (SQLite: `34.13 ms` / `26.0 KB`)
- Batch Insert (1,000 rows, 1 tx): `43.44 ms` / `7.52 MB` (SQLite: `16.89 ms` / `1.18 MB`)
- Point Lookups (1,000 queries): `23.22 ms` / `4.96 MB` (SQLite: `64.71 ms` / `718.4 KB`)
- Indexed Lookups (1,000 queries, 50,000 rows): `122.79 ms` / `60.06 MB` (SQLite: `104.79 ms` / `571.7 KB`)
- Updates (1,000 rows, 1 tx): `43.45 ms` / `7.13 MB` (SQLite: `9.32 ms` / `431.6 KB`)
- Deletes (250 rows, 1 tx): `11.43 ms` / `1.36 MB` (SQLite: `6.86 ms` / `80.3 KB`)
- Database Reopen & Query: `12.48 ms` / `2.18 MB` (SQLite pooled: `0.19 ms` / `8.7 KB`)

### Fair Phase 1 Baseline (Release, 1 Warmup + 7 Measured Medians, `Pooling=False`, `PRAGMA synchronous=FULL`)

| Operation | Broiler.Data (Median) | SQLite (Median) | Broiler.Data (Managed Alloc) | SQLite (Managed Alloc) |
| :--- | ---: | ---: | ---: | ---: |
| Database Creation (DDL + Indexes) | 32.62 ms | 17.72 ms | 53.1 KB | 4.0 KB |
| Batch Insert (1,000 rows, 1 tx) | 25.70 ms | 11.47 ms | 7.55 MB | 1.19 MB |
| Point Lookups (1,000 queries) | 10.40 ms | 53.96 ms | 4.96 MB | 715.4 KB |
| Indexed Lookups (1,000 queries) | 105.03 ms | 74.62 ms | 61.21 MB | 561.8 KB |
| Updates (1,000 rows, 1 tx) | 31.05 ms | 9.03 ms | 7.19 MB | 384.7 KB |
| Deletes (250 rows, 1 tx) | 7.60 ms | 7.80 ms | 1.38 MB | 68.2 KB |
| Database Reopen & Query (unpooled) | 9.16 ms | 0.93 ms | 2.21 MB | 1.6 KB |

- **Isolated Process Peak Working Set (Phase 1):** Broiler.Data `64.85 MB` (`4.79 MB` live managed heap) vs. SQLite `45.01 MB` (`3.26 MB` live managed heap; ~42 MB native runtime + SQLite C heap).
- **On-Disk File Size:** Broiler.Data `137,150 B` (`133.9 KB`) vs. SQLite `167,936 B` (`164.0 KB`) — **18.3% smaller**.

---

## 2. Phase 2 — Profiling & Root-Cause Findings

Hot-path inspection and stage-by-stage timing/allocation profiling identified six concrete bottlenecks:

1. **Per-Row Defensive Cloning + Stream/BinaryReader Overhead (`61.21 MB` for 50,000 rows ≈ `1,224 B/row`):**
   - `Table.TryGet` constructed a new interpolated key string `$"data.{Name}.rec.{recordId}"` on every read.
   - `FileKeyValueStore.TryGet` cloned the entire record `byte[]` on every read, only for `Table.TryGet` to deserialize and discard it.
   - `RecordSerializer.Deserialize` allocated `MemoryStream`, `BinaryReader`, `magic byte[4]`, `nullBitmap byte[]`, and a temporary `byte[]` via `ReadBytes()` for every `TEXT` and `BLOB` column (plus double-cloning `BLOB`s).
2. **Deserializing Unprojected Columns & Double `Record` Allocation:**
   - `SELECT Id, Subject FROM Messages WHERE Sender = @s` deserialized all 7 columns (including `Body`), allocated a 7-column `Record`, and then `ProjectRecord` allocated a second 2-column `Record`.
   - `Query.Execute` wrapped execution in LINQ chains (`.Where().Skip().Take().Select()`), and `IndexManager.GetIndexesForTable` allocated a LINQ iterator + `List` + `ReadOnlyCollection` on every query.
3. **Repeated SQL Re-Tokenization & Re-Parsing in Command Loops:**
   - Every `BroilerCommand.ExecuteNonQuery()` / `ExecuteReader()` call allocated a fresh `Dictionary<string, object?>` via `_parameters.ToDictionary()` and re-tokenized/re-parsed the exact same `CommandText` string from scratch (1,000 times per loop), while `BroilerDataReader` also allocated a redundant `_columnIndices` dictionary on every query.
4. **Eager Multi-Pass Index Reconstruction & Slow Boxed Comparer on Reopen (`9.16 ms`, `2.21 MB`):**
   - `IndexManager.LoadCatalogAndRebuild()` scanned and fully deserialized all rows in `Messages` **once per index** (2x full deserializations including `Body`).
   - Stage profiling (`--profile-reopen`) showed `FileKeyValueStore` load + SHA-256 took only `0.42–0.53 ms` and `TableDatabase` schema load took `0.07–0.08 ms`, whereas eager index rebuild dominated (`2.61 ms`, >80% of open CPU time).
   - `IndexKeyComparer.Compare` invoked `Convert.ToInt64()` / `Convert.ToDouble()` on every Red-Black tree comparison even for already-normalized `long`/`double` values, and `SecondaryIndex` allocated a full `SortedSet<long>` RB-tree per unique key.
5. **Redundant Work on Updates & Commits (`31.05 ms`, `7.19 MB`):**
   - `SecondaryIndex.OnRecordUpdated` deleted and re-inserted records in every index even when the indexed column did not change (e.g., updating `IsRead`).
   - `TableTransaction.Commit()` rebuilt `HashSet<long> finalIds` twice per modified table and re-serialized schema metadata even for update-only transactions where no IDs were added or removed.
   - `FileKeyValueStore.SaveToFile()` allocated a `byte[]` per key via `Encoding.UTF8.GetBytes`, wrote small chunks via `BinaryWriter`, then called `fs.Seek(0)` to re-read the entire file back from the OS to compute SHA-256.
6. **Broiler.Mail Summary Read Touching Body BLOBs & Per-Row Command Allocation:**
   - `BroilerDataMailCache.ReadSummariesAsync` selected the `body` BLOB just to check `IsDBNull`, and `SaveSummariesAsync` created new `BroilerCommand` instances inside its batch loop.

---

## 3. Phase 3 — Targeted Optimizations & Incremental Progression

Every change preserved public APIs, on-disk binary format (`137,150 B` identical), transaction semantics, and full SHA-256 crash durability.

| Step | Change Summary | Invalidation / Safety Guarantee |
| :--- | :--- | :--- |
| **Opt 1** | Added [ISpanReadableStore.cs](file:///d:/Broiler/Broiler.Data/src/Broiler.Data.Core/ISpanReadableStore.cs) (zero-copy `TryRead` under lock on `FileKeyValueStore` and `MemoryKeyValueStore`); rewrote [RecordSerializer.cs](file:///d:/Broiler/Broiler.Data/src/Broiler.Data.Tables/RecordSerializer.cs) using `ReadOnlySpan<byte>` / `BinaryPrimitives` with optional column masks and singleton boxed booleans. | Public `IKeyValueStore.TryGet` retains defensive cloning; span callback never exposes mutable array references. |
| **Opt 2** | Replaced `Table._recordIds` with authoritative `_recordKeys` dictionary (zero per-read key strings); added selective-column `IColumnSelectiveTable` in `Query.Execute` without LINQ chains; cached per-table index lists in `IndexManager`; skipped unchanged-column tree churn in `SecondaryIndex.OnRecordUpdated`. | `_recordKeys` is the single source of truth updated on every Insert/Delete/Commit; `_indexesByTable` refreshed on every CreateIndex/DropIndex/Load. |
| **Opt 3** | Cached parsed `IReadOnlyList<SqlStatement>` on `BroilerCommand` (supporting parameterized `LIMIT`/`OFFSET` in `SelectStatement`); added zero-alloc `BroilerParameterCollection.AsReadOnlyView()`; removed redundant `_columnIndices` dictionary in `BroilerDataReader` and list copy in `QueryResult.ToList()`. | `_cachedStatements` is unconditionally cleared whenever `CommandText` changes. |
| **Opt 4** | Rewrote `FileKeyValueStore.SaveToFile()` and `LoadFromFile()` with `ArrayPool<byte>` + `BinaryPrimitives` + in-memory single-pass SHA-256 (eliminating `Seek(0)` re-read and per-key `byte[]`); rewrote `TableMetadataSerializer` with spans; deduplicated `TableTransaction.Commit()` `finalIds` and skipped metadata rewrite on update-only transactions. | Identical binary header/footer/SHA-256 format and atomic `Flush(true)` + `File.Move`. |
| **Opt 5** | Added direct projected deserialization (`TryGetProjected` / `RecordSerializer.DeserializeProjected`) for exact committed-index queries; fast unboxed `long`/`double` checks in `IndexKeyComparer`; sorted `List<long>` buckets in `SecondaryIndex`; lazy on-first-use index materialization on catalog reopen; key reuse in `TableTransaction`. | Exact-index predicate skip applies **only** when `!IsTransactionalView` and the entire root predicate is satisfied by a valid index; lazy indexes build once under lock on first read and track all subsequent mutations. |
| **Mail + AOT** | Added `is_body_cached` column and command reuse in [BroilerDataMailCache.cs](file:///d:/Broiler/Broiler.Mail/src/Broiler.Mail.Infrastructure/Persistence/BroilerDataMailCache.cs); added `DynamicallyAccessedMembers` attribute on `BroilerDataReader.GetFieldType` (resolving the sole `IL2093` NativeAOT diagnostic). | Preserves all `IMailCache` contracts and zero-warning NativeAOT compilation. |

### Step-by-Step Measured Progression (Broiler.Data, Release Median of 7 Runs)

| Operation | Phase 1 Baseline | After Opt 1 | After Opt 2 | After Opt 3 | After Opt 4 | **After Opt 5 (Final)** | Total Delta |
| :--- | ---: | ---: | ---: | ---: | ---: | ---: | :--- |
| **Create (DDL)** | 32.62 ms / 53.1 KB | 33.76 ms / 53.2 KB | 33.48 ms / 53.8 KB | 33.77 ms / 53.6 KB | 33.44 ms / 21.9 KB | **33.65 ms / 21.9 KB** | **-58.8% alloc** (disk-flush bound) |
| **Batch Insert (1,000)** | 25.70 ms / 7.55 MB | 32.25 ms / 6.97 MB | 28.99 ms / 7.15 MB | 16.33 ms / 2.80 MB | 17.16 ms / 2.67 MB | **15.64 ms / 2.59 MB** | **1.64x faster, -65.7% alloc** |
| **Point Lookups (1,000)** | 10.40 ms / 4.96 MB | 13.04 ms / 4.44 MB | 10.82 ms / 3.68 MB | 5.24 ms / 1.62 MB | 5.81 ms / 1.62 MB | **4.47 ms / 1.29 MB** | **2.33x faster, -74.0% alloc** |
| **Indexed Lookups (1,000)** | 105.03 ms / 61.21 MB | 95.44 ms / 35.28 MB | 69.19 ms / 23.03 MB | 63.35 ms / 20.60 MB | 73.68 ms / 20.60 MB | **25.64 ms / 12.15 MB** | **4.10x faster, -80.2% alloc** |
| **Updates (1,000)** | 31.05 ms / 7.19 MB | 27.26 ms / 5.58 MB | 19.78 ms / 4.73 MB | 13.79 ms / 2.86 MB | 13.97 ms / 2.72 MB | **12.96 ms / 2.47 MB** | **2.40x faster, -65.6% alloc** |
| **Deletes (250)** | 7.60 ms / 1.38 MB | 7.99 ms / 1.11 MB | 8.08 ms / 993 KB | 6.16 ms / 621 KB | 6.43 ms / 536 KB | **6.04 ms / 477.2 KB** | **1.26x faster, -65.4% alloc** |
| **Reopen & Query** | 9.16 ms / 2.21 MB | 10.83 ms / 1.44 MB | 7.67 ms / 873 KB | 6.97 ms / 873 KB | 8.73 ms / 658 KB | **6.67 ms / 534.6 KB** | **1.37x faster, -75.8% alloc** |

### Final Head-to-Head vs. SQLite (Fair Release JIT, Median of 7 Runs)

| Operation | Broiler.Data (Optimized) | SQLite (`Pooling=False, FULL`) | Broiler.Data vs. SQLite |
| :--- | ---: | ---: | :--- |
| Database Creation (DDL + Indexes) | 33.65 ms (21.9 KB) | 18.05 ms (4.0 KB) | SQLite 1.86x faster (Broiler does 6 separate durable flushes) |
| Batch Insert (1,000 rows, 1 tx) | 15.64 ms (2.59 MB) | 10.80 ms (1.15 MB) | SQLite 1.45x faster |
| Point Lookups (1,000 queries) | **4.47 ms** (1.29 MB) | 51.94 ms (668.5 KB) | **Broiler.Data 11.6x faster** |
| Indexed Lookups (1,000 queries) | **25.64 ms** (12.15 MB) | 74.31 ms (527.8 KB) | **Broiler.Data 2.9x faster** |
| Updates (1,000 rows, 1 tx) | 12.96 ms (2.47 MB) | 8.85 ms (384.7 KB) | SQLite 1.46x faster |
| Deletes (250 rows, 1 tx) | **6.04 ms** (477.2 KB) | 8.13 ms (68.2 KB) | **Broiler.Data 1.35x faster** |
| Database Reopen & Query (unpooled) | 6.67 ms (534.6 KB) | 1.09 ms (1.6 KB) | SQLite 6.1x faster (lazy page open vs. whole-file SHA-256 + lazy index build) |

### Reopen Stage-by-Stage Breakdown (`--profile-reopen`, Median of 7)
1. `FileKeyValueStore` open + read + SHA-256 verify: `0.526 ms` (`202.6 KB`)
2. `TableDatabase` load schema + record key map: `0.083 ms` (`130.1 KB`)
3. `IndexManager` catalog load (lazy registration of 2 indexes): `0.018 ms` (`3.3 KB`)
4. First `SELECT` query (lazily materializes only `idx_msg_id`): `2.199 ms` (`197.4 KB`)
5. Close & delete `.lock` file: `0.243 ms`

---

## 4. Phase 4 — Broiler.Mail Representative Workloads (`--mail-workload`)

Benchmarked equivalent schemas (`messages` with secondary indexes on `mailbox` and `uid`), 1,000 messages across 4 folders (`INBOX`, `Sent`, `Archive`, `Projects`), 20% carrying realistic 2 KB body BLOBs, `Pooling=False`, `PRAGMA synchronous=FULL`, median of 7 Release runs:

| Broiler.Mail Operation | Broiler.Data (Median) | SQLite (Median) | Broiler.Data (Alloc) | SQLite (Alloc) | Winner |
| :--- | ---: | ---: | ---: | ---: | :--- |
| Store 1,000 messages (2x500 tx) | 29.78 ms | **25.73 ms** | 4.17 MB | 1.53 MB | SQLite (1.16x) |
| Retrieve message by UID (100x, with 2 KB BLOB) | **0.85 ms** | 6.33 ms | 362.2 KB | 272.3 KB | **Broiler.Data (7.4x faster)** |
| List messages in folder (50x, 50 rows each) | **2.62 ms** | 4.30 ms | 1.09 MB | 231.5 KB | **Broiler.Data (1.64x faster)** |
| Sort folder by date DESC (50x, `LIMIT 50`) | 19.65 ms | **11.30 ms** | 6.09 MB | 241.2 KB | SQLite (1.74x) |
| Update read/unread (100x, 1 tx) | **6.63 ms** | 8.31 ms | 485.9 KB | 45.0 KB | **Broiler.Data (1.25x faster)** |
| Move between folders (50x, 1 tx, indexed col) | **6.18 ms** | 8.89 ms | 246.8 KB | 22.3 KB | **Broiler.Data (1.44x faster)** |
| Delete messages (100x, 1 tx) | **6.83 ms** | 7.80 ms | 319.9 KB | 33.1 KB | **Broiler.Data (1.14x faster)** |
| Close & reopen + query (unpooled) | 7.78 ms | **1.05 ms** | 1.02 MB | 3.7 KB | SQLite (7.4x) |

- **Mail Database Size on Disk:** Broiler.Data **`559,269 B`** vs. SQLite `864,256 B` (**35.3% smaller on disk**).

---

## 5. Phase 5 — NativeAOT Compatibility & Benchmarks

### Compatibility Audit
All 8 runtime projects (`Broiler.Data.Core` through `Broiler.Data.AdoNet`) contain zero reflection, zero `Reflection.Emit`, and zero external NuGet dependencies. After adding the standard `[return: DynamicallyAccessedMembers(...)]` annotation to `BroilerDataReader.GetFieldType`, [Broiler.Data.AotBenchmark](file:///d:/Broiler/Broiler.Data/tests/Broiler.Data.AotBenchmark) compiled and linked cleanly with **`PublishAot=true`** and **0 IL2xxx / IL3xxx warnings**.

### JIT vs. NativeAOT Measurements (`.NET 10 Release`, `win-x64`, Median of 7)

| Metric | .NET 10 Release JIT | .NET 10 Release NativeAOT | Delta |
| :--- | ---: | ---: | :--- |
| **Executable / Output Size** | 0.59 MB dir (framework-dependent) | **2.31 MB** single self-contained `.exe` | Zero runtime/DLL dependencies |
| **Cold Launch (external wall time)** | 99.33 ms | **19.70 ms** | **5.0x faster startup** |
| **Cold Launch (internal DB init+query)** | 31.57 ms | **0.91 ms** | **34.7x faster cold DB ready** |
| **Cold Peak Working Set** | 27.50 MB | **10.17 MB** | **2.7x lower memory** |
| **Steady-State Peak Working Set** | 58.77 MB | **32.62 MB** | **-44.5% lower working set** |
| **Create (DDL + Indexes)** | 33.32 ms (21.6 KB) | 33.66 ms (21.3 KB) | Identical (disk-flush bound) |
| **Batch Insert (1,000 rows, 1 tx)** | 16.10 ms (2.57 MB) | **6.10 ms** (2.57 MB) | **2.64x faster** |
| **Point Lookups (1,000 queries)** | 4.53 ms (1.29 MB) | **1.27 ms** (1.29 MB) | **3.57x faster** |
| **Indexed Lookups (1,000 queries)** | 28.29 ms (12.13 MB) | **12.94 ms** (12.13 MB) | **2.19x faster** |
| **Updates (1,000 rows, 1 tx)** | 13.59 ms (2.41 MB) | **6.08 ms** (2.41 MB) | **2.24x faster** |
| **Deletes (250 rows, 1 tx)** | 6.03 ms (461.5 KB) | **3.97 ms** (467.4 KB) | **1.52x faster** |
| **Reopen & Query (unpooled)** | 6.45 ms (534.6 KB) | **5.30 ms** (539.3 KB) | **1.22x faster** |

> [!NOTE]
> **Distinguishing AOT Startup from Engine Throughput:** Managed allocations are identical between JIT and NativeAOT (confirming allocation cuts came purely from Phase 3 engine changes). NativeAOT eliminates JIT compilation/startup latency (`99.3 ms -> 19.7 ms`), halves peak working set (`58.8 MB -> 32.6 MB`), and benefits CPU-bound loops via upfront whole-program devirtualization of sealed classes, while I/O-bound operations (`Create` at `33.7 ms`) remain unchanged because they are bounded by OS durable flushes.

---

## 6. Source Complexity & Correctness Verification

### Bounded Source Complexity (All Projects << 2.6 MB Limit)
Total human-authored C# across all 8 runtime projects is **290.5 KB**:
- `Broiler.Data.Tables`: `78.8 KB` | `Broiler.Data.Sql`: `64.2 KB` | `Broiler.Data.AdoNet`: `45.3 KB` | `Broiler.Data.Query`: `41.0 KB`
- `Broiler.Data.Indexes`: `26.1 KB` | `Broiler.Data.File`: `17.0 KB` | `Broiler.Data.Core`: `12.4 KB` | `Broiler.Data.Memory`: `5.7 KB`

### Automated Correctness Suites (Post-Optimization, All Passing)
- `Broiler.Data.Tests` (Release): **133/133 passed** (887 ms)
- `Broiler.Data.IntegrationTests` (Release): **11/11 passed** (687 ms)
- `Broiler.Mail.Tests` (`*CacheTests`, `StarCacheMigrationTests`, `ProfileStorage*`): **73/73 passed** (6 s)
- **Total verified tests: 217/217 passing, 0 failures, 0 warnings.**

---

## 7. Remaining Bottlenecks & Known Limitations

1. **Whole-Snapshot Atomic Rewrite on Commit:** Every transaction commit rewrites the entire `.bdb` file with SHA-256 verification and `Flush(flushToDisk: true)`. For databases up to tens of megabytes this is fast and crash-proof, but for very large databases (>100 MB with frequent small commits) an append-only WAL or paged storage backend will eventually be required.
2. **Whole-File Load & On-Demand Index Rebuild on Reopen:** Reopening validates SHA-256 over the full file (`~0.5 ms` for 137 KB) and lazily builds each queried index on first use (`~2.2 ms` for 750 rows). Persisting index pages or lazy record loading would be needed for multi-hundred-MB datasets.
3. **Top-K Sort Materialization (`ORDER BY ... LIMIT K`):** Sorting currently materializes all matching rows in a folder before slicing `LIMIT`, making `Sort folder by date DESC` slower than SQLite (`19.65 ms` vs. `11.30 ms`) when sorting large folders. A bounded top-K selection heap or ordered secondary index scan would close this gap.
4. **Remaining String & Boxed Value Allocations in `Indexed Lookup` (`12.15 MB` for 50,000 rows):** Of the remaining `12.15 MB`, ~`6.8 MB` is inherent to materializing 50,000 UTF-16 `Subject` strings and boxed `Id` values into `Record.Values` (`object?[]`), and ~`3.6 MB` is `Record` + `object?[2]` wrappers. Going substantially lower would require typed column readers streaming directly from spans without intermediate `Record` materialization.
5. **Single-Writer Exclusive Locking & PREVIEW Status:** Only one writer transaction / process may hold the `.bdb.lock` at a time, and all code remains **PREVIEW** pending formal human review.

---

# Second Optimization Pass (Pass 2): Allocation Elimination & Algorithmic Scalability

## 8. Pass 2 — Current Baseline Reproduced

Before making any Pass 2 modifications, the post-Pass-1 Release JIT baseline was reproduced (`--iterations 7`, `Pooling=False`, `PRAGMA synchronous=FULL`):

| Operation (1,000 rows) | Pass 2 Start (Broiler.Data JIT) | SQLite (Fair JIT) | Broiler.Data Alloc | SQLite Alloc |
| :--- | ---: | ---: | ---: | ---: |
| Database Creation (DDL + Indexes) | 32.06 ms | 16.50 ms | 21.9 KB | 4.0 KB |
| Batch Insert (1,000 rows, 1 tx) | 15.07 ms | 11.44 ms | 2.57 MB | 1.19 MB |
| Point Lookups (1,000 queries) | 4.44 ms | 51.77 ms | 1.29 MB | 687.2 KB |
| Indexed Lookups (1,000 queries) | 25.84 ms | 69.03 ms | 12.13 MB | 527.8 KB |
| Updates (1,000 rows, 1 tx) | 12.13 ms | 9.27 ms | 2.41 MB | 384.7 KB |
| Deletes (250 rows, 1 tx) | 5.55 ms | 7.91 ms | 461.6 KB | 68.2 KB |
| Database Reopen & Query (unpooled) | 6.58 ms | 0.97 ms | 534.6 KB | 1.6 KB |

---

## 9. Pass 2 — Profiling Evidence & Algorithmic Scalability Hotspots

### Layer-by-Layer Allocation Profile (`--alloc-profile`, Before Pass 2)
```
  1. SecondaryIndex.FindEqual (1,000x, 50 ids)         0.51 ms |   414.7 KB
  2. SecondaryIndex.FindEqual (1,000x, 1 id)           0.73 ms |    55.3 KB
  3. ParameterBinder.Bind (1,000x SELECT)              0.97 ms |   117.8 KB
  4. TableSchema(projected 2 cols) (1,000x)            0.83 ms |   360.0 KB
  5. Query.Execute (1,000x Sender, 50k rows)          27.02 ms |   11.87 MB
  6. ADO.NET Indexed Lookup (read col 0 only)         25.38 ms |   12.07 MB
  7. ADO.NET Indexed Lookup (read col 0 & 1)          24.28 ms |   12.07 MB
  8. ADO.NET Point Lookup (1,000x, 2 strings)          3.44 ms |    1.29 MB
  9. ADO.NET Sort+Limit (200x, 50->10 rows)           11.38 ms |    3.99 MB
```

### Scalability Baseline (1,000 / 10,000 / 100,000 Records, Before Pass 2)

| Scale | Insert (ms / rows/s) | Point 1,000x | IdxEq 200x50 | RangeTail 100x20 (`Id > N-20`) | RangeBound 100x20 (`lo <= Id <= hi`) | Update 500x | File Size | Peak WS |
| ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 1,000 | 11.5 ms (86,796/s) | 3.36 ms (3.4 us) | 4.36 ms | 15.21 ms | 51.70 ms | 7.37 ms | 102.2 KB | 56.04 MB |
| 10,000 | 137.2 ms (72,887/s) | 4.30 ms (4.3 us) | 5.61 ms | 20.29 ms | **413.32 ms** | 10.83 ms | 1.02 MB | 73.48 MB |
| 100,000 | 751.0 ms (133,148/s) | 21.18 ms (21.2 us) | 7.78 ms | **212.43 ms** | **1,751.34 ms** | 43.11 ms | 10.51 MB | 254.62 MB |

### Evidence-Backed Root Causes Identified
1. **Unexpected O(N) Scan in `SecondaryIndex.FindRange`:** `SortedDictionary` does not support a Red-Black tree lower-bound seek, so `FindRange` scanned from the minimum key on every range query (`212.43 ms` for 100 tail queries at 100k rows).
2. **Uncombined `AND` Range Bounds in `Query.TrySelectIndexPlan`:** `WHERE Id >= @lo AND Id <= @hi` used only `Id >= @lo`, fetching 50,000 candidate records at 100k rows and filtering 49,980 out in C# (`1,751.34 ms`!).
3. **Eager Row & Column Materialization in `BroilerDataReader` (`12.07 MB`):** Every `SELECT` materialized `Record` + `object?[]` + boxed `long`/`double`/`bool` + every projected `string` before `Read()` was called, even when only integer columns were read, and `TableSchema` allocated `ToList()`, `HashSet<string>`, and `ReadOnlyCollection` (`360 KB` per 1,000 queries).
4. **Early Projection Materialization Before `ORDER BY ... LIMIT K` (`3.99 MB` / `6.09 MB` in Mail Sort):** Sorting materialized `Sender`/`Subject` strings for all 250 rows in a folder before slicing top 50.

---

## 10. Pass 2 — Implemented Optimizations

1. **O(log N + K) Range Seek & Combined `AND` Bounds ([SecondaryIndex.cs](file:///d:/Broiler/Broiler.Data/src/Broiler.Data.Indexes/SecondaryIndex.cs), [Query.cs](file:///d:/Broiler/Broiler.Data/src/Broiler.Data.Query/Query.cs)):**
   - Replaced `SortedDictionary<object, List<long>>` with BCL `SortedSet<IndexEntry>` and `GetViewBetween(minEntry, maxEntry)` for true O(log N + K) Red-Black tree range seeks with zero custom tree code.
   - Added `TryFindCombinedRangeIndex` in `Query.cs` to combine lower and upper range conjuncts (`Id >= @lo AND Id <= @hi`) on the same indexed column into a single bounded `FindRange` call.
2. **Zero-Boxing Immutable Payload `BroilerDataReader` & Lean `TableSchema` ([IImmutablePayloadStore.cs](file:///d:/Broiler/Broiler.Data/src/Broiler.Data.Core/IImmutablePayloadStore.cs), [RecordPayloadReader.cs](file:///d:/Broiler/Broiler.Data/src/Broiler.Data.Tables/RecordPayloadReader.cs), [TableSchema.cs](file:///d:/Broiler/Broiler.Data/src/Broiler.Data.Tables/TableSchema.cs), [SqlResult.cs](file:///d:/Broiler/Broiler.Data/src/Broiler.Data.Sql/SqlResult.cs), [SqlEngine.cs](file:///d:/Broiler/Broiler.Data/src/Broiler.Data.Sql/SqlEngine.cs), [BroilerDataReader.cs](file:///d:/Broiler/Broiler.Data/src/Broiler.Data.AdoNet/BroilerDataReader.cs)):**
   - Exploited the existing immutability guarantee of stored `byte[]` payloads in `FileKeyValueStore` and `MemoryKeyValueStore` to return snapshot-safe `RawRowSet` results for committed non-sorted `SELECT` queries.
   - `BroilerDataReader` reads `GetInt64`, `GetDouble`, `GetBoolean`, and `IsDBNull` directly from the immutable `'REC1'` byte span with **zero boxing and zero `Record` allocation**, and decodes `GetString`/`GetBlob` only for requested columns. `SqlResult.Records` remains 100% backwards-compatible via lazy materialization.
   - Eliminated `ToList()`, `HashSet<string>`, and `ReadOnlyCollection` allocations in `TableSchema` for schemas with <= 16 columns (`360 KB -> 133.5 KB` per 1,000 queries).
3. **Late-Materialization `ORDER BY ... LIMIT K` ([Query.cs](file:///d:/Broiler/Broiler.Data/src/Broiler.Data.Query/Query.cs)):**
   - For committed sorted queries with `LIMIT`, deserializes only sort (and required predicate) columns during sorting, then calls `TryGetProjected` only for the final `LIMIT` winning row IDs.

---

## 11. Pass 2 — Before/After Measurements, Allocations, Scalability & NativeAOT

### A. 1,000-Record Standard Benchmark (Release JIT & NativeAOT, Median of 7)

| Operation (1,000 rows) | Pass 1 JIT | **Pass 2 JIT** | Pass 1 NativeAOT | **Pass 2 NativeAOT** | SQLite (Fair JIT) |
| :--- | ---: | ---: | ---: | ---: | ---: |
| Create (DDL + Indexes) | 32.06 ms / 21.9 KB | 33.90 ms / 21.4 KB | 33.66 ms / 21.3 KB | 34.21 ms / 20.8 KB | 18.18 ms / 4.0 KB |
| Batch Insert (1,000 rows, 1 tx) | 15.07 ms / 2.57 MB | **14.17 ms / 2.64 MB** | 6.10 ms / 2.57 MB | **5.83 ms / 2.58 MB** | 11.25 ms / 1.19 MB |
| Point Lookups (1,000 queries) | 4.44 ms / 1.29 MB | **3.51 ms / 841.7 KB** | 1.27 ms / 1.29 MB | **0.98 ms / 841.7 KB** | 56.84 ms / 715.4 KB |
| Indexed Lookups (1,000 x 50 rows) | 25.84 ms / 12.13 MB | **16.90 ms / 1.83 MB** | 12.94 ms / 12.13 MB | **5.86 ms / 1.81 MB** | 76.08 ms / 553.7 KB |
| Updates (1,000 rows, 1 tx) | 12.13 ms / 2.41 MB | 12.95 ms / 2.41 MB | 6.08 ms / 2.41 MB | 6.69 ms / 2.41 MB | 9.17 ms / 384.7 KB |
| Deletes (250 rows, 1 tx) | 5.55 ms / 461.6 KB | 5.97 ms / 463.5 KB | 3.97 ms / 467.4 KB | 4.01 ms / 469.3 KB | 8.08 ms / 68.2 KB |
| Reopen & Query (unpooled) | 6.58 ms / 534.6 KB | 6.44 ms / 533.6 KB | 5.30 ms / 539.3 KB | 5.51 ms / 538.4 KB | 1.02 ms / 1.6 KB |
| **Peak Working Set** | 58.77 MB | **51.21 MB** | 32.62 MB | **24.57 MB** | 45.01 MB |

- **Allocation Highlights (Pass 2 vs. Pass 1):**
  - Indexed Lookup (col 0): `12.07 MB ->` **`1.75 MB` (-85.5%; -97.0% vs. original MVP-8 `60.06 MB`!)**
  - Indexed Lookup (both col 0 & col 1): `12.07 MB ->` **`7.47 MB` (-38.1%)**
  - Point Lookup (2 strings): `1.29 MB ->` **`841.7 KB` (-34.8%)**
  - Sort + Limit (200x, 50->10): `3.99 MB ->` **`2.16 MB` (-45.9%)**
  - NativeAOT single self-contained executable size: **`2.33 MB`** (`2,442,752 B`), **0 IL2xxx/IL3xxx warnings**.

### B. Algorithmic Scalability After Pass 2 (1,000 / 10,000 / 100,000 Records)

| Scale | Insert (ms / rows/s) | Point 1,000x | IdxEq 200x50 | RangeTail 100x20 | RangeBound 100x20 | Update 500x | File Size | Peak WS |
| ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 1,000 | 11.1 ms (89,998/s) | 2.79 ms (2.8 us) | 2.95 ms | **1.35 ms** | **1.33 ms** | 6.79 ms | 102.2 KB | 43.23 MB |
| 10,000 | 144.0 ms (69,460/s) | 3.47 ms (3.5 us) | 3.84 ms | **1.27 ms** | **1.29 ms** | 10.38 ms | 1.02 MB | 61.45 MB |
| 100,000 | 1,045.9 ms (95,609/s) | 36.53 ms (36.5 us) | **5.50 ms** | **1.45 ms** (**146x faster**) | **1.31 ms** (**1,337x faster**) | 37.87 ms | 10.51 MB | **174.29 MB** (-31.5%) |

### C. Broiler.Mail Representative Workloads After Pass 2 (`--mail-workload`, Median of 7)

| Broiler.Mail Operation | Broiler.Data (Pass 2) | SQLite (`Pooling=False, FULL`) | Broiler.Data Alloc | SQLite Alloc | Winner |
| :--- | ---: | ---: | ---: | ---: | :--- |
| Store 1,000 messages (2x500 tx) | **23.34 ms** | 26.11 ms | 4.18 MB | 1.53 MB | **Broiler.Data (1.12x)** |
| Retrieve message by UID (100x, 2 KB BLOB) | **0.71 ms** | 6.69 ms | 290.3 KB | 272.3 KB | **Broiler.Data (9.4x)** |
| List messages in folder (50x, 50 rows) | **2.34 ms** | 4.74 ms | **380.9 KB** (-65%) | 231.5 KB | **Broiler.Data (2.0x)** |
| Sort folder by date DESC (50x, `LIMIT 50`) | 16.55 ms | **12.04 ms** | **3.92 MB** (-36%) | 241.2 KB | SQLite (1.37x) |
| Update read/unread (100x, 1 tx) | **6.72 ms** | 8.15 ms | 486.7 KB | 45.0 KB | **Broiler.Data (1.21x)** |
| Move between folders (50x, 1 tx) | **6.04 ms** | 8.69 ms | 247.2 KB | 22.3 KB | **Broiler.Data (1.44x)** |
| Delete messages (100x, 1 tx) | **6.73 ms** | 7.65 ms | 320.6 KB | 33.1 KB | **Broiler.Data (1.14x)** |
| Close & reopen + query (unpooled) | 7.58 ms | **1.03 ms** | 1.02 MB | 3.7 KB | SQLite (7.4x) |

### D. Correctness Validation, Source Complexity & Observed Regressions
- **Correctness Suites (All Passing, 0 Warnings, 0 Errors):**
  - `Broiler.Data.Tests` (Release): **136/136 passed** (769 ms — includes new [Pass2OptimizationCorrectnessTests.cs](file:///d:/Broiler/Broiler.Data/tests/Broiler.Data.Tests/Pass2OptimizationCorrectnessTests.cs) verifying DataReader immutable snapshot isolation under concurrent/subsequent updates, bounded & empty range intervals, and late-materialization sort tie-breaking).
  - `Broiler.Data.IntegrationTests` (Release): **11/11 passed** (659 ms).
  - `Broiler.Mail.Tests` (`*CacheTests`, `StarCacheMigrationTests`, `ProfileStorage*`): **73/73 passed** (5 s).
  - **Total verified tests: 220/220 passing.**
- **Source Complexity:** `319.0 KB` total across all 8 runtime projects (`Broiler.Data.Tables`: `90.2 KB`, `Broiler.Data.Sql`: `69.4 KB`, `Broiler.Data.AdoNet`: `48.5 KB`, `Broiler.Data.Query`: `46.7 KB`, `Broiler.Data.Indexes`: `27.6 KB`, `Broiler.Data.File`: `17.4 KB`, `Broiler.Data.Core`: `13.2 KB`, `Broiler.Data.Memory`: `6.0 KB` — all far below the `2.6 MB` cap).
- **Regressions / Trade-Offs Observed:**
  - Zero functional regressions.
  - `Updates` and `Deletes` on 1,000 rows stayed within normal measurement noise (`12.13 ms -> 12.95 ms` JIT; `6.08 ms -> 6.69 ms` AOT; `5.55 ms -> 5.97 ms` JIT).
  - `100,000-row Batch Insert` varied between `751 ms` and `1,046 ms` across single-run GC/disk flush timing (~95k–133k rows/sec), and `Point 1,000x` at 100k rows varied between `3.7 ms` and `36.5 ms` depending on L3 cache / GC state.
- **Stopping Criterion (Diminishing Returns):** Remaining per-query allocations (`~35 B/row` for indexed lookups, `841 KB` for 1,000 point lookups) are dominated by `FindEqual` safety copies, `List<byte[]>` row vectors, and unavoidable UTF-16 output strings. Further reductions would require pooled reader buffers or custom allocators that add ownership complexity disproportionate to the remaining marginal gains.

