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

An eligible call acquires the store lock, writes and verifies the new image, and cuts over synchronously. An active transaction, an observer callback, a reentrant store callback, a faulted store, or a store without journaling rejects maintenance. The observer guard also applies to work queued by an observer with the normal flowing execution context. Recover a faulted commit session by closing and reopening before requesting maintenance again. Ordinary checkpoint I/O failures leave the original writer usable. An unresolved replacement outcome requires reopening before any more operations.

## Scheduling choices

| Policy | Decision |
|---|---|
| Explicit checkpoint between write batches | Selected. The caller sets its pause window and temp limit and can handle maintenance errors independently of commits. |
| Graceful-close checkpoint | Omitted. It ties close latency and error handling to a potentially long write, and a long-lived cache may rarely close. |
| Automatic journal-byte threshold | Available through an explicit call with a minimum byte count. Automatic triggering inside transactions or commits was omitted. |
| Transaction-count threshold | Omitted. The same number of frames can contain very different amounts of data. |
| Estimated replay-work threshold | Omitted. The replay loop's time depends on frame shapes, flush, and the device. Measuring and retaining extra estimates is unnecessary for the initial policy. |

Schedule the call in the same writer control flow after each bounded batch or at a known quiet point. With one check after each successful commit, the suffix is below the configured threshold after each successful check. Just before the check it can exceed the threshold by at most the size of the latest frame. With wider batches of unchecked commits, the bound includes their aggregate bytes. This is a caller-controlled growth bound. The engine retains the existing four-GiB format limit and surfaces errors if no maintenance runs.

Since the operation is synchronous and explicit, an eligible call between writes gets a maintenance window independent of update count. The lock has no starvation guarantee for arbitrary competing threads. There are no background workers, automatic retries, or maintenance on commit, close, or recovery. A one-megabyte BLOB can cost far more than a small update. Set the journal threshold relative to observed replay time, available disk headroom and the full snapshot pause.

See the [C2C measured pause and resource use](OPTIMIZATION_C2C_RESULTS.md), [rotation protocol](JOURNAL_COMPACTION.md), and [failure outcomes](CHECKPOINT_RECOVERY.md).
