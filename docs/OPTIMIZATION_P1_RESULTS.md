# P1 · Incremental table membership persistence

## Representation

`TableTransaction.Commit` used to append the table schema plus eight bytes per live ID whenever an insert or delete changed membership. The same transaction already appended each new record payload or deleted record key. For journal-backed tables, record keys now constitute the persisted membership. An explicitly versioned `SCH2` schema value contains the same column definitions and the next record ID. It omits the membership count and list. A delete from a converted table only emits a row deletion. An insert also emits the short schema value to advance the next ID. The journal frame encoding, checksums and sequencing remain those of C1. Snapshot-only stores and other backends continue to use `SCH1`.

On reopen, C1 validates and replays the journal first. The table then selects canonical positive integer record keys under its exact prefix and rejects IDs outside the allocated range. It rebuilds membership in numeric order and can reuse the keys from the store. A key from a different table with an overlapping prefix has a nonnumeric suffix and is excluded. Secondary indexes continue rebuilding from opened tables.

The implementation retains the pre-commit preparation of replacement in-memory membership maps for predictable publication after persistence. This leaves an O(table size) memory and CPU cost on membership-changing commits. Reopening derives each converted table's membership from the committed key set and sorts its IDs. The probe times full reopen with recovery and catalog load in a single measurement.

Source paths are [schema encoding](../src/Broiler.Data.Tables/TableMetadataSerializer.cs), [record key and migration logic](../src/Broiler.Data.Tables/Table.cs), [transaction publication](../src/Broiler.Data.Tables/TableTransaction.cs), and the [journal store's committed key view](../src/Broiler.Data.File/FileKeyValueStore.cs).

## Compatibility, migration and recovery

- V1 snapshot-only databases keep the original version, metadata and write behavior. C1 can replay historical `SCH1` frames. Tables migrate independently on the first journal-backed membership edit. A record-only update can continue using the old schema representation.
- The migration uses the legacy membership as authority. It checks retained legacy IDs still have payloads and stages removal of unlisted canonical keys that would otherwise surface at reopen. A staged insert can legitimately replace an old orphan at the newly allocated ID. New tables with reused names also remove orphan keys at creation. Unrelated keys and other tables' record keys remain intact.
- A migration frame includes its schema representation, row changes, and orphan cleanup together. Recovery sees the old state or the complete new state. In-process state publishes the new membership and next ID only after the store reports success. A canceled insert consumes its ID on a successful commit as before. Rollback and empty commits append no frame.
- An older Table reader that understands C1 but only accepts `SCH1` will reject a database containing `SCH2`. Preserve the original file if a downgrade remains necessary. The storage layer continues to treat schema values as opaque bytes. The table layer owns the `data.<table>.rec.` key space.
- The existing process-crash recovery model applies. The fault tests exercise interrupted append, the point immediately before flush, and the point after flush but before publication. These tests establish which frame is recovered in the tested scenarios. They provide no OS-crash or power-loss evidence.

[Membership regressions](../tests/Broiler.Data.Tests/JournalMembershipTests.cs) cover mixed V1, legacy C1 and converted tables, prefix overlap, orphan cleanup, repeated reopen, updates, insert/delete, rollback, empty commits, ID allocation and index rebuild. The [C1 suite](../tests/Broiler.Data.Tests/JournalTests.cs) covers corruption and process termination.

## Measured results

Matched Release probes on the same host used one warmup, seven independent repetitions per size and operation, and identical journal fixtures. Values are median ± MAD. Commit timing starts after staging. Reopen includes replay of every frame in the fixture plus catalog load. Enumeration times iteration of the reopened table's ID sequence. Appended bytes measure file growth. Each pair of operations verifies the visible row count and each reopen verifies full membership count.

| Live rows before insert | Operation | P0 → P1 latency (ms) | P0 → P1 managed bytes | P0 → P1 appended bytes |
| ---: | --- | ---: | ---: | ---: |
| 100 | insert commit | 1.6899 ± 0.0251 → 2.0121 ± 0.0057 | 9,776 ± 0 → 7,320 ± 0 | 991 ± 0 → 179 ± 0 |
| 100 | delete commit | 1.6728 ± 0.0107 → 2.0078 ± 0.0089 | 9,800 ± 0 → 6,944 ± 0 | 970 ± 0 → 116 ± 0 |
| 100 | reopen | 1.2643 ± 0.1245 → 1.4754 ± 0.2148 | 67,000 ± 0 → 61,464 ± 0 | — |
| 100 | enumerate | 0.0045 ± 0.0004 → 0.0050 ± 0.0006 | 904 ± 0 → 904 ± 0 | — |
| 1,000 | insert commit | 0.8204 ± 0.0492 → 2.0688 ± 1.3231 | 86,416 ± 0 → 62,360 ± 0 | 8,192 ± 0 → 180 ± 0 |
| 1,000 | delete commit | 0.8472 ± 0.0482 → 2.0200 ± 0.1691 | 86,408 ± 0 → 61,952 ± 0 | 8,171 ± 0 → 117 ± 0 |
| 1,000 | reopen | 1.7160 ± 0.0752 → 1.6415 ± 0.0435 | 559,552 ± 0 → 485,800 ± 0 | — |
| 1,000 | enumerate | 0.0438 ± 0.0011 → 0.0369 ± 0.0027 | 8,104 ± 0 → 8,104 ± 0 | — |
| 10,000 | insert commit | 2.1232 ± 0.0728 → 2.3199 ± 0.0486 | 806,432 ± 0 → 566,368 ± 0 | 80,193 ± 0 → 181 ± 0 |
| 10,000 | delete commit | 2.0735 ± 0.0245 → 2.3837 ± 0.0534 | 806,408 ± 0 → 565,952 ± 0 | 80,172 ± 0 → 118 ± 0 |
| 10,000 | reopen | 4.3705 ± 0.5823 → 5.0170 ± 0.5395 | 5,395,936 ± 240 → 4,541,968 ± 392 | — |
| 10,000 | enumerate | 0.0689 ± 0.0142 → 0.0550 ± 0.0013 | 80,104 ± 0 → 80,104 ± 0 | — |
| 100,000 | insert commit | 5.9471 ± 0.5638 → 4.3797 ± 0.1821 | 8,415,784 ± 0 → 6,015,720 ± 0 | 800,194 ± 0 → 182 ± 0 |
| 100,000 | delete commit | 7.2875 ± 0.1847 → 4.7044 ± 0.0540 | 8,415,752 ± 0 → 6,015,296 ± 0 | 800,173 ± 0 → 119 ± 0 |
| 100,000 | reopen | 63.0270 ± 2.4749 → 70.4070 ± 7.2206 | 54,954,656 ± 0 → 44,281,680 ± 0 | — |
| 100,000 | enumerate | 0.6904 ± 0.1675 → 0.4914 ± 0.0753 | 800,104 ± 0 → 800,104 ± 0 | — |

The 100,000-row insert fell from 800,194 to 182 appended bytes and the delete from 800,173 to 119. The remaining difference between sizes is the decimal record key length. At that size, reopen with replay allocated 44.28 MB after the change (54.95 MB before). Its observed median rose from 63.03 ms to 70.41 ms, with 7.22 ms MAD after. The probe includes catalog reconstruction so it cannot isolate replay throughput.

| 10,000-summary Mail import (three runs) | P0 | P1 |
| --- | ---: | ---: |
| Latency (ms) | 1977.9352 ± 11.7299 | 2134.5701 ± 62.9293 |
| Managed bytes | 261,736,240 ± 74,600 | 259,173,480 ± 72,368 |
| Appended bytes | 2,672,821 ± 0 | 1,832,261 ± 0 |

A single 100,000-summary P1 run passed the bounded validation in 5.40 s for import and appended 18,524,044 bytes, compared with 98,929,644 bytes in the equivalent P0 trial. The observations show a reduction in journal growth. The single timings do not establish a runtime change. [P0 baseline and commands](benchmark-runs/optimization-p0-final/manifest.json) · [P1 raw observations and commands](benchmark-runs/optimization-p1/manifest.json)

## Validation and phase gate

The Release build, 189 Data unit tests, 11 Data integration tests, 13 focused Mail cache tests, the recovery and migration checks, and the benchmark result checks passed. The Windows x64 NativeAOT build and journal smoke run passed. P1 cleared its gate before P2 changes started. The P1 manifest also records three independent payload trials for the pre-P2 baseline.
