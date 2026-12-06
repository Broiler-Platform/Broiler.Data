# Checkpoint maintenance

Broiler.Data remains **PREVIEW**. Call synchronous maintenance on the file store or an open file-backed ADO.NET connection between transactions.

```csharp
using var connection = new BroilerConnection("Data Source=mail.bdb;Journal=true");
connection.Open();
bool installed = connection.Checkpoint(
    minimumJournalBytes: 32L * 1024 * 1024,
    maximumTemporaryBytes: 256L * 1024 * 1024);
```

The minimum applies to the transaction suffix alone. An empty or smaller suffix returns false without creating a candidate. The temporary limit includes the journal container header and the full next snapshot. A candidate larger than the limit fails before file creation and leaves the existing database usable. The defaults are a minimum of one byte and no caller-imposed maximum. The BRDF image size limit still applies. Allow disk headroom for the existing database plus this one candidate. Disk exhaustion may still produce an I/O failure even with a configured byte limit.

A legacy-journal checkpoint holds the store lock through verification and cutover.
A large-journal checkpoint holds it while capturing committed value locations,
then releases it while writing and verifying the candidate. At publication, the
store reacquires the lock and installs the candidate only if its generation and
commit sequence still match and no transaction is active. A concurrent commit or
active transaction makes the attempt return false. Retry during a quiet interval.
The store keeps its database lease until any staging operation has finished
cleanup, including when the caller disposes the store. A call stays synchronous
in both formats. An active transaction, an observer callback, a reentrant store callback, a faulted store, or a store without journaling rejects maintenance. The observer guard also applies to work queued by an observer with the normal flowing execution context. Recover a faulted commit session by closing and reopening before requesting maintenance again. Ordinary checkpoint I/O failures leave the original writer usable. An unresolved replacement outcome requires reopening before any more operations.

## Snapshot export and database file limits

An open file-backed ADO.NET connection can export a verified standalone database
between transactions. The target directory must exist and the destination must be
new. The export holds the writer lock through serialization and verification.
Journal-backed databases export a compact journal container with a new generation.

```csharp
connection.SetMaximumFileBytes(256L * 1024 * 1024);
connection.ExportSnapshot(backupPath, maximumBytes: 256L * 1024 * 1024, cancellationToken: token);
```

The current open store enforces the configured limit before appending a journal
frame or publishing a replacement snapshot. Opening an existing file above the
limit leaves it readable. A checkpoint that brings the resulting file below the
limit can still run if it fits the separate temporary-space budget. The limit
does not reserve disk space or account for other files. The caller must allow
space for both the active database and any candidate or export.

Snapshot reads verify checksums and load entries incrementally without reserving
a whole-file byte buffer. The in-memory key-value set and existing on-disk format
limits still bound capacity.

## Large journal format

Set `Large Journal=true` when creating a file-backed database that needs more
than the 4 GiB legacy journal limit. This explicitly selects BRDJ version 3,
which supports up to 16 GiB including the header, snapshot, and journal suffix.
Existing journals retain their version, and older readers reject version 3.

The store indexes the locations of committed values and verifies the snapshot
and journal during open. Reads fetch individual values from the authoritative
file. Checkpoint and export stream values into a verified candidate, and
checkpoint switches the location index with the installed generation. Memory
still grows with the number of keys and the size of an active transaction or
query. Each journal value is limited to 32 MiB and each frame to 64 MiB. Plan
space for a full candidate on the same volume before calling checkpoint.

The capacity probe writes, reopens, checkpoints, exports, and verifies a database
of 1,022 deterministic 16 MiB values. It requires roughly 33 GiB of free space on
the temporary volume and removes its own test files after the run. From the
Broiler.Data checkout, run:

```powershell
dotnet run -c Release --project tests/Broiler.Data.Benchmark -- --large-journal-capacity 1022
```

The writer-pause probe starts a writer during capture and another during installation.
It reports the two transaction-admission waits separately from the total checkpoint
duration and verifies the checkpointed payloads. Run it from the Broiler.Data checkout:

```powershell
dotnet run -c Release --project tests/Broiler.Data.Benchmark -- --large-checkpoint-pause artifacts/checkpoint-pause
```

## Scheduling choices

| Policy | Decision |
|---|---|
| Explicit checkpoint between write batches | Selected. The caller sets its pause window and temp limit and can handle maintenance errors independently of commits. |
| Graceful-close checkpoint | Omitted. It ties close latency and error handling to a potentially long write, and a long-lived cache may rarely close. |
| Automatic journal-byte threshold | Available through an explicit call with a minimum byte count. Automatic triggering inside transactions or commits was omitted. |
| Transaction-count threshold | Omitted. The same number of frames can contain very different amounts of data. |
| Estimated replay-work threshold | Omitted. The replay loop's time depends on frame shapes, flush, and the device. Measuring and retaining extra estimates is unnecessary for the initial policy. |

Schedule the call in the same writer control flow after each bounded batch or at a known quiet point. With one check after each successful commit, the suffix is below the configured threshold after each successful check. Just before the check it can exceed the threshold by at most the size of the latest frame. With wider batches of unchecked commits, the bound includes their aggregate bytes. This is a caller-controlled growth bound. The selected journal format limit still applies.

Schedule maintenance independently of update count and leave a quiet interval for large-journal publication. The lock has no starvation guarantee for arbitrary competing threads. There are no background workers, automatic retries, or maintenance on commit, close, or recovery. A one-megabyte BLOB can cost far more than a small update. Set the journal threshold relative to observed replay time, available disk headroom and the full snapshot pause.

See the [C2C measured pause and resource use](OPTIMIZATION_C2C_RESULTS.md), [rotation protocol](JOURNAL_COMPACTION.md), and [failure outcomes](CHECKPOINT_RECOVERY.md).
