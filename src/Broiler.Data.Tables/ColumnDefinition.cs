namespace Broiler.Data.Tables;

/// <summary>
/// Defines an explicit column schema in a table.
/// </summary>
public sealed class ColumnDefinition
{
    /// <summary>
    /// Gets the name of the column.
    /// </summary>
    public string Name { get; }

    /// <summary>
    /// Gets the data type of the column.
    /// </summary>
    public DataType DataType { get; }

    /// <summary>
    /// Gets a value indicating whether the column permits null values.
    /// </summary>
    public bool IsNullable { get; }

    /// <summary>
    /// Initializes a new instance of the <see cref="ColumnDefinition"/> class.
    /// </summary>
    /// <param name="name">The column name. Cannot be null or whitespace.</param>
    /// <param name="dataType">The primitive data type.</param>
    /// <param name="isNullable">Whether null values are permitted.</param>
    public ColumnDefinition(string name, DataType dataType, bool isNullable = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        Name = name;
        DataType = dataType;
        IsNullable = isNullable;
    }

    /// <inheritdoc />
    public override string ToString() =>
        $"{Name} {DataType}{(IsNullable ? " NULL" : " NOT NULL")}";
}
