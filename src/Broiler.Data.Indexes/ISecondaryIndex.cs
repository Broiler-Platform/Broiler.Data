namespace Broiler.Data.Indexes;

using Broiler.Data.Tables;

/// <summary>
/// Defines the contract for an in-memory secondary index over a single column.
/// </summary>
public interface ISecondaryIndex
{
    /// <summary>
    /// Gets the unique name of the index.
    /// </summary>
    string Name { get; }

    /// <summary>
    /// Gets the name of the indexed table.
    /// </summary>
    string TableName { get; }

    /// <summary>
    /// Gets the name of the indexed column.
    /// </summary>
    string ColumnName { get; }

    /// <summary>
    /// Gets a value indicating whether the index is currently valid and usable.
    /// </summary>
    bool IsValid { get; }

    /// <summary>
    /// Finds all record identifiers matching the exact specified value.
    /// </summary>
    /// <param name="value">The target value, or null for null check.</param>
    /// <returns>A collection of matching record identifiers.</returns>
    IReadOnlyCollection<long> FindEqual(object? value);

    /// <summary>
    /// Finds all record identifiers within the specified range bounds.
    /// </summary>
    /// <param name="lowerBound">The lower bound value, or null if open.</param>
    /// <param name="includeLower">Whether the lower bound is inclusive.</param>
    /// <param name="upperBound">The upper bound value, or null if open.</param>
    /// <param name="includeUpper">Whether the upper bound is inclusive.</param>
    /// <returns>A collection of matching record identifiers.</returns>
    IReadOnlyCollection<long> FindRange(object? lowerBound, bool includeLower, object? upperBound, bool includeUpper);

    /// <summary>
    /// Finds all record identifiers where the indexed column value is null.
    /// </summary>
    /// <returns>A collection of matching record identifiers.</returns>
    IReadOnlyCollection<long> FindNull();

    /// <summary>
    /// Finds all record identifiers where the indexed column value is not null.
    /// </summary>
    /// <returns>A collection of matching record identifiers.</returns>
    IReadOnlyCollection<long> FindNotNull();

    /// <summary>
    /// Rebuilds the index completely from the table's records.
    /// </summary>
    /// <param name="table">The source table.</param>
    void Rebuild(ITable table);

    /// <summary>
    /// Marks the index as invalid, forcing queries to fall back to full table scans.
    /// </summary>
    void Invalidate();
}
