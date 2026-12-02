# Broiler.Data final PREVIEW benchmark report

The campaign measures the implementation after C1, P0–P2 and C2. Broiler.Data remains **PREVIEW** pending human review. [Methodology](FINAL_BENCHMARK_METHODOLOGY.md) · [Coverage and limits](FINAL_BENCHMARK_COVERAGE.md) · [Final manifest](benchmark-runs/final-20261202T180900669Z/final-manifest.json)

## Executive summary

The campaign completed 30 of 31 run groups within their limits. FULL produced six verified million-row results and two bounded V1 snapshot cutoffs. The sequential run groups took 44.92 minutes, excluding build, validation and reporting.

The strongest measured results were:

1. An unchanged indexed transaction miss at 100,000 rows allocated 152 bytes in the final build and examined zero records. The matched C1 baseline allocated 12.57 MB and considered all 100,000 rows. This was the largest verified relative allocation improvement.
2. A one-row update at 100,000 rows took 1.08 ms with journal persistence and 96.45 ms with V1 in the matched JIT matrix. The journal appended 225 bytes, while V1 replaced a 23.92 MB image.
3. SCH2 kept a 100,000-row typed insert at 182 appended bytes, down from 800,194 in the matched pre-P1 fixture. A typed delete appended 119 bytes.
4. On a million small records, checkpointing replaced 78.00 MB of journal suffix with an empty suffix. Replay fell from 362.24 ms to 0.32 ms and total reopen fell from 363.09 ms to 288.13 ms. The candidate itself was 77.85 MB.
5. The production Mail cache fixture imported 100,000 summaries in a 4.08 s journal median and a 4.62 s SQLite median across seven trials per backend. The checkpoint-enabled cache separately preserved the complete persisted-state checksum across all 14 tested interruptions.

The main remaining weaknesses are:

1. Membership-changing commits still allocate about 6 MB for a single insert or delete at 100,000 rows despite their small disk deltas.
2. The engine loads the live image at open, and retained journal history adds replay. At 100,000 rows the journal matrix reopened in 284.40 ms after its write phases. The SQLite connection-open boundary loads less data.
3. Large rows still incur full-row updates and full-frame allocation. Staging and committing a 5 MiB BLOB allocated about 15.73 MB in total.
4. Checkpointing pauses writers and needs one additional image on disk. The million-row small fixture had a 634 ms median writer wait and a 737 ms observed maximum in three trials.
5. Import latency alone understates Mail resource costs. The 100,000-summary journal fixture allocated 3.15 GB cumulatively and its median peak working set during import reached 208 MB. Concurrency, disk exhaustion, OS-crash and power-loss behavior remain outside the verified contract.

The largest repeatable proportional allocation regression found in the matched typed-query history was the post-P2 committed index miss, from 80 to 112 bytes. It is an absolute 32-byte increase across every tested size. The campaign did not establish a causal historical latency regression. Selective seeks stayed inexpensive across the size ladder, while scan allocation, membership preparation and persistence remained sensitive to table or payload size. These results support serial local-cache evaluation in Broiler.Mail with controlled maintenance windows. Production readiness still requires human review, representative deployments and target-system fault evidence.

## Environment and source inventory

The campaign ran on Windows x64 build 26200, an AMD Ryzen 7 5800X with 16 logical processors and 34,276,364,288 bytes installed RAM. Release used .NET SDK 10.0.404 and .NET runtime 10.0.15. Windows x64 NativeAOT used the installed Visual Studio Community 2026 toolchain, installation version 18.11.12402.416. The managed matrix used an explicit working directory on D:. Specialized and legacy workers used the local temp directories recorded in their command manifests. The first observed startup used uncontrolled OS caches, and subsequent launches retained that uncontrolled cache state. [Preflight environment and source fingerprints](benchmark-runs/final-20261202T180900669Z/baseline.json) · [SQLite build and compile options](benchmark-runs/final-20261202T180900669Z/build-environment.json)

| Source | Git HEAD | Production SHA-256 prefix |
|---|---|---|
| Broiler.Data | `c580681ca44793f8b8cf1fbddb7a4e12c5ec167d` | `833e884d334e` |
| Broiler.Mail | `22650e0ab0e137be6a177dcbb48acdf113e7699f` | `d45f89b51145` |

Broiler.Data was clean at preflight. The workspace root and Mail checkout had pre-existing working-tree changes. The manifest records their status and the hashes of the actual source and executables used. [Preflight manifest](benchmark-runs/final-20261202T180900669Z/baseline.json)

| Broiler.Data source scope | Files | Bytes | KiB |
|---|---:|---:|---:|
| Production C# under `src` | 57 | 372,112 | 363.39 |
| Managed and NativeAOT C# benchmark projects | 11 | 165,217 | 161.34 |
| Benchmarks including native C and the C# trace summarizer | 13 | 196,160 | 191.56 |
| Unit, integration and crash-worker C# | 20 | 242,186 | 236.51 |

Counts sum file byte lengths, including line endings, and exclude generated-file suffixes, build directories, packages, dependencies, temporary files, and historical results. The owner figures match the managed-source scope when expressed in KiB. Native C adds 28,023 bytes and the trace summarizer adds 2,920 bytes. Python/PowerShell orchestration and the sibling Mail probe are separate from these sizes.

## Correctness validation

| Gate | Passed | Failed | Skipped |
|---|---:|---:|---:|
| Data Release unit suite | 238 | 0 | 0 |
| Data Release integration suite | 11 | 0 | 0 |
| Focused Broiler.Mail cache suite | 13 | 0 | 0 |
| Win-x64 NativeAOT smoke scenarios | 3 | 0 | 0 |

Unit coverage includes process termination and corrupt frames, snapshot compatibility, SCH1/SCH2 migration, observer exceptions, checkpoint boundary faults, repeated rotation, and the first append after cutover. NativeAOT smoke covered checkpoint, a separate in-memory cold launch, and journal reopen and query. The full managed matrix was also published for NativeAOT. Other Mail suites were outside the focused cache gate. [Validation logs](benchmark-runs/final-20261202T180900669Z/validation/)

## Core operations and SQLite comparison

These are seven-trial STANDARD medians in milliseconds at 100,000 rows. Queries include complete result consumption. The range returns a fixed fraction of the table, so its work increases with size. Ordered and paginated cases use the same schema, predicates and validated order across engines.

| JIT operation | Broiler journal | Broiler V1 snapshot | Microsoft.Data.Sqlite DELETE | Microsoft.Data.Sqlite WAL |
|---|---:|---:|---:|---:|
| Prepared logical-ID lookup | 0.0007 | 0.0006 | 0.13 | 0.0037 |
| New-command logical-ID lookup | 0.0019 | 0.0021 | 0.14 | 0.0073 |
| Indexed range | 0.78 | 0.81 | 12.22 | 12.20 |
| Projected scan | 33.36 | 33.50 | 48.76 | 49.09 |
| Full-width scan | 56.19 | 56.55 | 124.45 | 123.60 |
| ORDER BY date | 84.00 | 83.16 | 64.81 | 64.01 |
| ORDER BY with LIMIT | 60.31 | 58.97 | 15.80 | 15.61 |
| ORDER BY with LIMIT and OFFSET | 63.93 | 55.78 | 16.20 | 15.80 |
| Connection reopen | 284.40 | 66.75 | 0.41 | 1.46 |

The prepared Broiler lookup allocated 888 bytes at all three STANDARD sizes. Its very short timings varied with warmup and runtime behavior. The full-width journal scan allocated 0.43 MB at 1,000 rows, 4.54 MB at 10,000, and 44.34 MB at 100,000. Measured scan medians at those sizes were 1.91, 17.99 and 56.19 ms. SQLite native COUNT is a separate operation with no Broiler counterpart. SQLite's much shorter connection open does less work at that boundary, since Broiler loads the stored dictionary and table catalog. [Raw STANDARD matrix](benchmark-runs/final-20261202T180900669Z/standard/manifest.json) · [Scaling chart](benchmark-runs/final-20261202T180900669Z/figures/core-scaling.svg)

The JIT journal FULL worker completed verification at one million rows. Its prepared lookup still allocated 888 bytes. The full-width scan took 612.84 ms and allocated 435.02 MB at the median. One-row insert allocated 63.82 MB and took 24.28 ms. Reopen after the full write sequence took 1.15 s at the median. The single setup observation allocated 6.06 GB cumulatively. Process peak working set through reopen was 2.19 GB. This matrix uses wider records and more retained history than the small-record checkpoint probe. [FULL JIT journal samples](benchmark-runs/final-20261202T180900669Z/full/JIT-journal.jsonl)

| Verified FULL worker, 1 million rows | Prepared ID ms | Full scan ms | Single insert ms | Connection reopen ms | Peak working set GB |
|---|---:|---:|---:|---:|---:|
| AOT · journal | 0.0009 | 833.51 | 43.94 | 1226.69 | 2.09 |
| AOT · sqlite-delete | 0.13 | 1632.38 | 4.11 | 0.39 | 0.06 |
| AOT · sqlite-wal | 0.0044 | 1710.08 | 1.18 | 1.51 | 0.06 |
| JIT · journal | 0.0006 | 612.84 | 24.28 | 1149.98 | 2.19 |
| JIT · sqlite-delete | 0.13 | 1265.65 | 4.13 | 0.37 | 0.08 |
| JIT · sqlite-wal | 0.0036 | 1308.14 | 1.17 | 1.67 | 0.08 |

Both V1 snapshot workers reached their deadline during the million-row dataset. They passed through 100,000 rows. Their unfinished million-row measurements stay in the raw files. [FULL worker outcomes](benchmark-runs/final-20261202T180900669Z/full/manifest.json) · [100-to-million journal chart](benchmark-runs/final-20261202T180900669Z/figures/journal-size-ladder.svg)

The native C fixture used SQLite 3.53.3 from the same package as Microsoft.Data.Sqlite, a 1,000-row file, DELETE journal mode and FULL synchronization. In prepared Variant B, the 1,000 point lookups took 163.97 ms in native C and 170.69 ms in the managed reference. The 1,000-row batch inserts took 8.53 and 9.37 ms. Native Variant A, which prepares and finalizes each query, took 178.12 ms for the 1,000 point lookups. Native C Variant B reported a 258,640-byte SQLite heap high-water and about 5.93 MB peak process working set. That native accounting is specific to the C fixture. The different lifetime and result boundaries keep these values separate from the managed matrix. [Native C Variant B](benchmark-runs/final-20261202T180900669Z/standard/native-c.jsonl) · [Native C Variant A](benchmark-runs/final-20261202T180900669Z/native-c-variant-a.jsonl) · [Managed reference log](benchmark-runs/final-20261202T180900669Z/standard/native-managed-reference.log)

## Transactions and persistence

STANDARD Broiler journal JIT, 100,000 rows, seven measured trials per case. The P95 is the observed maximum. The inner commit column measures only explicit commit or rollback. For autocommit and mixed operations, the implicit commit is part of total time. The rollback workload includes an unindexed validation query inside the timed interval, which accounts for much more work than the rollback itself.

| Operation | Median ms | P95 ms | Commit or rollback ms | Median allocated B | Median journal growth B |
|---|---:|---:|---:|---:|---:|
| insert 1 | 3.53 | 3.85 | 3.51 | 6,023,768 | 587 |
| insert 100 | 3.64 | 10.91 | 3.54 | 6,279,976 | 23,627 |
| insert 10000 | 48.23 | 102.51 | 24.42 | 36,863,040 | 2,323,932 |
| update 1 | 1.08 | 1.35 | 1.06 | 6,488 | 225 |
| delete 1 | 3.26 | 3.45 | 3.25 | 6,020,112 | 115 |
| rollback | 28.38 | 73.42 | 0.0035 | 20,580,624 | 0 |
| empty transaction | 0.0057 | 0.0067 | 0.0027 | 800 | 0 |
| autocommit update | 1.03 | 1.05 | 0.0000 | 5,848 | 226 |
| mixed read write | 1.01 | 1.05 | 0.0000 | 8,112 | 226 |

The 100-row journal batch achieved about 27,450 rows/s at its median serialized latency. A one-row V1 update took 96.45 ms and rewrote an image of 23.92 MB, even though its net file growth was zero. The same journal operation took 1.08 ms and appended 225 bytes. The one-row journal insert and delete still allocated about 6 MB apiece, showing the difference between persisted delta size and in-memory membership preparation. [Matrix samples and statistics](benchmark-runs/final-20261202T180900669Z/statistics.csv)

## JIT and NativeAOT

The same Broiler journal STANDARD worker at 100,000 rows gave these medians across seven samples.

| Operation | JIT ms | NativeAOT ms |
|---|---:|---:|
| Prepared logical-ID lookup | 0.0007 | 0.0007 |
| Full-width scan | 56.19 | 79.35 |
| Insert 100 rows | 3.64 | 5.26 |
| Connection reopen | 284.40 | 313.45 |

In the repeated-process journal startup fixture, median elapsed process time was 200.45 ms in JIT and 56.90 ms in NativeAOT. That includes process launch and teardown. At steady state here, NativeAOT did not consistently improve the timed operations. The two runtimes used the same deterministic workload and verified result values. The probe does not establish a general compilation-mode ordering. [Runtime and provider chart](benchmark-runs/final-20261202T180900669Z/figures/runtime-and-providers.svg)

## Transaction visibility and payload

The typed query probe used the committed view and the same deterministic table under a transaction. These are medians of seven observations. Candidate counts come from the verified plan and the fixture's known cardinalities. They exclude index-tree comparisons.

| Committed rows | Transaction probe | Median ms | Allocated B | Candidate rows |
|---:|---|---:|---:|---:|
| 100 | transaction miss | 0.0014 | 152 | 0 |
| 100 | staged update hit | 0.0031 | 664 | 2 |
| 1,000 | transaction miss | 0.0017 | 152 | 0 |
| 1,000 | staged update hit | 0.0031 | 664 | 2 |
| 10,000 | transaction miss | 0.0021 | 152 | 0 |
| 10,000 | staged update hit | 0.0034 | 664 | 2 |
| 100,000 | transaction miss | 0.0023 | 152 | 0 |
| 100,000 | staged update hit | 0.0044 | 664 | 2 |

At 100,000 rows, the out-of-transaction miss allocated 112 bytes and the unchanged transaction miss allocated 152. A small typed insert appended 182 bytes and a delete appended 119. Both still allocated about 6.02 MB during commit. The typed results and the SQL matrix use different row payload sizes. [Raw P0/P1 control](benchmark-runs/final-20261202T180900669Z/optimization/queries-membership.jsonl)

The first payload table uses three independent journal workers and one indexed row per size, with fixture allocations excluded. The digest check verifies reopened values. The cross-provider confirmation below ran each admitted case once in each of seven fresh workers.

| Body B | Stage ms | Stage allocated B | Commit ms | Commit allocated B | Appended B | Reopen with replay ms |
|---:|---:|---:|---:|---:|---:|---:|
| 1,024 | 0.03 | 5,840 | 2.12 | 2,528 | 1,242 | 1.40 |
| 10,240 | 0.04 | 24,272 | 2.07 | 11,744 | 10,458 | 2.63 |
| 102,400 | 0.09 | 208,592 | 2.25 | 103,904 | 102,618 | 2.86 |
| 1,048,576 | 0.39 | 2,100,944 | 4.50 | 1,050,080 | 1,048,794 | 3.41 |
| 5,242,880 | 1.09 | 10,489,552 | 11.80 | 5,244,384 | 5,243,098 | 6.40 |

The 5 MiB body case allocated 10.49 MB during staging and another 5.24 MB during commit. This is cumulative managed allocation for those phases. The remaining large buffers include a protected input copy, a serialized row and the journal frame. An existing row still serializes its full payload on update. Later fixture operations can influence the process working-set high-water and measured LOH residency. [Payload manifest](benchmark-runs/final-20261202T180900669Z/payload/manifest.json) · [Payload samples, statistics and provenance](benchmark-runs/final-20261202T180900669Z/statistics.csv)

For a single 1 MiB indexed BLOB, the seven-process confirmation measured the following medians. SQLite's stage allocation records the managed provider alone and excludes the SQLite native heap. Commit and reopen reflect different persistence and loading paths.

| Backend | Stage allocated B | Commit ms ± MAD | Reopen ms ± MAD |
|---|---:|---:|---:|
| Broiler journal | 2,100,944 | 4.64 ± 0.07 | 3.57 ± 0.04 |
| Broiler snapshot | 2,100,944 | 6.06 ± 0.07 | 1.63 ± 0.07 |
| SQLite DELETE | 1,224 | 9.85 ± 0.24 | 0.80 ± 0.01 |
| SQLite WAL | 1,224 | 6.27 ± 0.24 | 1.67 ± 0.05 |

In the three checkpoint-family Mail workers, marking a message with a 1 MiB HTML body as read took a median 5.15 ms, allocated 5,253,232 managed bytes and appended 1,049,133 bytes. This is a timed update of a flag on an existing row. Its journal delta confirms the unchanged body is still rewritten. [Raw body-update trials](benchmark-runs/final-20261202T180900669Z/checkpoint/manifest.json)

## Checkpoint and recovery

Each checkpoint result below summarizes three measured trials of the same state on both sides of maintenance, after 128 multi-operation commits plus seeding. The candidate includes its container header. Temporary bytes and journal bytes are logical lengths. The full statistical export separates live snapshot size, maximum simultaneous disk footprint, allocated bytes, sampled managed heap, peak working set and actual writer wait.

| Rows | Shape | Journal bytes before → after | Checkpoint ms | Writer wait ms | Max wait ms | Candidate B | Reopen ms before → after | Replay ms before → after |
|---:|---|---:|---:|---:|---:|---:|---:|---:|
| 1,000 | blob | 9,533,580 → 0 | 7.92 | 7.91 | 8.34 | 1,084,500 | 11.39 → 3.41 | 10.35 → 1.87 |
| 1,000 | mixed | 226,932 → 0 | 4.97 | 4.96 | 53.98 | 84,948 | 4.12 → 2.72 | 3.15 → 1.80 |
| 1,000 | small | 96,372 → 0 | 4.51 | 4.50 | 5.22 | 35,988 | 3.17 → 2.86 | 2.10 → 1.93 |
| 10,000 | blob | 12,315,524 → 0 | 16.08 | 16.08 | 20.06 | 3,865,652 | 16.75 → 5.73 | 15.51 → 1.91 |
| 10,000 | mixed | 2,070,572 → 0 | 12.26 | 12.26 | 13.54 | 1,927,796 | 10.46 → 4.16 | 9.50 → 1.89 |
| 10,000 | small | 781,292 → 0 | 8.26 | 8.26 | 8.82 | 720,116 | 9.90 → 3.76 | 8.53 → 1.91 |
| 100,000 | blob | 42,320,836 → 0 | 102.88 | 102.87 | 115.41 | 33,863,044 | 60.45 → 50.05 | 59.47 → 2.04 |
| 100,000 | mixed | 20,481,580 → 0 | 83.76 | 83.75 | 185.41 | 20,330,884 | 56.46 → 43.31 | 55.35 → 1.99 |
| 100,000 | small | 7,719,340 → 0 | 41.87 | 41.86 | 44.95 | 7,650,244 | 35.60 → 16.59 | 34.40 → 2.00 |
| 1,000,000 | small | 77,998,668 → 0 | 634.03 | 634.03 | 737.26 | 77,850,372 | 363.09 → 288.13 | 362.24 → 0.32 |

The small million-row fixture reached 155.85 MB combined disk length, 485.69 MB median peak process working set, and 68,456 bytes allocated in the synchronous checkpoint measurement. Reopen still loads the live image after replay work is removed. Repeated checkpoint cycles, including three generations and thousands of updates, passed correctness checks. Timing uses one checkpoint per matrix fixture, so there is no measured repeated-cycle throughput. [Checkpoint samples](benchmark-runs/final-20261202T180900669Z/checkpoint/manifest.json) · [Checkpoint and recovery chart](benchmark-runs/final-20261202T180900669Z/figures/checkpoint-and-recovery.svg)

The journal process-kill control has 1,000 seeded keys and a later two-key transaction. Sequence 1 denotes the verified base commit. Sequence 2 includes the test transaction. The parser enforces consecutiveness and validates generation-bound frame hashes. The table gives median milliseconds. A fully written frame observed before its flush was recovered on all seven trials here. The protocol allows either valid outcome at that boundary.

| Boundary | Trials | Store reopen ms | Replay ms | Repeat open ms | Recovered sequence |
|---|---:|---:|---:|---:|---|
| BeforeAppend | 7 | 1.12 | 0.72 | 0.68 | 7 at 1, 0 at 2 |
| PartialPayloadWritten | 7 | 1.64 | 1.28 | 4.89 | 7 at 1, 0 at 2 |
| PartialCommitMarkerWritten | 7 | 1.62 | 1.30 | 5.39 | 7 at 1, 0 at 2 |
| BeforeFlush | 7 | 1.53 | 1.20 | 0.57 | 0 at 1, 7 at 2 |
| BeforePublish | 7 | 0.57 | 0.23 | 0.61 | 0 at 1, 7 at 2 |
| AfterPublication | 7 | 0.56 | 0.21 | 0.55 | 0 at 1, 7 at 2 |
| InvalidChecksum | 7 | 0.40 | — | — | Rejected |

Repeated openings verified the same records. The corrupt-frame control failed open and preserved the input file. Checkpoint process kills validate the committed digest and selected generation before and after the pathname switch in unit tests and the Mail adapter. The harness has no isolated checkpoint-crash recovery latency for each boundary. [Journal recovery samples](benchmark-runs/final-20261202T180900669Z/standard/recovery.jsonl)

## Broiler.Mail application workloads

The real cache adapter imported all four sizes across four folders in batches of 500, using fresh fixture databases, one warmup, and seven measured trials for each backend. Import timing includes constructing each batch's summary objects. The table gives median ± MAD in milliseconds and median cumulative managed allocation. The latter omits SQLite native memory.

| Summaries | Journal import ms | SQLite import ms | Journal managed B | SQLite managed B |
|---:|---:|---:|---:|---:|
| 100 | 7.90 ± 0.28 | 34.48 ± 0.78 | 663,392 | 461,592 |
| 1,000 | 156.47 ± 3.87 | 73.30 ± 0.76 | 15,017,544 | 3,997,640 |
| 10,000 | 353.76 ± 5.51 | 402.69 ± 5.90 | 258,030,384 | 38,553,696 |
| 100,000 | 4081.36 ± 76.07 | 4618.43 ± 49.85 | 3,147,782,416 | 385,300,944 |

At 100,000 summaries, the journal allocated 3.15 GB cumulatively during import, with a 208.08 MB median process high-water mark by the end of import. SQLite managed counters were 385.30 MB and its median process high-water was 67.51 MB. These are separate metrics. The common page fixture checks the UID and content after import, delete, sync and reopen.

| 10,000-summary fixture | Journal ms | SQLite ms |
|---|---:|---:|
| inbox page | 0.80 ± 0.09 | 1.47 ± 0.13 |
| switch folder | 0.76 ± 0.03 | 1.31 ± 0.06 |
| save body | 1.18 ± 0.04 | 5.84 ± 0.08 |
| retrieve body | 0.70 ± 0.03 | 1.46 ± 0.08 |
| mark read | 1.81 ± 0.10 | 17.91 ± 0.37 |
| delete | 2.06 ± 0.18 | 18.62 ± 0.66 |
| sync 25 | 1.44 ± 0.05 | 6.46 ± 0.23 |
| reopen page | 12.88 ± 1.14 | 1.51 ± 0.07 |

The checkpoint-enabled Mail probe verifies read and unread transitions, folder and UID scopes, body content and complete persisted state across 14 child-process interruptions. These runs differ from the main application fixture in their timed setup, work directory and process lifetime. The table compares its own matched before/after state and reports the actual trial count. [Application matrix](benchmark-runs/final-20261202T180900669Z/mail/manifest.json) · [Checkpoint Mail samples](benchmark-runs/final-20261202T180900669Z/checkpoint/manifest.json)

| Workload | Trials | Checkpoint ms | Reopen and verify ms before → after | Total file B before → after |
|---|---:|---:|---:|---:|
| 10,000 summaries | 3 | 20.17 | 31.23 → 30.38 | 1,835,416 → 1,822,398 |
| 100,000 summaries | 1 | 78.50 | 231.35 → 161.70 | 18,527,212 → 18,413,365 |
| 4 messages × 1 MiB | 3 | 13.01 | 9.12 → 6.30 | 9,446,808 → 3,148,489 |

The journal is practical for **PREVIEW evaluation of a serial local Mail cache**, where cyclic maintenance and recovery can be controlled. Import latency was competitive in the tested application fixture. Memory pressure, reopen and folder-page costs still matter at larger sizes. The workload provides no network, UI or production deployment evidence. [Mail adapter](../../Broiler.Mail/src/Broiler.Mail.Infrastructure/Persistence/BroilerDataMailCache.cs)

## Historical performance evolution

The typed query and membership measurements below use matching fixtures and seven samples. They are directly comparable at the operation boundary. The 10,000-summary historical allocation column uses the separate optimization/checkpoint family, with three process trials per release. Coverage depends on the worker recorded in each archive. [Optimization phase archives](SCALABILITY_OPTIMIZATION_SUMMARY.md) · [C2 archive](C2_COMPLETION_REPORT.md)

| Phase | 100,000-row transaction miss allocated B | 100,000-row typed insert appended B | 10,000-summary import managed B |
|---|---:|---:|---:|
| Post-C1 before P0 | 12,573,088 | 800,194 | 17,981,975,152 |
| Post-P0 | 120 | 800,194 | 261,736,240 |
| Post-P1 | 120 | 182 | 259,173,480 |
| Post-P2 | 152 | 182 | 258,496,664 |
| Pre-C2 control | 152 | 182 | 258,495,456 |
| Post-C2 archive | — | — | 258,498,120 |
| Final campaign | 152 | 182 | 258,495,368 |

- **Pre-C1, not comparable for a regression claim.** The older MVP provider report used SQLite `synchronous=NORMAL`, different runtime conditions and older fixtures. Its timings remain historical. The current matrix's V1-vs-journal rows provide the controlled persistence comparison. [Pre-C1 report](SQLITE_COMPARISON.md)
- **Post-C1, partially comparable.** The STANDARD archive uses the same named operations and seed, but omits an immutable benchmark source digest. Its large journal grew differently because it rewrote SCH1 membership lists. The matching typed P0 baseline above provides a stronger reference for the historical query change. [C1 matrix archive](benchmark-runs/phase-c1-standard/manifest.json)
- **P0, directly comparable.** At 100,000 committed rows, an unchanged indexed transaction miss stopped reading all 100,000 candidates. The final fixture allocates 152 bytes versus 12,573,088 bytes on the C1 baseline. This is the largest verified proportional improvement in the matched allocation series. [P0 results](OPTIMIZATION_P0_RESULTS.md)
- **P1, directly comparable.** The 100,000-row typed insert fell from 800,194 appended bytes to 182. The disk delta no longer includes a full ID list. The most pronounced adverse historical timing difference among the matched typed steps with disjoint samples was the 100-row P0-to-P1 delete, 1.67 to 2.01 ms. Session-level flush variation limits causal attribution. [P1 results](OPTIMIZATION_P1_RESULTS.md)
- **P2, directly comparable.** A 5 MiB BLOB saved roughly one serialized row copy during staging. The largest repeatable proportional allocation regression in the matched typed-query history was the committed miss at all four sizes, from 80 to 112 bytes (40%, 32 bytes absolute). It persists in the final run. The unchanged transaction miss increased from 120 to 152 bytes. These are deterministic allocation differences, with no established corresponding latency regression. [P2 results](OPTIMIZATION_P2_RESULTS.md)
- **C2, directly comparable for matched fixtures.** The C2 archive and the final campaign have identical production source digests. Their checkpoint timings still vary across sessions. At one million small rows the earlier maximum writer wait was 1.33 s, while the final campaign observed 0.74 s. The measured replay and disk reductions should be interpreted alongside this repeatability control. [Prior C2 matrix](benchmark-runs/c2-verified/manifest.json)

## Source-based scalability

The tree-backed secondary index has logarithmic seeks. A committed equality or range also pays for candidates returned by the index and materialized from the table. Transactional queries merge the selected committed candidates with current staged mutations and recheck values. Selective, unchanged-transaction misses avoid enumerating the committed table. Large staged batches can still cost work proportional to the staged set on each lookup. Repeated staged checks within a growing batch can form a quadratic sum in batch size. The observed point-lookup timings alone cannot distinguish constant-time from logarithmic work.

Filtered scans have work proportional to rows examined and columns decoded. An unrestricted ordering that sorts all matches adds comparison-sort work. The bounded projection paths can defer final column materialization, while OFFSET and broad result sets still incur input-side work. Individually cheap point queries and linear scans therefore represent different scaling families. [Query execution](../src/Broiler.Data.Query/Query.cs) · [Secondary index](../src/Broiler.Data.Indexes/SecondaryIndex.cs)

Journal append work depends on frame payload. SCH2 removes proportional on-disk ID-list writes for ordinary membership changes. The in-memory membership commit still prepares a full replacement map when IDs change. One-at-a-time inserts into a growing table can form a quadratic total in that work. Snapshot replacement requires writing the complete image. Checkpoint streams the live key/value state and verifies it before rotating the journal. Exclusive writer pause scales with image size and I/O, and open still reads the live base. [Transaction staging](../src/Broiler.Data.Tables/TableTransaction.cs) · [Checkpoint architecture](CHECKPOINT_ARCHITECTURE.md)

## Compatibility, durability and production readiness

Snapshot V1 and C1 journals are readable. The C2 checkpointed container requires a C2-aware reader. SCH1 and SCH2 are preserved. C2 maintenance is explicit, and the caller chooses when to pay for the pause and the temporary full image. The process-kill protocol supports the tested local Windows filesystem model. OS-crash and power-loss durability, behavior under physical disk exhaustion, cross-filesystem replacement semantics, and operational evidence from live deployments remain unverified. [Checkpoint recovery contract](CHECKPOINT_RECOVERY.md) · [Maintenance settings](CHECKPOINT_MAINTENANCE.md)

## Recommended next measurements

Repeat the campaign on an independent host and storage device. Capture matched physical I/O and cold-cache traces, and validate directory durability on each target platform before strengthening the crash contract. Add long-duration Mail workloads with realistic payload distributions and repeated maintenance. Measure the large-table membership map and full-row rewrite costs before selecting further optimizations. Keep the final PREVIEW baseline and its raw history as regression references.

## Artifact verification

The final checks matched the production sources, test and runner sources, benchmark executables, 34 repository HEADs, and historical benchmark files to their preflight fingerprints. The exporter parsed the raw files, checked 168 matrix query shapes across workers, and verified chart values and selected report medians against the statistical export. The final manifest hashes each CSV, JSONL and SVG artifact. [Final manifest and verification](benchmark-runs/final-20261202T180900669Z/final-manifest.json) · [Statistical export](benchmark-runs/final-20261202T180900669Z/statistics.csv) · [Chart point data](benchmark-runs/final-20261202T180900669Z/chart-data.csv)
