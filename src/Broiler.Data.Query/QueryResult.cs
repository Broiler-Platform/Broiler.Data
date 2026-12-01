namespace Broiler.Data.Query;

using System.Collections;
using Broiler.Data.Tables;

/// <summary>
/// Represents the result set of an executed query.
/// </summary>
/// <remarks>
/// Initializes a new instance of the <see cref="QueryResult"/> class.
/// </remarks>
/// <param name="schema">The result schema.</param>
/// <param name="records">The enumerable records.</param>
/// <param name="usedIndexName">The name of the index used, or null if full table scan.</param>
public sealed class QueryResult(TableSchema schema, IEnumerable<Record> records, string? usedIndexName = null) : IEnumerable<Record>
{
    private readonly IEnumerable<Record> _records = records ?? throw new ArgumentNullException(nameof(records));
    private IReadOnlyList<Record>? _materialized;

    /// <summary>
    /// Gets the schema of the query result (including any applied projections).
    /// </summary>
    public TableSchema Schema { get; } = schema ?? throw new ArgumentNullException(nameof(schema));

    /// <summary>
    /// Gets the name of the secondary index used to accelerate this query, or null if a full table scan was performed.
    /// </summary>
    public string? UsedIndexName { get; } = usedIndexName;

    /// <summary>
    /// Gets the records as an in-memory materialized list.
    /// </summary>
    public IReadOnlyList<Record> ToList()
    {
        if (_materialized == null)
        {
            _materialized = _records is IReadOnlyList<Record> existing
                ? existing
                : [.. _records];
        }
        return _materialized;
    }

    /// <inheritdoc />
    public IEnumerator<Record> GetEnumerator() =>
        _materialized != null ? _materialized.GetEnumerator() : _records.GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
