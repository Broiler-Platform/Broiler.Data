namespace Broiler.Data.Tables;

using System.Buffers.Binary;
using System.IO;
using System.Text;

/// <summary>
/// Zero-allocation typed column reader over an immutable serialized record payload ('REC1' binary format).
/// Used by streaming data readers to avoid boxing value types and decoding unrequested columns.
/// </summary>
public static class RecordPayloadReader
{
    private static ReadOnlySpan<byte> RecordMagic => "REC1"u8;

    /// <summary>
    /// Validates the 'REC1' header and null-bitmap presence of a serialized record payload.
    /// </summary>
    public static void ValidateHeader(ReadOnlySpan<byte> bytes, TableSchema schema)
    {
        int bitmapLength = (schema.Columns.Count + 7) >> 3;
        if (bytes.Length < 4 + bitmapLength)
        {
            throw new InvalidDataException("Record payload is truncated.");
        }

        if (!bytes.Slice(0, 4).SequenceEqual(RecordMagic))
        {
            throw new InvalidDataException("Invalid record magic header. Expected 'REC1'.");
        }
    }

    /// <summary>
    /// Checks whether the column at <paramref name="schemaColIndex"/> is NULL in <paramref name="bytes"/>.
    /// </summary>
    public static bool IsNull(ReadOnlySpan<byte> bytes, TableSchema schema, int schemaColIndex)
    {
        int byteIdx = 4 + (schemaColIndex >> 3);
        return (bytes[byteIdx] & (1 << (schemaColIndex & 7))) != 0;
    }

    /// <summary>
    /// Reads a non-null 64-bit integer directly from <paramref name="bytes"/> without boxing.
    /// </summary>
    public static long ReadInt64(ReadOnlySpan<byte> bytes, TableSchema schema, int schemaColIndex)
    {
        int offset = SeekColumnOffset(bytes, schema, schemaColIndex, out bool isNull);
        if (isNull) throw new InvalidCastException($"Column '{schema.Columns[schemaColIndex].Name}' is NULL.");
        if (offset + 8 > bytes.Length) throw new InvalidDataException("Truncated Integer value in record payload.");
        return BinaryPrimitives.ReadInt64LittleEndian(bytes.Slice(offset, 8));
    }

    /// <summary>
    /// Reads a non-null 64-bit floating-point value directly from <paramref name="bytes"/> without boxing.
    /// </summary>
    public static double ReadDouble(ReadOnlySpan<byte> bytes, TableSchema schema, int schemaColIndex)
    {
        int offset = SeekColumnOffset(bytes, schema, schemaColIndex, out bool isNull);
        if (isNull) throw new InvalidCastException($"Column '{schema.Columns[schemaColIndex].Name}' is NULL.");
        if (offset + 8 > bytes.Length) throw new InvalidDataException("Truncated Real value in record payload.");
        return BinaryPrimitives.ReadDoubleLittleEndian(bytes.Slice(offset, 8));
    }

    /// <summary>
    /// Reads a non-null boolean value directly from <paramref name="bytes"/> without boxing.
    /// </summary>
    public static bool ReadBoolean(ReadOnlySpan<byte> bytes, TableSchema schema, int schemaColIndex)
    {
        int offset = SeekColumnOffset(bytes, schema, schemaColIndex, out bool isNull);
        if (isNull) throw new InvalidCastException($"Column '{schema.Columns[schemaColIndex].Name}' is NULL.");
        if (offset + 1 > bytes.Length) throw new InvalidDataException("Truncated Boolean value in record payload.");
        return bytes[offset] != 0;
    }

    /// <summary>
    /// Decodes a non-null UTF-8 text column directly from <paramref name="bytes"/>.
    /// </summary>
    public static string ReadString(ReadOnlySpan<byte> bytes, TableSchema schema, int schemaColIndex)
    {
        int offset = SeekColumnOffset(bytes, schema, schemaColIndex, out bool isNull);
        if (isNull) throw new InvalidCastException($"Column '{schema.Columns[schemaColIndex].Name}' is NULL.");
        if (offset + 4 > bytes.Length) throw new InvalidDataException("Truncated Text length in record payload.");
        int len = BinaryPrimitives.ReadInt32LittleEndian(bytes.Slice(offset, 4));
        offset += 4;
        if (len < 0 || offset + len > bytes.Length) throw new InvalidDataException("Invalid or truncated Text payload.");
        return len == 0 ? string.Empty : Encoding.UTF8.GetString(bytes.Slice(offset, len));
    }

    /// <summary>
    /// Copies a non-null binary blob column from <paramref name="bytes"/> into a newly allocated byte array.
    /// </summary>
    public static byte[] ReadBlob(ReadOnlySpan<byte> bytes, TableSchema schema, int schemaColIndex)
    {
        int offset = SeekColumnOffset(bytes, schema, schemaColIndex, out bool isNull);
        if (isNull) throw new InvalidCastException($"Column '{schema.Columns[schemaColIndex].Name}' is NULL.");
        if (offset + 4 > bytes.Length) throw new InvalidDataException("Truncated Blob length in record payload.");
        int len = BinaryPrimitives.ReadInt32LittleEndian(bytes.Slice(offset, 4));
        offset += 4;
        if (len < 0 || offset + len > bytes.Length) throw new InvalidDataException("Invalid or truncated Blob payload.");
        return len == 0 ? [] : bytes.Slice(offset, len).ToArray();
    }

    /// <summary>
    /// Reads the column value as an object (returning <c>null</c> if SQL NULL).
    /// </summary>
    public static object? ReadValue(ReadOnlySpan<byte> bytes, TableSchema schema, int schemaColIndex)
    {
        int offset = SeekColumnOffset(bytes, schema, schemaColIndex, out bool isNull);
        if (isNull)
        {
            return null;
        }

        switch (schema.Columns[schemaColIndex].DataType)
        {
            case DataType.Integer:
                if (offset + 8 > bytes.Length) throw new InvalidDataException("Truncated Integer value in record payload.");
                return BinaryPrimitives.ReadInt64LittleEndian(bytes.Slice(offset, 8));
            case DataType.Real:
                if (offset + 8 > bytes.Length) throw new InvalidDataException("Truncated Real value in record payload.");
                return BinaryPrimitives.ReadDoubleLittleEndian(bytes.Slice(offset, 8));
            case DataType.Text:
                if (offset + 4 > bytes.Length) throw new InvalidDataException("Truncated Text length in record payload.");
                int textLen = BinaryPrimitives.ReadInt32LittleEndian(bytes.Slice(offset, 4));
                offset += 4;
                if (textLen < 0 || offset + textLen > bytes.Length) throw new InvalidDataException("Invalid or truncated Text payload.");
                return textLen == 0 ? string.Empty : Encoding.UTF8.GetString(bytes.Slice(offset, textLen));
            case DataType.Blob:
                if (offset + 4 > bytes.Length) throw new InvalidDataException("Truncated Blob length in record payload.");
                int blobLen = BinaryPrimitives.ReadInt32LittleEndian(bytes.Slice(offset, 4));
                offset += 4;
                if (blobLen < 0 || offset + blobLen > bytes.Length) throw new InvalidDataException("Invalid or truncated Blob payload.");
                return blobLen == 0 ? Array.Empty<byte>() : bytes.Slice(offset, blobLen).ToArray();
            case DataType.Boolean:
                if (offset + 1 > bytes.Length) throw new InvalidDataException("Truncated Boolean value in record payload.");
                return bytes[offset] != 0;
            default:
                throw new InvalidOperationException($"Unsupported data type {schema.Columns[schemaColIndex].DataType}.");
        }
    }

    /// <summary>
    /// Deserializes a full or projected <see cref="Record"/> from a raw payload (used for lazy materialization).
    /// </summary>
    public static Record DeserializeRow(byte[] bytes, long recordId, TableSchema sourceSchema, int[]? projectionIndices) =>
        projectionIndices != null
            ? RecordSerializer.DeserializeProjected(bytes, recordId, sourceSchema, projectionIndices)
            : RecordSerializer.Deserialize(bytes, recordId, sourceSchema);

    private static int SeekColumnOffset(ReadOnlySpan<byte> bytes, TableSchema schema, int targetColIndex, out bool isNull)
    {
        var columns = schema.Columns;
        int colCount = columns.Count;
        int bitmapLength = (colCount + 7) >> 3;
        ReadOnlySpan<byte> nullBitmap = bytes.Slice(4, bitmapLength);

        if ((nullBitmap[targetColIndex >> 3] & (1 << (targetColIndex & 7))) != 0)
        {
            isNull = true;
            return -1;
        }

        isNull = false;
        int offset = 4 + bitmapLength;

        for (int i = 0; i < targetColIndex; i++)
        {
            if ((nullBitmap[i >> 3] & (1 << (i & 7))) != 0)
            {
                continue;
            }

            switch (columns[i].DataType)
            {
                case DataType.Integer:
                case DataType.Real:
                    offset += 8;
                    break;
                case DataType.Text:
                case DataType.Blob:
                    if (offset + 4 > bytes.Length) throw new InvalidDataException("Truncated variable-length header in record payload.");
                    int len = BinaryPrimitives.ReadInt32LittleEndian(bytes.Slice(offset, 4));
                    offset += 4 + len;
                    break;
                case DataType.Boolean:
                    offset += 1;
                    break;
            }
        }

        return offset;
    }
}
