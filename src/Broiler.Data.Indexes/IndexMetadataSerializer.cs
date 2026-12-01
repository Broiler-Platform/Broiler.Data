namespace Broiler.Data.Indexes;

using System.IO;
using System.Text;

internal sealed record IndexMetadata(string IndexName, string TableName, string ColumnName);

internal static class IndexMetadataSerializer
{
    private static readonly byte[] IndexMagic = [(byte)'I', (byte)'D', (byte)'X', (byte)'1'];
    private static readonly byte[] CatalogMagic = [(byte)'I', (byte)'C', (byte)'A', (byte)'1'];

    public static byte[] SerializeIndex(IndexMetadata metadata)
    {
        using var ms = new MemoryStream();
        using var writer = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);

        writer.Write(IndexMagic);
        writer.Write(metadata.IndexName);
        writer.Write(metadata.TableName);
        writer.Write(metadata.ColumnName);

        writer.Flush();
        return ms.ToArray();
    }

    public static IndexMetadata DeserializeIndex(byte[] bytes)
    {
        if (bytes.Length < 4)
        {
            throw new InvalidDataException("Index metadata is truncated.");
        }

        using var ms = new MemoryStream(bytes, writable: false);
        using var reader = new BinaryReader(ms, Encoding.UTF8, leaveOpen: false);

        byte[] magic = reader.ReadBytes(4);
        if (!magic.AsSpan().SequenceEqual(IndexMagic))
        {
            throw new InvalidDataException("Invalid index metadata magic header. Expected 'IDX1'.");
        }

        string indexName = reader.ReadString();
        string tableName = reader.ReadString();
        string columnName = reader.ReadString();

        return new IndexMetadata(indexName, tableName, columnName);
    }

    public static byte[] SerializeCatalog(IEnumerable<string> indexNames)
    {
        using var ms = new MemoryStream();
        using var writer = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);

        writer.Write(CatalogMagic);
        var list = indexNames.ToList();
        writer.Write(list.Count);

        foreach (string name in list)
        {
            writer.Write(name);
        }

        writer.Flush();
        return ms.ToArray();
    }

    public static List<string> DeserializeCatalog(byte[] bytes)
    {
        if (bytes.Length < 8)
        {
            throw new InvalidDataException("Index catalog is truncated.");
        }

        using var ms = new MemoryStream(bytes, writable: false);
        using var reader = new BinaryReader(ms, Encoding.UTF8, leaveOpen: false);

        byte[] magic = reader.ReadBytes(4);
        if (!magic.AsSpan().SequenceEqual(CatalogMagic))
        {
            throw new InvalidDataException("Invalid index catalog magic header. Expected 'ICA1'.");
        }

        int count = reader.ReadInt32();
        if (count < 0)
        {
            throw new InvalidDataException($"Invalid index catalog count {count}.");
        }

        var list = new List<string>(count);
        for (int i = 0; i < count; i++)
        {
            list.Add(reader.ReadString());
        }

        return list;
    }
}
