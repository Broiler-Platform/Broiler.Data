namespace Broiler.Data.Query;

/// <summary>
/// Specifies the sorting direction in query ordering clauses.
/// </summary>
public enum SortDirection
{
    /// <summary>
    /// Ascending order (lowest values first, nulls first).
    /// </summary>
    Ascending,

    /// <summary>
    /// Descending order (highest values first, nulls last).
    /// </summary>
    Descending
}
