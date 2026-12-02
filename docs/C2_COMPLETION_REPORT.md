# Phase C2 completion report

Broiler.Data remains **PREVIEW**, with human review pending.

## Architecture and publication

C2 streams the current committed key/value image into one same-directory candidate. The image includes raw records, schema and next record IDs, catalogs, and index definitions. The store holds its writer lock and stable file lease through validation, publication and writer handoff. The new journal generation starts at the last committed sequence in the snapshot. Its first frame advances that absolute sequence by one.

Publication and history reclamation share the same namespace operation. The main pathname is the sole authority, and an unpublished sibling cannot override it. The [state machine](CHECKPOINT_ARCHITECTURE.md) details each transition. The [recovery decision table](CHECKPOINT_RECOVERY.md) covers missing files, ambiguity, valid incomplete tails and corrupt data. [Rotation](JOURNAL_COMPACTION.md) describes the orphan policy and [maintenance](CHECKPOINT_MAINTENANCE.md) documents the public API.

## Compatibility matrix

| Format or behavior | C2 read and validation | C2 write and compatibility |
|---|---|---|
| Snapshot-only BRDF V1 | Existing reader and validation | Existing writer and default. Explicit journal activation remains available. |
| C1 BRDJ v1 with embedded BRDF | Replay from sequence 1 | Existing frames continue to append. First successful checkpoint upgrades the outer header. |
| C2 BRDJ v2 with embedded BRDF | Validate the cut and resume replay at C+1 | Prior C1-only readers reject the container version. Keep a pre-checkpoint backup if rollback is needed. |
| SCH1 and SCH2 | Interpret each schema representation independently | Checkpoint preserves its raw keys and payloads, with no table migration during maintenance. |
| SQL, ADO.NET, Mail | Existing query and cache behavior | Maintenance adds public methods without changing the existing connection strings, SQL, or Mail schema. |

## Performance and resource tradeoffs

The Release matrix verifies identical logical data before and after checkpoint. Values below are medians of three trials except for the single bounded 100,000-summary Mail observation. Dispersion, all shapes, and complete raw measurements are in the phase reports. [Pre-change controls](benchmark-runs/c2-baseline/manifest.json) · [C2A](OPTIMIZATION_C2A_RESULTS.md) · [C2B](OPTIMIZATION_C2B_RESULTS.md) · [C2C](OPTIMIZATION_C2C_RESULTS.md)

| Workload | Result |
|---|---|
| 100,000 small records | The 7,719,340-byte suffix became empty. Reopen dropped from 34.89 to 15.95 ms, with a 48.93 ms writer wait. |
| 100,000 records with BLOBs | The 42,320,836-byte suffix became empty. The candidate occupied 33,863,044 bytes and the median writer wait was 241.11 ms. |
| 1,000,000 small records | Replay dropped from 362.50 to 2.08 ms. The candidate occupied 77,850,372 bytes. The median writer wait was 601.25 ms, with a 1.33 s maximum in three trials. |
| 100,000 Mail summaries | Import took 5.36 s in one bounded run. Reopen and verify took 251.52 ms before checkpoint and 188.62 ms after. |
| Four Mail messages with 1 MiB bodies | The file shrank from 9,446,808 to 3,148,489 bytes after body and flag updates. |

Checkpoint pauses and temporary space scale with live image size. Reopen still loads and verifies the live image and rebuilds table membership. When history mainly consists of each live value's first write, compaction can eliminate replay with a small reduction in total file size. The byte threshold keeps maintenance timing under caller control. [Maintenance policy](CHECKPOINT_MAINTENANCE.md)

## Recovery coverage

The checkpoint suite kills a child at 16 preparation, writing, flush, replacement, handoff and cleanup boundaries. It additionally kills the first append in a rotated generation before its commit marker is complete and after its flush. Fault injection exercises creation, verification, flush, replacement outcomes, orphan deletion and loss of authority. The rotation test validates three generations, over 2,000 commits, a 5 MiB BLOB, ordered frames and preserved logical contents. Corruption tests reject invalid bases, foreign frames, gaps, duplicate sequences and unsupported versions. [Checkpoint tests](../tests/Broiler.Data.Tests/CheckpointTests.cs)

The independent C1 recovery matrix passed seven trials at each of six process boundaries, plus seven checksum rejections. The Mail fixtures preserved their complete persisted-state digests after a normal checkpoint and after 14 process terminations in total across the two publication boundaries. [Recovery matrix](benchmark-runs/c2-verified/recovery/manifest.json) · [Mail runs](benchmark-runs/c2-verified/manifest.json)

| Validation | Baseline | C2A | C2B | C2C |
|---|---:|---:|---:|---:|
| Data unit tests | 193 | 216 | 230 | 238 |
| Data integration tests | 11 | 11 | 11 | 11 |
| Focused Mail cache tests | 13 | 13 | 13 | 13 |
| Windows x64 NativeAOT journal run | Pass | Pass | Pass | Pass |
| Windows x64 NativeAOT checkpoint run | — | Pass | Pass | Pass |
| Matched checkpoint dataset cohorts | — | 10 | 10 | 10 |

The phase gates passed in sequence. Raw matched comparisons preserve each production source digest and the original baseline. The million-record mixed and BLOB cohorts exceeded the estimated disk budget and were omitted. The final source digest matches the final measurement manifest. [NativeAOT build](benchmark-runs/c2-verified/nativeaot-build.log) · [Checkpoint smoke](benchmark-runs/c2-verified/nativeaot-checkpoint.log) · [Raw matrix](benchmark-runs/c2-verified/manifest.json)

## Durability and review

Process termination on the tested Windows local filesystem is the validated model. The same-directory replacement and stable lease preserve an old or new complete authoritative generation in the tested cases. Candidate file flushing precedes installation. The parent-directory namespace was not synchronized, and neither OS-crash nor physical power-loss behavior has been verified. See the [replacement and file-flush assumptions](CHECKPOINT_RECOVERY.md).

Production changes stay at the existing journal codec, file-store boundary and small public maintenance surface. The streaming writer and verifier use standard managed file I/O, binary primitives and hashing. An internal observer scope prevents reentry. No table storage structure, background service or external runtime dependency was added. Existing overlapping changes and read-only Git metadata prevented independent commits. Benchmark manifests record Git HEADs and checked-out production source digests.

### HAIRS human-review checklist

- Review the replacement and reconciliation paths for retention of the exclusive lease, correctness of old/new identity checks, and handoff to exactly one writer.
- Check BRDJ version dispatch, length arithmetic, checkpoint sequence continuity, and generation-bound frame digests. Confirm that corruption never selects a candidate.
- Check the stream writer and verifier against V1 field layout, SHA-256 coverage, empty values, and maximum permitted lengths.
- Verify that staged changes, catalog metadata, SCH1 membership, SCH2 keys, and next IDs cross one commit boundary before capture.
- Review orphan ownership and cleanup after interrupted installation. Confirm uncertain outcomes keep available recovery evidence.
- Review the maintenance budget and measured pauses against target workloads. Check the observer callback scope and active-transaction gates.
- Repeat filesystem-level fault validation on any additional platform before extending support. Separately assess directory synchronization and device behavior before publishing a stronger durability claim.
