# Final benchmark methodology

The campaign measures Broiler.Data **PREVIEW** after C2. Production files are read-only inputs. The unique run directory contains the preflight state, executable hashes, worker commands and outcomes, raw files, statistical export, charts, and verification results. [Run directory](benchmark-runs/final-20261202T180900669Z/) · [Measured report](FINAL_BENCHMARK_REPORT.md) · [Coverage](FINAL_BENCHMARK_COVERAGE.md)

## Reproducibility and bounds

The baseline records the workspace and available submodule Git HEADs and porcelain status, production source digests for Data and Mail, a combined runner and test digest, and a digest over the historical result tree. Digests hash the sorted workspace-relative path and file bytes with NUL separators. The production IDs use the existing optimization runner's digest. The baseline intentionally records any preexisting working-tree edits. The campaign independently checks source and historical-file digests at the end.

The Data solution, Mail tests and StorageProbe were built in Release. The existing test executables and the win-x64 NativeAOT checkpoint, in-memory and journal smoke tests ran before the timed workers. The campaign also published the managed benchmark matrix as win-x64 NativeAOT and used the repo's MSVC build script for the native SQLite fixture. Native C linked the DLL shipped beside the managed SQLite build. The preflight queried SQLite's version and compile options directly from that DLL before running the comparisons.

Launch workers sequentially from the workspace. The campaign script invokes the existing runners and preserves each command and status. Reproduce into a newly created directory, leaving earlier outputs alone. Build commands and software versions are part of the preflight evidence. [Recorded worker orchestration](benchmark-runs/final-20261202T180900669Z/run-campaign.py) · [Build fingerprint and SQLite compile options](benchmark-runs/final-20261202T180900669Z/build-environment.json)

```powershell
dotnet build Broiler.Data/Broiler.Data.slnx -c Release
dotnet build Broiler.Mail/tests/Broiler.Mail.Tests/Broiler.Mail.Tests.csproj -c Release
dotnet build Broiler.Mail/eng/Broiler.Mail.StorageProbe/Broiler.Mail.StorageProbe.csproj -c Release
dotnet publish Broiler.Data/tests/Broiler.Data.AotBenchmark -c Release -r win-x64 -p:PublishAot=true
dotnet publish Broiler.Data/tests/Broiler.Data.Benchmark -c Release -r win-x64 -p:PublishAot=true
./Broiler.Data/tests/Broiler.Data.NativeSqliteBenchmark/build.ps1
```

In the recorded build, NuGet auditing was disabled and MSBuild shared compilation was disabled. The preflight validation logs preserve the test counters and smoke output. A reproduction requires fresh source and build fingerprints before timing. Use the runner commands from the final manifest to reproduce individual workers, including the limits and prepare settings. The optional EventPipe analyzer requires dotnet-trace and its TraceEvent libraries.

The matrix uses the campaign's explicit work directory on D: with a 2 GiB managed heap limit and a 1.5 GiB sampled work-directory cap. Worker deadlines are 90 seconds for QUICK, 210 for STANDARD, and 240 for FULL and EXTENDED. The established optimization, payload and checkpoint runners keep their own lower memory, disk and input caps and use the temporary directory logged in their manifests. The sampled caps limit logical disk usage at each poll. The managed heap cap excludes SQLite native allocations and other process memory. Older text-only workers have fixed datasets and deadlines.

The preflight forecast was tens of minutes for the complete sequential campaign. The large dataset and Mail workers dominate the upper bound. Only one benchmark worker runs at a time, and the work directories are disposable. FULL covers the entire size ladder. EXTENDED repeats the larger ladder for engines that passed million-row verification in FULL. A failed large case remains in the raw results, and the campaign continues with independent engines and fixtures.

## Sampling and validation

- Seven measured iterations follow one warmup where the matrix or application fixture supports them. Setup is one observation. The checkpoint matrix uses three measured trials after a smaller warmup. Bounded and diagnostic cases preserve their actual counts, including single observations. Legacy median-only output has no recoverable per-iteration dispersion.
- The cross-provider payload confirmation repeats the existing diagnostic across seven sequential sets of fresh workers. Each admitted case contributes one observation per run. It preserves the same logical input cap, fixture validation and phase boundaries. [Confirmation commands](benchmark-runs/final-20261202T180900669Z/confirm-payload.py)
- Export medians, nearest-rank P95, median absolute deviation, minimum, maximum, and sample count. With seven observations P95 is the observed maximum. Three and one observations have limited inferential value. Keep all raw measurements. Use independent environment repeats to establish small regressions.
- Validate the result count, content and ordering for each matrix query. Count and checksum all fixture fields after writes and reopen. Only summarize observations from datasets that completed their correctness checks. Keep incomplete fields, runner timeouts and failed validation visible in coverage.
- Use total query execution plus row consumption for comparison. The preview providers defer work at different points. Report execution-to-reader time independently when available. Reopen is the source fixture's timed boundary. ADO.NET open includes opening the store and catalog, while an indexed query can trigger a lazy index rebuild later. Checkpoint replay timing starts after the base image is loaded and includes its final flush.
- Throughput divides serialized operations by median elapsed time. It does not measure uncapped concurrent throughput. The database lease admits one cooperating owner. There are no concurrent benchmark comparisons in this campaign.
- Thread-allocated bytes for synchronous matrix operations and process-wide allocated bytes for Mail describe cumulative managed allocations. Process peak working set includes native allocations and earlier phases. Neither metric is a per-operation retained-memory total. SQLite managed counters omit its native memory.
- Journal append bytes describe file length deltas in uncheckpointed journal fixtures. Snapshot image length characterizes replacement volume. SQLite footprint includes measured sidecars. Process I/O byte counters and file lengths cannot establish physical media writes. C2 writer pause measures one waiting writer. It is not a production deadline.

## Comparisons

The primary matrix shares deterministic IDs and payloads, index definitions, SQL, write transaction boundaries, result consumption, and a seed of 1729. SQLite pooling is disabled. SQLite DELETE and WAL use verified `synchronous=FULL`, and WAL retains its default checkpoint behavior. Broiler V1 flushes replacement file contents and its journal flushes successful commit frames. Explicit C2 maintenance is benchmarked separately. These describe the tested I/O paths and do not establish equal machine-crash or storage-device guarantees.

The native C fixture uses 1,000 records, the prepared Variant B, the same native SQLite DLL, and a matching managed Variant B reference. Its timing and memory data stay separate from the managed matrix. Absolute times between the cohorts require additional parity checks for lifetime, SQL and result materialization. SQLite native COUNT has no Broiler counterpart in the fixture. The common positive-key lookup uses secondary indexes on logical IDs and does not measure SQLite rowid aliasing or primary-key uniqueness.

Each runtime uses Release and default runtime settings except for recorded heap limits. JIT versus NativeAOT comparisons pair the same managed matrix operation at the same size, engine and profile. Startup launches new processes, with the first recorded separately from seven repeats. OS cache state remains uncontrolled. The application fixture uses a real cache adapter and its own schema, batch and indexing behavior. Its application-level differences are distinct from raw engine timing. [Earlier fixture contract](BENCHMARK_METHODOLOGY.md)

Historical comparisons require an unchanged operation, dataset, size and timing boundary. They are labeled directly comparable when the recorded controls match, partially comparable when revisions or environmental details are missing, and not comparable across different workload boundaries. Even a direct fixture match from a different session does not control file cache, competing machine load or storage jitter.
