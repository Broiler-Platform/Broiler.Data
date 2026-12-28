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

            totalLength += columns[i].DataType switch
            {
                DataType.Integer or DataType.Real => 8,
                DataType.Text => 4 + Encoding.UTF8.GetByteCount((string)val),
                DataType.Blob => 4 + ((byte[])val).Length,
                DataType.Boolean => 1,
                _ => throw new InvalidOperationException($"Unsupported data type {columns[i].DataType}."),
            };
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
                    int written = Encoding.UTF8.GetBytes(str, span[(offset + 4)..]);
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
        Deserialize(bytes.AsSpan(), recordId, schema, []);

    public static Record Deserialize(ReadOnlySpan<byte> bytes, long recordId, TableSchema schema) =>
        Deserialize(bytes, recordId, schema, []);

    public static Record Deserialize(
        ReadOnlySpan<byte> bytes,
        long recordId,
        TableSchema schema,
        ReadOnlySpan<bool> columnMask)
    {
        int offset = ReadHeader(bytes, schema);
        var columns = schema.Columns;
        object?[] values = new object?[columns.Count];

        for (int i = 0; i < values.Length; i++)
        {
            if (IsNull(bytes, i))
            {
                ThrowIfNotNullable(columns[i]);
                continue;
            }

            ReadOnlySpan<byte> field = ReadField(bytes, columns[i].DataType, ref offset);
            if (columnMask.IsEmpty || columnMask[i])
            {
                values[i] = Decode(field, columns[i].DataType);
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
        int offset = ReadHeader(bytes, schema);
        var columns = schema.Columns;
        int colCount = columns.Count;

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
            if (IsNull(bytes, i))
            {
                ThrowIfNotNullable(columns[i]);
                continue;
            }

            ReadOnlySpan<byte> field = ReadField(bytes, columns[i].DataType, ref offset);
            int targetSlot = slotMap[i];
            if (targetSlot >= 0)
            {
                object val = Decode(field, columns[i].DataType);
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

    /// <summary>Validates the magic and null bitmap, and returns the offset of the first column value.</summary>
    public static int ReadHeader(ReadOnlySpan<byte> bytes, TableSchema schema)
    {
        if (bytes.Length < RecordMagic.Length)
        {
            throw new InvalidDataException("Record payload is truncated: less than 4 bytes.");
        }

        if (!bytes[..RecordMagic.Length].SequenceEqual(RecordMagic))
        {
            throw new InvalidDataException("Invalid record magic header. Expected 'REC1'.");
        }

        int offset = GetValuesOffset(schema);
        if (offset > bytes.Length)
        {
            throw new InvalidDataException("Record payload is truncated: missing null bitmap.");
        }

        return offset;
    }

    public static int GetValuesOffset(TableSchema schema) => RecordMagic.Length + ((schema.Columns.Count + 7) >> 3);

    public static bool IsNull(ReadOnlySpan<byte> bytes, int columnIndex) =>
        (bytes[RecordMagic.Length + (columnIndex >> 3)] & (1 << (columnIndex & 7))) != 0;

    /// <summary>Returns the encoded bytes of the non-null value at <paramref name="offset"/> and advances past it.</summary>
    public static ReadOnlySpan<byte> ReadField(ReadOnlySpan<byte> bytes, DataType dataType, scoped ref int offset)
    {
        int length;
        switch (dataType)
        {
            case DataType.Integer:
            case DataType.Real:
                length = 8;
                break;
            case DataType.Boolean:
                length = 1;
                break;
            case DataType.Text:
            case DataType.Blob:
                if (bytes.Length - offset < 4) throw new InvalidDataException($"Truncated {dataType} length in record payload.");
                length = BinaryPrimitives.ReadInt32LittleEndian(bytes[offset..]);
                offset += 4;
                break;
            default:
                throw new InvalidOperationException($"Unsupported data type {dataType}.");
        }

        if (length < 0 || length > bytes.Length - offset)
        {
            throw new InvalidDataException($"Invalid or truncated {dataType} value in record payload.");
        }

        ReadOnlySpan<byte> field = bytes.Slice(offset, length);
        offset += length;
        return field;
    }

    public static object Decode(ReadOnlySpan<byte> field, DataType dataType) => dataType switch
    {
        DataType.Integer => BinaryPrimitives.ReadInt64LittleEndian(field),
        DataType.Real => BinaryPrimitives.ReadDoubleLittleEndian(field),
        DataType.Text => Encoding.UTF8.GetString(field),
        DataType.Blob => field.ToArray(),
        DataType.Boolean => field[0] != 0 ? BoxedTrue : BoxedFalse,
        _ => throw new InvalidOperationException($"Unsupported data type {dataType}.")
    };

    private static void ThrowIfNotNullable(ColumnDefinition column)
    {
        if (!column.IsNullable)
        {
            throw new InvalidDataException($"Record contains NULL for non-nullable column '{column.Name}'.");
        }
    }
}
