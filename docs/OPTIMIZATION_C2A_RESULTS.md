# C2A · Checkpoint creation and recovery

The pre-change Release baseline passed 193 Data unit tests, 11 Data integration tests, 13 focused Mail cache tests, seven trials at each of six journal process-termination boundaries, seven corruption rejections, and Windows x64 NativeAOT. The pre-change 100,000-row typed fixture reopened in 74.53 ms at the median. The actual Mail baseline imported 10,000 summaries in 1.90 s and appended 1,832,261 bytes at the median of three trials. The single 100,000-summary bounded run took 5.33 s and appended 18,524,044 bytes over 200 commits. The raw controls are separate workloads from the checkpoint matrix. [Baseline identity and raw results](benchmark-runs/c2-baseline/manifest.json) · [Baseline journal recovery](benchmark-runs/c2-baseline/recovery/manifest.json)

C2A passed 216 Data unit tests, 11 Data integration tests, 13 focused Mail cache tests, the checkpoint matrix, and Windows x64 NativeAOT journal and checkpoint smoke runs. The new tests cover 14 child-process boundaries, six prepublication exception boundaries, two replacement outcomes, active transaction rejection, and the first append after recovery. They verify stable logical payloads, legacy and migrated schema, index results, and ID continuity. [Checkpoint tests](../tests/Broiler.Data.Tests/CheckpointTests.cs)

## Measured results

Windows x64, .NET 10 Release. The matrix uses raw journal-backed records with 1,000 per seed transaction, then 128 multi-operation commits with updates, inserts and deletes. The small cohort starts with 64-byte values. Mixed adds 16 KiB values every 128 rows. BLOB adds 1 MiB values every 4,096 rows and rewrites one BLOB eight times. The probe verifies every surviving key and value against the independent fixture and compares complete logical hashes before and after checkpoint. Three measured trials per cohort follow one 1,000-record warmup. The million-record attempt ran the small shape within the 768 MiB managed heap, 384 MiB sampled disk and 150 s worker caps. [Raw measurements and reproduction commands](benchmark-runs/c2a/manifest.json)

Values below are median ± MAD. Disk values are logical file bytes. Initial size is after seeding, before the 128 revisions. Temporary space counts the candidate. Peak disk includes the old main and candidate simultaneously.

| Rows | Shape | Initial file | Snapshot before | Snapshot after | Journal before | Journal after | Temporary file | Peak disk |
|---:|---|---:|---:|---:|---:|---:|---:|---:|
| 1,000 | blob | 1,123,638 ± 0 | 52 ± 0 | 1,084,396 ± 0 | 9,533,580 ± 0 | 0 ± 0 | 1,084,500 ± 0 | 10,618,228 ± 0 |
| 1,000 | mixed | 205,686 ± 0 | 52 ± 0 | 84,844 ± 0 | 226,932 ± 0 | 0 ± 0 | 84,948 ± 0 | 312,028 ± 0 |
| 1,000 | small | 75,126 ± 0 | 52 ± 0 | 35,884 ± 0 | 96,372 ± 0 | 0 ± 0 | 35,988 ± 0 | 132,508 ± 0 |
| 10,000 | blob | 3,905,454 ± 0 | 52 ± 0 | 3,865,548 ± 0 | 12,315,524 ± 0 | 0 ± 0 | 3,865,652 ± 0 | 16,181,324 ± 0 |
| 10,000 | mixed | 2,049,198 ± 0 | 52 ± 0 | 1,927,692 ± 0 | 2,070,572 ± 0 | 0 ± 0 | 1,927,796 ± 0 | 3,998,516 ± 0 |
| 10,000 | small | 759,918 ± 0 | 52 ± 0 | 720,012 ± 0 | 781,292 ± 0 | 0 ± 0 | 720,116 ± 0 | 1,501,556 ± 0 |
| 100,000 | blob | 33,910,638 ± 0 | 52 ± 0 | 33,862,940 ± 0 | 42,320,836 ± 0 | 0 ± 0 | 33,863,044 ± 0 | 76,184,028 ± 0 |
| 100,000 | mixed | 20,460,078 ± 0 | 52 ± 0 | 20,330,780 ± 0 | 20,481,580 ± 0 | 0 ± 0 | 20,330,884 ± 0 | 40,812,612 ± 0 |
| 100,000 | small | 7,697,838 ± 0 | 52 ± 0 | 7,650,140 ± 0 | 7,719,340 ± 0 | 0 ± 0 | 7,650,244 ± 0 | 15,369,732 ± 0 |
| 1,000,000 | small | 77,977,038 ± 0 | 52 ± 0 | 77,850,268 ± 0 | 77,998,668 ± 0 | 0 ± 0 | 77,850,372 ± 0 | 155,849,188 ± 0 |

Writer pause is the elapsed wait to begin a transaction that attempts entry during checkpoint. Peak managed memory is sampled at instrumented stages. Peak working set is cumulative for the worker and includes fixture operations. Replay times include C1's last flush, even when the new suffix is empty.

| Rows | Shape | Checkpoint ms | Writer wait ms | Checkpoint allocations B | Sampled managed peak B | Working set peak B | Reopen before ms | Reopen after ms | Replay before ms | Replay after ms |
|---:|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| 1,000 | blob | 5.98 ± 0.18 | 5.98 ± 0.19 | 67,864 ± 0 | 7,041,728 ± 1,007,208 | 69,271,552 ± 0 | 10.03 ± 0.25 | 2.11 ± 0.03 | 9.17 ± 0.31 | 0.57 ± 0.01 |
| 1,000 | mixed | 3.82 ± 0.79 | 3.82 ± 0.78 | 67,440 ± 0 | 9,486,552 ± 2,103,936 | 43,319,296 ± 2,142,208 | 3.11 ± 0.04 | 1.54 ± 0.01 | 2.19 ± 0.00 | 0.58 ± 0.03 |
| 1,000 | small | 3.13 ± 0.16 | 3.12 ± 0.15 | 67,416 ± 0 | 7,555,256 ± 1,529,856 | 42,278,912 ± 1,527,808 | 3.21 ± 0.03 | 1.58 ± 0.11 | 2.35 ± 0.12 | 0.63 ± 0.05 |
| 10,000 | blob | 13.32 ± 0.31 | 13.32 ± 0.31 | 67,864 ± 0 | 20,756,352 ± 2,163,712 | 88,420,352 ± 5,607,424 | 14.78 ± 1.97 | 5.12 ± 0.00 | 13.80 ± 1.95 | 0.59 ± 0.00 |
| 10,000 | mixed | 11.36 ± 0.70 | 11.36 ± 0.69 | 67,440 ± 24 | 15,432,856 ± 1,408,848 | 67,510,272 ± 688,128 | 6.31 ± 0.96 | 3.13 ± 0.01 | 5.34 ± 0.88 | 0.56 ± 0.00 |
| 10,000 | small | 7.82 ± 0.13 | 7.82 ± 0.13 | 67,416 ± 0 | 7,964,544 ± 1,829,648 | 63,066,112 ± 8,564,736 | 6.12 ± 0.97 | 2.54 ± 0.14 | 5.11 ± 0.81 | 0.55 ± 0.01 |
| 100,000 | blob | 99.13 ± 0.39 | 99.13 ± 0.39 | 67,864 ± 0 | 130,399,976 ± 1,097,872 | 238,088,192 ± 34,263,040 | 60.50 ± 4.79 | 43.81 ± 6.27 | 59.61 ± 4.79 | 1.93 ± 0.03 |
| 100,000 | mixed | 67.76 ± 8.77 | 67.77 ± 8.77 | 67,864 ± 0 | 72,372,304 ± 2,164,408 | 146,186,240 ± 12,382,208 | 52.64 ± 4.19 | 42.75 ± 3.60 | 51.47 ± 4.25 | 1.30 ± 0.32 |
| 100,000 | small | 47.27 ± 1.43 | 47.27 ± 1.44 | 67,864 ± 0 | 35,608,968 ± 13,852,312 | 121,143,296 ± 3,727,360 | 36.08 ± 3.81 | 27.52 ± 1.12 | 35.02 ± 3.77 | 1.52 ± 0.50 |
| 1,000,000 | small | 362.48 ± 17.69 | 362.48 ± 17.69 | 67,864 ± 0 | 343,046,648 ± 153,313,736 | 509,378,560 ± 46,243,840 | 359.61 ± 0.57 | 299.29 ± 6.09 | 358.64 ± 0.50 | 2.40 ± 1.43 |

The pathname swap both publishes the checkpoint and makes the old embedded suffix unreachable. C2B adds deterministic orphan reclamation, repeated rotation and hostile-input coverage without introducing independent journal files.
