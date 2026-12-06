namespace Broiler.Data.File;

using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;
using File = System.IO.File;

internal enum JournalStage
{
    BeforeCreate,
    HeaderWritten,
    BasePublished,
    FrameHeaderWritten,
    PartialPayloadWritten,
    PartialCommitMarkerWritten,
    BeforeFlush,
    BeforePublish,
    ReplayStarted,
    BeforeReplay,
    ReplayFinished
}

// The base snapshot and journal share one pathname so an older reader cannot ignore committed frames.
internal sealed class TransactionJournal(FileStream stream, JournalHeader header, Action<JournalStage>? fault,
    ulong? lastSequence = null) : IDisposable
{
    internal const int HeaderSize = 96;
    internal const int CheckpointHeaderSize = 104;
    internal const int FrameHeaderSize = 52;
    internal const int FooterSize = 36;
    private const int MaxPayload = 64 * 1024 * 1024;
    private const int MaxValue = 32 * 1024 * 1024;
    private const int MaxKey = 64 * 1024;
    private const int MaxOperations = 1_000_000;
    private const long MaxFileLength = 4L * 1024 * 1024 * 1024;
    internal const long MaxLargeFileLength = 16L * 1024 * 1024 * 1024;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    private ulong _sequence = lastSequence ?? header.CheckpointSequence;

    internal JournalHeader Header => header;
    internal ulong Sequence => _sequence;
    internal long Length => stream.Length;
    internal long JournalBytes => Length - header.HeaderLength - header.SnapshotLength;

    internal static bool HasMagic(ReadOnlySpan<byte> prefix) => prefix.SequenceEqual("BRDJ"u8);

    internal static void Create(string path, byte[] snapshotHash, Action<JournalStage>? fault, bool large = false)
    {
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            fault?.Invoke(JournalStage.BeforeCreate);
            using (var snapshot = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var destination = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1))
            {
                WriteHeader(destination, snapshot.Length, snapshotHash, large ? 0UL : null, large);
                fault?.Invoke(JournalStage.HeaderWritten);
                snapshot.CopyTo(destination);
                destination.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: true);
            fault?.Invoke(JournalStage.BasePublished);
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    internal static void WriteHeader(FileStream target, long snapshotLength, byte[] snapshotHash, ulong? checkpointSequence,
        bool large = false)
    {
        Span<byte> header = stackalloc byte[CheckpointHeaderSize];
        "BRDJ"u8.CopyTo(header);
        BinaryPrimitives.WriteUInt32LittleEndian(header[4..], large ? 3u : checkpointSequence.HasValue ? 2u : 1u);
        BinaryPrimitives.WriteInt64LittleEndian(header[8..], snapshotLength);
        snapshotHash.CopyTo(header[16..48]);
        RandomNumberGenerator.Fill(header[48..64]);
        int contentLength = 64;
        if (checkpointSequence is ulong sequence)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(header[64..], sequence);
            contentLength += 8;
        }
        SHA256.HashData(header[..contentLength], header.Slice(contentLength, 32));
        target.Write(header[..(contentLength + 32)]);
    }

    internal static JournalHeader ReadHeader(FileStream source)
    {
        Span<byte> header = stackalloc byte[CheckpointHeaderSize];
        if (source.Length < HeaderSize)
            throw Invalid("Invalid journal container length.");
        source.ReadExactly(header[..8]);
        uint version = BinaryPrimitives.ReadUInt32LittleEndian(header[4..]);
        if (!HasMagic(header[..4]) || version is not (1 or 2 or 3))
            throw Invalid("Unsupported journal format.");
        bool large = version == 3;
        if (source.Length > (large ? MaxLargeFileLength : MaxFileLength))
            throw Invalid("Invalid journal container length.");
        int headerSize = version == 1 ? HeaderSize : CheckpointHeaderSize;
        int contentLength = headerSize - 32;
        if (source.Length < headerSize)
            throw Invalid("Truncated journal header.");
        source.ReadExactly(header[8..headerSize]);
        if (!HasHash(header[..contentLength], header[contentLength..headerSize]))
            throw Invalid("Invalid journal header checksum.");

        long length = BinaryPrimitives.ReadInt64LittleEndian(header[8..]);
        if (length < 52 || (!large && length > int.MaxValue) || length > source.Length - headerSize)
            throw Invalid("Invalid journal snapshot length.");
        ulong checkpointSequence = version == 1 ? 0 : BinaryPrimitives.ReadUInt64LittleEndian(header[64..]);
        return new JournalHeader(headerSize, length, header[16..48].ToArray(), header[48..64].ToArray(), checkpointSequence, large);
    }

    internal byte[] Prepare(IReadOnlyDictionary<string, byte[]> puts, IReadOnlySet<string> deletes,
        long maximumFileBytes = long.MaxValue)
    {
        long count = (long)puts.Count + deletes.Count;
        if (count is <= 0 or > MaxOperations || _sequence == ulong.MaxValue)
            throw new InvalidOperationException("Journal transaction operation or sequence limit exceeded.");

        long length = 0;
        foreach (var (key, value) in puts)
        {
            if (value.Length > MaxValue)
                throw new InvalidOperationException("Journal value is too large.");
            length += MeasureKey(key) + (long)value.Length;
        }
        foreach (string key in deletes)
        {
            length += MeasureKey(key);
        }
        long finalLength = stream.Length + FrameHeaderSize + length + FooterSize;
        if (length > MaxPayload || finalLength > (header.Large ? MaxLargeFileLength : MaxFileLength))
            throw new InvalidOperationException("Journal transaction or database file size limit exceeded.");
        if (finalLength > maximumFileBytes)
            throw new IOException($"The journal would require {finalLength} bytes, above the limit of {maximumFileBytes}.");

        byte[] frame = new byte[FrameHeaderSize + (int)length + FooterSize];
        Span<byte> bytes = frame;
        WriteFramePrefix(bytes, _sequence + 1);
        BinaryPrimitives.WriteInt32LittleEndian(bytes[12..], (int)length);
        BinaryPrimitives.WriteInt32LittleEndian(bytes[16..], (int)count);
        SHA256.HashData(bytes[..20], bytes[20..FrameHeaderSize]);

        int offset = FrameHeaderSize;
        foreach (var (key, value) in puts)
            offset += WriteOperation(bytes[offset..], key, value);
        foreach (string key in deletes)
            offset += WriteOperation(bytes[offset..], key, null);
        using var checksum = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        ComputeFrameHash(checksum, bytes[..FrameHeaderSize], bytes[FrameHeaderSize..offset], bytes.Slice(offset, 32));
        "CMIT"u8.CopyTo(bytes[^4..]);
        return frame;
    }

    internal void Append(byte[] frame)
    {
        stream.Write(frame.AsSpan(0, FrameHeaderSize));
        fault?.Invoke(JournalStage.FrameHeaderWritten);
        var body = frame.AsSpan(FrameHeaderSize, frame.Length - FrameHeaderSize - 4);
        if (fault != null)
        {
            int split = (body.Length - 32) / 2;
            stream.Write(body[..split]);
            fault(JournalStage.PartialPayloadWritten);
            body = body[split..];
        }
        stream.Write(body);
        var marker = frame.AsSpan(frame.Length - 4);
        if (fault != null)
        {
            stream.Write(marker[..2]);
            fault(JournalStage.PartialCommitMarkerWritten);
            marker = marker[2..];
        }
        stream.Write(marker);
        fault?.Invoke(JournalStage.BeforeFlush);
        stream.Flush(flushToDisk: true);
        fault?.Invoke(JournalStage.BeforePublish);
        _sequence++;
    }

    internal void Replay(Dictionary<string, StoredValue> entries)
    {
        fault?.Invoke(JournalStage.ReplayStarted);
        Span<byte> header = stackalloc byte[FrameHeaderSize];
        Span<byte> expectedPrefix = stackalloc byte[12];
        Span<byte> expectedFooter = stackalloc byte[FooterSize];
        using var checksum = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        while (stream.Position != stream.Length)
        {
            long start = stream.Position;
            if (_sequence == ulong.MaxValue)
                throw Invalid("Journal sequence limit exceeded.");
            WriteFramePrefix(expectedPrefix, _sequence + 1);
            int headerRead = stream.ReadAtLeast(header, header.Length, false);
            int prefixLength = Math.Min(headerRead, expectedPrefix.Length);
            if (!header[..prefixLength].SequenceEqual(expectedPrefix[..prefixLength]))
                throw Invalid("Invalid journal frame magic or transaction sequence.");
            if (headerRead != header.Length)
            {
                ValidatePartialFrameLengths(header[..headerRead]);
                if (headerRead > 20)
                {
                    SHA256.HashData(header[..20], expectedFooter[..32]);
                    if (!header[20..headerRead].SequenceEqual(expectedFooter[..(headerRead - 20)]))
                        throw Invalid("Invalid partial journal header checksum.");
                }
                RepairTail(start);
                break;
            }

            var (length, count) = ReadFrameLengths(header);
            if (!HasHash(header[..20], header[20..]))
                throw Invalid("Invalid journal frame header checksum.");
            long available = stream.Length - stream.Position;
            if (available < length)
            {
                RepairTail(start);
                break;
            }

            byte[] rented = ArrayPool<byte>.Shared.Rent(length);
            try
            {
                Span<byte> payload = rented.AsSpan(0, length);
                long payloadOffset = stream.Position;
                stream.ReadExactly(payload);
                int footerRead = stream.ReadAtLeast(expectedFooter, FooterSize, false);
                ValidateFooter(checksum, header, payload, expectedFooter[..footerRead]);

                // Validate every operation before treating even a full payload with a partial footer as recoverable.
                var operations = ReadOperations(payload, count, Header.Large ? payloadOffset : null);
                if (footerRead != FooterSize)
                {
                    RepairTail(start);
                    break;
                }

                fault?.Invoke(JournalStage.BeforeReplay);
                foreach (var (key, value) in operations)
                {
                    if (value == null) entries.Remove(key);
                    else entries[key] = value.Value;
                }
                _sequence++;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
        // A prior process may have written a complete frame and died without flushing it.
        stream.Flush(flushToDisk: true);
        fault?.Invoke(JournalStage.ReplayFinished);
    }

    private void RepairTail(long start)
    {
        stream.SetLength(start);
        stream.Position = start;
    }

    private static (int Length, int Count) ReadFrameLengths(ReadOnlySpan<byte> header)
    {
        int length = BinaryPrimitives.ReadInt32LittleEndian(header[12..]);
        int count = BinaryPrimitives.ReadInt32LittleEndian(header[16..]);
        if (length is < 8 or > MaxPayload || count is <= 0 or > MaxOperations || count > length / 8)
            throw Invalid("Invalid journal frame length or operation count.");
        return (length, count);
    }

    private static void ValidatePartialFrameLengths(ReadOnlySpan<byte> header)
    {
        if (header.Length >= 20)
        {
            ReadFrameLengths(header);
        }
        else if (header.Length >= 16)
        {
            int length = BinaryPrimitives.ReadInt32LittleEndian(header[12..]);
            if (length is < 8 or > MaxPayload)
                throw Invalid("Invalid partial journal frame length.");

            var countPrefix = header[16..];
            if (!countPrefix.IsEmpty)
            {
                Span<byte> count = stackalloc byte[4];
                count.Clear();
                countPrefix.CopyTo(count);
                int minimum = BinaryPrimitives.ReadInt32LittleEndian(count);
                if (minimum == 0) minimum = 1 << (countPrefix.Length * 8);
                if (minimum > Math.Min(length / 8, MaxOperations))
                    throw Invalid("Invalid partial journal operation count.");
            }
        }
    }

    private void ValidateFooter(IncrementalHash checksum, ReadOnlySpan<byte> header, ReadOnlySpan<byte> payload, ReadOnlySpan<byte> footer)
    {
        Span<byte> expected = stackalloc byte[FooterSize];
        ComputeFrameHash(checksum, header, payload, expected[..32]);
        "CMIT"u8.CopyTo(expected[32..]);
        if (!footer.SequenceEqual(expected[..footer.Length]))
            throw Invalid("Invalid journal checksum or commit marker.");
    }

    private void ComputeFrameHash(IncrementalHash checksum, ReadOnlySpan<byte> frameHeader, ReadOnlySpan<byte> payload, Span<byte> destination)
    {
        checksum.AppendData(header.Generation);
        checksum.AppendData(frameHeader);
        checksum.AppendData(payload);
        checksum.GetHashAndReset(destination);
    }

    private static Dictionary<string, StoredValue?> ReadOperations(ReadOnlySpan<byte> payload, int count, long? payloadOffset)
    {
        var operations = new Dictionary<string, StoredValue?>(count, StringComparer.Ordinal);
        int payloadLength = payload.Length;
        try
        {
            for (int i = 0; i < count; i++)
            {
                if (payload.Length < 8)
                    throw Invalid("Truncated journal operation.");
                int keyLength = BinaryPrimitives.ReadInt32LittleEndian(payload);
                int valueLength = BinaryPrimitives.ReadInt32LittleEndian(payload[4..]);
                payload = payload[8..];
                if (keyLength < 0 || keyLength > MaxKey || keyLength > payload.Length ||
                    valueLength < -1 || valueLength > MaxValue || valueLength > payload.Length - keyLength)
                    throw Invalid("Invalid journal operation length.");
                string key = Utf8.GetString(payload[..keyLength]);
                payload = payload[keyLength..];
                StoredValue? value = valueLength < 0 ? null : payloadOffset is long offset
                    ? new StoredValue(offset + payloadLength - payload.Length, valueLength)
                    : new StoredValue(payload[..valueLength].ToArray());
                if (!operations.TryAdd(key, value))
                    throw Invalid("Repeated key in journal frame.");
                if (valueLength >= 0)
                    payload = payload[valueLength..];
            }
        }
        catch (DecoderFallbackException ex)
        {
            throw new InvalidDataException("Invalid UTF-8 journal key.", ex);
        }
        if (!payload.IsEmpty)
            throw Invalid("Unexpected bytes in journal payload.");
        return operations;
    }

    internal static int MeasureKey(string key)
    {
        int length = Utf8.GetByteCount(key);
        if (length > MaxKey)
            throw new InvalidOperationException("Journal key is too large.");
        return 8 + length;
    }

    private static int WriteOperation(Span<byte> destination, string key, byte[]? value)
    {
        int size = Utf8.GetBytes(key, destination[8..]);
        BinaryPrimitives.WriteInt32LittleEndian(destination, size);
        BinaryPrimitives.WriteInt32LittleEndian(destination[4..], value?.Length ?? -1);
        value.AsSpan().CopyTo(destination[(8 + size)..]);
        return 8 + size + (value?.Length ?? 0);
    }

    private static void WriteFramePrefix(Span<byte> destination, ulong sequence)
    {
        "TXN1"u8.CopyTo(destination);
        BinaryPrimitives.WriteUInt64LittleEndian(destination[4..], sequence);
    }

    private static bool HasHash(ReadOnlySpan<byte> data, ReadOnlySpan<byte> expected)
    {
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(data, hash);
        return hash.SequenceEqual(expected);
    }

    private static InvalidDataException Invalid(string message) => new(message);

    internal byte[] ReadValue(long offset, int length)
    {
        byte[] value = new byte[length];
        ReadValue(offset, value);
        return value;
    }

    internal void ReadValue(long offset, Span<byte> value) => ReadValue(stream.SafeFileHandle, offset, value);

    internal static void ReadValue(SafeFileHandle handle, long offset, Span<byte> value)
    {
        while (!value.IsEmpty)
        {
            int count = RandomAccess.Read(handle, value, offset);
            if (count == 0) throw Invalid("The journal value is truncated.");
            offset += count;
            value = value[count..];
        }
    }

    public void Dispose() => stream.Dispose();
}

internal readonly record struct JournalHeader(int HeaderLength, long SnapshotLength, byte[] SnapshotHash, byte[] Generation,
    ulong CheckpointSequence, bool Large)
{
    internal bool Matches(JournalHeader other) =>
        Large == other.Large && HeaderLength == other.HeaderLength && SnapshotLength == other.SnapshotLength && CheckpointSequence == other.CheckpointSequence &&
        SnapshotHash.AsSpan().SequenceEqual(other.SnapshotHash) && Generation.AsSpan().SequenceEqual(other.Generation);
}
