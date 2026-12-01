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
public sealed class FileKeyValueStore : ITransactionalStore, IImmutablePayloadStore
{
    private const uint CurrentFormatVersion = 1;
    private const int MinimumValidFileSize = 52; // Header (16) + Footer (36)
    private static readonly byte[] MagicHeader = [(byte)'B', (byte)'R', (byte)'D', (byte)'F'];
    private static readonly byte[] EndMarker = [(byte)'E', (byte)'N', (byte)'D', (byte)'F'];

    private readonly string _filePath;
    private readonly string _lockFilePath;
    private readonly FileStream _lockStream;
    private readonly Dictionary<string, byte[]> _entries;
    private readonly object _syncLock = new();
    private StagedStoreTransaction? _activeTransaction;
    private bool _disposed;

    /// <summary>
    /// Gets a value indicating whether a single-writer transaction is currently active.
    /// </summary>
    public bool IsTransactionActive
    {
        get
        {
            lock (_syncLock)
            {
                return _activeTransaction != null && _activeTransaction.IsActive;
            }
        }
    }

    /// <inheritdoc />
    public IStoreTransaction BeginTransaction()
    {
        ThrowIfDisposed();
        lock (_syncLock)
        {
            ThrowIfDisposed();
            if (_activeTransaction != null && _activeTransaction.IsActive)
            {
                throw new InvalidOperationException("A transaction is already active. Only a single writer transaction is permitted.");
            }

            var tx = new StagedStoreTransaction(
                this,
                onCommit: (puts, deletes) =>
                {
                    lock (_syncLock)
                    {
                        foreach (var (k, v) in puts)
                        {
                            _entries[k] = v;
                        }
                        foreach (string k in deletes)
                        {
                            _entries.Remove(k);
                        }

                        try
                        {
                            // Atomically replace file snapshot with checksum flush
                            SaveToFile();
                        }
                        catch
                        {
                            // Re-read valid on-disk state if saving failed
                            if (File.Exists(_filePath))
                            {
                                try { LoadFromFile(); } catch { }
                            }
                            throw;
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
    public FileKeyValueStore(string filePath)
    {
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

        _entries = new Dictionary<string, byte[]>(StringComparer.Ordinal);

        try
        {
            if (File.Exists(_filePath))
            {
                LoadFromFile();
            }
            else
            {
                SaveToFile();
            }
        }
        catch
        {
            _lockStream.Dispose();
            try { File.Delete(_lockFilePath); } catch { }
            throw;
        }
    }

    /// <inheritdoc />
    public void Put(string key, byte[] value)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(value);

        byte[] copy = value.Length == 0 ? [] : (byte[])value.Clone();

        lock (_syncLock)
        {
            ThrowIfDisposed();
            if (_activeTransaction != null && _activeTransaction.IsActive)
            {
                throw new InvalidOperationException("Cannot perform direct store operation while a transaction is active.");
            }

            _entries[key] = copy;
            SaveToFile();
        }
    }

    /// <inheritdoc />
    public byte[] Get(string key)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(key);

        lock (_syncLock)
        {
            ThrowIfDisposed();
            if (_entries.TryGetValue(key, out byte[]? stored))
            {
                return stored.Length == 0 ? [] : (byte[])stored.Clone();
            }
        }

        throw new KeyNotFoundException($"Key '{key}' was not found in the store.");
    }

    /// <inheritdoc />
    public bool TryGet(string key, [NotNullWhen(true)] out byte[]? value)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(key);

        lock (_syncLock)
        {
            ThrowIfDisposed();
            if (_entries.TryGetValue(key, out byte[]? stored))
            {
                value = stored.Length == 0 ? [] : (byte[])stored.Clone();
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
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(reader);

        lock (_syncLock)
        {
            ThrowIfDisposed();
            if (_entries.TryGetValue(key, out byte[]? stored))
            {
                result = reader(stored, state);
                return true;
            }
        }

        result = default;
        return false;
    }

    /// <inheritdoc />
    public bool TryGetImmutablePayload(string key, [NotNullWhen(true)] out byte[]? payload)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(key);

        lock (_syncLock)
        {
            ThrowIfDisposed();
            return _entries.TryGetValue(key, out payload);
        }
    }

    /// <inheritdoc />
    public bool Contains(string key)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(key);

        lock (_syncLock)
        {
            ThrowIfDisposed();
            return _entries.ContainsKey(key);
        }
    }

    /// <inheritdoc />
    public bool Delete(string key)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(key);

        lock (_syncLock)
        {
            ThrowIfDisposed();
            if (_activeTransaction != null && _activeTransaction.IsActive)
            {
                throw new InvalidOperationException("Cannot perform direct store operation while a transaction is active.");
            }

            if (_entries.Remove(key))
            {
                SaveToFile();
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
            ThrowIfDisposed();
            lock (_syncLock)
            {
                ThrowIfDisposed();
                return _entries.Count;
            }
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        lock (_syncLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            if (_activeTransaction != null && _activeTransaction.IsActive)
            {
                _activeTransaction.Rollback();
            }
            _activeTransaction = null;
            _entries.Clear();

            try
            {
                _lockStream.Dispose();
            }
            catch
            {
                // Ignore errors during stream close
            }

            try
            {
                if (File.Exists(_lockFilePath))
                {
                    File.Delete(_lockFilePath);
                }
            }
            catch
            {
                // Ignore cleanup error if another process or thread interacts
            }
        }
    }

    private void SaveToFile()
    {
        // Pass 1: Compute exact payload byte length (16-byte header + entries + 4-byte end marker)
        long payloadLengthLong = 16L + 4L;
        foreach (var (k, v) in _entries)
        {
            payloadLengthLong += 4L + Encoding.UTF8.GetByteCount(k) + 4L + v.Length;
        }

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
            BinaryPrimitives.WriteInt32LittleEndian(span.Slice(offset, 4), _entries.Count);
            offset += 4;
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(offset, 4), 0u);
            offset += 4;

            // 2. Entries (zero per-key byte[] allocations)
            foreach (var (k, v) in _entries)
            {
                int keyLen = Encoding.UTF8.GetBytes(k, span.Slice(offset + 4));
                BinaryPrimitives.WriteInt32LittleEndian(span.Slice(offset, 4), keyLen);
                offset += 4 + keyLen;

                BinaryPrimitives.WriteInt32LittleEndian(span.Slice(offset, 4), v.Length);
                offset += 4;
                v.AsSpan().CopyTo(span.Slice(offset, v.Length));
                offset += v.Length;
            }

            // 3. End Marker (4 bytes)
            EndMarker.CopyTo(span.Slice(offset, 4));
            offset += 4;

            // 4. Compute SHA-256 in memory directly into trailing 32 bytes (no file seek or re-read)
            SHA256.HashData(span.Slice(0, payloadLength), span.Slice(payloadLength, 32));

            // 5. Write entire file in a single sequential write + durable flush
            using (var fs = new FileStream(tempFilePath, FileMode.CreateNew, FileAccess.Write, FileShare.None, bufferSize: 1))
            {
                fs.Write(span);
                fs.Flush(flushToDisk: true);
            }

            // Atomic file replacement
            File.Move(tempFilePath, _filePath, overwrite: true);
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

    private void LoadFromFile()
    {
        byte[]? rented = null;
        int fileLength;
        try
        {
            using (var fs = new FileStream(_filePath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                fileLength = checked((int)fs.Length);
                if (fileLength < MinimumValidFileSize)
                {
                    throw new InvalidDataException($"File '{_filePath}' is truncated: length is {fileLength} bytes, minimum required is {MinimumValidFileSize} bytes.");
                }

                rented = ArrayPool<byte>.Shared.Rent(fileLength);
                fs.ReadExactly(rented.AsSpan(0, fileLength));
            }

            ReadOnlySpan<byte> span = rented.AsSpan(0, fileLength);

            // Verify SHA-256 Checksum over all bytes preceding the checksum (last 32 bytes)
            int contentPayloadLength = fileLength - 32;
            Span<byte> computedHash = stackalloc byte[32];
            SHA256.HashData(span.Slice(0, contentPayloadLength), computedHash);
            ReadOnlySpan<byte> storedHash = span.Slice(contentPayloadLength, 32);

            if (!computedHash.SequenceEqual(storedHash))
            {
                throw new InvalidDataException($"Checksum mismatch in '{_filePath}': file has been corrupted or tampered with.");
            }

            int offset = 0;

            // 1. Read Header (16 bytes)
            if (!span.Slice(offset, 4).SequenceEqual(MagicHeader))
            {
                throw new InvalidDataException($"Invalid magic header in '{_filePath}'. Expected 'BRDF'.");
            }
            offset += 4;

            uint version = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(offset, 4));
            offset += 4;
            if (version != CurrentFormatVersion)
            {
                throw new InvalidDataException($"Unsupported file format version {version} in '{_filePath}'. Expected version {CurrentFormatVersion}.");
            }

            int entryCount = BinaryPrimitives.ReadInt32LittleEndian(span.Slice(offset, 4));
            offset += 4;
            if (entryCount < 0)
            {
                throw new InvalidDataException($"Negative entry count {entryCount} in '{_filePath}'.");
            }

            uint reserved = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(offset, 4));
            offset += 4;
            if (reserved != 0)
            {
                throw new InvalidDataException($"Non-zero reserved field in header of '{_filePath}'.");
            }

            _entries.Clear();
            _entries.EnsureCapacity(entryCount);

            int endLimit = contentPayloadLength - 4;

            // 2. Read Entries directly from span (zero per-key byte[] allocations)
            for (int i = 0; i < entryCount; i++)
            {
                if (offset + 4 > endLimit)
                {
                    throw new InvalidDataException($"Truncated entry in '{_filePath}' at entry index {i}.");
                }

                int keyLength = BinaryPrimitives.ReadInt32LittleEndian(span.Slice(offset, 4));
                offset += 4;
                if (keyLength < 0 || offset + keyLength > endLimit)
                {
                    throw new InvalidDataException($"Invalid or truncated key length {keyLength} in '{_filePath}' at index {i}.");
                }

                string key = keyLength == 0 ? string.Empty : Encoding.UTF8.GetString(span.Slice(offset, keyLength));
                offset += keyLength;

                if (offset + 4 > endLimit)
                {
                    throw new InvalidDataException($"Truncated value length header in '{_filePath}' at index {i}.");
                }

                int valueLength = BinaryPrimitives.ReadInt32LittleEndian(span.Slice(offset, 4));
                offset += 4;
                if (valueLength < 0 || offset + valueLength > endLimit)
                {
                    throw new InvalidDataException($"Invalid or truncated value length {valueLength} in '{_filePath}' at index {i}.");
                }

                byte[] valueBytes = valueLength == 0 ? Array.Empty<byte>() : span.Slice(offset, valueLength).ToArray();
                offset += valueLength;

                _entries[key] = valueBytes;
            }

            // 3. Read End Marker (4 bytes)
            if (!span.Slice(offset, 4).SequenceEqual(EndMarker))
            {
                throw new InvalidDataException($"Invalid end marker in '{_filePath}'. Expected 'ENDF'.");
            }
            offset += 4;

            if (offset != contentPayloadLength)
            {
                throw new InvalidDataException($"Unexpected data between end marker and checksum in '{_filePath}'.");
            }
        }
        finally
        {
            if (rented != null)
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
    }
}
