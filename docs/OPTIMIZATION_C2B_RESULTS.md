# C2B · Journal rotation and compaction

The rotating checkpoint makes one checksummed image authoritative at one path. Recovery keeps the installed image and verifies the absolute sequence cut and generation. Orphan cleanup uses one reserved name after validation, and an ambiguous publication preserves that candidate. The tests verify a complete logical SHA-256 digest of all committed keys and values after each crash or rotation. [Protocol and tests](JOURNAL_COMPACTION.md)

The matched Release matrix repeated all ten C2A cohorts with the C2B working tree. Each measurement verifies the same pre-maintenance and post-maintenance logical state. The table shows selected pairs, as median ± MAD across three trials. Disk values are logical journal bytes. The raw rows include the full matrix, snapshot byte counts, peak disk, checkpoint duration, allocations, working set and memory samples. [C2B run manifest](benchmark-runs/c2b/manifest.json)

| Rows | Shape | Journal bytes before → after | Reopen ms before → after | Replay ms before → after | Writer wait ms |
|---:|---|---:|---:|---:|---:|
| 1,000 | small | 96,372 ± 0 → 0 ± 0 | 4.46 ± 0.25 → 2.78 ± 0.01 | 3.50 ± 0.02 → 1.91 ± 0.00 | 4.39 ± 0.04 |
| 10,000 | small | 781,292 ± 0 → 0 ± 0 | 9.90 ± 0.99 → 3.69 ± 0.31 | 8.91 ± 0.79 → 1.92 ± 0.03 | 7.19 ± 0.41 |
| 100,000 | small | 7,719,340 ± 0 → 0 ± 0 | 34.25 ± 8.75 → 24.20 ± 3.44 | 33.29 ± 8.79 → 2.41 ± 0.37 | 41.21 ± 9.52 |
| 100,000 | mixed | 20,481,580 ± 0 → 0 ± 0 | 67.84 ± 6.66 → 35.58 ± 4.46 | 66.92 ± 6.14 → 4.06 ± 0.08 | 83.93 ± 4.95 |
| 100,000 | blob | 42,320,836 ± 0 → 0 ± 0 | 65.14 ± 2.87 → 52.08 ± 0.50 | 64.24 ± 2.53 → 3.85 ± 0.37 | 141.97 ± 41.81 |
| 1,000,000 | small | 77,998,668 ± 0 → 0 ± 0 | 373.65 ± 19.61 → 288.53 ± 9.31 | 372.59 ± 19.70 → 2.38 ± 1.07 | 391.10 ± 27.28 |

The 100,000-row BLOB fixture lost 42.32 MB of journal history, while its checkpoint still had to write and validate the full live snapshot. The independently bounded million-row small fixture recovered from the compacted image with a near-empty replay loop. These pairs compare the same logical dataset on either side of one maintenance operation.

The Release build, 230 Data unit tests, 11 Data integration tests, 13 focused Mail cache tests, the journal and checkpoint failure cases, all benchmark correctness checks and both Windows x64 NativeAOT smoke runs passed before C2C started.
