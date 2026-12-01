namespace Broiler.Data.Query;

/// <summary>
/// Defines an ordering specification for a single column.
/// </summary>
public sealed class OrderByClause
{
    /// <summary>
    /// Gets the column name to sort by.
    /// </summary>
    public string ColumnName { get; }

    /// <summary>
    /// Gets the sorting direction.
    /// </summary>
    public SortDirection Direction { get; }

    /// <summary>
    /// Initializes a new instance of the <see cref="OrderByClause"/> class.
    /// </summary>
    /// <param name="columnName">The column name. Cannot be null or whitespace.</param>
    /// <param name="direction">The sort direction. Defaults to Ascending.</param>
    public OrderByClause(string columnName, SortDirection direction = SortDirection.Ascending)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(columnName);
        ColumnName = columnName;
        Direction = direction;
    }
}
