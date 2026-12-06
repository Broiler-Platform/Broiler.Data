namespace Broiler.Data.File;

using Broiler.Data.Core;
using File = System.IO.File;

public sealed partial class FileKeyValueStore
{
    private long _maximumFileBytes = long.MaxValue;

    /// <summary>Limits the committed database file, including its journal, in bytes.</summary>
    /// <remarks>An existing file above the limit stays readable. Writes that exceed the limit fail before publication.</remarks>
    public long MaximumFileBytes
    {
        get
        {
            lock (_syncLock)
            {
                ThrowIfUnavailable();
                return _maximumFileBytes;
            }
        }
        set
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, MinimumValidFileSize);
            if (RecordObserverScope.IsActive || _syncLock.IsHeldByCurrentThread)
                throw new InvalidOperationException("The file limit cannot change during a store operation.");

            lock (_syncLock)
            {
                ThrowIfUnavailable();
                if (_activeTransaction != null)
                    throw new InvalidOperationException("The file limit cannot change during a transaction.");
                _maximumFileBytes = value;
            }
        }
    }

    /// <summary>
    /// Exports a verified standalone database at the current commit without replacing an existing destination.
    /// Call between transactions. The destination directory must exist.
    /// </summary>
    public void ExportSnapshot(string destinationPath, long maximumBytes = long.MaxValue,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationPath);
        ArgumentOutOfRangeException.ThrowIfNegative(maximumBytes);
        if (RecordObserverScope.IsActive || _syncLock.IsHeldByCurrentThread)
            throw new InvalidOperationException("Snapshot export cannot run inside a record observer or a store operation.");

        string destination = Path.GetFullPath(destinationPath);
        lock (_syncLock)
        {
            ThrowIfUnavailable();
            cancellationToken.ThrowIfCancellationRequested();
            if (_activeTransaction != null)
                throw new InvalidOperationException("Snapshot export requires a store with no active transaction.");

            long snapshotLength = MeasureCheckpointSnapshot();
            bool large = _journal?.Header.Large == true;
            int headerLength = _journal == null ? 0 : TransactionJournal.CheckpointHeaderSize;
            long totalLength = (long)headerLength + snapshotLength;
            if (totalLength > maximumBytes)
                throw new IOException($"Snapshot requires {totalLength} bytes, above the limit of {maximumBytes}.");

            string temporary = destination + "." + Guid.NewGuid().ToString("N") + ".export.tmp";
            bool created = false;
            try
            {
                using (var candidate = new FileStream(temporary, FileMode.CreateNew, FileAccess.ReadWrite,
                    FileShare.None, CheckpointBufferSize))
                {
                    created = true;
                    candidate.Position = headerLength;
                    byte[] checksum = WriteCheckpointSnapshot(candidate, fault: null, cancellationToken);
                    if (headerLength != 0)
                    {
                        candidate.Position = 0;
                        TransactionJournal.WriteHeader(candidate, snapshotLength, checksum, checkpointSequence: 0, large);
                    }
                    _flushSnapshot(candidate);
                    candidate.Position = 0;
                    if (headerLength != 0)
                    {
                        JournalHeader header = TransactionJournal.ReadHeader(candidate);
                        if (candidate.Position != headerLength || header.CheckpointSequence != 0 || header.Large != large ||
                            header.SnapshotLength != snapshotLength || !header.SnapshotHash.AsSpan().SequenceEqual(checksum))
                            throw new InvalidDataException("The exported journal header is invalid.");
                    }
                    VerifySnapshotBytes(candidate, snapshotLength, checksum, cancellationToken);
                }

                cancellationToken.ThrowIfCancellationRequested();
                File.Move(temporary, destination);
                created = false;
            }
            finally
            {
                if (created)
                {
                    try { File.Delete(temporary); }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
            }
        }
    }

    private void CheckFileBudget(long length)
    {
        if (length > _maximumFileBytes)
            throw new IOException($"The database would require {length} bytes, above the limit of {_maximumFileBytes}.");
    }
}
