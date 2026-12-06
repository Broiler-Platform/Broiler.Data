namespace Broiler.Data.File;

using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using Broiler.Data.Core;
using File = System.IO.File;

/// <summary>
/// A fully managed, thread-safe, persistent file-backed implementation of <see cref="ITransactionalStore"/>.
/// </summary>
public sealed partial class FileKeyValueStore : ITransactionalStore, IImmutablePayloadStore, IStoreAvailability, IDerivedTableMembershipStore
{
    private const uint CurrentFormatVersion = 1;
    private const int MinimumValidFileSize = 52; // Header (16) + Footer (36)
    private static readonly byte[] MagicHeader = [(byte)'B', (byte)'R', (byte)'D', (byte)'F'];
    private static readonly byte[] EndMarker = [(byte)'E', (byte)'N', (byte)'D', (byte)'F'];

    private readonly string _filePath;
    private readonly string _lockFilePath;
    private readonly FileStream _lockStream;
    private Dictionary<string, StoredValue> _entries = new(StringComparer.Ordinal);
    private byte[]? _snapshotHash;
    private TransactionJournal? _journal;
    private readonly Action<FileStream>? _beforeSnapshotWrite;
    private readonly Action<string, string, bool> _replaceSnapshot;
    private readonly Action<FileStream> _flushSnapshot;
    private readonly Action<JournalStage>? _journalFault;
    private volatile bool _faulted;
    private readonly Lock _syncLock = new();
    private StagedStoreTransaction? _activeTransaction;
    private volatile bool _disposed;

    /// <summary>
    /// Gets a value indicating whether a single-writer transaction is currently active.
    /// </summary>
    public bool IsTransactionActive
    {
        get
        {
            lock (_syncLock)
            {
                return _activeTransaction != null;
            }
        }
    }

    /// <inheritdoc />
    public IStoreTransaction BeginTransaction()
    {
        ThrowIfUnavailable();
        lock (_syncLock)
        {
            ThrowIfUnavailable();
            if (_activeTransaction != null)
            {
                throw new InvalidOperationException("A transaction is already active. Only a single writer transaction is permitted.");
            }

            var tx = new StagedStoreTransaction(
                this,
                onCommit: (puts, deletes) =>
                {
                    lock (_syncLock)
                    {
                        try
                        {
                            ThrowIfUnavailable();
                            if (puts.Count != 0 || deletes.Any(_entries.ContainsKey))
                            {
                                PersistChanges(puts, deletes);
                            }
                        }
                        finally
                        {
                            _activeTransaction = null;
                        }
                    }
                },
                onRollback: () =>
                {
                    lock (_syncLock)
                    {
                        _activeTransaction = null;
                    }
                });

            _activeTransaction = tx;
            return tx;
        }
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="FileKeyValueStore"/> class at the specified file path.
    /// If the file does not exist, an empty store file is initialized.
    /// </summary>
    /// <param name="filePath">The path to the storage file. Cannot be null or whitespace.</param>
    /// <exception cref="ArgumentException">Thrown if <paramref name="filePath"/> is null or whitespace.</exception>
    /// <exception cref="IOException">Thrown if the file is locked by another instance or an I/O error occurs.</exception>
    /// <exception cref="InvalidDataException">Thrown if an existing file is corrupted or truncated.</exception>
    public FileKeyValueStore(string filePath) : this(filePath, null)
    {
    }

    /// <summary>
    /// Opens a database and optionally enables the PREVIEW append-only journal.
    /// Once enabled, the database uses the journal on every subsequent open.
    /// </summary>
    public FileKeyValueStore(string filePath, bool useJournal) : this(filePath, null, useJournal: useJournal)
    {
    }

    /// <summary>Opens a database and explicitly selects the large journal format when enabling journaling.</summary>
    public FileKeyValueStore(string filePath, bool useJournal, bool useLargeJournal) :
        this(filePath, null, useJournal: useJournal, useLargeJournal: useLargeJournal)
    {
    }

    internal FileKeyValueStore(
        string filePath,
        Action<FileStream>? beforeSnapshotWrite,
        Action<string, string, bool>? replaceSnapshot = null,
        Action<FileStream>? flushSnapshot = null,
        bool useJournal = false,
        Action<JournalStage>? journalFault = null,
        bool useLargeJournal = false)
    {
        _beforeSnapshotWrite = beforeSnapshotWrite;
        _replaceSnapshot = replaceSnapshot ?? File.Move;
        _flushSnapshot = flushSnapshot ?? (static stream => stream.Flush(flushToDisk: true));
        _journalFault = journalFault;
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);

        _filePath = Path.GetFullPath(filePath);
        _lockFilePath = _filePath + ".lock";

        string? directory = Path.GetDirectoryName(_filePath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        try
        {
            _lockStream = new FileStream(_lockFilePath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException ex)
        {
            throw new IOException($"Cannot acquire exclusive lock on database '{_filePath}'. It is currently in use by another instance.", ex);
        }

        try
        {
            try
            {
                if (HasJournal())
                {
                    OpenJournal();
                    return;
                }
                _entries = ReadSnapshot(out _snapshotHash);
            }
            catch (FileNotFoundException)
            {
                if (HasUnpublishedCheckpoint())
                    throw new InvalidDataException("The database is missing and an unpublished checkpoint exists.");
                PersistSnapshot(_entries, overwrite: false);
            }

            if (useJournal || useLargeJournal)
            {
                TransactionJournal.Create(_filePath, _snapshotHash!, journalFault, useLargeJournal);
                OpenJournal();
            }
        }
        catch
        {
            _lockStream.Dispose();
            throw;
        }
    }

    private bool HasJournal()
    {
        using var source = new FileStream(_filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        Span<byte> prefix = stackalloc byte[4];
        return source.ReadAtLeast(prefix, prefix.Length, false) == prefix.Length
            && TransactionJournal.HasMagic(prefix);
    }

    private void OpenJournal()
    {
        var stream = new FileStream(_filePath, FileMode.Open, FileAccess.ReadWrite, FileShare.Read, bufferSize: 1);
        try
        {
            JournalHeader header = TransactionJournal.ReadHeader(stream);
            var recovered = ReadSnapshot(stream, header.SnapshotLength, out byte[] hash, header.Large);
            if (!hash.AsSpan().SequenceEqual(header.SnapshotHash))
                throw new InvalidDataException("Journal snapshot identity does not match the embedded snapshot.");

            var journal = new TransactionJournal(stream, header, _journalFault);
            journal.Replay(recovered);
            _entries = recovered;
            _journal = journal;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    /// <inheritdoc />
    public void Put(string key, byte[] value)
    {
        ThrowIfUnavailable();
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(value);

        byte[] copy = value.Length == 0 ? [] : (byte[])value.Clone();

        lock (_syncLock)
        {
            ThrowIfUnavailable();
            if (_activeTransaction != null)
            {
                throw new InvalidOperationException("Cannot perform direct store operation while a transaction is active.");
            }

            PersistChanges(new Dictionary<string, byte[]>(StringComparer.Ordinal) { [key] = copy }, NoDeletes);
        }
    }

    /// <inheritdoc />
    public byte[] Get(string key)
    {
        ThrowIfUnavailable();
        ArgumentNullException.ThrowIfNull(key);

        lock (_syncLock)
        {
            ThrowIfUnavailable();
            if (_entries.TryGetValue(key, out StoredValue stored))
            {
                return stored.Bytes is { } bytes ? (byte[])bytes.Clone() : stored.Read(_journal);
            }
        }

        throw new KeyNotFoundException($"Key '{key}' was not found in the store.");
    }

    /// <inheritdoc />
    public bool TryGet(string key, [NotNullWhen(true)] out byte[]? value)
    {
        ThrowIfUnavailable();
        ArgumentNullException.ThrowIfNull(key);

        lock (_syncLock)
        {
            ThrowIfUnavailable();
            if (_entries.TryGetValue(key, out StoredValue stored))
            {
                value = stored.Bytes is { } bytes ? (byte[])bytes.Clone() : stored.Read(_journal);
                return true;
            }
        }

        value = null;
        return false;
    }

    /// <inheritdoc />
    public bool TryRead<TState, TResult>(
        string key,
        TState state,
        SpanReader<TState, TResult> reader,
        [MaybeNullWhen(false)] out TResult result)
    {
        ThrowIfUnavailable();
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(reader);

        lock (_syncLock)
        {
            ThrowIfUnavailable();
            if (_entries.TryGetValue(key, out StoredValue stored))
            {
                result = reader(stored.Read(_journal), state);
                return true;
            }
        }

        result = default;
        return false;
    }

    /// <inheritdoc />
    public bool TryGetImmutablePayload(string key, [NotNullWhen(true)] out byte[]? payload)
    {
        ThrowIfUnavailable();
        ArgumentNullException.ThrowIfNull(key);

        lock (_syncLock)
        {
            ThrowIfUnavailable();
            if (_entries.TryGetValue(key, out StoredValue stored))
            {
                payload = stored.Read(_journal);
                return true;
            }
            payload = null;
            return false;
        }
    }

    /// <inheritdoc />
    public bool Contains(string key)
    {
        ThrowIfUnavailable();
        ArgumentNullException.ThrowIfNull(key);

        lock (_syncLock)
        {
            ThrowIfUnavailable();
            return _entries.ContainsKey(key);
        }
    }

    /// <inheritdoc />
    public bool Delete(string key)
    {
        ThrowIfUnavailable();
        ArgumentNullException.ThrowIfNull(key);

        lock (_syncLock)
        {
            ThrowIfUnavailable();
            if (_activeTransaction != null)
            {
                throw new InvalidOperationException("Cannot perform direct store operation while a transaction is active.");
            }

            if (_entries.ContainsKey(key))
            {
                PersistChanges(NoPuts, new HashSet<string>(StringComparer.Ordinal) { key });
                return true;
            }

            return false;
        }
    }

    /// <inheritdoc />
    public int Count
    {
        get
        {
            ThrowIfUnavailable();
            lock (_syncLock)
            {
                ThrowIfUnavailable();
                return _entries.Count;
            }
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        StagedStoreTransaction? transaction;
        lock (_syncLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            transaction = _activeTransaction;
            _activeTransaction = null;
            _entries.Clear();
            try { _journal?.Dispose(); }
            finally
            {
                // A staged checkpoint keeps the path leased until its candidate is cleaned up.
                if (!_checkpointActive) _lockStream.Dispose();
            }
        }

        transaction?.Rollback();
    }

    private static readonly Dictionary<string, byte[]> NoPuts = new(StringComparer.Ordinal);
    private static readonly HashSet<string> NoDeletes = new(StringComparer.Ordinal);

    private void PersistChanges(IReadOnlyDictionary<string, byte[]> puts, IReadOnlySet<string> deletes)
    {
        if (_journal == null)
        {
            var candidate = new Dictionary<string, StoredValue>(_entries, StringComparer.Ordinal);
            ApplyChanges(candidate, puts, deletes);
            PersistSnapshot(candidate);
            return;
        }

        byte[] frame = _journal.Prepare(puts, deletes, _maximumFileBytes);
        _entries.EnsureCapacity(checked(_entries.Count + puts.Count));
        try
        {
            long payloadOffset = _journal.Length + TransactionJournal.FrameHeaderSize;
            _journal.Append(frame);
            ApplyChanges(_entries, puts, deletes, _journal.Header.Large ? payloadOffset : null);
        }
        catch (Exception ex)
        {
            _faulted = true;
            throw new IOException("Journal commit outcome is unknown. Close and reopen the database before retrying.", ex);
        }
    }

    private static void ApplyChanges(Dictionary<string, StoredValue> entries, IReadOnlyDictionary<string, byte[]> puts,
        IReadOnlySet<string> deletes, long? payloadOffset = null)
    {
        foreach (var (key, value) in puts)
        {
            if (payloadOffset is long offset)
            {
                long bodyOffset = offset + TransactionJournal.MeasureKey(key);
                entries[key] = new StoredValue(bodyOffset, value.Length);
                payloadOffset = bodyOffset + value.Length;
            }
            else
            {
                entries[key] = new StoredValue(value);
            }
        }
        foreach (string key in deletes)
            entries.Remove(key);
    }

    private void PersistSnapshot(Dictionary<string, StoredValue> candidate, bool overwrite = true)
    {
        byte[] hash = SaveToFile(candidate, overwrite);
        _entries = candidate;
        _snapshotHash = hash;
    }

    private byte[] SaveToFile(Dictionary<string, StoredValue> entries, bool overwrite)
    {
        // Pass 1: Compute exact payload byte length (16-byte header + entries + 4-byte end marker)
        long payloadLengthLong = 16L + 4L;
        foreach (var (k, v) in entries)
        {
            payloadLengthLong += 4L + Encoding.UTF8.GetByteCount(k) + 4L + v.Length;
        }

        CheckFileBudget(payloadLengthLong + 32);
        int payloadLength = checked((int)payloadLengthLong);
        int totalLength = checked(payloadLength + 32);

        byte[] rented = ArrayPool<byte>.Shared.Rent(totalLength);
        string tempFilePath = _filePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Span<byte> span = rented.AsSpan(0, totalLength);
            int offset = 0;

            // 1. Header (16 bytes)
            MagicHeader.CopyTo(span.Slice(offset, 4));
            offset += 4;
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(offset, 4), CurrentFormatVersion);
            offset += 4;
            BinaryPrimitives.WriteInt32LittleEndian(span.Slice(offset, 4), entries.Count);
            offset += 4;
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(offset, 4), 0u);
            offset += 4;

            // 2. Entries (zero per-key byte[] allocations)
            foreach (var (k, v) in entries)
            {
                int keyLen = Encoding.UTF8.GetBytes(k, span[(offset + 4)..]);
                BinaryPrimitives.WriteInt32LittleEndian(span.Slice(offset, 4), keyLen);
                offset += 4 + keyLen;

                BinaryPrimitives.WriteInt32LittleEndian(span.Slice(offset, 4), v.Length);
                offset += 4;
                v.Read(null).AsSpan().CopyTo(span.Slice(offset, v.Length));
                offset += v.Length;
            }

            // 3. End Marker (4 bytes)
            EndMarker.CopyTo(span.Slice(offset, 4));
            offset += 4;

            // 4. Compute SHA-256 in memory directly into trailing 32 bytes (no file seek or re-read)
            byte[] hash = SHA256.HashData(span[..payloadLength]);
            hash.CopyTo(span[payloadLength..]);

            // 5. Write entire file in a single sequential write + durable flush
            using (var fs = new FileStream(tempFilePath, FileMode.CreateNew, FileAccess.Write, FileShare.None, bufferSize: 1))
            {
                _beforeSnapshotWrite?.Invoke(fs);
                fs.Write(span);
                _flushSnapshot(fs);
            }

            // Atomic file replacement
            try
            {
                _replaceSnapshot(tempFilePath, _filePath, overwrite);
            }
            catch (Exception ex) when (overwrite && (ex is IOException or UnauthorizedAccessException))
            {
                // Reconcile before allowing the caller to continue with the live store.
                byte[]? current = TryReadCurrentSnapshotHash();
                if (current != null && current.AsSpan().SequenceEqual(_snapshotHash))
                {
                    throw;
                }
                if (current == null || !current.AsSpan().SequenceEqual(hash))
                {
                    _faulted = true;
                    throw new IOException("Snapshot replacement outcome is unknown. Close and reopen the database before retrying.", ex);
                }
            }

            return hash;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
            if (File.Exists(tempFilePath))
            {
                try
                {
                    File.Delete(tempFilePath);
                }
                catch
                {
                    // Ignore transient cleanup errors
                }
            }
        }
    }

    private byte[]? TryReadCurrentSnapshotHash()
    {
        try
        {
            ReadSnapshot(out byte[] hash);
            return hash;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or OverflowException)
        {
            return null;
        }
    }

    private Dictionary<string, StoredValue> ReadSnapshot(out byte[] hash)
    {
        using var source = new FileStream(_filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        return ReadSnapshot(source, checked((int)source.Length), out hash);
    }

    private Dictionary<string, StoredValue> ReadSnapshot(FileStream source, long fileLength, out byte[] hash,
        bool diskBacked = false)
    {
        if (fileLength < MinimumValidFileSize)
        {
            throw new InvalidDataException($"File '{_filePath}' is truncated: length is {fileLength} bytes, minimum required is {MinimumValidFileSize} bytes.");
        }

        long start = source.Position;
        long end = start + fileLength;
        if (end > source.Length)
            throw new InvalidDataException($"File '{_filePath}' contains a truncated snapshot.");

        source.Position = end - 32;
        hash = new byte[32];
        source.ReadExactly(hash);
        source.Position = start;
        VerifySnapshotBytes(source, fileLength, hash, requireExactLength: false);
        source.Position = start;

        Span<byte> header = stackalloc byte[16];
        source.ReadExactly(header);
        if (!header[..4].SequenceEqual(MagicHeader))
            throw new InvalidDataException($"Invalid magic header in '{_filePath}'. Expected 'BRDF'.");

        uint version = BinaryPrimitives.ReadUInt32LittleEndian(header[4..]);
        if (version != CurrentFormatVersion)
            throw new InvalidDataException($"Unsupported file format version {version} in '{_filePath}'.");

        int count = BinaryPrimitives.ReadInt32LittleEndian(header[8..]);
        long entriesEnd = end - 36;
        if (count < 0 || count > (entriesEnd - source.Position) / 8)
            throw new InvalidDataException($"Invalid entry count {count} in '{_filePath}'.");
        if (BinaryPrimitives.ReadUInt32LittleEndian(header[12..]) != 0)
            throw new InvalidDataException($"Non-zero reserved field in header of '{_filePath}'.");

        var entries = new Dictionary<string, StoredValue>(Math.Min(count, 4096), StringComparer.Ordinal);
        Span<byte> number = stackalloc byte[4];
        for (int i = 0; i < count; i++)
        {
            int keyLength = ReadLength(source, number, entriesEnd);
            byte[] keyBytes = ArrayPool<byte>.Shared.Rent(keyLength);
            string key;
            try
            {
                source.ReadExactly(keyBytes.AsSpan(0, keyLength));
                key = Encoding.UTF8.GetString(keyBytes, 0, keyLength);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(keyBytes);
            }

            int valueLength = ReadLength(source, number, entriesEnd);
            if (diskBacked)
            {
                entries[key] = new StoredValue(source.Position, valueLength);
                source.Position += valueLength;
            }
            else
            {
                byte[] value = new byte[valueLength];
                source.ReadExactly(value);
                entries[key] = new StoredValue(value);
            }
        }

        if (source.Position != entriesEnd)
            throw new InvalidDataException($"Unexpected entries before the end marker of '{_filePath}'.");
        source.ReadExactly(number);
        if (!number.SequenceEqual(EndMarker))
            throw new InvalidDataException($"Invalid end marker in '{_filePath}'. Expected 'ENDF'.");

        source.Position = end;
        return entries;

        int ReadLength(FileStream file, Span<byte> lengthBytes, long limit)
        {
            if (limit - file.Position < lengthBytes.Length)
                throw new InvalidDataException($"Truncated entry in '{_filePath}'.");

            file.ReadExactly(lengthBytes);
            int length = BinaryPrimitives.ReadInt32LittleEndian(lengthBytes);
            if (length < 0 || length > limit - file.Position)
                throw new InvalidDataException($"Invalid entry length {length} in '{_filePath}'.");
            return length;
        }
    }

    bool IDerivedTableMembershipStore.SupportsDerivedTableMembership => _journal != null;

    IReadOnlyList<string> IDerivedTableMembershipStore.GetCommittedKeys(string prefix)
    {
        lock (_syncLock)
        {
            ThrowIfUnavailable();
            return _entries.Keys.Where(key => key.StartsWith(prefix, StringComparison.Ordinal)).ToArray();
        }
    }

    void IStoreAvailability.ThrowIfUnavailable() => ThrowIfUnavailable();

    private void ThrowIfUnavailable()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_faulted)
        {
            throw new InvalidOperationException("The database must be reopened after an uncertain persistence operation.");
        }
    }
}
