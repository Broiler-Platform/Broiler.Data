namespace Broiler.Data.Sql;

using System.Collections;
using Broiler.Data.Tables;

/// <summary>
/// Immutable serialized row snapshot returned for zero-copy streaming by <c>BroilerDataReader</c>.
/// </summary>
internal sealed class RawRowSet(
    TableSchema sourceSchema,
    int[]? projectionIndices,
    IReadOnlyList<long> recordIds,
    IReadOnlyList<byte[]> payloads)
{
    public TableSchema SourceSchema { get; } = sourceSchema;
    public int[]? ProjectionIndices { get; } = projectionIndices;
    public IReadOnlyList<long> RecordIds { get; } = recordIds;
    public IReadOnlyList<byte[]> Payloads { get; } = payloads;
}

/// <summary>
/// Represents the result of executing a SQL statement.
/// </summary>
public sealed class SqlResult : IEnumerable<Record>
{
    private IReadOnlyList<Record>? _records;
    internal RawRowSet? RawRows { get; }

    /// <summary>
    /// Gets the result schema for query statements, or null for non-query statements.
    /// </summary>
    public TableSchema? Schema { get; }

    /// <summary>
    /// Gets the records returned by a SELECT query.
    /// </summary>
    public IReadOnlyList<Record> Records => _records ??= MaterializeRecords();

    /// <summary>
    /// Gets the number of rows affected by an INSERT, UPDATE, or DELETE statement.
    /// </summary>
    public int RowsAffected { get; }

    /// <summary>
    /// Gets the assigned identifier of the last inserted record, if applicable.
    /// </summary>
    public long? LastInsertedId { get; }

    /// <summary>
    /// Gets the name of the secondary index utilized by a query, if applicable.
    /// </summary>
    public string? UsedIndexName { get; }

    /// <summary>
    /// Gets an optional message describing the result of a DDL or transaction command.
    /// </summary>
    public string? Message { get; }

    public SqlResult(
        TableSchema? schema,
        IReadOnlyList<Record>? records = null,
        int rowsAffected = 0,
        long? lastInsertedId = null,
        string? usedIndexName = null,
        string? message = null)
    {
        Schema = schema;
        _records = records ?? [];
        RowsAffected = rowsAffected;
        LastInsertedId = lastInsertedId;
        UsedIndexName = usedIndexName;
        Message = message;
    }

    private SqlResult(TableSchema schema, RawRowSet rawRows, string? usedIndexName)
    {
        Schema = schema;
        RawRows = rawRows;
        _records = null;
        RowsAffected = 0;
        UsedIndexName = usedIndexName;
    }

    public static SqlResult Query(TableSchema schema, IReadOnlyList<Record> records, string? usedIndexName = null) =>
        new(schema, records, rowsAffected: 0, lastInsertedId: null, usedIndexName: usedIndexName);

    internal static SqlResult RawQuery(
        TableSchema resultSchema,
        TableSchema sourceSchema,
        int[]? projectionIndices,
        IReadOnlyList<long> recordIds,
        IReadOnlyList<byte[]> payloads,
        string? usedIndexName = null) =>
        new(resultSchema, new RawRowSet(sourceSchema, projectionIndices, recordIds, payloads), usedIndexName);

    public static SqlResult Mutation(int rowsAffected, long? lastInsertedId = null) =>
        new(schema: null, records: null, rowsAffected: rowsAffected, lastInsertedId: lastInsertedId);

    public static SqlResult Command(string message) =>
        new(schema: null, records: null, rowsAffected: 0, lastInsertedId: null, usedIndexName: null, message: message);

    private IReadOnlyList<Record> MaterializeRecords()
    {
        if (RawRows == null)
        {
            return [];
        }

        int count = RawRows.Payloads.Count;
        var list = new List<Record>(count);
        for (int i = 0; i < count; i++)
        {
            list.Add(RecordPayloadReader.DeserializeRow(
                RawRows.Payloads[i],
                RawRows.RecordIds[i],
                RawRows.SourceSchema,
                RawRows.ProjectionIndices));
        }
        return list;
    }

    public IEnumerator<Record> GetEnumerator() => Records.GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
