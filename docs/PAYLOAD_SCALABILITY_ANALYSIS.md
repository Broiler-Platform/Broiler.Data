# Payload scalability and allocation diagnosis

**PREVIEW.** The 10,000-message Broiler.Mail allocation result comes from repeatedly scanning and materializing transaction-visible rows during summary existence checks. The import contains **zero body bytes and zero attachment bytes**. The verified repeat allocated **17.982 GB** for **782,336 bytes of logical metadata**. A controlled replay measured **17.942 GB** inside the 10,000 existence queries alone. Sampled allocation stacks independently identify record deserialization and transaction-visible ID enumeration.

## Existing fixtures

- The application benchmark imports 10,000 summaries into four folders in 20 batches of 500. Its import timer includes summary-object construction in the original benchmark. A separate later step saves one 2,048-byte ASCII plain-text body and no inline data or attachment content. Initial import performs one existence SELECT and one INSERT per message, plus a mailbox-head DELETE and INSERT per batch. That gives 20,040 SQL statements and 20 commits on the Broiler path. The current diagnostic separates fixture construction, which allocated 2,160,712 bytes. It measured 1,522,336 stored Broiler message-record bytes and 80,185 bytes for the final messages schema and membership value. The latter is stored again when membership changes. [Original app fixture](../../Broiler.Mail/eng/Broiler.Mail.StorageProbe/MailBenchmark.cs) · [Import path](../../Broiler.Mail/src/Broiler.Mail.Infrastructure/Persistence/BroilerDataMailCache.cs#L163)
- The earlier synthetic 1,000-row Mail SQL cohort assigns the same 2 KiB binary input buffer to 200 rows, for **409,600 logical body bytes**, and writes no attachment bytes. Counting its text, integer and flag fields yields 557,093 total logical input bytes and 583,893 derived REC1 bytes. It issues 1,000 INSERT statements in two transactions with no existence lookup during import. [Synthetic fixture](../tests/Broiler.Data.Benchmark/Program.cs)
- The corrected generic benchmark matrix stores one BLOB per ten rows and cycles through 128, 256, 512, 1,024 and 2,048 bytes. Its first trial fixture had a fixed-size BLOB, as documented in its run history. The table below counts the corrected fixture's UTF-8 fields, 64-bit integers and BLOB bytes from the generator. REC1 bytes include the null bitmap, magic and variable-length prefixes and exclude keys, schema, journal and page overhead. SQLite native row encodings were not decoded. [Fixture](../tests/Broiler.Data.Benchmark/MatrixFixture.cs) · [REC1 serializer](../src/Broiler.Data.Tables/RecordSerializer.cs)

| Generic fixture rows | BLOB bytes | All logical bytes | Derived Broiler REC1 bytes |
|---:|---:|---:|---:|
| 100 | 7,936 | 19,428 | 20,688 |
| 1,000 | 79,360 | 192,562 | 205,162 |
| 10,000 | 793,600 | 1,927,715 | 2,053,715 |
| 100,000 | 7,936,000 | 19,275,329 | 20,535,329 |

## How to reproduce

From the checkout containing both repositories, build Release and run the bounded diagnostic. It uses Python 3.10 or later. Each mode gets a separate sequential worker. Per-phase counters are single diagnostic observations, separate from the seven-trial performance baseline in the benchmark report.

```powershell
dotnet build Broiler.Data/Broiler.Data.slnx -c Release
dotnet build Broiler.Mail/eng/Broiler.Mail.StorageProbe -c Release -p:PublishAot=false
python Broiler.Data/eng/run-payload.py artifacts/payload-run --mail-app Broiler.Mail/eng/Broiler.Mail.StorageProbe/bin/Release/net10.0/Broiler.Mail.StorageProbe.dll --max-input-mib 24 --managed-heap-mib 512 --disk-mib 192 --worker-seconds 180
```

The runner bounds logical input per added group, sets a .NET managed-heap cap, and samples the working directory against its disk limit, including nested Mail data. The heap cap applies to managed memory. Peak process working set is observed separately. Disk sampling can overshoot between polls. The result directory is created exclusively. Verified cases carry a separate gate in the flattened CSV. The initial run is retained because its 10,000-message checks used an invalid page size for both adapters. The corrected probe verifies flag and deletion state with a valid one-row page. [Verified manifest](benchmark-runs/payload-verified/manifest.json) · [Detailed CSV](benchmark-runs/payload-verified/summary.csv) · [Initial attempt](benchmark-runs/payload-diagnostics/manifest.json)

## Allocation diagnosis

Logical Mail metadata counts a 16-byte account, 8-byte epoch, 4-byte UID, 8-byte timestamp, four one-byte flags and UTF-8 folder, sender and subject text. The logical count excludes database formatting. Allocation amplification divides cumulative allocations for the measured operation by its logical input.

| Initial summaries | Logical bytes | C1 allocated bytes | C1 bytes/message | C1 amplification | SQLite allocated bytes | SQLite amplification |
|---:|---:|---:|---:|---:|---:|---:|
| 100 | 7,628 | 2,071,088 | 20,711 | 271.5× | 486,384 | 63.8× |
| 1,000 | 77,240 | 160,090,048 | 160,090 | 2,072.6× | 3,781,032 | 49.0× |
| 10,000 | 782,336 | 17,982,218,368 | 1,798,222 | 22,985.3× | 37,407,776 | 47.8× |

The 10,000-summary C1 phase appended **2,672,821 bytes** and ended with a **2,674,256-byte** file. Its peak working set through import was **78,069,760 bytes**. GC collection deltas were **1,214 / 275 / 197** for generations 0, 1 and 2. Cumulative allocated bytes measure churn across collections. Neither file size nor peak working set approaches 17.98 GB.

The control runs used the real Mail schema, prepared existence SQL, 500-row batches and the same sequence of new summaries. They omitted mailbox-head writes and application wrapper work so the counters isolate selected phases.

| Control scope | Operations | Cumulative allocation |
|---|---:|---:|
| Existence lookup, with lookup | 10,000 | 17,941,937,688 B |
| INSERT, with lookup | 10,000 | 21,681,064 B |
| Commit, with lookup | 20 | 14,946,016 B |
| INSERT, without lookup | 10,000 | 21,684,424 B |
| Commit, without lookup | 20 | 14,936,392 B |

At 10,000 loaded messages, 100 identical misses allocated **88.08 MB outside a transaction** and **368.31 MB inside**. The committed Mail UID index is nonunique across folders and this multi-column predicate can still require filtering and decoding. The transaction view avoids candidates from committed-only indexes to preserve staged visibility. It builds and sorts the visible ID set for each lookup, then evaluates the projected predicate fields against staged records or decodes committed ones. In the initial import, enumeration traverses up to 9,999 rows per missed lookup, or 49,995,000 visible-row positions across the growing table. The allocation captured below comes largely from decoding predicate values and creating transient rows. [Query execution](../src/Broiler.Data.Query/Query.cs#L244) · [ID enumeration](../src/Broiler.Data.Tables/TableTransaction.cs#L232) · [Controlled probe](../../Broiler.Mail/eng/Broiler.Mail.StorageProbe/MailLookupProbe.cs)

An EventPipe trace sampled only the marked application import. Of **17.986 GB of sampled allocation weight**, **99.7%** had `SqlEngine.ExecuteSelect` on the stack, **86.5%** had `RecordSerializer.Deserialize`, and **11.1%** had `TableTransaction.GetRecordIds`. These weights are inclusive and can overlap. Leading sampled types included strings (6.165 GB), object arrays (5.762 GB), boxed Int64 values (2.192 GB), and records (1.447 GB). Large-kind ticks carried 0.930 GB of sampled weight, of which 0.922 GB included ID enumeration. Those ticks are evidence of large temporary buffers. They are not an exact LOH byte census or a retained-heap measurement. The untraced control counters and traced call stacks agree on the source of the allocation. [Sample weights](benchmark-runs/payload-verified/allocation-samples.csv) · [Traced worker counters](benchmark-runs/payload-verified/profile/trace-worker.jsonl) · [Tracing tool](https://learn.microsoft.com/en-us/dotnet/core/diagnostics/dotnet-trace)

To repeat the sampled profile, run the storage probe under `dotnet-trace collect --profile gc-verbose --providers Broiler-PayloadProbe --duration 00:01:00 --output mail-import.nettrace -- dotnet <StorageProbe.dll> --trace-mail-import <isolated-work-directory> <new-raw.jsonl>`. The analyzer uses the TraceEvent assemblies shipped with the installed tool. Build `eng/PayloadTraceSummary` with `-p:TraceToolDir=<directory containing TraceEvent DLL>`, then pass the trace and a fresh CSV path to its Release DLL. The binary trace stays in the local artifacts directory. The CSV and marked worker counters are preserved in the report. [Analyzer](../eng/PayloadTraceSummary/Program.cs)

## Payload sensitivity and persistence

The binary matrix tried 1, 32 and 256 rows at each body size, plus a seeded transaction-size axis. Each engine passed **23 cases** and skipped **five** above the 24 MiB logical-input limit. The five skipped cells were 256 × 100 KiB, 32 and 256 × 1 MiB, and 32 and 256 × 5 MiB. The fixture reuses a prebuilt deterministic input buffer across rows. Every successful case reopens and checks the full indexed row range, all UIDs, null handling and a SHA-256 digest for every BLOB. For C1 and V1, serialized record and membership lengths come from the reopened key-value store.

| C1 single-row body size | Logical input B | REC1 B | Stage allocated B | Commit allocated B | Journal append B |
|---|---:|---:|---:|---:|---:|
| None | 26 | 35 | 3,880 | 1,576 | 226 |
| 1 KiB | 1,050 | 1,063 | 6,928 | 2,600 | 1,254 |
| 10 KiB | 10,266 | 10,279 | 34,576 | 11,816 | 10,470 |
| 100 KiB | 102,426 | 102,439 | 311,056 | 103,976 | 102,630 |
| 1 MiB | 1,048,602 | 1,048,615 | 3,149,584 | 1,050,152 | 1,048,806 |
| 5 MiB | 5,242,906 | 5,242,919 | 15,732,496 | 5,253,808 | 5,243,110 |

At 5 MiB, staging grows by roughly three payload copies. Source performs a schema-validation clone, copies bytes into a REC1 buffer, then clones that buffer into the staged store. C1 allocates the encoded frame at commit, close to one additional copy. Snapshot mode had the same staging cost and allocated 8,390,760 bytes during its 5 MiB commit in this run. SQLite reported about 1.2 KB of managed stage allocations for the already allocated input. Its provider binds into native SQLite, so managed counters cannot measure native copying or allocation. [Schema clone](../src/Broiler.Data.Tables/SchemaValidator.cs#L92) · [Staged store copy](../src/Broiler.Data.Core/StagedStoreTransaction.cs#L40) · [Journal preparation](../src/Broiler.Data.File/TransactionJournal.cs)

Windows process write-transfer counters recorded **5,243,110 bytes** for C1 and **5,243,200 bytes** for V1 staging plus commit of the 5 MiB row. SQLite DELETE recorded **5,272,624 bytes**, and WAL recorded **10,549,344 bytes** over the same phases. The SQLite rows include spill during staging. SQLite WAL sidecars and close-time checkpoint work make live file size and closed size different. These counters are process-level I/O transfers, with no device-layer tracing. They cannot establish physical disk writes.

The C1 5 MiB case reported **17.95 MB** of managed memory after a forced collection with the connection open. Last-GC LOH size was **26.97 MB**, which includes space after GC and can include fragmentation. The collection follows earlier cases in the same worker, so pool high-water effects and live fixture objects can contribute. Retained memory, LOH size and process peak working set are reported separately from allocation traffic. [Per-phase results](benchmark-runs/payload-verified/summary.csv)

## Transaction-size and index sensitivity

The following C1 cases each start with 10,000 committed metadata rows. The timed miss looks for an absent UID once. The committed indexed miss allocated **2,264 bytes**. Inside the transaction before staging any changes, the same miss allocated about **1.405 MB**. Adding 10,000 staged records raised the miss to **1.905 MB**, even though the query returns zero rows.

| Added rows per transaction | Stage allocated B/row | Commit ms | Transaction miss after staging ms | Journal append B | Final membership B | Reopen ms |
|---:|---:|---:|---:|---:|---:|---:|
| 1 | 3,704 | 1.188 | 9.495 | 80,230 | 80,060 | 3.469 |
| 10 | 1,378 | 1.382 | 8.433 | 80,851 | 80,132 | 3.239 |
| 100 | 1,177 | 1.609 | 7.300 | 87,061 | 80,852 | 3.634 |
| 1,000 | 1,152 | 3.709 | 7.600 | 149,161 | 88,052 | 3.845 |
| 10,000 | 1,138 | 22.814 | 11.270 | 770,161 | 160,052 | 5.644 |

Batching amortizes fixed storage, statement and membership work. Inserting a single 35-byte REC1 row still appended 80,230 bytes to C1 because the membership value includes the existing 10,000 IDs. At 10,000 added rows, the indexed commit allocated 5,371,344 bytes versus 4,171,344 bytes without an index, and measured 22.814 versus 13.819 ms. That is a paired diagnostic on this fixture, with no latency confidence interval. The raw results include indexed and unindexed observations for all four persistence modes. Reopen is the connection-open boundary. Broiler replays the journal and loads rows at open. SQLite lazy row retrieval occurs in the subsequent untimed checksum verification.

## Real Mail body and cache operations

Both Mail adapters passed **eight cases** and skipped the 5 MiB HTML case. Body tests use HTML so 100 KiB and 1 MiB fit the shared decoded-body limits. The Broiler adapter caps HTML at 1,280,000 characters, a single inline image at 1 MiB and JSON at 8 MiB. Inline variants store 64 KiB of actual binary resource data, which JSON encodes as base64. This is separate from regular attachment descriptors, retained MIME or attachment streaming. Folder moves have no equivalent Broiler.Data cache API, so they are marked unsupported in the paired workload.

| Real Mail body phase | Rows | Body and inline input B | C1 allocated B | SQLite allocated B | C1 append B |
|---|---:|---:|---:|---:|---:|
| 1 KiB HTML | 32 | 32,768 | 1,867,360 | 634,304 | 50,679 |
| 10 KiB HTML | 32 | 327,680 | 7,834,080 | 863,880 | 345,591 |
| 100 KiB HTML | 32 | 3,276,800 | 68,887,520 | 4,295,144 | 3,294,711 |
| 1 MiB HTML | 4 | 4,194,304 | 31,513,784 | 8,461,960 | 4,196,540 |
| 10 KiB HTML + 64 KiB inline | 4 | 303,104 | 2,595,992 | 617,792 | 393,008 |

The cache probe verifies page order, body or inline checksum on reopen, read/unread updates, summary synchronization and deletion. After storing a 1 MiB body, a single C1 mark-read call allocated **6,312,104 bytes** and appended **1,049,133 bytes**. The update replaces the full stored row, so the existing body is copied and emitted again even though the logical change is a flag. SQLite's managed mark-read allocation was 45,784 bytes on that fixture. Aggregate counts, latency, allocated bytes, file footprint and GC deltas for these phases are in the raw exports. This payload-dependent cost is separate from the metadata-only allocation finding. [Broiler cache observations](benchmark-runs/payload-verified/mail-journal.jsonl) · [SQLite cache observations](benchmark-runs/payload-verified/mail-sqlite.jsonl)

## Correctness and next measurements

All **183 Broiler.Data unit tests**, **11 integration tests**, and **13 focused Broiler.Mail cache tests** passed. New tests verify digest-preserving 5 MiB reopen and rollback under V1 and C1, index consistency across rollback, and three controlled process terminations with a 5 MiB journal payload. Two kills leave partial frames, and the post-flush kill preserves the complete payload. Mail tests check a 1 MiB HTML body and 1 MiB binary inline resource through reopen with both adapters. These tests establish process-crash behavior at tested boundaries. Machine-crash and power-loss behavior remain unverified.

Profile a transaction-aware candidate strategy or a keyed upsert first. Any new approach needs tests that preserve read-your-own-writes and distinguish committed candidates from staged rows. Separately measure changes that avoid full membership-value writes and reduce the three large-payload staging copies. Evaluate checkpointing against journal size and reopen time after those measurements. The observed allocation spike is dominated by the query path, so reducing the journal size alone cannot address it. This task changed tests, benchmarking, and reporting only.
