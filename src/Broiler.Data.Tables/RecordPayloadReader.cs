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
    /// <summary>
    /// Validates the 'REC1' header and null-bitmap presence of a serialized record payload.
    /// </summary>
    public static void ValidateHeader(ReadOnlySpan<byte> bytes, TableSchema schema) => RecordSerializer.ReadHeader(bytes, schema);

    /// <summary>
    /// Checks whether the column at <paramref name="schemaColIndex"/> is NULL in <paramref name="bytes"/>.
    /// </summary>
    public static bool IsNull(ReadOnlySpan<byte> bytes, TableSchema schema, int schemaColIndex) =>
        RecordSerializer.IsNull(bytes, schemaColIndex);

    /// <summary>
    /// Reads a non-null 64-bit integer directly from <paramref name="bytes"/> without boxing.
    /// </summary>
    public static long ReadInt64(ReadOnlySpan<byte> bytes, TableSchema schema, int schemaColIndex) =>
        BinaryPrimitives.ReadInt64LittleEndian(ReadNonNull(bytes, schema, schemaColIndex, DataType.Integer));

    /// <summary>
    /// Reads a non-null 64-bit floating-point value directly from <paramref name="bytes"/> without boxing.
    /// </summary>
    public static double ReadDouble(ReadOnlySpan<byte> bytes, TableSchema schema, int schemaColIndex) =>
        BinaryPrimitives.ReadDoubleLittleEndian(ReadNonNull(bytes, schema, schemaColIndex, DataType.Real));

    /// <summary>
    /// Reads a non-null boolean value directly from <paramref name="bytes"/> without boxing.
    /// </summary>
    public static bool ReadBoolean(ReadOnlySpan<byte> bytes, TableSchema schema, int schemaColIndex) =>
        ReadNonNull(bytes, schema, schemaColIndex, DataType.Boolean)[0] != 0;

    /// <summary>
    /// Decodes a non-null UTF-8 text column directly from <paramref name="bytes"/>.
    /// </summary>
    public static string ReadString(ReadOnlySpan<byte> bytes, TableSchema schema, int schemaColIndex) =>
        Encoding.UTF8.GetString(ReadNonNull(bytes, schema, schemaColIndex, DataType.Text));

    /// <summary>
    /// Copies a non-null binary blob column from <paramref name="bytes"/> into a newly allocated byte array.
    /// </summary>
    public static byte[] ReadBlob(ReadOnlySpan<byte> bytes, TableSchema schema, int schemaColIndex) =>
        ReadNonNull(bytes, schema, schemaColIndex, DataType.Blob).ToArray();

    /// <summary>
    /// Reads the column value as an object (returning <c>null</c> if SQL NULL).
    /// </summary>
    public static object? ReadValue(ReadOnlySpan<byte> bytes, TableSchema schema, int schemaColIndex)
    {
        if (RecordSerializer.IsNull(bytes, schemaColIndex))
        {
            return null;
        }

        DataType dataType = schema.Columns[schemaColIndex].DataType;
        int offset = SeekColumn(bytes, schema, schemaColIndex);
        return RecordSerializer.Decode(RecordSerializer.ReadField(bytes, dataType, ref offset), dataType);
    }

    /// <summary>
    /// Deserializes a full or projected <see cref="Record"/> from a raw payload (used for lazy materialization).
    /// </summary>
    public static Record DeserializeRow(byte[] bytes, long recordId, TableSchema sourceSchema, int[]? projectionIndices) =>
        projectionIndices != null
            ? RecordSerializer.DeserializeProjected(bytes, recordId, sourceSchema, projectionIndices)
            : RecordSerializer.Deserialize(bytes, recordId, sourceSchema);

    private static ReadOnlySpan<byte> ReadNonNull(ReadOnlySpan<byte> bytes, TableSchema schema, int schemaColIndex, DataType dataType)
    {
        if (RecordSerializer.IsNull(bytes, schemaColIndex))
        {
            throw new InvalidCastException($"Column '{schema.Columns[schemaColIndex].Name}' is NULL.");
        }

        int offset = SeekColumn(bytes, schema, schemaColIndex);
        return RecordSerializer.ReadField(bytes, dataType, ref offset);
    }

    private static int SeekColumn(ReadOnlySpan<byte> bytes, TableSchema schema, int targetColIndex)
    {
        int offset = RecordSerializer.GetValuesOffset(schema);
        for (int i = 0; i < targetColIndex; i++)
        {
            if (!RecordSerializer.IsNull(bytes, i))
            {
                RecordSerializer.ReadField(bytes, schema.Columns[i].DataType, ref offset);
            }
        }

        return offset;
    }
}
