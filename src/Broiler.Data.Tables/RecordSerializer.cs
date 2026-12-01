namespace Broiler.Data.Tables;

using System.Buffers.Binary;
using System.IO;
using System.Text;

internal static class RecordSerializer
{
    private static ReadOnlySpan<byte> RecordMagic => "REC1"u8;
    private static readonly object BoxedTrue = true;
    private static readonly object BoxedFalse = false;

    public static byte[] Serialize(Record record, TableSchema schema)
    {
        var columns = schema.Columns;
        int colCount = columns.Count;
        int bitmapLength = (colCount + 7) >> 3;

        // Pass 1: Compute exact serialized byte length (zero intermediate stream/array allocations)
        int totalLength = 4 + bitmapLength;
        for (int i = 0; i < colCount; i++)
        {
            object? val = record.Values[i];
            if (val is null)
            {
                continue;
            }

            switch (columns[i].DataType)
            {
                case DataType.Integer:
                case DataType.Real:
                    totalLength += 8;
                    break;
                case DataType.Text:
                    totalLength += 4 + Encoding.UTF8.GetByteCount((string)val);
                    break;
                case DataType.Blob:
                    totalLength += 4 + ((byte[])val).Length;
                    break;
                case DataType.Boolean:
                    totalLength += 1;
                    break;
                default:
                    throw new InvalidOperationException($"Unsupported data type {columns[i].DataType}.");
            }
        }

        // Pass 2: Write directly into a single exact-sized buffer
        byte[] buffer = new byte[totalLength];
        Span<byte> span = buffer;

        RecordMagic.CopyTo(span);
        int offset = 4;

        // Null bitmap (buffer is already zero-initialized)
        for (int i = 0; i < colCount; i++)
        {
            if (record.Values[i] is null)
            {
                span[offset + (i >> 3)] |= (byte)(1 << (i & 7));
            }
        }
        offset += bitmapLength;

        // Non-null values
        for (int i = 0; i < colCount; i++)
        {
            object? val = record.Values[i];
            if (val is null)
            {
                continue;
            }

            switch (columns[i].DataType)
            {
                case DataType.Integer:
                    long intVal = val is long l ? l : Convert.ToInt64(val);
                    BinaryPrimitives.WriteInt64LittleEndian(span.Slice(offset, 8), intVal);
                    offset += 8;
                    break;
                case DataType.Real:
                    double dblVal = val is double d ? d : Convert.ToDouble(val);
                    BinaryPrimitives.WriteDoubleLittleEndian(span.Slice(offset, 8), dblVal);
                    offset += 8;
                    break;
                case DataType.Text:
                    string str = (string)val;
                    int written = Encoding.UTF8.GetBytes(str, span.Slice(offset + 4));
                    BinaryPrimitives.WriteInt32LittleEndian(span.Slice(offset, 4), written);
                    offset += 4 + written;
                    break;
                case DataType.Blob:
                    byte[] blob = (byte[])val;
                    BinaryPrimitives.WriteInt32LittleEndian(span.Slice(offset, 4), blob.Length);
                    blob.AsSpan().CopyTo(span.Slice(offset + 4, blob.Length));
                    offset += 4 + blob.Length;
                    break;
                case DataType.Boolean:
                    span[offset++] = (bool)val ? (byte)1 : (byte)0;
                    break;
                default:
                    throw new InvalidOperationException($"Unsupported data type {columns[i].DataType}.");
            }
        }

        return buffer;
    }

    public static Record Deserialize(byte[] bytes, long recordId, TableSchema schema) =>
        Deserialize(bytes.AsSpan(), recordId, schema, ReadOnlySpan<bool>.Empty);

    public static Record Deserialize(ReadOnlySpan<byte> bytes, long recordId, TableSchema schema) =>
        Deserialize(bytes, recordId, schema, ReadOnlySpan<bool>.Empty);

    public static Record Deserialize(
        ReadOnlySpan<byte> bytes,
        long recordId,
        TableSchema schema,
        ReadOnlySpan<bool> columnMask)
    {
        if (bytes.Length < 4)
        {
            throw new InvalidDataException("Record payload is truncated: less than 4 bytes.");
        }

        if (!bytes.Slice(0, 4).SequenceEqual(RecordMagic))
        {
            throw new InvalidDataException("Invalid record magic header. Expected 'REC1'.");
        }

        var columns = schema.Columns;
        int colCount = columns.Count;
        int bitmapLength = (colCount + 7) >> 3;
        int offset = 4;

        if (offset + bitmapLength > bytes.Length)
        {
            throw new InvalidDataException("Record payload is truncated: missing null bitmap.");
        }

        ReadOnlySpan<byte> nullBitmap = bytes.Slice(offset, bitmapLength);
        offset += bitmapLength;

        bool useMask = !columnMask.IsEmpty;
        object?[] values = new object?[colCount];

        for (int i = 0; i < colCount; i++)
        {
            bool isNull = (nullBitmap[i >> 3] & (1 << (i & 7))) != 0;
            if (isNull)
            {
                if (!columns[i].IsNullable)
                {
                    throw new InvalidDataException($"Record contains NULL for non-nullable column '{columns[i].Name}'.");
                }
                values[i] = null;
                continue;
            }

            bool materialize = !useMask || columnMask[i];

            switch (columns[i].DataType)
            {
                case DataType.Integer:
                    if (offset + 8 > bytes.Length) throw new InvalidDataException("Truncated Integer value in record payload.");
                    if (materialize)
                    {
                        values[i] = BinaryPrimitives.ReadInt64LittleEndian(bytes.Slice(offset, 8));
                    }
                    offset += 8;
                    break;
                case DataType.Real:
                    if (offset + 8 > bytes.Length) throw new InvalidDataException("Truncated Real value in record payload.");
                    if (materialize)
                    {
                        values[i] = BinaryPrimitives.ReadDoubleLittleEndian(bytes.Slice(offset, 8));
                    }
                    offset += 8;
                    break;
                case DataType.Text:
                    if (offset + 4 > bytes.Length) throw new InvalidDataException("Truncated Text length in record payload.");
                    int textLen = BinaryPrimitives.ReadInt32LittleEndian(bytes.Slice(offset, 4));
                    offset += 4;
                    if (textLen < 0 || offset + textLen > bytes.Length) throw new InvalidDataException("Invalid or truncated Text payload.");
                    if (materialize)
                    {
                        values[i] = textLen == 0 ? string.Empty : Encoding.UTF8.GetString(bytes.Slice(offset, textLen));
                    }
                    offset += textLen;
                    break;
                case DataType.Blob:
                    if (offset + 4 > bytes.Length) throw new InvalidDataException("Truncated Blob length in record payload.");
                    int blobLen = BinaryPrimitives.ReadInt32LittleEndian(bytes.Slice(offset, 4));
                    offset += 4;
                    if (blobLen < 0 || offset + blobLen > bytes.Length) throw new InvalidDataException("Invalid or truncated Blob payload.");
                    if (materialize)
                    {
                        values[i] = blobLen == 0 ? Array.Empty<byte>() : bytes.Slice(offset, blobLen).ToArray();
                    }
                    offset += blobLen;
                    break;
                case DataType.Boolean:
                    if (offset + 1 > bytes.Length) throw new InvalidDataException("Truncated Boolean value in record payload.");
                    if (materialize)
                    {
                        values[i] = bytes[offset] != 0 ? BoxedTrue : BoxedFalse;
                    }
                    offset += 1;
                    break;
            }
        }

        return new Record(recordId, values);
    }

    public static Record DeserializeProjected(
        ReadOnlySpan<byte> bytes,
        long recordId,
        TableSchema schema,
        int[] projectionIndices)
    {
        if (bytes.Length < 4)
        {
            throw new InvalidDataException("Record payload is truncated: less than 4 bytes.");
        }

        if (!bytes.Slice(0, 4).SequenceEqual(RecordMagic))
        {
            throw new InvalidDataException("Invalid record magic header. Expected 'REC1'.");
        }

        var columns = schema.Columns;
        int colCount = columns.Count;
        int bitmapLength = (colCount + 7) >> 3;
        int offset = 4;

        if (offset + bitmapLength > bytes.Length)
        {
            throw new InvalidDataException("Record payload is truncated: missing null bitmap.");
        }

        ReadOnlySpan<byte> nullBitmap = bytes.Slice(offset, bitmapLength);
        offset += bitmapLength;

        Span<int> slotMap = colCount <= 64 ? stackalloc int[colCount] : new int[colCount];
        slotMap.Fill(-1);
        bool hasDuplicates = false;
        for (int p = 0; p < projectionIndices.Length; p++)
        {
            int colIdx = projectionIndices[p];
            if (slotMap[colIdx] != -1)
            {
                hasDuplicates = true;
            }
            else
            {
                slotMap[colIdx] = p;
            }
        }

        object?[] projected = new object?[projectionIndices.Length];

        for (int i = 0; i < colCount; i++)
        {
            bool isNull = (nullBitmap[i >> 3] & (1 << (i & 7))) != 0;
            if (isNull)
            {
                if (!columns[i].IsNullable)
                {
                    throw new InvalidDataException($"Record contains NULL for non-nullable column '{columns[i].Name}'.");
                }
                continue;
            }

            int targetSlot = slotMap[i];
            bool materialize = targetSlot >= 0;

            object? val = null;
            switch (columns[i].DataType)
            {
                case DataType.Integer:
                    if (offset + 8 > bytes.Length) throw new InvalidDataException("Truncated Integer value in record payload.");
                    if (materialize)
                    {
                        val = BinaryPrimitives.ReadInt64LittleEndian(bytes.Slice(offset, 8));
                    }
                    offset += 8;
                    break;
                case DataType.Real:
                    if (offset + 8 > bytes.Length) throw new InvalidDataException("Truncated Real value in record payload.");
                    if (materialize)
                    {
                        val = BinaryPrimitives.ReadDoubleLittleEndian(bytes.Slice(offset, 8));
                    }
                    offset += 8;
                    break;
                case DataType.Text:
                    if (offset + 4 > bytes.Length) throw new InvalidDataException("Truncated Text length in record payload.");
                    int textLen = BinaryPrimitives.ReadInt32LittleEndian(bytes.Slice(offset, 4));
                    offset += 4;
                    if (textLen < 0 || offset + textLen > bytes.Length) throw new InvalidDataException("Invalid or truncated Text payload.");
                    if (materialize)
                    {
                        val = textLen == 0 ? string.Empty : Encoding.UTF8.GetString(bytes.Slice(offset, textLen));
                    }
                    offset += textLen;
                    break;
                case DataType.Blob:
                    if (offset + 4 > bytes.Length) throw new InvalidDataException("Truncated Blob length in record payload.");
                    int blobLen = BinaryPrimitives.ReadInt32LittleEndian(bytes.Slice(offset, 4));
                    offset += 4;
                    if (blobLen < 0 || offset + blobLen > bytes.Length) throw new InvalidDataException("Invalid or truncated Blob payload.");
                    if (materialize)
                    {
                        val = blobLen == 0 ? Array.Empty<byte>() : bytes.Slice(offset, blobLen).ToArray();
                    }
                    offset += blobLen;
                    break;
                case DataType.Boolean:
                    if (offset + 1 > bytes.Length) throw new InvalidDataException("Truncated Boolean value in record payload.");
                    if (materialize)
                    {
                        val = bytes[offset] != 0 ? BoxedTrue : BoxedFalse;
                    }
                    offset += 1;
                    break;
            }

            if (materialize)
            {
                projected[targetSlot] = val;
                if (hasDuplicates)
                {
                    for (int p = targetSlot + 1; p < projectionIndices.Length; p++)
                    {
                        if (projectionIndices[p] == i)
                        {
                            projected[p] = val;
                        }
                    }
                }
            }
        }

        return new Record(recordId, projected);
    }
}
