namespace Broiler.Data.Tables;

using System.Buffers.Binary;
using System.IO;
using System.Text;

internal static class TableMetadataSerializer
{
    private static ReadOnlySpan<byte> SchemaMagic => "SCH1"u8;
    private static ReadOnlySpan<byte> DerivedSchemaMagic => "SCH2"u8;
    private static ReadOnlySpan<byte> CatalogMagic => "CAT1"u8;

    public static byte[] SerializeSchema(TableSchema schema, long nextRecordId, IReadOnlyCollection<long>? recordIds)
    {
        var columns = schema.Columns;
        int totalLength = 4 + 4 + 8;
        if (recordIds != null)
        {
            totalLength += 4 + (recordIds.Count * 8);
        }
        else if (nextRecordId <= 0)
        {
            throw new InvalidDataException($"Invalid next record ID for table '{schema.TableName}'.");
        }
        for (int i = 0; i < columns.Count; i++)
        {
            totalLength += 4 + Encoding.UTF8.GetByteCount(columns[i].Name) + 2;
        }

        byte[] buffer = new byte[totalLength];
        Span<byte> span = buffer;
        int offset = 0;

        (recordIds == null ? DerivedSchemaMagic : SchemaMagic).CopyTo(span.Slice(offset, 4));
        offset += 4;
        BinaryPrimitives.WriteInt32LittleEndian(span.Slice(offset, 4), columns.Count);
        offset += 4;

        for (int i = 0; i < columns.Count; i++)
        {
            ColumnDefinition col = columns[i];
            int nameLen = Encoding.UTF8.GetBytes(col.Name, span[(offset + 4)..]);
            BinaryPrimitives.WriteInt32LittleEndian(span.Slice(offset, 4), nameLen);
            offset += 4 + nameLen;
            span[offset++] = (byte)col.DataType;
            span[offset++] = col.IsNullable ? (byte)1 : (byte)0;
        }

        BinaryPrimitives.WriteInt64LittleEndian(span.Slice(offset, 8), nextRecordId);
        if (recordIds == null) return buffer;

        offset += 8;
        BinaryPrimitives.WriteInt32LittleEndian(span.Slice(offset, 4), recordIds.Count);
        offset += 4;

        foreach (long id in recordIds)
        {
            BinaryPrimitives.WriteInt64LittleEndian(span.Slice(offset, 8), id);
            offset += 8;
        }

        return buffer;
    }

    public static (TableSchema Schema, long NextRecordId, HashSet<long>? RecordIds) DeserializeSchema(string tableName, byte[] bytes)
    {
        if (bytes.Length < 8)
        {
            throw new InvalidDataException($"Schema payload for table '{tableName}' is truncated.");
        }

        ReadOnlySpan<byte> span = bytes;
        int offset = 0;

        bool derived = span[..4].SequenceEqual(DerivedSchemaMagic);
        if (!derived && !span[..4].SequenceEqual(SchemaMagic))
        {
            throw new InvalidDataException($"Invalid schema magic header for table '{tableName}'. Expected 'SCH1' or 'SCH2'.");
        }
        offset += 4;

        int colCount = BinaryPrimitives.ReadInt32LittleEndian(span.Slice(offset, 4));
        offset += 4;
        if (colCount <= 0)
        {
            throw new InvalidDataException($"Invalid column count {colCount} for table '{tableName}'.");
        }

        var columns = new List<ColumnDefinition>(colCount);
        for (int i = 0; i < colCount; i++)
        {
            if (offset + 4 > span.Length)
            {
                throw new InvalidDataException($"Schema column header is truncated in table '{tableName}'.");
            }

            int nameLen = BinaryPrimitives.ReadInt32LittleEndian(span.Slice(offset, 4));
            offset += 4;
            if (nameLen < 0 || offset + nameLen + 2 > span.Length)
            {
                throw new InvalidDataException($"Invalid column name length {nameLen} in table '{tableName}'.");
            }

            string colName = Encoding.UTF8.GetString(span.Slice(offset, nameLen));
            offset += nameLen;

            byte dataTypeByte = span[offset++];
            if (!Enum.IsDefined((DataType)dataTypeByte))
            {
                throw new InvalidDataException($"Invalid data type byte {dataTypeByte} in table '{tableName}'.");
            }
            DataType dataType = (DataType)dataTypeByte;
            bool isNullable = span[offset++] != 0;

            columns.Add(new ColumnDefinition(colName, dataType, isNullable));
        }

        if (offset + (derived ? 8 : 12) > span.Length)
        {
            throw new InvalidDataException($"Schema state is truncated in table '{tableName}'.");
        }

        long nextRecordId = BinaryPrimitives.ReadInt64LittleEndian(span.Slice(offset, 8));
        offset += 8;
        var schema = new TableSchema(tableName, columns);
        if (derived)
        {
            if (nextRecordId <= 0 || offset != span.Length)
            {
                throw new InvalidDataException($"Invalid derived membership schema for table '{tableName}'.");
            }

            return (schema, nextRecordId, null);
        }

        int recordCount = BinaryPrimitives.ReadInt32LittleEndian(span.Slice(offset, 4));
        offset += 4;

        if (recordCount < 0 || offset + (recordCount * 8L) > span.Length)
        {
            throw new InvalidDataException($"Invalid record count or truncated record IDs in table '{tableName}'.");
        }

        var recordIds = new HashSet<long>(recordCount);
        for (int i = 0; i < recordCount; i++)
        {
            recordIds.Add(BinaryPrimitives.ReadInt64LittleEndian(span.Slice(offset, 8)));
            offset += 8;
        }

        return (schema, nextRecordId, recordIds);
    }

    public static byte[] SerializeCatalog(IEnumerable<string> tableNames)
    {
        var list = tableNames is IList<string> existing ? existing : [.. tableNames];
        int totalLength = 8;
        for (int i = 0; i < list.Count; i++)
        {
            totalLength += 4 + Encoding.UTF8.GetByteCount(list[i]);
        }

        byte[] buffer = new byte[totalLength];
        Span<byte> span = buffer;
        int offset = 0;

        CatalogMagic.CopyTo(span.Slice(offset, 4));
        offset += 4;
        BinaryPrimitives.WriteInt32LittleEndian(span.Slice(offset, 4), list.Count);
        offset += 4;

        for (int i = 0; i < list.Count; i++)
        {
            int len = Encoding.UTF8.GetBytes(list[i], span.Slice(offset + 4));
            BinaryPrimitives.WriteInt32LittleEndian(span.Slice(offset, 4), len);
            offset += 4 + len;
        }

        return buffer;
    }

    public static List<string> DeserializeCatalog(byte[] bytes)
    {
        if (bytes.Length < 8)
        {
            throw new InvalidDataException("Catalog payload is truncated.");
        }

        ReadOnlySpan<byte> span = bytes;
        int offset = 0;

        if (!span.Slice(offset, 4).SequenceEqual(CatalogMagic))
        {
            throw new InvalidDataException("Invalid catalog magic header. Expected 'CAT1'.");
        }
        offset += 4;

        int count = BinaryPrimitives.ReadInt32LittleEndian(span.Slice(offset, 4));
        offset += 4;
        if (count < 0)
        {
            throw new InvalidDataException($"Negative table count {count} in catalog.");
        }

        var list = new List<string>(count);
        for (int i = 0; i < count; i++)
        {
            if (offset + 4 > span.Length)
            {
                throw new InvalidDataException("Invalid or truncated table name in catalog.");
            }
            int nameLen = BinaryPrimitives.ReadInt32LittleEndian(span.Slice(offset, 4));
            offset += 4;
            if (nameLen < 0 || offset + nameLen > span.Length)
            {
                throw new InvalidDataException("Invalid or truncated table name in catalog.");
            }

            list.Add(Encoding.UTF8.GetString(span.Slice(offset, nameLen)));
            offset += nameLen;
        }

        return list;
    }
}
