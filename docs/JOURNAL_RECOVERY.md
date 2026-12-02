# Journal recovery and validation

Status is **PREVIEW, Phase C1**. Recovery targets process termination on tested local filesystems. It validates a single main file under the same exclusive lock used for commits. The legacy snapshot and journal container share the same pathname.

The original C1 protocol and measurements appear below. For checkpointed v2 files, use the [C2 recovery rules](CHECKPOINT_RECOVERY.md).

## Open and repair

1. Recognize V1 or the distinct journal magic. For a journal, verify version, container lengths and the header checksum. Load and validate the embedded V1 image and compare its checksum with the container's snapshot identity.
2. Starting with sequence 1, require monotonically consecutive frames. Bound each header's declared lengths before allocating. Verify the header checksum, the generation-bound frame checksum and commit marker, and validate every operation before applying the batch to the recovered dictionary. Start from the V1 base on every open. Replay does not execute SQL, mutate on-disk records, or fire observer events.
3. If physical EOF is reached within the next plausible frame header or a validated frame header declares a payload extending beyond EOF, discard that incomplete tail. If a whole payload is present, decode the operations and verify any checksum or marker bytes that are present. Only a matching incomplete footer may be discarded. Repair truncates to the start of the incomplete frame, with no compaction and no overwrite of the valid prefix.
4. Flush the repaired or complete file before exposing it or appending again. This also flushes a complete valid frame left by a process that died before it could flush. Only after successful replay and flushing does the store expose the recovered dictionary. Table and index definitions load from that dictionary, and indexes rebuild lazily from committed rows.

| Condition | Result |
|---|---|
| Valid V1, no journal format | Open using V1. Explicit opt-in activates journaling. |
| Valid container with no frames | Open at the embedded snapshot state. |
| Missing main path | Existing create-on-open API creates a database. There is no separately missing journal inside a valid container. For backup and restore, loss of the main file is loss of the database. |
| Invalid container, unsupported version, mismatched base identity, or incomplete embedded snapshot | Fail open without repair. |
| Valid frames followed by a plausible incomplete final frame | Replay the complete prefix, truncate the incomplete frame, and flush. Reuse its sequence only after repair. |
| Invalid complete frame, wrong sequence or generation, invalid checksum, malformed operation, or mismatching marker | Fail open. Do not salvage or modify the corrupted file. |
| I/O error during recovery or repair | Fail open. Any truncation already performed was confined to a verified incomplete tail. |
| Error during append or flush | Report an unknown commit outcome and fault the session. Reopen to determine whether a complete committed frame exists. |
| Process death after successful flush and before in-memory publication | A new process recovers the complete frame. The old caller may never receive acknowledgement. |

The valid-prefix rule assumes a process interrupted during an append to an intact file. A file deliberately or accidentally truncated at EOF can be indistinguishable from that case. Losing whole frames at a frame boundary may also be undetectable. A power cut can affect earlier acknowledged bytes, and file flushing does not establish durable publication of the parent directory entry on every platform. C1 makes no OS-crash or power-loss durability claim.

## Test evidence

The journal regression suite checks append-only prefixes, V1 activation, repeated reopen, empty commits and rollback, all byte truncations of a small transaction, oversized writes, corrupted headers and footers, foreign frames, sequence gaps and duplicate numbers, and recovered SQL index results. Fault injections cover container creation, header and payload writes, partial markers, flush, publication, and recovery replay. The crash fixture uses a separate process, an explicit boundary handshake, and parent termination. It exercises interruption during activation, before a complete frame exists, and after flush before publication. [Journal tests](../tests/Broiler.Data.Tests/JournalTests.cs) · [Crash child](../tests/Broiler.Data.CrashTest/Program.cs)

Windows validation passed 178 unit tests, including 33 C1 cases and six child-process crash boundaries, 11 Broiler.Data integration tests, and 32 focused Broiler.Mail tests. The Mail suite covers reopening a journal-backed cache with its message body, headers and embedded content intact. The `win-x64` NativeAOT build and its `--journal --iterations 1` file-backed query and reopen run passed. Builds used local restore with NuGet auditing disabled. No physical disk-exhaustion or machine power-cut harness was run.

## Performance measurements

Windows x64, .NET 10 Release JIT, local temporary files, one process per size and format. The unchanged V1 snapshot writer serves as the baseline. Both modes start from the same separately seeded V1 image at each size, with a 128-character value in each row. Conversion and initial seeding are outside the measured commit window. The benchmark warms one round and reports the median of five subsequent rounds. The update transaction changes 64 rows. Written bytes are the logical bytes sent to the replacement image or added to the journal. Managed allocation is on the calling thread. Peak working set is process-wide and includes setup. This run measures the storage and table paths. It is not a forecast of application throughput.

| Rows | Commit | V1 bytes | Journal bytes | V1 ms | Journal ms | V1 managed bytes | Journal managed bytes |
|---:|---|---:|---:|---:|---:|---:|---:|
| 1,000 | Insert one | 167,266 | 8,306 | 4.794 | 2.189 | 111,696 | 88,520 |
| 1,000 | Update one | 167,266 | 246 | 4.250 | 2.083 | 34,096 | 2,856 |
| 1,000 | Delete one | 167,098 | 8,161 | 4.764 | 2.195 | 111,360 | 88,120 |
| 1,000 | Update 64 | 167,098 | 10,255 | 4.652 | 2.169 | 92,856 | 71,624 |
| 10,000 | Insert one | 1,679,268 | 80,307 | 8.245 | 2.944 | 1,011,696 | 808,520 |
| 10,000 | Update one | 1,679,268 | 246 | 8.117 | 1.970 | 286,096 | 2,856 |
| 10,000 | Delete one | 1,679,099 | 80,162 | 7.947 | 2.869 | 1,011,360 | 808,120 |
| 10,000 | Update 64 | 1,679,099 | 10,255 | 8.478 | 2.313 | 352,704 | 71,624 |
| 100,000 | Insert one | 16,889,270 | 800,308 | 95.966 | 8.201 | 10,659,816 | 8,417,880 |
| 100,000 | Update one | 16,889,270 | 246 | 112.552 | 2.227 | 3,044,880 | 2,856 |
| 100,000 | Delete one | 16,889,100 | 800,163 | 99.116 | 8.260 | 10,659,488 | 8,417,464 |
| 100,000 | Update 64 | 16,889,100 | 10,255 | 93.088 | 2.429 | 3,103,640 | 71,624 |

Reopen timings include loading table metadata. The replay column measures the journal replay loop directly, including its final file flush. The journal contains 24 frames after six rounds, including the warm-up round.

| Rows | V1 reopen ms / managed bytes | Journal base-only open ms | Journal reopen ms / managed bytes | Replay ms / managed bytes | Journal growth bytes | Peak working set MiB V1 / journal |
|---:|---:|---:|---:|---:|---:|---:|
| 1,000 | 1.631 / 436,760 | 1.863 | 2.350 / 636,792 | 0.811 / 199,960 | 161,808 | 44.1 / 46.7 |
| 10,000 | 4.193 / 4,288,760 | 5.706 | 5.646 / 5,353,016 | 1.397 / 1,063,960 | 1,025,820 | 63.8 / 64.9 |
| 100,000 | 50.910 / 43,457,392 | 76.286 | 89.815 / 53,161,648 | 8.970 / 9,704,184 | 9,665,832 | 178.3 / 188.6 |

The update frame stayed at 246 bytes while V1 reached 16,889,270 bytes at 100,000 rows. Insert and delete frames grew with the table ID list. Replay cost and journal growth remain important even when commit traffic drops. Re-run each cell with `Broiler.Data.Benchmark --journal-c1 v1 1000` or `--journal-c1 journal 1000`, substituting the desired row count. [Benchmark source](../tests/Broiler.Data.Benchmark/JournalBenchmark.cs)

## C2 prerequisites

C1 has no checkpoint, automatic compaction, or downgrade export. The file grows until the size limit and reopen work grows with the journal. C2 needs a reviewed generation cutover, crash tests at publication and the first append to the new generation, a disk-space policy, and a backup/restore test across cutover. A stronger durability contract also needs a platform-specific argument and testing for file and namespace synchronization and storage-device behavior. Keep the rollout opt-in while those gates and the workload measurements are reviewed.

[Journal format and commit order](JOURNAL_ARCHITECTURE.md) · [Persistence plan](INCREMENTAL_PERSISTENCE_PLAN.md)
