# Broiler.Data benchmark results

**PREVIEW.** Release runs used Windows build 26200, an AMD Ryzen 7 5800X with 16 logical processors and about 31.9 GiB RAM. Files were on the local C: temporary volume. The SDK was 10.0.404 with Roslyn 5.9.0-1.26529.119. Raw rows record exact runtime and provider settings. SQLite reported 3.53.3 in the native comparison. Device identity and device-level write counters were unavailable.

## Executed inventory

- QUICK completed 384 seven-trial matrix cases across all four storage modes at 100 and 1,000 rows under JIT and Windows x64 NativeAOT. It also measured separate-process startup for journal and SQLite DELETE. Source-generated result export ran in both compilation modes. [Manifest](benchmark-runs/matrix-quick/manifest.json) · [Per-operation CSV](benchmark-runs/matrix-quick/summary.csv)
- STANDARD completed 384 seven-trial JIT matrix cases across all four storage modes at 1,000, 10,000 and 100,000 rows. It also executed the native C and legacy managed comparison, JIT startup and the process-crash recovery cohort. [Manifest](benchmark-runs/matrix-standard/manifest.json) · [Per-operation CSV](benchmark-runs/matrix-standard/summary.csv)
- The original QUICK and STANDARD runs used an earlier fixed-body fixture. They remain as execution history. They cannot establish regressions against the variable-body fixture. [Original QUICK](benchmark-runs/phase-c1-quick/manifest.json) · [Original STANDARD](benchmark-runs/phase-c1-standard/manifest.json)
- EXTENDED and FULL were not run. No one-million-row or five-million-row results are claimed.
- A matched repeat of the QUICK journal and SQLite DELETE JIT workers reproduced all 52 query result counts and digest sets. The 20% advisory threshold flagged five latency increases. An earlier repeat from a different launch environment emitted 44 advisories and is kept as a separate observation. Neither run establishes a code regression. [Matched repeat](benchmark-runs/matrix-repro-matched/manifest.json) · [Earlier repeat](benchmark-runs/matrix-repro/manifest.json)

The existing Broiler.Data suites passed 178 unit tests and 11 integration tests after the crash fixture changes.

## STANDARD at 100,000 rows

Latency is the median of seven trials. The 1-, 10-, 100-, 1,000- and 10,000-operation write cases and smaller datasets are in the CSV. All successful queries were fully consumed and checked against the deterministic fixture.

| Storage | Full-width scan ms | Update one in explicit transaction ms | Insert 100 rows ms | Reopen ms |
|---|---:|---:|---:|---:|
| Broiler.Data C1 journal | 58.047 | 32.472 | 7.423 | 454.650 |
| Broiler.Data V1 snapshot | 64.871 | 226.609 | 65.359 | 69.636 |
| SQLite DELETE | 143.767 | 7.027 | 13.971 | 0.622 |
| SQLite WAL | 143.018 | 2.226 | 3.539 | 1.617 |

The explicit one-row update uses a predicate inside a transaction. It can scan a Broiler transactional view and allocated 55,125,360 bytes in journal mode. Its journal frame was **225 bytes**, compared with a **23,924,638-byte** V1 replacement image. Thus file traffic and query/transaction work are separate costs. A single insert appended **800,599 bytes** at 100,000 rows because the membership list is part of the batch. SQLite's file-size changes do not reveal its total bytes written.

Broiler's reopen timing includes loading an in-memory snapshot and, for the journal, replaying the workload and its untimed restoration commits. SQLite's reopen configures the connection and verifies the pragmas. Logical data verification follows those timings. Reopen is an API cost comparison, with different data loading boundaries. The 100,000-row journal reopen allocated 322,642,128 bytes. V1 allocated 51,318,448 bytes. The workers' cumulative peak working sets through reopen were about 324 MiB for C1, 423 MiB for V1, 68 MiB for SQLite DELETE and 65 MiB for SQLite WAL.

![STANDARD scaling and storage charts](benchmark-runs/matrix-standard/scaling.svg)

## JIT and NativeAOT

These QUICK results are paired by storage mode and dataset. They are illustrative rather than regression thresholds.

| Storage, 1,000 rows | Full-width scan JIT / AOT ms | Update one JIT / AOT ms | Reopen JIT / AOT ms |
|---|---:|---:|---:|
| Broiler.Data C1 journal | 2.029 / 0.573 | 1.869 / 2.416 | 3.338 / 2.508 |
| Broiler.Data V1 snapshot | 1.932 / 0.579 | 4.676 / 3.400 | 0.962 / 0.459 |
| SQLite DELETE | 2.836 / 1.805 | 5.401 / 2.965 | 0.427 / 0.361 |
| SQLite WAL | 3.000 / 1.619 | 0.742 / 0.633 | 1.504 / 1.391 |

Repeated separate-process launches measured 207.014 / 58.783 ms for Broiler journal JIT / AOT and 173.736 / 65.209 ms for SQLite DELETE. The worker's initialization and first query have separate raw measurements. For the Broiler journal they were 94.108 / 22.223 ms and 7.854 / 0.033 ms. The managed entry DLL was 180,736 bytes and the native entry image 4,758,528 bytes. These sizes exclude the runtime and companion files, so they are not deployment-size totals. [Startup raw data](benchmark-runs/matrix-quick/manifest.json)

## Application and native cohorts

The separate prepared SQLite cohort used SQLite 3.53.3 from the same package DLL. Native C used MSVC `_MSC_FULL_VER=195136263`. With DELETE/FULL, 1,000 point lookups measured 49.931 ms through native C and 56.850 ms through Microsoft.Data.Sqlite JIT. The corresponding secondary-index lookup batch measured 65.078 and 73.921 ms. Both recorded the same 167,936-byte main file. These figures compare the repository's existing small cohort. They do not measure native C performance over the full matrix. [Native raw observations](benchmark-runs/matrix-standard/native-c.jsonl) · [SQLite compile options and native log](benchmark-runs/matrix-standard/native-c.log) · [Managed reference log](benchmark-runs/matrix-standard/native-managed-reference.log)

The synthetic 1,000-message fixture measured two 500-row imports at 10.69 ms for Broiler snapshot and 16.96 ms for SQLite. Its 100 read-flag updates in one transaction were 42.63 ms versus 6.43 ms, with 93.54 MB versus 40.2 KB allocated. This fixture uses direct SQL and is separate from application cache calls. [Synthetic Mail log](benchmark-runs/matrix-quick/synthetic-mail.log)

The corrected application QUICK run completed seven measured trials for each backend. The SQLite cache defers database access until operations need it. The Broiler backend opens and provisions its store during construction. The initialization sample captures those different boundaries. [Application QUICK manifest](benchmark-runs/mail-quick/manifest.json)

| 100-message cache operation | Broiler C1 median ms | Mail SQLite median ms |
|---|---:|---:|
| Import | 22.061 | 60.953 |
| Inbox summary page | 0.198 | 2.980 |
| Folder switch | 0.181 | 2.308 |
| Retrieve cached body | 0.216 | 2.365 |
| Mark read | 2.232 | 26.893 |
| Delete | 2.317 | 26.834 |
| Sync 25 summaries | 10.042 | 12.402 |
| Recreate cache and verify page | 4.317 | 2.755 |

Both application backends completed seven measured trials at 10,000 messages across four folders. Broiler C1's import allocated **17.98 GB cumulatively** at the median, against **38.56 MB** for SQLite. The Broiler worker's peak working set through the cohort was about 79 MiB. The import path checks existing messages within a transaction, where Broiler can scan transaction-visible rows. That path deserves profiling independently of checkpointing. [Application 10,000-message manifest and raw logs](benchmark-runs/mail-standard-10000/manifest.json)

The follow-up payload study isolated the existence lookups and sampled their allocation stacks. [Payload scalability and allocation diagnosis](PAYLOAD_SCALABILITY_ANALYSIS.md)

| 10,000-message cache operation | Broiler C1 median ms | Mail SQLite median ms |
|---|---:|---:|
| Import | 13,965.191 | 603.256 |
| Inbox summary page | 1.005 | 2.451 |
| Retrieve cached body | 0.837 | 2.189 |
| Mark read | 3.123 | 24.674 |
| Recreate cache and verify page | 11.122 | 2.549 |

At **100,000 messages**, Mail SQLite completed all seven measured trials. Median import was **7.676 seconds**. The C1 worker initialized the cache but reached its **70-second deadline during its first import**. It emitted zero valid import samples at that size, so there is no C1 latency estimate or paired comparison. [Application 100,000-message manifest and raw logs](benchmark-runs/mail-standard-100000/manifest.json)

The first application attempt failed at SQLite reopen because the probe cast the SQLite cache object to `IDisposable`. The current probe disposes the cache only when it implements that interface. The initial SQLite samples are invalid for a full paired comparison. [Preserved initial QUICK attempt](benchmark-runs/matrix-quick/manifest.json) · [Preserved initial Mail STANDARD attempt](benchmark-runs/matrix-mail/manifest.json)

## Recovery

All 42 timed child-process terminations recovered an allowed commit prefix on Windows. The worker checked both affected keys and all 1,000 base keys, then verified the same state on a second reopen. At the boundary after the marker and before the flush call, either complete old or complete new state was allowed. All seven trials observed the new state, consistent with the OS retaining the complete frame across process termination. [Raw recovery samples](benchmark-runs/matrix-standard/recovery.jsonl)

| Kill boundary | New state, out of 7 | Median open ms | Median repeated open ms | Median tail bytes removed |
|---|---:|---:|---:|---:|
| Before append | 0 | 2.778 | 1.011 | 0 |
| Partial payload | 0 | 2.862 | 2.757 | 64 |
| Partial commit marker | 0 | 2.747 | 2.652 | 111 |
| Complete marker before flush | 7 | 2.809 | 0.888 | 0 |
| After flush before publication | 7 | 2.560 | 0.967 | 0 |
| After publication | 7 | 2.578 | 0.958 | 0 |

The instrumented recovery repeat measured the replay loop separately, including its final flush. Per boundary, median replay was 1.906–2.342 ms, or about 428,000–527,000 key operations per second on this two-frame-at-most fixture. Seven additional attempts rejected a complete frame with a corrupt checksum and preserved the input file. Median time to reject was 0.585 ms. The existing journal tests also reject malformed frames, foreign generations, duplicate sequence numbers and sequence gaps. [Instrumented replay and rejection samples](benchmark-runs/recovery-focused/recovery.jsonl)

## Phase C2 implications

C1 reduces logical write bytes for small payload changes. The main follow-up costs in this run were row-ID metadata growth, transactional scan allocations, and replay of retained history. Measure checkpoint pause time, storage headroom during cutover, and reopened memory before selecting a maintenance policy. A workload that measures only point updates would miss the insert/delete and replay costs. No checkpoint timing or stronger crash guarantee follows from these results.

[Methodology](BENCHMARK_METHODOLOGY.md) · [Limitations](BENCHMARK_LIMITATIONS.md)
