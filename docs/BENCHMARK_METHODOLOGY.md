# Benchmark methodology

Broiler.Data remains **PREVIEW**. The benchmark code lives under `tests` and `eng`. Each managed matrix worker runs one engine and runtime in its own process. Engines run sequentially. Every run directory is created exclusively, so an earlier result cannot be overwritten.

## Run profiles

| Profile | Matrix rows | Transaction operations | Optional cohorts |
|---|---|---|---|
| QUICK | 100, 1,000 | 1, 10 | Startup, 100-message Mail application smoke, legacy native comparison |
| STANDARD | 1,000, 10,000, 100,000 | 1, 10, 100, 1,000, 10,000 up to dataset size | Startup, recovery, 10,000/100,000-message Mail application and native comparison |
| EXTENDED | 100,000, 1,000,000 | Same as STANDARD | Recovery and large dataset measurements |
| FULL | 100, 1,000, 10,000, 100,000, 1,000,000 | Same as STANDARD | Supply built AOT, native C, Mail and crash workers to include every available cohort |

The harness uses Python 3.9 or later and the .NET 10 SDK. Example PowerShell commands start in the Broiler.Data repository.

```powershell
dotnet build Broiler.Data.slnx -c Release
python eng/run-benchmarks.py QUICK artifacts/bench-quick --startup
python eng/run-benchmarks.py STANDARD artifacts/bench-standard --startup --recovery tests/Broiler.Data.CrashTest/bin/Release/net10.0/Broiler.Data.CrashTest.dll
python eng/run-benchmarks.py STANDARD artifacts/bench-recovery --no-matrix --recovery tests/Broiler.Data.CrashTest/bin/Release/net10.0/Broiler.Data.CrashTest.dll
python eng/run-benchmarks.py EXTENDED artifacts/bench-extended --worker-seconds 900 --worker-mib 3000 --recovery tests/Broiler.Data.CrashTest/bin/Release/net10.0/Broiler.Data.CrashTest.dll
```

On Windows x64, build the existing native C executable against the exact SQLite DLL used by the JIT build, and publish the same managed matrix for NativeAOT.

```powershell
./tests/Broiler.Data.NativeSqliteBenchmark/build.ps1
dotnet publish tests/Broiler.Data.Benchmark -c Release -r win-x64 -p:PublishAot=true
python eng/run-benchmarks.py QUICK artifacts/bench-aot --aot-only --startup --aot tests/Broiler.Data.Benchmark/bin/Release/net10.0/win-x64/publish/Broiler.Data.Benchmark.exe
python eng/run-benchmarks.py FULL artifacts/bench-full --worker-seconds 900 --worker-mib 3000 --startup --aot tests/Broiler.Data.Benchmark/bin/Release/net10.0/win-x64/publish/Broiler.Data.Benchmark.exe --native tests/Broiler.Data.NativeSqliteBenchmark/bin/Release/sqlite_bench.exe --recovery tests/Broiler.Data.CrashTest/bin/Release/net10.0/Broiler.Data.CrashTest.dll
```

With a sibling Broiler.Mail checkout, build its probe in Release and supply its DLL. `--mail-only` skips the matrix so larger application runs can have a separate deadline.

```powershell
dotnet build ../Broiler.Mail/eng/Broiler.Mail.StorageProbe -c Release -p:PublishAot=false
python eng/run-benchmarks.py STANDARD artifacts/bench-mail --no-matrix --mail-app ../Broiler.Mail/eng/Broiler.Mail.StorageProbe/bin/Release/net10.0/Broiler.Mail.StorageProbe.dll --mail-rows 10000 --worker-seconds 210
python eng/summarize-benchmarks.py artifacts/bench-standard --chart artifacts/bench-standard/scaling.svg
```

Provide `--baseline <run-directory> --threshold 0.20` to emit median latency advisories for matching profile, engine, runtime, row count and operation. It leaves the exit code to execution and correctness failures. Compare runs only across the same fixture revision and hardware, and inspect raw samples before treating a warning as a regression. The current disk budget is a sampled limit on the managed workers' explicit working directories. A write between polls can overshoot it. Use a disposable volume with a quota for a hard limit. External legacy harnesses have fixed datasets and process deadlines.

## Measurement and equivalence

- The fixture uses sequential logical IDs, a unique pseudorandom logical key, 64 reused secondary-index values, deterministic timestamps and headers, nullable text of varying lengths, and bodies ranging from 128 to 2,048 bytes. Inserts shuffle with seed 1729 at 10,000 rows and above. Both providers receive identical data, parameter values and SQL. Logical IDs and random keys use secondary indexes in both providers. This isolates indexed-key lookup from SQLite's rowid and uniqueness mechanisms.
- SQLite connections disable pooling and verify `synchronous=FULL` and the selected DELETE or WAL mode. SQLite WAL uses its default automatic checkpoint policy. Broiler V1 flushes replacement file contents and Broiler C1 flushes journal frames. The durability settings describe API behavior and the measured I/O path. OS-crash and power-loss guarantees are outside this comparison.
- A steady-state case gets one discarded warm-up and seven measured trials. Median, nearest-rank P95 and median absolute deviation are reported. At seven trials P95 is the maximum. Setup is recorded separately as one end-to-end observation. Reopen is measured with fresh unpooled connections on the same resulting file. Startup uses separate processes with one first observed launch and seven repeated launches. The OS file cache is uncontrolled. The process measurement includes startup and teardown, and the worker separately records database initialization and first query. JIT settings use runtime defaults unless environment overrides appear in raw results.
- Query execution ends when the reader is returned. Total time includes consuming every row and hashing its values into a deterministic count and digest. Because providers can defer different amounts of work to reader consumption, use total time for cross-engine comparisons. Each operation is validated against a model built independently from returned data. Ordered cases also verify sequence. Native aggregates have numeric-result checks. Setup and final reopened state validate all fields, including nullable text and BLOBs.
- Write timing includes the defined transaction and row operations. The commit column is the explicit Commit or Rollback call; implicit commit cost is included in autocommit total time. Post-operation checks and restoration happen outside the measured interval. Restorations intentionally remain in the journal and affect later footprint and reopen cost. At the end, the fixture verifies the closed and reopened database matches the original logical state. Throughput divides the operation count by the median of one sample. It is an inverse-latency estimate for serial calls.
- Raw samples record allocation on the synchronous worker thread and cumulative process peak working set. The Mail application cohort uses process-wide allocations across async calls. File growth is the net on-disk length delta across files observed at the measurement boundary, with SQLite sidecars included. C1 growth directly counts appended frame bytes. V1 effective commits write a complete snapshot whose size is the observed main-file length. File growth and file lengths cannot establish device write bytes or the physical cost of SQLite's in-place operations.
- The C fixture and original provider comparison are a separate 1,000-row cohort. Use the matched prepared variant and verify its workload before comparing any operation. Broiler.Mail has two separate cohorts: synthetic SQL from the original Data harness and application-level calls through the Mail cache factory. They use distinct results and are not interchangeable with matrix operations.
- Every run writes raw JSON Lines or the legacy harness log, plus a manifest with commands, process outcome, hardware/runtime observations and bounds. Preserve the manifest with the samples. A failed operation emits its error and invalidates later cases at that dataset size. A worker deadline preserves its completed rows and marks remaining work incomplete.

[Managed fixtures](../tests/Broiler.Data.Benchmark/MatrixFixture.cs) · [Runner](../eng/run-benchmarks.py) · [Limitations](BENCHMARK_LIMITATIONS.md)
