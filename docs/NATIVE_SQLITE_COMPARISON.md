# Native SQLite C API vs. Microsoft.Data.Sqlite vs. Broiler.Data NativeAOT

> [!NOTE]
> **Objective & Scope:** This benchmark compares three implementations on the identical 1,000-record dataset, schema, transactions, and durability settings to separate **database-engine performance**, **Windows OS file-locking semantics**, and **managed ADO.NET / P/Invoke provider overhead**. No `Broiler.Data` engine source files were modified for this comparison. `Broiler.Data` remains **PREVIEW** pending formal human review.

---

## 1. Environment, Toolchains & Build Flags

- **Operating System:** Windows 11 (`Microsoft Windows NT 10.0.26200.0`, `x64`, NTFS)
- **Native C Compiler:** Microsoft (R) C/C++ Optimizing Compiler `Version 19.51.36263 for x64` (Visual Studio 18 Community)
  - **Compile & Link Flags:** `cl /nologo /O2 /DNDEBUG /W4 /utf-8 sqlite_bench.c e_sqlite3.lib psapi.lib /Fe:sqlite_bench.exe` (`0` warnings)
  - **Import Library:** Generated via `lib /nologo /def:e_sqlite3.def /machine:x64 /out:e_sqlite3.lib` directly from the exact `e_sqlite3.dll` shipped with `Microsoft.Data.Sqlite`.
  - **Source & Build Script:** [tests/Broiler.Data.NativeSqliteBenchmark](file:///D:/Broiler.Data/tests/Broiler.Data.NativeSqliteBenchmark) ([sqlite_bench.c](file:///D:/Broiler.Data/tests/Broiler.Data.NativeSqliteBenchmark/sqlite_bench.c), [build.ps1](file:///D:/Broiler.Data/tests/Broiler.Data.NativeSqliteBenchmark/build.ps1))
- **Managed SQLite:** `Microsoft.Data.Sqlite` (`10.0.14` / `SQLitePCLRaw.lib.e_sqlite3`) on `.NET 10.0.15` (`Release`, `x64` JIT) — [tests/Broiler.Data.Benchmark](file:///D:/Broiler.Data/tests/Broiler.Data.Benchmark/Program.cs) (`--sqlite-variants --iterations 9`)
- **Broiler.Data NativeAOT:** `.NET 10.0.15` (`Release`, `win-x64`, `-p:PublishAot=true`) — [tests/Broiler.Data.AotBenchmark](file:///D:/Broiler.Data/tests/Broiler.Data.AotBenchmark/Program.cs) (`--variant both --iterations 9`)

### SQLite Version & Compile-Time Options Parity
Both `Microsoft.Data.Sqlite` and `sqlite_bench.exe` load the **exact same `e_sqlite3.dll` binary** (`SQLite 3.53.3`, **51 compile options**, verified via `sqlite3_libversion()` / `SELECT sqlite_version()` and `PRAGMA compile_options`):

- **SQLite Version:** `3.53.3` (`COMPILER=msvc-1951`)
- **Key Compile Options:**
  - `THREADSAFE=1`, `MUTEX_W32`, `ATOMIC_INTRINSICS=0`, `SYSTEM_MALLOC`, `MALLOC_SOFT_LIMIT=1024`
  - `DEFAULT_PAGE_SIZE=4096`, `DEFAULT_CACHE_SIZE=-2000`, `DEFAULT_SYNCHRONOUS=2` (`FULL`), `DEFAULT_WAL_SYNCHRONOUS=2`, `DEFAULT_MMAP_SIZE=0`, `TEMP_STORE=1`
  - `DIRECT_OVERFLOW_READ`, `DQS=0`, `ENABLE_COLUMN_METADATA`, `ENABLE_FTS3`, `ENABLE_FTS3_PARENTHESIS`, `ENABLE_FTS4`, `ENABLE_FTS5`, `ENABLE_GEOPOLY`, `ENABLE_MATH_FUNCTIONS`, `ENABLE_PREUPDATE_HOOK`, `ENABLE_RTREE`, `ENABLE_SESSION`, `ENABLE_SNAPSHOT`, `LIKE_DOESNT_MATCH_BLOBS`
  - `MAX_ATTACHED=10`, `MAX_COLUMN=2000`, `MAX_COMPOUND_SELECT=500`, `MAX_DEFAULT_PAGE_SIZE=8192`, `MAX_EXPR_DEPTH=1000`, `MAX_LENGTH=1000000000`, `MAX_LIKE_PATTERN_LENGTH=50000`, `MAX_MMAP_SIZE=0x7fff0000`, `MAX_PAGE_COUNT=0xfffffffe`, `MAX_PAGE_SIZE=65536`, `MAX_SQL_LENGTH=1000000000`, `MAX_TRIGGER_DEPTH=1000`, `MAX_VARIABLE_NUMBER=32766`, `MAX_VDBE_OP=250000000`, `MAX_WORKER_THREADS=8`
- **Differences Between Native C and Managed SQLite:** None in the SQLite library itself (identical `e_sqlite3.dll`). The only difference is the calling layer: direct C calls (`sqlite3_open_v2`, `sqlite3_prepare_v2`, `sqlite3_bind_*`, `sqlite3_step`, `sqlite3_reset`, `sqlite3_clear_bindings`, `sqlite3_finalize`, `sqlite3_close_v2`) vs. `Microsoft.Data.Sqlite` ADO.NET wrappers + `SQLitePCLRaw` P/Invoke + UTF-8/UTF-16 string conversion.

---

## 2. Benchmark Methodology & Fairness Guarantees

- **Dataset:** 1,000 mail-like rows in `Messages(Id, FolderId, Sender, Subject, Body, IsRead, ReceivedTimestamp)` with secondary index on `Sender` (and primary key / index on `Id`).
- **Durability & Connection Lifetime:**
  - SQLite (C & Managed): `PRAGMA synchronous = FULL; PRAGMA journal_mode = DELETE;`, unpooled (`Pooling=False` in `Microsoft.Data.Sqlite`; real `sqlite3_close_v2` + `sqlite3_open_v2` in C).
  - Broiler.Data NativeAOT: Native atomic snapshot replace with SHA-256 checksum + `FileStream.Flush(flushToDisk: true)` + real `Close()` / `Open()`.
- **Iterations:** 1 warmup iteration + **9 measured iterations** per variant, reporting **median** timings.
- **Logical Result Verification (Enforced on All 3 Implementations):**
  - Point Lookups (1,000x): Reads both `Subject` and `Sender` strings and verifies non-zero total byte/char length.
  - Indexed Lookups (1,000x): Iterates all 50 matching rows per query and asserts exact `rowCount == 50,000` and `sum(Id) == 25,025,000`.
  - Reopen & Query: Closes connection, records on-disk file size, opens a fresh unpooled connection, queries `Id = 500`, and asserts `Subject == "Email Subject #500: Work update and project notes"`.
- **Statement Variants:**
  - **Variant A (Unprepared / Per-Query Statement):** Native C calls `sqlite3_prepare_v2` + `bind` + `step` + `sqlite3_finalize` on every query/mutation; Managed SQLite and Broiler.Data create, bind, execute, and dispose a new `DbCommand` on every iteration.
  - **Variant B (Reused Prepared Statement):** Native C calls `sqlite3_prepare_v2` once before each loop and reuses it via `sqlite3_bind_*` + `sqlite3_step` + `sqlite3_reset` + `sqlite3_clear_bindings`; Managed SQLite and Broiler.Data create one `DbCommand`, call `cmd.Prepare()`, and reuse it across the loop.

---

## 3. Measured Results (Release, Median of 9 Runs)

### Variant B — Reused Prepared Statements / Reused Prepared Commands

| Operation | Broiler.Data NativeAOT | Microsoft.Data.Sqlite (.NET 10 JIT) | Native SQLite C API (`e_sqlite3.dll`) | Provider Overhead (Managed - Native C) |
| :--- | ---: | ---: | ---: | ---: |
| **Create (DDL + Indexes)** | 33.093 ms | 18.367 ms | **18.107 ms** | +0.260 ms (+1.4%) |
| **Batch Insert (1,000 rows, 1 tx)** | **5.959 ms** | 9.757 ms | 8.905 ms | +0.852 ms (+9.6%) |
| **Point Lookups (1,000x, autocommit)** | **0.900 ms** | 49.135 ms | 43.728 ms | +5.407 ms (+12.4%) |
| **Indexed Lookups (1,000x50, autocommit)** | **5.560 ms** | 66.316 ms | 56.100 ms | +10.216 ms (+18.2%) |
| **Updates (1,000 rows, 1 tx)** | **6.091 ms** | 10.033 ms | 8.284 ms | +1.749 ms (+21.1%) |
| **Deletes (250 rows, 1 tx)** | **3.857 ms** | 8.049 ms | 7.654 ms | +0.395 ms (+5.2%) |
| **Reopen & Query (unpooled)** | 5.505 ms | 0.955 ms | **0.936 ms** | +0.019 ms (+2.0%) |

### Variant A — Prepare & Finalize / New Command Per Query

| Operation | Broiler.Data NativeAOT | Microsoft.Data.Sqlite (.NET 10 JIT) | Native SQLite C API (`e_sqlite3.dll`) | Provider Overhead (Managed - Native C) |
| :--- | ---: | ---: | ---: | ---: |
| **Create (DDL + Indexes)** | 33.373 ms | 18.392 ms | **18.026 ms** | +0.366 ms (+2.0%) |
| **Batch Insert (1,000 rows, 1 tx)** | **8.457 ms** | 12.788 ms | 10.764 ms | +2.024 ms (+18.8%) |
| **Point Lookups (1,000x, autocommit)** | **2.253 ms** | 57.769 ms | 50.346 ms | +7.423 ms (+14.7%) |
| **Indexed Lookups (1,000x50, autocommit)** | **7.145 ms** | 76.082 ms | 65.916 ms | +10.166 ms (+15.4%) |
| **Updates (1,000 rows, 1 tx)** | **8.834 ms** | 10.839 ms | 9.814 ms | +1.025 ms (+10.4%) |
| **Deletes (250 rows, 1 tx)** | **4.197 ms** | 8.555 ms | 7.972 ms | +0.583 ms (+7.3%) |
| **Reopen & Query (unpooled)** | 5.354 ms | 0.939 ms | **0.935 ms** | +0.004 ms (+0.4%) |

### Prepared vs. Unprepared Cost Within Each Implementation (Variant A minus Variant B)

| Operation | Broiler.Data NativeAOT (AST Parse Cost) | Microsoft.Data.Sqlite (Cmd + Prepare Cost) | Native SQLite C API (`prepare_v2` + `finalize` Cost) |
| :--- | ---: | ---: | ---: |
| Batch Insert (1,000x) | +2.498 ms | +3.031 ms | +1.859 ms |
| Point Lookups (1,000x) | +1.353 ms | +8.634 ms | +6.618 ms |
| Indexed Lookups (1,000x) | +1.585 ms | +9.766 ms | +9.816 ms |
| Updates (1,000x) | +2.743 ms | +0.806 ms | +1.530 ms |
| Deletes (250x) | +0.340 ms | +0.506 ms | +0.318 ms |

### Memory, Native Heap & On-Disk File Size

> [!IMPORTANT]
> Managed allocations (`GC.GetTotalAllocatedBytes`) are reported **only** for managed implementations and are **not** directly comparable to SQLite's native C allocator (`sqlite3_memory_highwater`). Total process `PeakWorkingSet` provides the apples-to-apples OS memory footprint across all three implementations.

| Metric | Broiler.Data NativeAOT | Microsoft.Data.Sqlite (.NET 10 JIT) | Native SQLite C API (`e_sqlite3.dll`) |
| :--- | ---: | ---: | ---: |
| **Database File Size on Disk** | **137,150 B (133.9 KB)** | 167,936 B (164.0 KB) | 167,936 B (164.0 KB) |
| **Peak Process Working Set** | 34.11 MB (both variants) | 54.86 MB | **5.10 MB** |
| **SQLite Native Heap High-Water** | N/A (pure managed) | N/A (not exposed directly) | **258,376 B (252.3 KB)** |
| **Managed Alloc — Batch Insert (A / B)** | 7.36 MB / 2.58 MB | 2.15 MB / 1.15 MB | N/A |
| **Managed Alloc — Point Lookups (A / B)** | 2.65 MB / 841.7 KB | 1.14 MB / 668.5 KB | N/A |
| **Managed Alloc — Indexed Lookups (A / B)** | 3.64 MB / 1.81 MB | 1.00 MB / 527.9 KB | N/A |
| **Managed Alloc — Updates (A / B)** | 4.28 MB / 2.41 MB | 946.6 KB / 384.6 KB | N/A |
| **Managed Alloc — Deletes (A / B)** | 840.9 KB / 469.3 KB | 188.8 KB / 68.1 KB | N/A |
| **Managed Alloc — Reopen & Query** | 538.4 KB | 1.6 KB | N/A |

---

## 4. Provider Overhead & Engine Architecture Analysis

Comparing the native C benchmark against `Microsoft.Data.Sqlite` and `Broiler.Data NativeAOT` reveals **three distinct factors** behind the measured timings:

### A. Managed Provider & P/Invoke Overhead (`Microsoft.Data.Sqlite` vs. Native C)
1. **Indexed Lookups (50,000 rows returned):** `Microsoft.Data.Sqlite` adds **`+10.22 ms` (+18.2%)** in Variant B (`66.32 ms` vs. `56.10 ms`) — ~`200 ns/row` across 50,000 `sqlite3_step` + `sqlite3_column_int64` P/Invoke boundary crossings and reader state checks.
2. **Point Lookups (1,000 rows, 2 strings each):** `Microsoft.Data.Sqlite` adds **`+5.41 ms` (+12.4%)** in Variant B (`49.14 ms` vs. `43.73 ms`) and **`+7.42 ms` (+14.7%)** in Variant A (`57.77 ms` vs. `50.35 ms`) for UTF-8 -> UTF-16 string marshaling, command/reader wrappers, and parameter binding.
3. **Transactional Writes (`Insert`, `Update`, `Delete`):** Provider overhead is small in absolute terms (**`+0.40 ms` to `+2.02 ms`**) because `PRAGMA synchronous = FULL` disk flushes dominate single-transaction commits.
4. **Reopen & Query:** Provider overhead is negligible (**`+0.019 ms`**, `0.955 ms` vs. `0.936 ms`).

### B. Why Autocommit SQLite Reads Take `43.7 ms` Even in Pure C (OS Shared-Lock Diagnostic)
A critical finding from the native C benchmark is that **autocommit Point Lookups take `43.73 ms` even in pure C (`e_sqlite3.dll`)** — meaning `Microsoft.Data.Sqlite` is **NOT** the primary reason SQLite trails Broiler.Data on standalone `SELECT` loops!

To isolate SQLite's B-tree engine speed from Windows NTFS per-statement locking (`LockFileEx` / `UnlockFileEx` + 16-byte file change-counter check), an opt-in diagnostic (`--diag-read-tx`) executed the exact same Variant B loops inside a single `BEGIN ... COMMIT` read transaction (acquiring the shared lock **once** instead of 1,000 times):

| Native SQLite C API (Variant B) | Autocommit (1,000x OS Shared Lock) | Single Read Tx (1x OS Shared Lock) | Broiler.Data NativeAOT (Variant B, Exclusive `.lock`) |
| :--- | ---: | ---: | ---: |
| **Point Lookups (1,000 queries)** | 43.728 ms | **0.302 ms** (`0.30 us/q`) | 0.900 ms (`0.90 us/q`) |
| **Indexed Lookups (1,000 x 50 rows)** | 56.100 ms | 9.971 ms | **5.560 ms** |

**Key Architectural Conclusions:**
1. **Point Lookups:** **`~43.4 ms` (99.3%)** of SQLite's `43.73 ms` autocommit latency on Windows NTFS (`journal_mode = DELETE`) is Windows shared-lock synchronization required to support **multi-process concurrent readers**. Inside a single read transaction, SQLite's C B-tree executes 1,000 point lookups in **`0.302 ms`** — **3.0x faster** than `Broiler.Data NativeAOT` (`0.900 ms`). `Broiler.Data` avoids per-statement OS locks because it holds a single exclusive `.bdb.lock` for the connection's lifetime.
2. **Indexed Lookups (50,000 rows):** Even with OS locking removed (`9.971 ms` in native C SQLite inside a single read transaction), **`Broiler.Data NativeAOT` (`5.560 ms`) is `1.79x` faster than pure C SQLite**, because Broiler.Data resolves secondary index lookups directly in process memory and streams columns directly from immutable `'REC1'` spans without B-tree page-cache probes or VDBE bytecode interpretation.
3. **Transactional Writes at 1,000 Rows:** `Broiler.Data NativeAOT` (`5.96 ms` insert, `6.09 ms` update, `3.86 ms` delete) outperforms native C SQLite (`8.91 ms`, `8.28 ms`, `7.65 ms`) at `134 KB` because a single atomic snapshot write + SHA-256 + `Flush(true)` + `File.Move` requires fewer NTFS sync barriers than SQLite's `DELETE`-mode rollback journal lifecycle. (On large databases >10 MB, SQLite's page-level updates overtake whole-file snapshot rewrites.)
4. **Memory Footprint & Instant Reopen:** Native C SQLite's **`5.10 MB` Peak Working Set** (`252 KB` heap high-water) and **`0.936 ms` unpooled reopen** clearly beat both `Broiler.Data NativeAOT` (`34.11 MB` / `5.51 ms`) and `Microsoft.Data.Sqlite` (`54.86 MB` / `0.955 ms`) because C avoids a managed GC runtime and SQLite opens pages lazily without verifying a full-file SHA-256 checksum or rebuilding secondary indexes on demand.

---

## 5. Remaining Limitations & Reproducibility

- **Reproducing All Three Benchmarks:**
  ```powershell
  # 1. Broiler.Data NativeAOT (Variant A & B, median of 9)
  dotnet publish tests\Broiler.Data.AotBenchmark\Broiler.Data.AotBenchmark.csproj -c Release -r win-x64 -p:PublishAot=true -o tests\Broiler.Data.AotBenchmark\bin\publish-aot
  .\tests\Broiler.Data.AotBenchmark\bin\publish-aot\Broiler.Data.AotBenchmark.exe --variant both --iterations 9

  # 2. Microsoft.Data.Sqlite (Variant A & B, median of 9)
  dotnet build -c Release tests\Broiler.Data.Benchmark\Broiler.Data.Benchmark.csproj
  .\tests\Broiler.Data.Benchmark\bin\Release\net10.0\Broiler.Data.Benchmark.exe --sqlite-variants --iterations 9

  # 3. Native SQLite C API (Variant A, Variant B, compile options, and read-tx diagnostic)
  .\tests\Broiler.Data.NativeSqliteBenchmark\build.ps1
  .\tests\Broiler.Data.NativeSqliteBenchmark\bin\Release\sqlite_bench.exe --compile-options --iterations 9 --diag-read-tx
  ```
- **Limitations:**
  - Benchmarks target a 1,000-row dataset (`134–164 KB` on disk) under `PRAGMA synchronous=FULL; journal_mode=DELETE`. Under `journal_mode=WAL` or on multi-hundred-megabyte databases, SQLite's read concurrency and incremental page updates behave differently from `Broiler.Data`'s single-writer exclusive-lock whole-snapshot model.
  - Native SQLite heap measurement uses `sqlite3_memory_highwater(0)` (exact SQLite allocator peak inside `e_sqlite3.dll`) paired with Win32 `PeakWorkingSetSize` for OS-level comparison; C runtime stack/stdio allocations are captured in `PeakWorkingSetSize`.
  - `Broiler.Data` remains **PREVIEW** pending formal human review.
