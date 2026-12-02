# Append-only transaction journal architecture

Status is **PREVIEW, Phase C1**. The journal is an opt-in file-store format. The existing V1 snapshot writer remains the default for new and existing snapshot-only files.

This document records the C1 layout and its original measurements. P1 uses SCH2 for journal-backed membership changes, and C2 adds a versioned checkpoint container and explicit maintenance. [P1 results](OPTIMIZATION_P1_RESULTS.md) · [C2 checkpoint layout](CHECKPOINT_ARCHITECTURE.md)

## Layout and compatibility

Enable journaling with `new FileKeyValueStore(path, useJournal: true)` or `Journal=true` in a file-backed ADO.NET connection string. A subsequent open detects the journal format even without the option. Broiler.Mail can open either format at its existing path, and its default storage selection stays unchanged. An older Broiler.Data binary rejects journal containers. Back up the closed V1 file before opting in, and stop all old clients before opening or converting a database.

The configured database path holds one authoritative file. Journal activation writes a new container in the same directory, copies the validated V1 image into it byte for byte, flushes it, closes the streams, and replaces the original. For a new path, the regular empty V1 image is first created. There is no independent log to lose, pair with the wrong snapshot, or copy separately. The stable `.lock` file carries ownership only. Its handle is released at close and its pathname remains. Back up or copy the closed database at the configured path.

## Binary format

All integers are little-endian. SHA-256 digests are 32 bytes. Magic and marker strings are literal ASCII.

| Container offset | Bytes | Value |
|---:|---:|---|
| 0 | 4 | `BRDJ` |
| 4 | 4 | Unsigned format version, currently 1 |
| 8 | 8 | Signed byte length of embedded snapshot, at least 52 and at most Int32.MaxValue |
| 16 | 32 | Digest of the embedded V1 snapshot content, equal to its existing SHA-256 trailer |
| 48 | 16 | Random journal generation identity |
| 64 | 32 | SHA-256 of bytes 0 through 63 |
| 96 | Snapshot length | Complete V1 `BRDF` snapshot, including its initial signature and final digest |
| After snapshot | Variable | Consecutive transaction frames, or EOF for an empty journal |

Each transaction uses a 52-byte frame header, payload, and 36-byte footer.

| Frame offset | Bytes | Value |
|---:|---:|---|
| 0 | 4 | `TXN1` |
| 4 | 8 | Unsigned consecutive sequence, starting at 1 |
| 12 | 4 | Signed payload length |
| 16 | 4 | Signed operation count |
| 20 | 32 | SHA-256 of header bytes 0 through 19 |
| 52 | Payload length | Operations described below |
| After payload | 32 | SHA-256 of generation bytes, the full frame header, and the payload, in that order |
| After frame digest | 4 | `CMIT` |

An operation has a 32-bit key length and a 32-bit value length, followed by the strict UTF-8 key and the value. Value length -1 encodes deletion, and zero encodes a present empty value. Empty keys are supported. A frame cannot repeat a key or contain trailing bytes after the declared operations. C1 limits are 64 KiB per encoded key, 32 MiB per value, 64 MiB per frame payload, 1,000,000 operations per frame, and 4 GiB total container length. It rejects a write that would exceed a limit before appending. The format uses length checks and digests for accidental corruption and wrong-generation detection. They provide no authentication against an adversary with write access.

## Commit and visibility

1. The existing table and store transactions stage changes, including row membership and catalog metadata. The file store receives one normalized set of puts and deletes. Empty/effectively empty storage transactions and rollback append zero bytes.
2. Under the file-store lock, build and validate the frame and reserve dictionary capacity. Legacy V1 still uses its existing snapshot path.
3. Append the frame header, its payload and digest, and the final commit marker. Flush the file with `FileStream.Flush(flushToDisk: true)`.
4. Apply the prepared delta to the in-memory dictionary while holding the same lock. The table transaction then publishes its prepared membership data and maintains built-in indexes before notifying public observers. Public observer failures remain isolated.
5. On an append, flush, or uncertain publication error, fault the live store. Close and reopen to resolve the actual result. A complete valid frame may survive an error or interrupted acknowledgement. Automatic retries of business operations are unsafe without checking recovered state.

Ordinary commits append only the frame bytes. They never rewrite the embedded snapshot. Updates still serialize an entire row value, and membership changes still serialize the table's ID list. The session model remains one cooperating writer on the same local lock-file identity. Existing raw readers retain their immutable value buffers. The journal adds no cross-session isolation or stronger table/query concurrency guarantees.

[Recovery protocol and measurements](JOURNAL_RECOVERY.md) · [File-store boundary](../src/Broiler.Data.File/FileKeyValueStore.cs) · [Journal codec](../src/Broiler.Data.File/TransactionJournal.cs)
