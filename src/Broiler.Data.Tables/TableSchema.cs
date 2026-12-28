namespace Broiler.Data.Tables;

/// <summary>
/// Defines the explicit schema of a named table.
/// </summary>
public sealed class TableSchema
{
    /// <summary>
    /// Gets the name of the table.
    /// </summary>
    public string TableName { get; }

    /// <summary>
    /// Gets the ordered list of column definitions.
    /// </summary>
    public IReadOnlyList<ColumnDefinition> Columns { get; }

    /// <summary>
    /// Initializes a new instance of the <see cref="TableSchema"/> class.
    /// </summary>
    /// <param name="tableName">The table name. Cannot be null or whitespace.</param>
    /// <param name="columns">The column definitions. Must contain at least one column with unique names.</param>
    public TableSchema(string tableName, IEnumerable<ColumnDefinition> columns)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);
        ArgumentNullException.ThrowIfNull(columns);

        TableName = tableName;
        ColumnDefinition[] colArray = columns is ICollection<ColumnDefinition> coll
            ? CopyCollection(coll)
            : columns.ToArray();

        if (colArray.Length == 0)
        {
            throw new ArgumentException("A table schema must contain at least one column.", nameof(columns));
        }

        if (colArray.Length <= 16)
        {
            // Zero-allocation duplicate validation for typical table/projection schemas
            for (int i = 0; i < colArray.Length; i++)
            {
                ColumnDefinition col = colArray[i];
                ArgumentNullException.ThrowIfNull(col);
                for (int j = 0; j < i; j++)
                {
                    if (string.Equals(colArray[j].Name, col.Name, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new ArgumentException($"Duplicate column name '{col.Name}' in table schema '{tableName}'.", nameof(columns));
                    }
                }
            }
        }
        else
        {
            var seen = new HashSet<string>(colArray.Length, StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < colArray.Length; i++)
            {
                ColumnDefinition col = colArray[i];
                ArgumentNullException.ThrowIfNull(col);
                if (!seen.Add(col.Name))
                {
                    throw new ArgumentException($"Duplicate column name '{col.Name}' in table schema '{tableName}'.", nameof(columns));
                }
            }
        }

        Columns = colArray;
    }

    private static ColumnDefinition[] CopyCollection(ICollection<ColumnDefinition> coll)
    {
        if (coll.Count == 0)
        {
            return [];
        }

        var array = new ColumnDefinition[coll.Count];
        coll.CopyTo(array, 0);
        return array;
    }

    /// <summary>
    /// Gets the 0-based index of the column with the specified name.
    /// </summary>
    /// <param name="columnName">The name of the column to find.</param>
    /// <returns>The 0-based column index.</returns>
    public int GetColumnIndex(string columnName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(columnName);
        for (int i = 0; i < Columns.Count; i++)
        {
            if (string.Equals(Columns[i].Name, columnName, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        throw new ArgumentException($"Column '{columnName}' does not exist in table '{TableName}'.");
    }

    /// <summary>
    /// Gets the column definition with the specified name.
    /// </summary>
    /// <param name="columnName">The column name.</param>
    /// <returns>The column definition.</returns>
    public ColumnDefinition GetColumn(string columnName) => Columns[GetColumnIndex(columnName)];

    /// <summary>
    /// Resolves a projection. No names selects every column and leaves <paramref name="indices"/> null.
    /// </summary>
    internal TableSchema Project(IReadOnlyList<string>? columnNames, out int[]? indices)
    {
        if (columnNames == null || columnNames.Count == 0)
        {
            indices = null;
            return this;
        }

        indices = new int[columnNames.Count];
        var columns = new ColumnDefinition[columnNames.Count];
        for (int i = 0; i < columns.Length; i++)
        {
            indices[i] = GetColumnIndex(columnNames[i]);
            columns[i] = Columns[indices[i]];
        }

        return new TableSchema(TableName, columns);
    }
}
