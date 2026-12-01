namespace Broiler.Data.Sql;

using Broiler.Data.Query;

/// <summary>
/// Helper utilities for resolving and binding parameters in SQL statements and predicates.
/// </summary>
public static class ParameterBinder
{
    /// <summary>
    /// Resolves the runtime value of a named SQL parameter from a parameter dictionary.
    /// Handles prefix tolerance (@, :, $) and case-insensitive lookup.
    /// DBNull.Value is automatically converted to null.
    /// </summary>
    public static object? ResolveParameterValue(IReadOnlyDictionary<string, object?> parameters, string paramName)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        ArgumentException.ThrowIfNullOrWhiteSpace(paramName);

        // 1. Direct match (e.g. "@id")
        if (parameters.TryGetValue(paramName, out object? val))
        {
            return val is DBNull ? null : val;
        }

        // 2. Unprefixed match (e.g. "id" when paramName is "@id")
        string cleanName = paramName.TrimStart('@', ':', '$');
        if (parameters.TryGetValue(cleanName, out val))
        {
            return val is DBNull ? null : val;
        }

        // 3. Case-insensitive lookup
        foreach (KeyValuePair<string, object?> kvp in parameters)
        {
            string keyClean = kvp.Key.TrimStart('@', ':', '$');
            if (string.Equals(keyClean, cleanName, StringComparison.OrdinalIgnoreCase))
            {
                return kvp.Value is DBNull ? null : kvp.Value;
            }
        }

        throw new KeyNotFoundException($"Parameter '{paramName}' was not provided in the parameters collection.");
    }

    /// <summary>
    /// Resolves a value if it is a parameter reference; otherwise returns the value as-is.
    /// </summary>
    public static object? ResolveValue(object? value, IReadOnlyDictionary<string, object?> parameters)
    {
        if (value is SqlParameterReference pref)
        {
            return ResolveParameterValue(parameters, pref.Name);
        }

        return value;
    }

    /// <summary>
    /// Binds parameters to a parsed <see cref="SqlStatement"/>, producing an executable statement with bound values.
    /// </summary>
    public static SqlStatement Bind(SqlStatement stmt, IReadOnlyDictionary<string, object?> parameters)
    {
        ArgumentNullException.ThrowIfNull(stmt);
        ArgumentNullException.ThrowIfNull(parameters);

        return stmt switch
        {
            InsertStatement ins => BindInsert(ins, parameters),
            UpdateStatement upd => BindUpdate(upd, parameters),
            DeleteStatement del => BindDelete(del, parameters),
            SelectStatement sel => BindSelect(sel, parameters),
            _ => stmt
        };
    }

    /// <summary>
    /// Binds parameters into a <see cref="FilterPredicate"/> tree.
    /// </summary>
    public static FilterPredicate? BindPredicate(FilterPredicate? predicate, IReadOnlyDictionary<string, object?> parameters)
    {
        if (predicate == null)
        {
            return null;
        }

        return predicate switch
        {
            ComparisonPredicate cp => cp.Value is SqlParameterReference pref
                ? new ComparisonPredicate(cp.ColumnName, cp.Operator, ResolveParameterValue(parameters, pref.Name))
                : cp,
            AndPredicate and => new AndPredicate(BindPredicate(and.Left, parameters)!, BindPredicate(and.Right, parameters)!),
            OrPredicate or => new OrPredicate(BindPredicate(or.Left, parameters)!, BindPredicate(or.Right, parameters)!),
            NotPredicate not => new NotPredicate(BindPredicate(not.Inner, parameters)!),
            NullPredicate nullPred => nullPred,
            _ => predicate
        };
    }

    private static InsertStatement BindInsert(InsertStatement ins, IReadOnlyDictionary<string, object?> parameters)
    {
        var boundValues = new List<object?>(ins.Values.Count);
        foreach (object? v in ins.Values)
        {
            boundValues.Add(ResolveValue(v, parameters));
        }
        return new InsertStatement(ins.TableName, ins.ColumnNames, boundValues);
    }

    private static UpdateStatement BindUpdate(UpdateStatement upd, IReadOnlyDictionary<string, object?> parameters)
    {
        var boundAssignments = new List<ColumnAssignment>(upd.Assignments.Count);
        foreach (ColumnAssignment assign in upd.Assignments)
        {
            boundAssignments.Add(new ColumnAssignment(assign.ColumnName, ResolveValue(assign.Value, parameters)));
        }
        FilterPredicate? boundWhere = BindPredicate(upd.WhereClause, parameters);
        return new UpdateStatement(upd.TableName, boundAssignments, boundWhere);
    }

    private static DeleteStatement BindDelete(DeleteStatement del, IReadOnlyDictionary<string, object?> parameters)
    {
        FilterPredicate? boundWhere = BindPredicate(del.WhereClause, parameters);
        return new DeleteStatement(del.TableName, boundWhere);
    }

    private static SelectStatement BindSelect(SelectStatement sel, IReadOnlyDictionary<string, object?> parameters)
    {
        FilterPredicate? boundWhere = BindPredicate(sel.WhereClause, parameters);

        int? limit = sel.Limit;
        if (sel.LimitParameter != null)
        {
            object? val = ResolveParameterValue(parameters, sel.LimitParameter.Name);
            limit = Convert.ToInt32(val);
            if (limit < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(parameters), "LIMIT must be non-negative.");
            }
        }

        int? offset = sel.Offset;
        if (sel.OffsetParameter != null)
        {
            object? val = ResolveParameterValue(parameters, sel.OffsetParameter.Name);
            offset = Convert.ToInt32(val);
            if (offset < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(parameters), "OFFSET must be non-negative.");
            }
        }

        if (ReferenceEquals(boundWhere, sel.WhereClause) && sel.LimitParameter == null && sel.OffsetParameter == null)
        {
            return sel;
        }

        return new SelectStatement(sel.TableName, sel.ProjectedColumns, boundWhere, sel.Orderings, limit, offset);
    }
}
