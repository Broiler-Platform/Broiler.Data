namespace Broiler.Data.File;

using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Broiler.Data.Core;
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

    internal static string GetCheckpointCandidatePath(string path, JournalHeader header) =>
        path + "." + Convert.ToHexString(header.Generation) + CheckpointSuffix;

    /// <summary>
    /// Explicitly replaces the current journal generation with a snapshot of committed state.
    /// </summary>
    /// <param name="minimumJournalBytes">Only checkpoint when the existing journal suffix reaches this size.</param>
    /// <param name="maximumTemporaryBytes">Maximum logical length of the checkpoint candidate, including its header.</param>
    /// <returns>True when a checkpoint is installed. False when the journal suffix is empty or below the threshold.</returns>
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
            int snapshotLength = MeasureCheckpointSnapshot();
            long temporaryBytes = (long)TransactionJournal.CheckpointHeaderSize + snapshotLength;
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

    private int MeasureCheckpointSnapshot()
    {
        long length = MinimumValidFileSize;
        foreach (var (key, value) in _entries)
            length += 8L + Encoding.UTF8.GetByteCount(key) + value.Length;
        if (length > Array.MaxLength)
            throw new IOException("Checkpoint snapshot exceeds the maximum image size the current reader can load.");
        return (int)length;
    }

    private byte[] WriteCheckpointSnapshot(FileStream destination, Action<CheckpointStage>? fault)
    {
        using var checksum = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> header = stackalloc byte[16];
        header.Clear();
        MagicHeader.CopyTo(header);
        BinaryPrimitives.WriteUInt32LittleEndian(header[4..], CurrentFormatVersion);
        BinaryPrimitives.WriteInt32LittleEndian(header[8..], _entries.Count);
        fault?.Invoke(CheckpointStage.SnapshotSerializing);
        Write(header);
        if (fault != null)
        {
            destination.Flush();
            fault(CheckpointStage.SnapshotWriting);
        }

        Span<byte> number = stackalloc byte[4];
        byte[] keyBuffer = ArrayPool<byte>.Shared.Rent(CheckpointBufferSize);
        try
        {
            foreach (var (key, value) in _entries)
            {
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
                Write(value);
            }
            Write(EndMarker);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(keyBuffer);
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

            using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            int remaining = header.SnapshotLength - 32;
            byte[] rented = ArrayPool<byte>.Shared.Rent(CheckpointBufferSize);
            try
            {
                while (remaining > 0)
                {
                    Span<byte> block = rented.AsSpan(0, Math.Min(remaining, CheckpointBufferSize));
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
            if (!trailer.SequenceEqual(header.SnapshotHash) || !trailer.SequenceEqual(digest.GetHashAndReset()))
                throw new InvalidDataException("The checkpoint candidate snapshot checksum is invalid.");

            return new TransactionJournal(source, header, _journalFault);
        }
        catch
        {
            source.Dispose();
            throw;
        }
    }
}
