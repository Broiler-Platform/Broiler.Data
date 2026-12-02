# P2 · Large payload ownership and update cost

`SchemaValidator.ValidateAndClone` detaches caller-owned BLOB values. `RecordSerializer.Serialize` writes a fresh full `REC1` buffer. Previously the public staged-store `Put` cloned this fresh buffer again. The table path now transfers ownership to the built-in staged transaction. The receiving store continues to replace stored payload buffers atomically and never mutates them in place. Public key/value `Put` still copies caller input, and custom transaction implementations still receive data through their existing public API.

Staged table reads and mutation notifications return detached records, including selected BLOB values. This protects pending values and secondary index keys from changes to a returned array. Indexed transaction queries evaluate the predicate before copying qualifying staged rows, so a failed match avoids a defensive allocation. The existing advanced raw-payload interfaces retain their explicit read-only borrowing contract.

Source paths are [table staging](../src/Broiler.Data.Tables/TableTransaction.cs), [ownership transfer](../src/Broiler.Data.Core/StagedStoreTransaction.cs), [record copying](../src/Broiler.Data.Tables/Record.cs), and [filtered transactional reads](../src/Broiler.Data.Query/Query.cs).

## Metadata-only updates

A SQL UPDATE replaces a row. The persisted value is one complete `REC1` record under the row key, and a C1 PUT stores that complete value in a checksummed frame. The Mail cache stores the body and flags in that same row. Changing a read flag therefore still rewrites the unchanged body. The journal prepares one contiguous frame before append and replay materializes its payloads again. This phase removes one large serialization-sized copy during staging. It leaves the record and frame encoding intact.

A separate Mail body table could avoid body rewrites at the application layer. The change would require a versioned cross-backend Mail migration, atomic body/summary lifecycle handling and compatibility tests for existing caches. Field patches inside C1 would require versioned operations, base-row validation, ordered redo and a longer recovery proof. Neither approach fits this localized ownership change. Streamed frame construction is a separate opportunity to reduce commit allocations while preserving full-row journal bytes, with append and fault-boundary equivalence to validate.

The [ownership regressions](../tests/Broiler.Data.Tests/PayloadOwnershipTests.cs) exercise mutations of caller and returned arrays, observer isolation, indexed and nonindexed updates, repeated updates, rollback, mixed record sizes, null fields and checksums after reopen. The [journal recovery suite](../tests/Broiler.Data.Tests/JournalTests.cs) exercises interruption, corruption and large frames.

## Measured results

P1 and P2 used identical seeded BLOB fixtures, Windows x64, Release and .NET 10.0.15. The table shows one indexed insert per case, repeated in three fresh benchmark processes. Fixture arrays and reference digests are allocated before timing. Each qualifying case checks reopened membership, the payload SHA-256 digest and null fields. Values are median ± MAD. Reopen includes journal replay and catalog load. Journal bytes are file growth.

| BLOB | Phase | P1 → P2 latency (ms) | P1 → P2 managed bytes | P1 → P2 appended bytes |
| ---: | --- | ---: | ---: | ---: |
| 1 KiB | stage | 0.0252 ± 0.0008 → 0.0285 ± 0.0005 | 6,928 ± 0 → 5,840 ± 0 | 0 ± 0 → 0 ± 0 |
| 1 KiB | commit | 2.0083 ± 0.0464 → 1.9888 ± 0.2008 | 2,528 ± 0 → 2,528 ± 0 | 1,242 ± 0 → 1,242 ± 0 |
| 1 KiB | reopen with recovery | 2.7192 ± 0.0010 → 1.3752 ± 0.0924 | 17,976 ± 0 → 17,976 ± 0 | 0 ± 0 → 0 ± 0 |
| 10 KiB | stage | 0.0268 ± 0.0009 → 0.0317 ± 0.0023 | 34,576 ± 0 → 24,272 ± 0 | 0 ± 0 → 0 ± 0 |
| 10 KiB | commit | 2.0805 ± 0.0139 → 2.1384 ± 0.0055 | 11,744 ± 0 → 11,744 ± 0 | 10,458 ± 0 → 10,458 ± 0 |
| 10 KiB | reopen with recovery | 2.6782 ± 0.0999 → 2.6498 ± 0.3129 | 27,192 ± 0 → 27,192 ± 0 | 0 ± 0 → 0 ± 0 |
| 100 KiB | stage | 0.1445 ± 0.0003 → 0.0878 ± 0.0004 | 311,056 ± 0 → 208,592 ± 0 | 0 ± 0 → 0 ± 0 |
| 100 KiB | commit | 2.2552 ± 0.0338 → 2.5366 ± 0.0062 | 103,904 ± 0 → 103,904 ± 0 | 102,618 ± 0 → 102,618 ± 0 |
| 100 KiB | reopen with recovery | 2.9658 ± 0.0197 → 1.6199 ± 0.1322 | 250,448 ± 0 → 250,448 ± 0 | 0 ± 0 → 0 ± 0 |
| 1 MiB | stage | 0.5732 ± 0.0079 → 0.4112 ± 0.0134 | 3,149,584 ± 0 → 2,100,944 ± 0 | 0 ± 0 → 0 ± 0 |
| 1 MiB | commit | 3.6796 ± 0.0705 → 4.5095 ± 0.1821 | 1,050,080 ± 0 → 1,050,080 ± 0 | 1,048,794 ± 0 → 1,048,794 ± 0 |
| 1 MiB | reopen with recovery | 3.5796 ± 0.1125 → 3.4651 ± 0.0154 | 3,162,704 ± 0 → 3,162,704 ± 0 | 0 ± 0 → 0 ± 0 |
| 5 MiB | stage | 2.2566 ± 0.0429 → 1.0738 ± 0.0361 | 15,732,496 ± 0 → 10,489,552 ± 0 | 0 ± 0 → 0 ± 0 |
| 5 MiB | commit | 12.2812 ± 0.0728 → 12.5166 ± 0.9999 | 5,254,408 ± 0 → 5,244,384 ± 0 | 5,243,098 ± 0 → 5,243,098 ± 0 |
| 5 MiB | reopen with recovery | 6.5164 ± 0.4219 → 4.9481 ± 0.0325 | 13,648,464 ± 0 → 13,648,464 ± 0 | 0 ± 0 → 0 ± 0 |

Staging saves one encoded row per insert. It saves 1,048,640 bytes for a 1 MiB BLOB and 5,242,944 bytes for a 5 MiB BLOB. A 100 KiB or larger encoded row would have placed that additional allocation on the large object heap (LOH). Commit still builds the frame. The timing samples include the journal flush, so higher latency in some commit cells does not establish a staging-related cause.

| BLOB | Commit GC counts (gen 0 / 1 / 2) P1 → P2 | Commit peak process working set bytes P1 → P2 | Last-GC LOH bytes after the retention diagnostic P1 → P2 |
| ---: | ---: | ---: | ---: |
| 1 KiB | 0 ± 0 / 0 ± 0 / 0 ± 0 → 0 ± 0 / 0 ± 0 / 0 ± 0 | 39,387,136 ± 4,096 → 39,374,848 ± 28,672 | 0 ± 0 → 0 ± 0 |
| 10 KiB | 0 ± 0 / 0 ± 0 / 0 ± 0 → 0 ± 0 / 0 ± 0 / 0 ± 0 | 40,935,424 ± 4,096 → 40,837,120 ± 28,672 | 524,344 ± 0 → 524,344 ± 0 |
| 100 KiB | 0 ± 0 / 0 ± 0 / 0 ± 0 → 0 ± 0 / 0 ± 0 / 0 ± 0 | 60,579,840 ± 364,544 → 59,330,560 ± 12,288 | 5,128,608 ± 0 → 5,026,112 ± 0 |
| 1 MiB | 0 ± 0 / 0 ± 0 / 0 ± 0 → 0 ± 0 / 0 ± 0 / 0 ± 0 | 80,818,176 ± 61,440 → 78,483,456 ± 303,104 | 25,721,216 ± 0 → 24,598,720 ± 0 |
| 5 MiB | 1 ± 0 / 1 ± 0 / 1 ± 0 → 0 ± 0 / 0 ± 0 / 0 ± 0 | 101,269,504 ± 4,096 → 87,945,216 ± 303,104 | 26,973,032 ± 0 → 29,841,696 ± 0 |

Working set is the cumulative process high-water mark, and the LOH value describes the most recent GC after a separate forced-GC diagnostic. Later cases can retain the effects of earlier cases. These metrics do not measure per-operation live bytes, and observed LOH residency is mixed. Raw records include stage, commit, reopen and retention measurements for all admitted batches, and skip reasons for batches over the 24 MiB logical input limit.

| Actual Mail mark-read, 1 MiB HTML body | P1 | P2 |
| --- | ---: | ---: |
| Latency (ms) | 5.2504 ± 0.3743 | 4.3185 ± 0.5892 |
| Managed bytes | 6,302,248 ± 0 | 5,262,800 ± 296 |
| Appended bytes | 1,049,133 ± 0 | 1,049,133 ± 0 |
| Peak process working set bytes | 107,855,872 ± 753,664 | 107,278,336 ± 790,528 |

The Mail probe checks the reopened body and flag transitions. Managed allocation for mark-read fell 16.5% and journal growth stayed at 1,049,133 bytes. The paired 10,000-summary P2 import still passes. Its median allocation is 258.50 MB. [P1 raw baseline](benchmark-runs/optimization-p1/manifest.json) · [P2 raw results](benchmark-runs/optimization-p2/manifest.json)

## Validation and phase gate

The Release build, 193 Data unit tests, 11 Data integration tests, 13 focused Mail cache tests, the payload and journal failure tests, and the benchmark result checks passed. The Windows x64 NativeAOT build and journal smoke run passed. The 1 MiB interrupted-update test checks the old payload after a partial append and the updated payload after a flushed frame that was interrupted before publication. The C1 process-crash suite separately exercises incomplete frames, recovery idempotence and rejection of corruption.
