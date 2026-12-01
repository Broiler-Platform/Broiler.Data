# MVP-1 Specification: Persistent Key-Value Storage

## 1. Overview and Objective

**MVP-1** introduces persistent, file-backed storage to `Broiler.Data` via `Broiler.Data.File`. It provides a fully managed, zero-dependency implementation of `IKeyValueStore` named `FileKeyValueStore`.

The file-backed store persists binary-safe keys and values across process restarts, detects malformed and truncated files, prevents silent corruption, enforces single-writer file locking, and provides atomic file updates.

---

## 2. Storage Strategy Evaluation & Decision

Two minimal approaches were evaluated for MVP-1:

### Approach A: Snapshot-Based Storage with Atomic File Replacement (Selected)
- **Mechanism:** On each mutating operation (`Put`, `Delete`), an in-memory dictionary is updated, and a complete snapshot is written to a unique temporary file (`{filePath}.{guid}.tmp`), flushed to disk with `FileStream.Flush(flushToDisk: true)`, and atomically moved over the target file using `File.Move(..., overwrite: true)`.
- **Strengths:**
  - **Asymptotic Simplicity:** No write-ahead log compaction, segment merging, or tombstone tracking required.
  - **Natural Compaction:** Overwritten and deleted keys are discarded immediately. File size is always minimal and directly proportional to active data.
  - **Corruption Resistance:** Because writes occur in temporary files before atomic replacement, a crash during write leaves the previous valid snapshot intact.
  - **Clean Integrity Verification:** Full file SHA-256 verification on startup ensures zero undetected bit flips or truncations.
- **Tradeoff:** $O(N)$ write cost proportional to total database size.

### Approach B: Append-Only Log with Replay on Startup (Rejected for MVP-1)
- **Mechanism:** Mutations appended sequentially as log records; on startup, log is replayed to rebuild index.
- **Weaknesses:** Requires tombstone management, background or manual log compaction to prevent unbounded disk growth, complex recovery when crashes occur mid-record at the end of the log, and increased source code complexity.

**Decision:** **Approach A** was selected. It adheres to Broiler's core principles of *Asymptotic Simplicity*, *Bounded Source Complexity*, and *Local Reasoning*.

---

## 3. On-Disk Binary Format (`.bdf`)

The on-disk format is strictly deterministic, binary-safe, and self-validating.

```
+-------------------------------------------------------------+
| Header (16 bytes)                                           |
|   - Magic: "BRDF" (0x42, 0x52, 0x44, 0x46) (4 bytes)       |
|   - Version: 1 (uint32, little-endian) (4 bytes)            |
|   - Entry Count: N (int32, little-endian) (4 bytes)         |
|   - Reserved: 0 (uint32) (4 bytes)                          |
+-------------------------------------------------------------+
| Entries (N records)                                         |
|   Repeat N times:                                           |
|     - Key Length: K (int32, little-endian) (4 bytes)        |
|     - Key Bytes: UTF-8 encoded string (K bytes)             |
|     - Value Length: V (int32, little-endian) (4 bytes)      |
|     - Value Bytes: binary payload (V bytes)                 |
+-------------------------------------------------------------+
| Footer (36 bytes)                                           |
|   - End Marker: "ENDF" (0x45, 0x4E, 0x44, 0x46) (4 bytes)  |
|   - Checksum: SHA-256 over Header + Entries + Marker        |
|               (32 bytes)                                    |
+-------------------------------------------------------------+
```

---

## 4. Integrity and Corruption Detection

The store guards against silent data corruption through comprehensive validation:

1. **Header Validation:**
   - Magic bytes must equal ASCII `"BRDF"`. Any variation throws `InvalidDataException`.
   - Format version must equal `1`. Unsupported versions throw `InvalidDataException`.
   - Entry count cannot be negative.
2. **Payload Validation:**
   - Key and value lengths cannot be negative.
   - If EOF is encountered before reading the expected number of bytes for a key or value, `InvalidDataException` is thrown (truncated entry).
3. **Footer & Checksum Validation:**
   - The end marker `"ENDF"` must immediately follow the last entry.
   - The 32-byte SHA-256 checksum is computed over all bytes preceding the checksum (Header + Entries + End Marker) and compared against the stored hash. Any bit flip or payload modification throws `InvalidDataException`.
   - The file length must match the exact position after the checksum. Any unexpected trailing garbage throws `InvalidDataException`.

---

## 5. Durability Guarantees and Limitations

### Guarantees
- **Persistence Across Restarts:** All successful `Put` and `Delete` operations are persisted to disk and restored upon reopening.
- **Atomic Replacement:** Mutations are written to a temporary file and flushed to physical disk (`flushToDisk: true`) before atomic replacement. If a crash or power failure occurs during writing, the original database file is unharmed.
- **Single-Writer Exclusivity:** An exclusive file lock (`{filePath}.lock` held with `FileShare.None`) is acquired upon opening. Concurrent attempts to open the same file path throw `IOException`.
- **Thread Safety:** Multiple threads within the same process can safely invoke operations concurrently on the same `FileKeyValueStore` instance.

### Limitations
- **Write Amplification:** Rewriting the full snapshot on every mutation is suitable for small-to-medium datasets. Large high-frequency write workloads are a non-goal for MVP-1.
- **OS/Hardware Write Caching:** While `Flush(flushToDisk: true)` requests disk controller synchronization, drives or operating systems with write-caching enabled that ignore flush barriers can experience data loss during abrupt power loss. Crash resilience is qualified by host filesystem atomic rename semantics.

---

## 6. Disposal and File-Handle Ownership

- `FileKeyValueStore` implements `IKeyValueStore` and `IDisposable`.
- Upon `Dispose()`:
  - The exclusive lock file stream is closed and disposed.
  - The `.lock` file is removed from disk.
  - In-memory entries are cleared.
  - Subsequent calls to store operations throw `ObjectDisposedException`.
  - Calling `Dispose()` multiple times is idempotent.
