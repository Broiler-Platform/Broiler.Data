namespace Broiler.Data.Tables;

/// <summary>
/// Represents a structured, typed table record.
/// </summary>
public sealed class Record
{
    /// <summary>
    /// Gets the stable unique identifier of the record.
    /// </summary>
    public long Id { get; internal set; }

    /// <summary>
    /// Gets the ordered array of column values.
    /// </summary>
    public object?[] Values { get; }

    /// <summary>
    /// Initializes a new instance of the <see cref="Record"/> class.
    /// </summary>
    /// <param name="values">The column values matching the table schema.</param>
    public Record(params object?[] values)
    {
        ArgumentNullException.ThrowIfNull(values);
        Values = values;
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="Record"/> class with an explicit record identifier.
    /// </summary>
    /// <param name="id">The stable record identifier.</param>
    /// <param name="values">The array of column values.</param>
    public Record(long id, object?[] values)
    {
        ArgumentNullException.ThrowIfNull(values);
        Id = id;
        Values = values;
    }

    /// <summary>
    /// Gets the value at the specified column index.
    /// </summary>
    public object? this[int index] => Values[index];

    /// <summary>
    /// Gets the 64-bit integer value at the specified column index.
    /// </summary>
    public long GetInt64(int index) => (long)Values[index]!;

    /// <summary>
    /// Gets the 64-bit real/double value at the specified column index.
    /// </summary>
    public double GetDouble(int index) => (double)Values[index]!;

    /// <summary>
    /// Gets the text string value at the specified column index.
    /// </summary>
    public string GetString(int index) => (string)Values[index]!;

    /// <summary>
    /// Gets the binary blob value at the specified column index.
    /// </summary>
    public byte[] GetBlob(int index) => (byte[])Values[index]!;

    /// <summary>
    /// Gets the boolean value at the specified column index.
    /// </summary>
    public bool GetBoolean(int index) => (bool)Values[index]!;

    /// <summary>
    /// Determines whether the value at the specified column index is null.
    /// </summary>
    public bool IsNull(int index) => Values[index] is null;

    internal Record Copy(bool[]? columnMask = null)
    {
        var values = new object?[Values.Length];
        bool useMask = columnMask?.Length == values.Length;
        for (int i = 0; i < values.Length; i++)
        {
            if (!useMask || columnMask![i])
            {
                object? value = Values[i];
                values[i] = value is byte[] blob ? (byte[])blob.Clone() : value;
            }
        }
        return new Record(Id, values);
    }

    internal Record Project(int[] indices)
    {
        var values = new object?[indices.Length];
        for (int i = 0; i < indices.Length; i++)
        {
            values[i] = Values[indices[i]];
        }
        return new Record(Id, values);
    }
}
