# Checkpoint architecture

Broiler.Data remains **PREVIEW**. C2 keeps the embedded snapshot and the journal at the same authoritative pathname used by C1. A checkpoint streams the committed key/value image into one sibling candidate, validates it, and installs it at that pathname. The stable lock file carries ownership across the whole operation.

## What the checkpoint contains

The file-store dictionary is authoritative after replay and after a successful commit flush. A checkpoint captures that dictionary and the journal's last committed sequence, C, under the store lock. It includes every committed value, including row payloads, the table catalog, table schema, next record IDs, and index definitions. SCH1 retains its authoritative membership list. SCH2 retains its next ID and derives membership from record keys. Indexes rebuild from the same committed records. Pending store transactions are rejected. Raw readers holding immutable payloads may continue reading those values.

The checkpoint creates a new random journal generation and embeds a complete BRDF V1 snapshot. It carries C even when the new suffix contains no frames. The first subsequent append is C+1 under the new generation.

## Checkpointed container header

All integers are little-endian. The C1 v1 container header remains 96 bytes. The C2 v2 header is 104 bytes. The byte layout of BRDF snapshots and TXN1 frames remains unchanged.

| Offset | Bytes | Value |
|---:|---:|---|
| 0 | 4 | BRDJ magic |
| 4 | 4 | Container version, unsigned 2 |
| 8 | 8 | Embedded snapshot size including BRDF digest |
| 16 | 32 | Digest of the BRDF snapshot content |
| 48 | 16 | Random journal generation |
| 64 | 8 | Unsigned last transaction sequence included in the snapshot |
| 72 | 32 | SHA-256 of bytes 0 through 71 |
| 104 | Variable | Complete BRDF snapshot followed by any newer TXN1 frames |

An uncheckpointed C1 container continues to use version 1 and starts replay at 1. Version 2 starts replay at C+1. Frame digests bind frames to the file generation. Unsupported versions fail open. A C1-only binary rejects v2, so upgrade all readers before checkpointing. Snapshot-only files remain in their original format.

## State machine

| State | Action | Recovery authority |
|---|---|---|
| Requested | Acquire the store lock and reject an active transaction | Current main path |
| Captured | Hold C and the existing committed dictionary steady | Current main path |
| Preparing | Create the sibling named for the current journal generation and stream an image | Current main path |
| Written | Write the new header and flush the candidate to disk | Current main path |
| Verified | Verify header digest, snapshot length, sequence, and payload digest with bounded scratch | Current main path |
| Installing | Close the original append handle while retaining the lock and replace the main pathname | Old or new complete image at the main path |
| Installed | Adopt the already-open candidate append handle at EOF | New image at the main path, including C |
| Transitioned | Release the store lock after the writer handoff and cleanup | New image and subsequent frames starting at C+1 |

Under the tested process-crash model, the publication boundary is successful same-directory replacement of the main pathname. Through candidate flush and validation, the old journal remains untouched and authoritative. The new image needs no other file to recover. The replacement and writer handoff are one serialized operation. No later commit can append to the superseded generation.

The checkpoint writer streams existing values directly and uses bounded key and checksum scratch for normal journal keys. Opening a BRDF image still uses the existing snapshot reader and its image-sized pooled buffer. The operation holds the store lock for the whole measurement, write, verification, installation and handoff. This gives an explicit writer pause and avoids a second in-memory database copy. See the [recovery decision table](CHECKPOINT_RECOVERY.md) and [implementation](../src/Broiler.Data.File/FileKeyValueStore.Checkpoint.cs).
