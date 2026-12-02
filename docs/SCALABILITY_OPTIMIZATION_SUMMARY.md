# Broiler.Data scalability optimization

Broiler.Data remains in **PREVIEW**, with human review pending.

- [P0 · Transaction-aware indexed queries](OPTIMIZATION_P0_RESULTS.md) uses a selective committed index and the current staged rows. It rechecks final values and preserves scan order and pagination.
- [P1 · Incremental table membership persistence](OPTIMIZATION_P1_RESULTS.md) makes the journal's existing row keys authoritative for converted tables. A versioned schema value retains columns and ID allocation state.
- [P2 · Large payload ownership and update cost](OPTIMIZATION_P2_RESULTS.md) transfers the encoded row buffer into staging and detaches buffers returned through record APIs.

## Before and after

All entries are matched Release medians except the separately labeled large Mail trial. The phase reports include dispersion, commands, fixture sizes, limits and raw files.

| Workload | Metric | Before | After |
| --- | --- | ---: | ---: |
| Mail import, 10,000 summaries | Managed allocation, pre-P0 → P2 | 17,981,975,152 B | 258,496,664 B |
| Mail import, 10,000 summaries | Time, pre-P0 → P2 | 14.71 s | 2.05 s |
| Mail import, 10,000 summaries | Journal bytes, pre-P0 → P2 | 2,672,821 B | 1,832,261 B |
| Indexed transactional miss, 10,000 rows | Allocation and candidate rows, pre-P0 → P0 | 1,242,528 B / 10,000 | 120 B / 0 |
| Insert into 100,000 rows | Journal bytes, P0 → P1 | 800,194 B | 182 B |
| Delete from a 100,000-row fixture | Journal bytes, P0 → P1 | 800,173 B | 119 B |
| Reopen and replay, 100,000 rows | Time and managed allocation, P0 → P1 | 63.03 ms / 54.95 MB | 70.41 ms / 44.28 MB |
| Stage a 5 MiB BLOB | Managed allocation, P1 → P2 | 15,732,496 B | 10,489,552 B |
| Mark read, 1 MiB Mail body | Managed allocation, P1 → P2 | 6,302,248 B | 5,262,800 B |
| Mark read, 1 MiB Mail body | Journal bytes, P1 → P2 | 1,049,133 B | 1,049,133 B |

Final 10,000-summary Mail allocation fell 98.56%. The bounded 100,000-summary run passed during P0, P1 and P2. The single final trial imported 100,000 summaries in 5.28 s and appended 18,524,044 bytes. This is a bounded workload observation without a runtime dispersion estimate.

Run these commands from the workspace containing both submodules to repeat the final Release probes. Use a fresh output directory for each run. The runner caps the managed heap at 512 MiB and samples work-directory usage against a 192 MiB budget.

```powershell
dotnet build Broiler.Data/Broiler.Data.slnx -c Release
dotnet build Broiler.Mail/eng/Broiler.Mail.StorageProbe/Broiler.Mail.StorageProbe.csproj -c Release
python Broiler.Data/eng/run-optimization.py Broiler.Data/docs/benchmark-runs/optimization-repeat Broiler.Mail/eng/Broiler.Mail.StorageProbe/bin/Release/net10.0/Broiler.Mail.StorageProbe.dll --payload --bounded-mail
```

## Validation

| Gate | P0 | P1 | P2 |
| --- | ---: | ---: | ---: |
| Data unit tests | 184 passed | 189 passed | 193 passed |
| Data integration tests | 11 passed | 11 passed | 11 passed |
| Focused Mail cache tests | 13 passed | 13 passed | 13 passed |
| Windows x64 NativeAOT build and journal smoke run | Passed | Passed | Passed |
| Benchmark correctness checks | Passed | Passed | Passed |

Data unit results include journal corruption, append failures and process termination. P1 adds mixed-format and migration fault cases. P2 adds detached-record and large payload checksum cases.

### Process-termination control

The final build also passed seven trials at each of six process termination boundaries, plus seven expected checksum rejections. This independent control uses 1,000 raw keys and separately measures C1 replay and total store reopen. It carries no table membership or Mail workload. Values are median ± MAD in milliseconds. Use the matched 100,000-row results above to assess P1 reopen cost. [Recovery control and raw measurements](benchmark-runs/optimization-p2/recovery/manifest.json)

| Boundary | Total reopen or rejection (ms) | Journal replay (ms) |
| --- | ---: | ---: |
| BeforeAppend | 2.226 ± 0.773 | 1.261 ± 0.556 |
| PartialPayloadWritten | 2.831 ± 0.039 | 2.151 ± 0.018 |
| PartialCommitMarkerWritten | 2.880 ± 0.034 | 2.186 ± 0.029 |
| BeforeFlush | 2.901 ± 0.070 | 2.107 ± 0.029 |
| BeforePublish | 2.666 ± 0.065 | 1.919 ± 0.096 |
| AfterPublication | 2.668 ± 0.052 | 1.981 ± 0.020 |
| InvalidChecksum | 0.750 ± 0.055 | — |

## Compatibility and review

Snapshot V1 remains readable and retains its write format. The existing journal frame encoding remains compatible with raw C1 replay. The first journal-backed membership edit on a legacy table migrates it atomically. Table readers that only understand `SCH1` reject converted tables. The ordinary SQL, ADO.NET, and Mail shapes stay compatible with the new implementation.

The changes use the existing index tree, transaction staging dictionary, serializer, and journal. Added production surface consists of transaction overlay planning, a small internal key enumeration capability, a versioned schema branch, and internal buffer ownership transfer. No additional storage trees, allocators, or external runtime dependencies are introduced. Earlier edits already overlapped the same files in these submodule working trees, and Git metadata was read-only. Independent commits were unavailable. The raw manifests identify the measured production revisions by Git HEAD and a source digest.

Review the candidate set and ordering proof, the `SCH1` to `SCH2` atomic migration and key namespace, and the ownership boundary between serializers, transactions, indexes and observers. Existing recovery evidence covers the tested in-process fault cases and process termination boundaries. There is no OS-crash or power-loss result.

## Remaining costs

- Large transaction batches can still consider every staged record for each indexed query. Measure actual wider batches before adding a staged index.
- Membership-changing commits still prepare complete in-memory maps before durable publication. At 100,000 rows, individual commits still allocate about 6 MB even when they append under 200 bytes. Review a small preallocated delta approach separately if these allocations dominate.
- Reopen replays the journal and rebuilds per-table membership. The 100,000-row benchmark observed slower reopen with P1 even though allocated bytes fell. Measure recovery and catalog load separately before choosing a data structure change.
- A change to a Mail flag still appends the whole stored body. A versioned Mail body split and bounded journal-frame streaming are separate options with distinct compatibility and recovery review requirements.
- The journal continues to grow with history. Phase C2 checkpointing and compaction remain future work.
