# C2C · Explicit bounded maintenance

The public checkpoint API takes a minimum journal suffix size and a maximum candidate size. It returns false for an empty or below-threshold suffix. It checks the candidate budget before creating the file. The API bypasses no transaction, lease or fault gate. Work occurs between writes at caller-selected times. [API, scheduling choices and growth bound](CHECKPOINT_MAINTENANCE.md)

Policy regressions exercise threshold crossings across repeated writes, preflight refusal, an injected file flush failure, reentry from direct, async and store callbacks, faulted commit recovery, and an ADO.NET checkpoint followed by a new commit. The final candidate name is scoped to the current random journal generation. A similarly named independent database is preserved. [Checkpoint tests](../tests/Broiler.Data.Tests/CheckpointTests.cs)

## Benchmark methodology

The final Release matrix repeats the C2A workloads with matched before and after recovery of the same logical dataset. One test writer attempts to begin a transaction during the checkpoint. Each cohort runs one warmup and three measured trials. Median and MAD quantify dispersion, and the maximum wait is the largest of the three observed waits. Memory values distinguish allocated bytes, sampled managed heap size, and peak process working set. The process high-water mark includes fixture work. Disk sizes are logical file lengths.

The million-record small workload was run. At that row count, the mixed and BLOB workloads were omitted because the old image plus the candidate were estimated to exceed the 384 MiB disk-workspace budget. The worker also enforces a 768 MiB managed heap limit and a 150-second deadline per cohort. [Reproduction and raw JSONL](benchmark-runs/c2-verified/manifest.json)

## Database matrix

The initial file is measured after seeding. The before/after pair follows 128 revision transactions. All sizes are bytes. Peak disk is the sum of the old authoritative file and the complete temporary candidate.

| Rows | Shape | Initial file | Snapshot before → after | Journal before → after | Candidate | Peak disk |
|---:|---|---:|---:|---:|---:|---:|
| 1,000 | small | 75,126 ± 0 | 52 ± 0 → 35,884 ± 0 | 96,372 ± 0 → 0 ± 0 | 35,988 ± 0 | 132,508 ± 0 |
| 1,000 | mixed | 205,686 ± 0 | 52 ± 0 → 84,844 ± 0 | 226,932 ± 0 → 0 ± 0 | 84,948 ± 0 | 312,028 ± 0 |
| 1,000 | blob | 1,123,638 ± 0 | 52 ± 0 → 1,084,396 ± 0 | 9,533,580 ± 0 → 0 ± 0 | 1,084,500 ± 0 | 10,618,228 ± 0 |
| 10,000 | small | 759,918 ± 0 | 52 ± 0 → 720,012 ± 0 | 781,292 ± 0 → 0 ± 0 | 720,116 ± 0 | 1,501,556 ± 0 |
| 10,000 | mixed | 2,049,198 ± 0 | 52 ± 0 → 1,927,692 ± 0 | 2,070,572 ± 0 → 0 ± 0 | 1,927,796 ± 0 | 3,998,516 ± 0 |
| 10,000 | blob | 3,905,454 ± 0 | 52 ± 0 → 3,865,548 ± 0 | 12,315,524 ± 0 → 0 ± 0 | 3,865,652 ± 0 | 16,181,324 ± 0 |
| 100,000 | small | 7,697,838 ± 0 | 52 ± 0 → 7,650,140 ± 0 | 7,719,340 ± 0 → 0 ± 0 | 7,650,244 ± 0 | 15,369,732 ± 0 |
| 100,000 | mixed | 20,460,078 ± 0 | 52 ± 0 → 20,330,780 ± 0 | 20,481,580 ± 0 → 0 ± 0 | 20,330,884 ± 0 | 40,812,612 ± 0 |
| 100,000 | blob | 33,910,638 ± 0 | 52 ± 0 → 33,862,940 ± 0 | 42,320,836 ± 0 → 0 ± 0 | 33,863,044 ± 0 | 76,184,028 ± 0 |
| 1,000,000 | small | 77,977,038 ± 0 | 52 ± 0 → 77,850,268 ± 0 | 77,998,668 ± 0 → 0 ± 0 | 77,850,372 ± 0 | 155,849,188 ± 0 |

| Rows | Shape | Checkpoint ms | Writer wait ms | Max wait ms | Allocated B | Sampled managed peak B | Working set peak B | Reopen ms before → after | Replay ms before → after |
|---:|---|---:|---:|---:|---:|---:|---:|---:|---:|
| 1,000 | small | 4.53 ± 0.13 | 4.52 ± 0.12 | 4.69 | 68,008 ± 0 | 7,574,072 ± 1,530,152 | 46,747,648 ± 1,613,824 | 4.50 ± 0.07 → 2.73 ± 0.03 | 3.39 ± 0.12 → 1.89 ± 0.01 |
| 1,000 | mixed | 4.86 ± 0.08 | 4.85 ± 0.08 | 5.00 | 68,008 ± 0 | 9,509,952 ± 2,099,528 | 48,934,912 ± 2,117,632 | 4.55 ± 0.04 → 2.85 ± 0.08 | 3.40 ± 0.15 → 1.93 ± 0.01 |
| 1,000 | blob | 8.74 ± 0.10 | 8.73 ± 0.10 | 8.94 | 68,456 ± 0 | 8,065,648 ± 1,078,472 | 76,865,536 ± 0 | 11.78 ± 0.33 → 3.50 ± 0.25 | 10.94 ± 0.48 → 1.91 ± 0.08 |
| 10,000 | small | 8.84 ± 0.42 | 8.83 ± 0.42 | 10.13 | 68,008 ± 0 | 7,912,488 ± 2,270,144 | 64,151,552 ± 8,577,024 | 9.38 ± 0.75 → 3.75 ± 0.29 | 8.10 ± 1.09 → 1.93 ± 0.04 |
| 10,000 | mixed | 12.90 ± 0.53 | 12.90 ± 0.52 | 13.42 | 68,008 ± 0 | 15,149,232 ± 1,615,552 | 70,574,080 ± 135,168 | 9.76 ± 1.43 → 4.42 ± 0.06 | 8.87 ± 1.02 → 1.97 ± 0.00 |
| 10,000 | blob | 17.79 ± 0.83 | 17.79 ± 0.82 | 18.61 | 68,456 ± 0 | 27,597,696 ± 8,707,600 | 92,119,040 ± 8,056,832 | 17.68 ± 1.00 → 6.22 ± 0.14 | 16.66 ± 0.62 → 2.01 ± 0.01 |
| 100,000 | small | 48.94 ± 10.64 | 48.93 ± 10.62 | 71.56 | 68,456 ± 0 | 30,104,696 ± 8,034,120 | 117,080,064 ± 0 | 34.89 ± 1.56 → 15.95 ± 3.19 | 33.96 ± 1.63 → 2.10 ± 0.00 |
| 100,000 | mixed | 164.80 ± 36.62 | 164.79 ± 36.60 | 235.05 | 68,456 ± 0 | 69,262,456 ± 163,720 | 157,671,424 ± 16,318,464 | 48.16 ± 0.78 → 38.08 ± 8.28 | 47.25 ± 0.92 → 2.11 ± 0.02 |
| 100,000 | blob | 241.12 ± 14.95 | 241.11 ± 14.95 | 256.06 | 68,456 ± 0 | 157,648,728 ± 20,681,344 | 269,742,080 ± 0 | 64.68 ± 12.46 → 51.74 ± 0.22 | 63.68 ± 12.50 → 2.14 ± 0.06 |
| 1,000,000 | small | 601.26 ± 141.85 | 601.25 ± 141.84 | 1332.82 | 68,456 ± 0 | 303,979,312 ± 114,298,760 | 494,391,296 ± 37,867,520 | 363.64 ± 4.70 → 273.63 ± 33.25 | 362.50 ± 4.59 → 2.08 ± 0.08 |

Checkpoint duration covers the full write, validation and cutover interval. The paired reopen result measures the maintenance effect on the same logical state. The million-row small fixture required 77.85 MB of temporary storage and had a 601 ms median writer wait, with a 1.33 s maximum in three trials. Time depends on live data and I/O. The byte limit does not give a time deadline.

## Broiler.Mail

The probe uses the production cache adapter and the existing schema, four folders and 500-summary import batches. After exercising sync, mark-read and unread, deletion, and body operations, it checks folder heads, UIDs, flags and body content before and after maintenance. It independently computes a SHA-256 digest of the complete persisted Mail state. Two copies of each fixture are reopened after genuine child-process termination just after candidate flush and just after installation. The same full-state digest must match after each recovery and after ordinary checkpointing. Move remains unsupported in the existing adapter and is recorded as such in the raw probe output.

| Fixture | Trials | Import ms | Reopen and verify ms before → after | Checkpoint ms | Managed checkpoint bytes | Total file bytes before → after |
|---:|---:|---:|---:|---:|---:|---:|
| 10,000 | 3 | 1818.54 ± 18.95 | 32.61 ± 0.04 → 30.21 ± 0.13 | 18.25 ± 0.18 | 132,656 ± 0 | 1,835,416 ± 0 → 1,822,398 ± 0 |
| 100,000 | 1 | 5358.78 | 251.52 → 188.62 | 115.24 | 133,104 | 18,527,212 → 18,413,365 |
| 4 × 1 MiB HTML | 3 | 8.35 ± 0.09 | 9.58 ± 0.30 → 6.41 ± 0.05 | 17.33 ± 1.34 | 67,072 ± 0 | 9,446,808 ± 0 → 3,148,489 ± 0 |

All 14 Mail process-termination checks passed. The 100,000-summary result is a single bounded trial. With only one import and a few revisions, most file bytes are live data, which explains the modest total-size change. The 1 MiB message cohort rewrites bodies during flag changes, so it leaves more obsolete history for checkpoint to reclaim. [Raw Mail results and commands](benchmark-runs/c2-verified/manifest.json)

## Final validation

The Release gate passed 238 Data unit tests, 11 Data integration tests, 13 focused Mail cache tests, the journal and checkpoint recovery controls, all ten database matrix cohorts, and all four actual Mail workers. The win-x64 NativeAOT build, journal smoke and checkpoint smoke passed. The journal control used six crash boundaries plus an explicit checksum rejection case, with seven trials each. [Data unit log](benchmark-runs/c2-verified/data-unit.log) · [NativeAOT checkpoint smoke](benchmark-runs/c2-verified/nativeaot-checkpoint.log) · [Recovery control](benchmark-runs/c2-verified/recovery/manifest.json)
