namespace Broiler.Data.Sql;

using Broiler.Data.Query;
using Broiler.Data.Tables;

/// <summary>
/// Abstract base class for parsed SQL statements.
/// </summary>
public abstract record SqlStatement
{
    /// <summary>
    /// Returns a new statement with named parameter references substituted with bound values.
    /// </summary>
    public virtual SqlStatement BindParameters(IReadOnlyDictionary<string, object?> parameters) =>
        ParameterBinder.Bind(this, parameters);
}

/// <summary>
/// Represents a named parameter reference in an unexecuted SQL statement AST.
/// </summary>
public sealed record SqlParameterReference(string Name);

/// <summary>
/// Specification for a column in a CREATE TABLE statement.
/// </summary>
public sealed record ColumnSpec(string Name, DataType DataType, bool IsNullable);

/// <summary>
/// Represents a CREATE TABLE statement.
/// </summary>
public sealed record CreateTableStatement(string TableName, IReadOnlyList<ColumnSpec> Columns) : SqlStatement;

/// <summary>
/// Represents a CREATE INDEX statement.
/// </summary>
public sealed record CreateIndexStatement(string IndexName, string TableName, string ColumnName, bool IfNotExists) : SqlStatement;

/// <summary>
/// Represents a DROP INDEX statement.
/// </summary>
public sealed record DropIndexStatement(string IndexName, bool IfExists) : SqlStatement;

/// <summary>
/// Represents an INSERT INTO statement.
/// </summary>
public sealed record InsertStatement(
    string TableName,
    IReadOnlyList<string>? ColumnNames,
    IReadOnlyList<object?> Values) : SqlStatement;

/// <summary>
/// An assignment of a value to a column in an UPDATE statement.
/// </summary>
public sealed record ColumnAssignment(string ColumnName, object? Value);

/// <summary>
/// Represents an UPDATE ... SET ... WHERE statement.
/// </summary>
public sealed record UpdateStatement(
    string TableName,
    IReadOnlyList<ColumnAssignment> Assignments,
    FilterPredicate? WhereClause) : SqlStatement;

/// <summary>
/// Represents a DELETE FROM ... WHERE statement.
/// </summary>
public sealed record DeleteStatement(string TableName, FilterPredicate? WhereClause) : SqlStatement;

/// <summary>
/// Represents a SELECT ... FROM statement.
/// </summary>
public sealed record SelectStatement(
    string TableName,
    IReadOnlyList<string>? ProjectedColumns,
    FilterPredicate? WhereClause,
    IReadOnlyList<OrderByClause> Orderings,
    int? Limit,
    int? Offset,
    SqlParameterReference? LimitParameter = null,
    SqlParameterReference? OffsetParameter = null) : SqlStatement;

/// <summary>
/// Represents a BEGIN [TRANSACTION] statement.
/// </summary>
public sealed record BeginStatement : SqlStatement;

/// <summary>
/// Represents a COMMIT [TRANSACTION] statement.
/// </summary>
public sealed record CommitStatement : SqlStatement;

/// <summary>
/// Represents a ROLLBACK [TRANSACTION] statement.
/// </summary>
public sealed record RollbackStatement : SqlStatement;
