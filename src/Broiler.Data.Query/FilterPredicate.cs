namespace Broiler.Data.Query;

using Broiler.Data.Tables;

/// <summary>
/// Abstract base class for all query filter predicates (AST nodes).
/// </summary>
public abstract class FilterPredicate
{
    /// <summary>
    /// Evaluates the predicate against the specified record and schema.
    /// </summary>
    /// <param name="record">The record being evaluated.</param>
    /// <param name="schema">The table schema.</param>
    /// <returns>true if the record satisfies the predicate; otherwise, false.</returns>
    public bool Evaluate(Record record, TableSchema schema) => Bind(schema)(record);

    /// <summary>
    /// Resolves the referenced columns once and returns a filter to apply to many records of that schema.
    /// </summary>
    internal abstract Func<Record, bool> Bind(TableSchema schema);

    /// <summary>
    /// Validates that all columns referenced by this predicate exist in the schema and have compatible types.
    /// </summary>
    /// <param name="schema">The table schema.</param>
    public abstract void Validate(TableSchema schema);

    /// <summary>
    /// Marks the column indices referenced by this predicate in <paramref name="columnMask"/>.
    /// </summary>
    internal abstract void CollectColumns(TableSchema schema, bool[] columnMask);

    #region Factory Methods

    /// <summary>
    /// Creates an equality comparison predicate.
    /// </summary>
    public static FilterPredicate Equal(string column, object? value) =>
        new ComparisonPredicate(column, ComparisonOperator.Equal, value);

    /// <summary>
    /// Creates an inequality comparison predicate.
    /// </summary>
    public static FilterPredicate NotEqual(string column, object? value) =>
        new ComparisonPredicate(column, ComparisonOperator.NotEqual, value);

    /// <summary>
    /// Creates a less-than comparison predicate.
    /// </summary>
    public static FilterPredicate LessThan(string column, object value) =>
        new ComparisonPredicate(column, ComparisonOperator.LessThan, value);

    /// <summary>
    /// Creates a less-than-or-equal comparison predicate.
    /// </summary>
    public static FilterPredicate LessThanOrEqual(string column, object value) =>
        new ComparisonPredicate(column, ComparisonOperator.LessThanOrEqual, value);

    /// <summary>
    /// Creates a greater-than comparison predicate.
    /// </summary>
    public static FilterPredicate GreaterThan(string column, object value) =>
        new ComparisonPredicate(column, ComparisonOperator.GreaterThan, value);

    /// <summary>
    /// Creates a greater-than-or-equal comparison predicate.
    /// </summary>
    public static FilterPredicate GreaterThanOrEqual(string column, object value) =>
        new ComparisonPredicate(column, ComparisonOperator.GreaterThanOrEqual, value);

    /// <summary>
    /// Creates a null-check predicate.
    /// </summary>
    public static FilterPredicate IsNull(string column) =>
        new NullPredicate(column, isNull: true);

    /// <summary>
    /// Creates a not-null check predicate.
    /// </summary>
    public static FilterPredicate IsNotNull(string column) =>
        new NullPredicate(column, isNull: false);

    /// <summary>
    /// Combines two predicates using logical AND.
    /// </summary>
    public static FilterPredicate And(FilterPredicate left, FilterPredicate right) =>
        new AndPredicate(left, right);

    /// <summary>
    /// Combines two predicates using logical OR.
    /// </summary>
    public static FilterPredicate Or(FilterPredicate left, FilterPredicate right) =>
        new OrPredicate(left, right);

    /// <summary>
    /// Inverts a predicate using logical NOT.
    /// </summary>
    public static FilterPredicate Not(FilterPredicate inner) =>
        new NotPredicate(inner);

    #endregion

    #region Operator Overloads

    /// <summary>
    /// Combines two predicates with logical AND.
    /// </summary>
    public static FilterPredicate operator &(FilterPredicate left, FilterPredicate right) =>
        And(left, right);

    /// <summary>
    /// Combines two predicates with logical OR.
    /// </summary>
    public static FilterPredicate operator |(FilterPredicate left, FilterPredicate right) =>
        Or(left, right);

    /// <summary>
    /// Inverts a predicate with logical NOT.
    /// </summary>
    public static FilterPredicate operator !(FilterPredicate inner) =>
        Not(inner);

    #endregion
}

/// <summary>
/// Evaluates a binary comparison between a column value and an operand.
/// </summary>
public sealed class ComparisonPredicate : FilterPredicate
{
    public string ColumnName { get; }
    public ComparisonOperator Operator { get; }
    public object? Value { get; }

    public ComparisonPredicate(string columnName, ComparisonOperator op, object? value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(columnName);
        ColumnName = columnName;
        Operator = op;
        Value = value;
    }

    public override void Validate(TableSchema schema)
    {
        int colIndex = schema.GetColumnIndex(ColumnName);
        ColumnDefinition col = schema.Columns[colIndex];

        if (Value is null)
        {
            if (Operator is not ComparisonOperator.Equal and not ComparisonOperator.NotEqual)
            {
                throw new ArgumentException(
                    $"Relative comparison '{Operator}' cannot be performed with a null operand on column '{ColumnName}'.");
            }
            return;
        }

        switch (col.DataType)
        {
            case DataType.Integer:
                if (Value is not long and not int and not short and not byte and not sbyte and not uint and not ushort)
                {
                    throw new ArgumentException(
                        $"Column '{ColumnName}' is Integer, but operand is of incompatible type {Value.GetType().Name}.");
                }
                break;
            case DataType.Real:
                if (Value is not double and not float and not long and not int)
                {
                    throw new ArgumentException(
                        $"Column '{ColumnName}' is Real, but operand is of incompatible type {Value.GetType().Name}.");
                }
                break;
            case DataType.Text:
                if (Value is not string)
                {
                    throw new ArgumentException(
                        $"Column '{ColumnName}' is Text, but operand is of incompatible type {Value.GetType().Name}.");
                }
                break;
            case DataType.Blob:
                if (Value is not byte[])
                {
                    throw new ArgumentException(
                        $"Column '{ColumnName}' is Blob, but operand is of incompatible type {Value.GetType().Name}.");
                }
                break;
            case DataType.Boolean:
                if (Value is not bool)
                {
                    throw new ArgumentException(
                        $"Column '{ColumnName}' is Boolean, but operand is of incompatible type {Value.GetType().Name}.");
                }
                break;
        }
    }

    internal override void CollectColumns(TableSchema schema, bool[] columnMask) => columnMask[schema.GetColumnIndex(ColumnName)] = true;

    internal override Func<Record, bool> Bind(TableSchema schema)
    {
        int index = schema.GetColumnIndex(ColumnName);
        DataType dataType = schema.Columns[index].DataType;
        return record => Matches(record.Values[index], dataType);
    }

    private bool Matches(object? columnValue, DataType dataType)
    {
        if (columnValue is null || Value is null)
        {
            bool bothNull = columnValue is null && Value is null;
            return Operator switch
            {
                ComparisonOperator.Equal => bothNull,
                ComparisonOperator.NotEqual => !bothNull,
                // In three-valued logic, relative comparisons with null yield false
                _ => false
            };
        }

        int cmp = ValueComparer.Compare(columnValue, Value, dataType);
        return Operator switch
        {
            ComparisonOperator.Equal => cmp == 0,
            ComparisonOperator.NotEqual => cmp != 0,
            ComparisonOperator.LessThan => cmp < 0,
            ComparisonOperator.LessThanOrEqual => cmp <= 0,
            ComparisonOperator.GreaterThan => cmp > 0,
            ComparisonOperator.GreaterThanOrEqual => cmp >= 0,
            _ => throw new InvalidOperationException($"Unsupported comparison operator {Operator}.")
        };
    }
}

/// <summary>
/// Evaluates whether a column value is null or not null.
/// </summary>
public sealed class NullPredicate : FilterPredicate
{
    public string ColumnName { get; }
    public bool ExpectNull { get; }

    public NullPredicate(string columnName, bool isNull)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(columnName);
        ColumnName = columnName;
        ExpectNull = isNull;
    }

    public override void Validate(TableSchema schema) => schema.GetColumnIndex(ColumnName); // Throws if column missing

    internal override void CollectColumns(TableSchema schema, bool[] columnMask) => columnMask[schema.GetColumnIndex(ColumnName)] = true;

    internal override Func<Record, bool> Bind(TableSchema schema)
    {
        int index = schema.GetColumnIndex(ColumnName);
        return record => record.Values[index] is null == ExpectNull;
    }
}

/// <summary>
/// Combines two predicates using logical AND.
/// </summary>
public sealed class AndPredicate : FilterPredicate
{
    public FilterPredicate Left { get; }
    public FilterPredicate Right { get; }

    public AndPredicate(FilterPredicate left, FilterPredicate right)
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);
        Left = left;
        Right = right;
    }

    public override void Validate(TableSchema schema)
    {
        Left.Validate(schema);
        Right.Validate(schema);
    }

    internal override void CollectColumns(TableSchema schema, bool[] columnMask)
    {
        Left.CollectColumns(schema, columnMask);
        Right.CollectColumns(schema, columnMask);
    }

    internal override Func<Record, bool> Bind(TableSchema schema)
    {
        Func<Record, bool> left = Left.Bind(schema);
        Func<Record, bool> right = Right.Bind(schema);
        return record => left(record) && right(record);
    }
}

/// <summary>
/// Combines two predicates using logical OR.
/// </summary>
public sealed class OrPredicate : FilterPredicate
{
    public FilterPredicate Left { get; }
    public FilterPredicate Right { get; }

    public OrPredicate(FilterPredicate left, FilterPredicate right)
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);
        Left = left;
        Right = right;
    }

    public override void Validate(TableSchema schema)
    {
        Left.Validate(schema);
        Right.Validate(schema);
    }

    internal override void CollectColumns(TableSchema schema, bool[] columnMask)
    {
        Left.CollectColumns(schema, columnMask);
        Right.CollectColumns(schema, columnMask);
    }

    internal override Func<Record, bool> Bind(TableSchema schema)
    {
        Func<Record, bool> left = Left.Bind(schema);
        Func<Record, bool> right = Right.Bind(schema);
        return record => left(record) || right(record);
    }
}

/// <summary>
/// Inverts a predicate using logical NOT.
/// </summary>
public sealed class NotPredicate : FilterPredicate
{
    public FilterPredicate Inner { get; }

    public NotPredicate(FilterPredicate inner)
    {
        ArgumentNullException.ThrowIfNull(inner);
        Inner = inner;
    }

    public override void Validate(TableSchema schema) => Inner.Validate(schema);

    internal override void CollectColumns(TableSchema schema, bool[] columnMask) => Inner.CollectColumns(schema, columnMask);

    internal override Func<Record, bool> Bind(TableSchema schema)
    {
        Func<Record, bool> inner = Inner.Bind(schema);
        return record => !inner(record);
    }
}
