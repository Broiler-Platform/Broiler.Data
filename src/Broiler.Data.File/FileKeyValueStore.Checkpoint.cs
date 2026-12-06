namespace Broiler.Data.File;

using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Broiler.Data.Core;
using Microsoft.Win32.SafeHandles;
using File = System.IO.File;

internal enum CheckpointStage
{
    Requested,
    RemovingOrphan,
    OrphanRemoved,
    SnapshotCreated,
    SnapshotSerializing,
    SnapshotWriting,
    SnapshotWritten,
    SnapshotFlushed,
    CandidateVerified,
    BeforeInstall,
    Installing,
    Installed,
    BeforeTransition,
    Transitioning,
    Transitioned,
    Cleanup
}

public sealed partial class FileKeyValueStore
{
    private const int CheckpointBufferSize = 64 * 1024;
    private const string CheckpointSuffix = ".checkpoint.tmp";
    private bool _checkpointActive;

    internal static string GetCheckpointCandidatePath(string path, JournalHeader header) =>
        path + "." + Convert.ToHexString(header.Generation) + CheckpointSuffix;

    /// <summary>
    /// Explicitly replaces the current journal generation with a snapshot of committed state.
    /// </summary>
    /// <param name="minimumJournalBytes">Only checkpoint when the existing journal suffix reaches this size.</param>
    /// <param name="maximumTemporaryBytes">Maximum logical length of the checkpoint candidate, including its header.</param>
    /// <returns>True when a checkpoint is installed. False if maintenance is unnecessary or the captured generation becomes stale.</returns>
    /// <exception cref="InvalidOperationException">The journal is disabled, a transaction is active, or the call is reentrant.</exception>
    /// <exception cref="IOException">A candidate exceeds the temporary byte limit or maintenance encounters an I/O failure.</exception>
    public bool Checkpoint(long minimumJournalBytes = 1, long maximumTemporaryBytes = long.MaxValue) =>
        Checkpoint(fault: null, minimumJournalBytes, maximumTemporaryBytes);

    internal bool Checkpoint(Action<CheckpointStage>? fault, long minimumJournalBytes = 1,
        long maximumTemporaryBytes = long.MaxValue)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(minimumJournalBytes);
        ArgumentOutOfRangeException.ThrowIfNegative(maximumTemporaryBytes);
        if (RecordObserverScope.IsActive || _syncLock.IsHeldByCurrentThread)
            throw new InvalidOperationException("Checkpoint cannot run inside a record observer or a store operation.");

        bool large;
        lock (_syncLock)
            large = _journal?.Header.Large == true;
        if (large)
            return CheckpointLarge(fault, minimumJournalBytes, maximumTemporaryBytes);

        lock (_syncLock)
        {
            ThrowIfUnavailable();
            if (_activeTransaction != null)
                throw new InvalidOperationException("Checkpoint requires a store with no active transaction.");
            TransactionJournal current = _journal ??
                throw new InvalidOperationException("Checkpoint requires an enabled journal.");
            if (current.Sequence == current.Header.CheckpointSequence || current.JournalBytes < minimumJournalBytes)
                return false;

            fault?.Invoke(CheckpointStage.Requested);
            long snapshotLength = MeasureCheckpointSnapshot();
            long temporaryBytes = (long)TransactionJournal.CheckpointHeaderSize + snapshotLength;
            CheckFileBudget(temporaryBytes);
            if (temporaryBytes > maximumTemporaryBytes)
                throw new IOException($"Checkpoint requires {temporaryBytes} temporary bytes, above the limit of {maximumTemporaryBytes}.");

            string temporary = GetCheckpointCandidatePath(_filePath, current.Header);
            // Only a validated, exclusively owned main file authorizes removal of this reserved name.
            fault?.Invoke(CheckpointStage.RemovingOrphan);
            File.Delete(temporary);
            fault?.Invoke(CheckpointStage.OrphanRemoved);
            bool ownsCandidate = false;
            TransactionJournal? candidate = null;
            try
            {
                using (var destination = new FileStream(temporary, FileMode.CreateNew, FileAccess.ReadWrite,
                    FileShare.None, CheckpointBufferSize))
                {
                    ownsCandidate = true;
                    fault?.Invoke(CheckpointStage.SnapshotCreated);
                    _beforeSnapshotWrite?.Invoke(destination);
                    destination.Position = TransactionJournal.CheckpointHeaderSize;
                    byte[] hash = WriteCheckpointSnapshot(destination, fault);
                    destination.Position = 0;
                    TransactionJournal.WriteHeader(destination, snapshotLength, hash, current.Sequence);
                    fault?.Invoke(CheckpointStage.SnapshotWritten);
                    _flushSnapshot(destination);
                    fault?.Invoke(CheckpointStage.SnapshotFlushed);
                }

                candidate = OpenVerifiedCheckpoint(temporary, current.Sequence);
                fault?.Invoke(CheckpointStage.CandidateVerified);
                fault?.Invoke(CheckpointStage.BeforeInstall);
                PublishCheckpoint(current, candidate, temporary, fault);
                fault?.Invoke(CheckpointStage.Transitioned);
            }
            finally
            {
                if (!ReferenceEquals(_journal, candidate)) candidate?.Dispose();
                if (ownsCandidate && !_faulted)
                {
                    fault?.Invoke(CheckpointStage.Cleanup);
                    try { File.Delete(temporary); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                }
            }
            return true;
        }
    }

    private bool CheckpointLarge(Action<CheckpointStage>? fault, long minimumJournalBytes, long maximumTemporaryBytes)
    {
        TransactionJournal current;
        Dictionary<string, StoredValue> captured;
        FileStream source;
        ulong cut;
        long fileBudget;
        lock (_syncLock)
        {
            ThrowIfUnavailable();
            if (_activeTransaction != null)
                throw new InvalidOperationException("Checkpoint requires a store with no active transaction.");
            current = _journal!;
            if (_checkpointActive || current.Sequence == current.Header.CheckpointSequence ||
                current.JournalBytes < minimumJournalBytes)
                return false;

            fault?.Invoke(CheckpointStage.Requested);
            cut = current.Sequence;
            fileBudget = _maximumFileBytes;
            captured = new Dictionary<string, StoredValue>(_entries, StringComparer.Ordinal);
            source = new FileStream(_filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 1);
            _checkpointActive = true;
        }

        string? temporary = null;
        bool ownsCandidate = false;
        TransactionJournal? candidate = null;
        try
        {
            var relocated = new Dictionary<string, StoredValue>(captured.Count, StringComparer.Ordinal);
            long snapshotLength;
            long temporaryBytes;
            using (source)
            {
                snapshotLength = MeasureCheckpointSnapshot(captured, large: true);
                temporaryBytes = TransactionJournal.CheckpointHeaderSize + snapshotLength;
                long limit = Math.Min(fileBudget, maximumTemporaryBytes);
                if (temporaryBytes > limit)
                    throw new IOException($"Checkpoint requires {temporaryBytes} bytes, above the limit of {limit}.");

                temporary = GetCheckpointCandidatePath(_filePath, current.Header);
                fault?.Invoke(CheckpointStage.RemovingOrphan);
                File.Delete(temporary);
                fault?.Invoke(CheckpointStage.OrphanRemoved);
                using var destination = new FileStream(temporary, FileMode.CreateNew, FileAccess.ReadWrite,
                    FileShare.None, CheckpointBufferSize);
                ownsCandidate = true;
                fault?.Invoke(CheckpointStage.SnapshotCreated);
                _beforeSnapshotWrite?.Invoke(destination);
                destination.Position = TransactionJournal.CheckpointHeaderSize;
                byte[] hash = WriteCheckpointSnapshot(destination, fault, relocated: relocated, entries: captured,
                    sourceHandle: source.SafeFileHandle);
                destination.Position = 0;
                TransactionJournal.WriteHeader(destination, snapshotLength, hash, cut, large: true);
                fault?.Invoke(CheckpointStage.SnapshotWritten);
                _flushSnapshot(destination);
                fault?.Invoke(CheckpointStage.SnapshotFlushed);
            }

            candidate = OpenVerifiedCheckpoint(temporary, cut);
            fault?.Invoke(CheckpointStage.CandidateVerified);
            fault?.Invoke(CheckpointStage.BeforeInstall);
            lock (_syncLock)
            {
                ThrowIfUnavailable();
                if (_activeTransaction != null || !ReferenceEquals(_journal, current) || current.Sequence != cut)
                    return false;

                CheckFileBudget(temporaryBytes);
                PublishCheckpoint(current, candidate, temporary, fault);
                _entries = relocated;
                candidate = null; // Ownership transferred to the store.
                fault?.Invoke(CheckpointStage.Transitioned);
            }
            return true;
        }
        finally
        {
            try
            {
                // Also closes the capture if allocation failed before entering the using block.
                source.Dispose();
                candidate?.Dispose();
                if (ownsCandidate && !_faulted)
                {
                    fault?.Invoke(CheckpointStage.Cleanup);
                    try { File.Delete(temporary!); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                }
            }
            finally
            {
                lock (_syncLock)
                {
                    _checkpointActive = false;
                    if (_disposed) _lockStream.Dispose();
                }
            }
        }
    }

    private bool HasUnpublishedCheckpoint()
    {
        string prefix = Path.GetFileName(_filePath) + ".";
        const int generationDigits = 32;
        foreach (string entry in Directory.EnumerateFileSystemEntries(Path.GetDirectoryName(_filePath)!, "*" + CheckpointSuffix))
        {
            ReadOnlySpan<char> name = Path.GetFileName(entry);
            if (name.Length != prefix.Length + generationDigits + CheckpointSuffix.Length ||
                !name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
                !name.EndsWith(CheckpointSuffix, StringComparison.OrdinalIgnoreCase))
                continue;

            bool isGeneration = true;
            foreach (char character in name.Slice(prefix.Length, generationDigits))
                isGeneration &= char.IsAsciiHexDigit(character);
            if (isGeneration) return true;
        }
        return false;
    }

    private void PublishCheckpoint(TransactionJournal current, TransactionJournal candidate, string temporary,
        Action<CheckpointStage>? fault)
    {
        ulong cut = current.Sequence;
        long oldLength = current.Length;
        try
        {
            // Windows denies an overwrite while the destination is open. The stable lock remains held.
            current.Dispose();
            fault?.Invoke(CheckpointStage.Installing);
            _replaceSnapshot(temporary, _filePath, true);
            fault?.Invoke(CheckpointStage.Installed);
            fault?.Invoke(CheckpointStage.BeforeTransition);
            fault?.Invoke(CheckpointStage.Transitioning);
        }
        catch (Exception failure)
        {
            if (!ResolveCheckpointInstall(current.Header, oldLength, cut, candidate, failure))
                throw;
        }
        _journal = candidate;
    }

    private bool ResolveCheckpointInstall(JournalHeader previous, long oldLength, ulong cut,
        TransactionJournal candidate, Exception installFailure)
    {
        try
        {
            using (var check = new FileStream(_filePath, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete))
            {
                JournalHeader found = TransactionJournal.ReadHeader(check);
                if (found.Matches(candidate.Header) && check.Length == candidate.Length)
                    return true;
                if (!found.Matches(previous) || check.Length != oldLength)
                    throw new InvalidDataException("The database pathname does not identify either checkpoint generation.");
            }

            var original = new FileStream(_filePath, FileMode.Open, FileAccess.ReadWrite, FileShare.Read, bufferSize: 1);
            try
            {
                original.Position = oldLength;
                _journal = new TransactionJournal(original, previous, _journalFault, cut);
            }
            catch
            {
                original.Dispose();
                throw;
            }
            return false;
        }
        catch (Exception recoveryFailure)
        {
            _faulted = true;
            throw new IOException("Checkpoint publication is uncertain. Close and reopen the database.",
                new AggregateException(installFailure, recoveryFailure));
        }
    }

    private long MeasureCheckpointSnapshot() => MeasureCheckpointSnapshot(_entries, _journal?.Header.Large == true);

    private static long MeasureCheckpointSnapshot(Dictionary<string, StoredValue> entries, bool large)
    {
        long length = MinimumValidFileSize;
        foreach (var (key, value) in entries)
            length += 8L + Encoding.UTF8.GetByteCount(key) + value.Length;
        if (!large && length > Array.MaxLength)
            throw new IOException("Checkpoint snapshot exceeds the maximum image size the current reader can load.");
        if (large && length > TransactionJournal.MaxLargeFileLength - TransactionJournal.CheckpointHeaderSize)
            throw new IOException("The snapshot exceeds the large journal format limit.");
        return length;
    }

    private byte[] WriteCheckpointSnapshot(FileStream destination, Action<CheckpointStage>? fault,
        CancellationToken cancellationToken = default, Dictionary<string, StoredValue>? relocated = null,
        Dictionary<string, StoredValue>? entries = null, SafeFileHandle? sourceHandle = null)
    {
        entries ??= _entries;
        using var checksum = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> header = stackalloc byte[16];
        header.Clear();
        MagicHeader.CopyTo(header);
        BinaryPrimitives.WriteUInt32LittleEndian(header[4..], CurrentFormatVersion);
        BinaryPrimitives.WriteInt32LittleEndian(header[8..], entries.Count);
        fault?.Invoke(CheckpointStage.SnapshotSerializing);
        Write(header);
        if (fault != null)
        {
            destination.Flush();
            fault(CheckpointStage.SnapshotWriting);
        }

        Span<byte> number = stackalloc byte[4];
        byte[] keyBuffer = ArrayPool<byte>.Shared.Rent(CheckpointBufferSize);
        byte[]? valueBuffer = sourceHandle != null || _journal?.Header.Large == true
            ? ArrayPool<byte>.Shared.Rent(CheckpointBufferSize) : null;
        try
        {
            foreach (var (key, value) in entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int keyLength = Encoding.UTF8.GetByteCount(key);
                if (keyLength > keyBuffer.Length)
                {
                    byte[] larger = ArrayPool<byte>.Shared.Rent(keyLength);
                    ArrayPool<byte>.Shared.Return(keyBuffer);
                    keyBuffer = larger;
                }
                BinaryPrimitives.WriteInt32LittleEndian(number, keyLength);
                Write(number);
                Encoding.UTF8.GetBytes(key, keyBuffer);
                Write(keyBuffer.AsSpan(0, keyLength));
                BinaryPrimitives.WriteInt32LittleEndian(number, value.Length);
                Write(number);
                relocated?.Add(key, new StoredValue(destination.Position, value.Length));
                if (value.Bytes is { } bytes)
                {
                    Write(bytes);
                }
                else
                {
                    for (int offset = 0; offset < value.Length;)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        Span<byte> block = valueBuffer.AsSpan(0, Math.Min(CheckpointBufferSize, value.Length - offset));
                        if (sourceHandle != null)
                            TransactionJournal.ReadValue(sourceHandle, value.Offset + offset, block);
                        else
                            _journal!.ReadValue(value.Offset + offset, block);
                        Write(block);
                        offset += block.Length;
                    }
                }
            }
            Write(EndMarker);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(keyBuffer);
            if (valueBuffer != null) ArrayPool<byte>.Shared.Return(valueBuffer);
        }
        byte[] hash = checksum.GetHashAndReset();
        destination.Write(hash);
        return hash;

        void Write(ReadOnlySpan<byte> bytes)
        {
            destination.Write(bytes);
            checksum.AppendData(bytes);
        }
    }

    private TransactionJournal OpenVerifiedCheckpoint(string temporary, ulong cut)
    {
        // The candidate handle moves with the file and is ready to append at C+1.
        var source = new FileStream(temporary, FileMode.Open, FileAccess.ReadWrite,
            FileShare.Read | FileShare.Delete, bufferSize: 1);
        try
        {
            JournalHeader header = TransactionJournal.ReadHeader(source);
            if (source.Position != TransactionJournal.CheckpointHeaderSize ||
                header.CheckpointSequence != cut || source.Length != source.Position + header.SnapshotLength)
                throw new InvalidDataException("The checkpoint candidate has an invalid sequence or length.");

            VerifySnapshotBytes(source, header.SnapshotLength, header.SnapshotHash);

            return new TransactionJournal(source, header, _journalFault);
        }
        catch
        {
            source.Dispose();
            throw;
        }
    }

    private static void VerifySnapshotBytes(FileStream source, long length, byte[] expectedChecksum,
        CancellationToken cancellationToken = default, bool requireExactLength = true)
    {
        long remainingFileBytes = source.Length - source.Position;
        if (remainingFileBytes < length || (requireExactLength && remainingFileBytes != length))
            throw new InvalidDataException("The snapshot candidate has an invalid length.");

        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long remaining = length - 32;
        byte[] rented = ArrayPool<byte>.Shared.Rent(CheckpointBufferSize);
        try
        {
            while (remaining > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Span<byte> block = rented.AsSpan(0, (int)Math.Min(remaining, CheckpointBufferSize));
                source.ReadExactly(block);
                digest.AppendData(block);
                remaining -= block.Length;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
        Span<byte> trailer = stackalloc byte[32];
        source.ReadExactly(trailer);
        if (!trailer.SequenceEqual(expectedChecksum) || !trailer.SequenceEqual(digest.GetHashAndReset()))
            throw new InvalidDataException("Checksum mismatch in the snapshot.");
    }
}
