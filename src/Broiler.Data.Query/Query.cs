namespace Broiler.Data.Query;

using System.Diagnostics.CodeAnalysis;
using Broiler.Data.Indexes;
using Broiler.Data.Tables;

/// <summary>
/// Represents an explicit query definition and fluent query builder over a table.
/// </summary>
public sealed class Query
{
    private readonly List<OrderByClause> _orderings = [];
    private List<string>? _projectedColumns;

    /// <summary>
    /// Gets the name of the target table.
    /// </summary>
    public string TableName { get; }

    /// <summary>
    /// Gets the root filter predicate AST, if any.
    /// </summary>
    public FilterPredicate? Predicate { get; private set; }

    /// <summary>
    /// Gets the projected column names, or null if all columns are selected.
    /// </summary>
    public IReadOnlyList<string>? ProjectedColumns => _projectedColumns?.AsReadOnly();

    /// <summary>
    /// Gets the list of ordering clauses.
    /// </summary>
    public IReadOnlyList<OrderByClause> Orderings => _orderings.AsReadOnly();

    /// <summary>
    /// Gets the maximum number of records to return, if configured.
    /// </summary>
    public int? LimitCount { get; private set; }

    /// <summary>
    /// Gets the number of records to skip, if configured.
    /// </summary>
    public int? OffsetCount { get; private set; }

    private Query(string tableName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);
        TableName = tableName;
    }

    /// <summary>
    /// Creates a new query against the specified table.
    /// </summary>
    /// <param name="tableName">The name of the target table.</param>
    /// <returns>A new <see cref="Query"/> instance.</returns>
    public static Query From(string tableName) => new(tableName);

    /// <summary>
    /// Adds a filter predicate to the query. If a predicate already exists, combines them using logical AND.
    /// </summary>
    /// <param name="predicate">The filter predicate to apply.</param>
    /// <returns>The query instance for chaining.</returns>
    public Query Where(FilterPredicate predicate)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        Predicate = Predicate == null ? predicate : FilterPredicate.And(Predicate, predicate);
        return this;
    }

    /// <summary>
    /// Adds a comparison filter predicate to the query.
    /// </summary>
    /// <param name="columnName">The column name to compare.</param>
    /// <param name="op">The comparison operator.</param>
    /// <param name="value">The comparison target value.</param>
    /// <returns>The query instance for chaining.</returns>
    public Query Where(string columnName, ComparisonOperator op, object? value) =>
        Where(new ComparisonPredicate(columnName, op, value));

    /// <summary>
    /// Specifies which columns to include in the query result.
    /// </summary>
    /// <param name="columnNames">The column names to project.</param>
    /// <returns>The query instance for chaining.</returns>
    public Query Select(params string[] columnNames)
    {
        ArgumentNullException.ThrowIfNull(columnNames);
        if (columnNames.Length == 0)
        {
            throw new ArgumentException("Projection must specify at least one column.", nameof(columnNames));
        }

        foreach (string col in columnNames)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(col);
        }

        _projectedColumns = [.. columnNames];
        return this;
    }

    /// <summary>
    /// Orders query results by the specified column in the given direction.
    /// </summary>
    /// <param name="columnName">The column to sort by.</param>
    /// <param name="direction">The sort direction. Defaults to Ascending.</param>
    /// <returns>The query instance for chaining.</returns>
    public Query OrderBy(string columnName, SortDirection direction = SortDirection.Ascending)
    {
        _orderings.Clear();
        _orderings.Add(new OrderByClause(columnName, direction));
        return this;
    }

    /// <summary>
    /// Orders query results by the specified column in descending order.
    /// </summary>
    /// <param name="columnName">The column to sort by.</param>
    /// <returns>The query instance for chaining.</returns>
    public Query OrderByDescending(string columnName) =>
        OrderBy(columnName, SortDirection.Descending);

    /// <summary>
    /// Adds a secondary ordering column to the query.
    /// </summary>
    /// <param name="columnName">The secondary column to sort by.</param>
    /// <param name="direction">The sort direction. Defaults to Ascending.</param>
    /// <returns>The query instance for chaining.</returns>
    public Query ThenBy(string columnName, SortDirection direction = SortDirection.Ascending)
    {
        _orderings.Add(new OrderByClause(columnName, direction));
        return this;
    }

    /// <summary>
    /// Adds a secondary ordering column in descending order.
    /// </summary>
    /// <param name="columnName">The secondary column to sort by.</param>
    /// <returns>The query instance for chaining.</returns>
    public Query ThenByDescending(string columnName) =>
        ThenBy(columnName, SortDirection.Descending);

    /// <summary>
    /// Limits the number of records returned by the query.
    /// </summary>
    /// <param name="count">The maximum number of records to return. Must be non-negative.</param>
    /// <returns>The query instance for chaining.</returns>
    public Query Limit(int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        LimitCount = count;
        return this;
    }

    /// <summary>
    /// Skips the specified number of records before returning results.
    /// </summary>
    /// <param name="count">The number of records to skip. Must be non-negative.</param>
    /// <returns>The query instance for chaining.</returns>
    public Query Offset(int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        OffsetCount = count;
        return this;
    }

    /// <summary>
    /// Executes the query against a database instance.
    /// </summary>
    /// <param name="database">The table database.</param>
    /// <returns>The executed query result.</returns>
    public QueryResult Execute(TableDatabase database) =>
        Execute(database, indexManager: null);

    /// <summary>
    /// Executes the query against a database instance, optionally accelerating evaluation with secondary indexes.
    /// </summary>
    /// <param name="database">The table database.</param>
    /// <param name="indexManager">Optional index manager providing secondary indexes.</param>
    /// <returns>The executed query result.</returns>
    public QueryResult Execute(TableDatabase database, IndexManager? indexManager)
    {
        ArgumentNullException.ThrowIfNull(database);
        ITable table = database.GetTable(TableName);
        return Execute(table, indexManager);
    }

    /// <summary>
    /// Executes the query against the specified table.
    /// </summary>
    /// <param name="table">The target table.</param>
    /// <returns>The executed query result.</returns>
    public QueryResult Execute(ITable table) =>
        Execute(table, indexManager: null);

    /// <summary>
    /// Executes the query against the specified table, optionally accelerating evaluation with secondary indexes.
    /// </summary>
    /// <param name="table">The target table.</param>
    /// <param name="indexManager">Optional index manager providing secondary indexes.</param>
    /// <returns>The executed query result.</returns>
    public QueryResult Execute(ITable table, IndexManager? indexManager)
    {
        ArgumentNullException.ThrowIfNull(table);
        if (!string.Equals(table.Name, TableName, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException(
                $"Cannot execute query for table '{TableName}' on table '{table.Name}'.",
                nameof(table));
        }

        // 1. Validate predicate against schema
        Predicate?.Validate(table.Schema);

        // 2. Validate sort columns
        foreach (OrderByClause clause in _orderings)
        {
            table.Schema.GetColumnIndex(clause.ColumnName);
        }

        // 3. Determine projected schema and column mapping
        TableSchema resultSchema = table.Schema.Project(_projectedColumns, out int[]? projectionIndices);

        // 4. Execution pipeline: determine if an index can accelerate candidate retrieval
        IColumnSelectiveTable? selectiveTable = table as IColumnSelectiveTable;
        string? usedIndexName = null;
        IReadOnlyCollection<long>? candidateIds = null;
        bool exactIndexMatch = false;

        var transactionTable = table as TransactionalTable;
        if (indexManager != null && Predicate != null &&
            (selectiveTable?.IsTransactionalView != true || transactionTable != null))
        {
            IReadOnlyList<ISecondaryIndex> tableIndexes = transactionTable == null
                ? indexManager.GetIndexesForTable(table.Name)
                : indexManager.GetIndexesForTable(transactionTable.CommittedTable);
            if (tableIndexes.Count > 0 &&
                TrySelectIndexPlan(Predicate, tableIndexes, out ISecondaryIndex? selectedIndex, out candidateIds,
                    out exactIndexMatch, transactionTable != null))
            {
                usedIndexName = selectedIndex.Name;
                if (transactionTable != null)
                {
                    // Staged values can enter or leave the committed predicate's candidate set.
                    candidateIds = transactionTable.MergeIndexCandidates(candidateIds);
                }
            }
        }

        if (LimitCount == 0)
        {
            return new QueryResult(resultSchema, new List<Record>(), usedIndexName);
        }

        bool needsSort = _orderings.Count > 0;
        int offset = OffsetCount ?? 0;
        int? limit = LimitCount;

        bool canSkipPredicate = exactIndexMatch && selectiveTable != null && !selectiveTable.IsTransactionalView;
        bool canDirectProject = !needsSort && projectionIndices != null && selectiveTable != null && (Predicate == null || canSkipPredicate);

        // Late materialization for ORDER BY ... LIMIT K: deserialize only sort (+ predicate) columns
        // during the sort phase, then project only the final K winning rows.
        bool useLateMaterialization = needsSort
            && limit.HasValue
            && projectionIndices != null
            && selectiveTable != null
            && !selectiveTable.IsTransactionalView
            && (candidateIds == null || (long)offset + limit.Value < candidateIds.Count);

        // 5. Read, filter, and page the rows. Every access path shares this loop.
        bool[]? columnMask = selectiveTable != null && !canDirectProject && projectionIndices != null
            ? BuildColumnMask(table.Schema, useLateMaterialization ? [] : projectionIndices, includePredicate: !canSkipPredicate)
            : null;
        Func<Record, bool>? filter = canSkipPredicate ? null : Predicate?.Bind(table.Schema);
        QueryRecordComparer? sortComparer = needsSort ? new QueryRecordComparer(_orderings, table.Schema) : null;

        // ORDER BY ... LIMIT K keeps only the best rows. The comparer breaks ties by ID, so trimming is exact.
        long keep = limit.HasValue ? (long)offset + limit.Value : long.MaxValue;
        long trimAt = needsSort && keep <= int.MaxValue / 2 ? Math.Max(256, keep * 2) : long.MaxValue;

        var results = candidateIds != null
            ? new List<Record>((int)Math.Min(candidateIds.Count, needsSort ? trimAt : limit ?? int.MaxValue))
            : new List<Record>();
        int skipped = 0;

        foreach (long id in candidateIds ?? table.GetRecordIds())
        {
            if (canDirectProject && skipped < offset)
            {
                // No filter remains, so skipped rows do not need to be read.
                if (table.Contains(id)) skipped++;
                continue;
            }

            if (!TryRead(id, out Record? record))
            {
                continue;
            }

            if (needsSort)
            {
                results.Add(record);
                if (results.Count >= trimAt)
                {
                    results.Sort(sortComparer);
                    results.RemoveRange((int)keep, results.Count - (int)keep);
                }
                continue;
            }

            if (skipped < offset)
            {
                skipped++;
                continue;
            }

            results.Add(projectionIndices == null || canDirectProject ? record : record.Project(projectionIndices));
            if (results.Count == limit)
            {
                break;
            }
        }

        // 6. Sorted queries page and project only after every candidate has been ranked.
        if (needsSort)
        {
            results.Sort(sortComparer);
            var page = new List<Record>(Math.Min(limit ?? int.MaxValue, Math.Max(0, results.Count - offset)));
            foreach (Record row in results.Skip(offset).Take(limit ?? int.MaxValue))
            {
                if (projectionIndices == null)
                {
                    page.Add(row);
                }
                else if (!useLateMaterialization)
                {
                    page.Add(row.Project(projectionIndices));
                }
                else if (selectiveTable!.TryGetProjected(row.Id, projectionIndices, out Record? projected))
                {
                    page.Add(projected);
                }
            }
            results = page;
        }

        return new QueryResult(resultSchema, results, usedIndexName);

        bool TryRead(long id, [NotNullWhen(true)] out Record? record)
        {
            if (canDirectProject)
            {
                return selectiveTable!.TryGetProjected(id, projectionIndices!, out record);
            }

            if (transactionTable != null)
            {
                // Filter staged rows before detaching the values that the query result will expose.
                return transactionTable.TryGetMatchingColumns(id, columnMask, filter, out record);
            }

            bool found = selectiveTable != null
                ? selectiveTable.TryGetColumns(id, columnMask, out record)
                : table.TryGet(id, out record);
            return found && (filter == null || filter(record!));
        }
    }

    // Returns null when every column is needed, so nothing can be skipped.
    private bool[]? BuildColumnMask(TableSchema schema, int[] resultColumns, bool includePredicate)
    {
        bool[] mask = new bool[schema.Columns.Count];
        foreach (int index in resultColumns)
        {
            mask[index] = true;
        }

        if (includePredicate)
        {
            Predicate?.CollectColumns(schema, mask);
        }

        foreach (OrderByClause clause in _orderings)
        {
            mask[schema.GetColumnIndex(clause.ColumnName)] = true;
        }

        return mask.Contains(false) ? mask : null;
    }

    /// <summary>
    /// Attempts to resolve exact candidate record IDs for a predicate using secondary indexes
    /// without scanning or deserializing records. Only succeeds when the index fully satisfies
    /// the entire predicate on a non-transactional table.
    /// </summary>
    public static bool TryResolveExactIndexCandidates(
        ITable table,
        FilterPredicate predicate,
        IndexManager? indexManager,
        [NotNullWhen(true)] out IReadOnlyCollection<long>? candidateIds,
        out string? usedIndexName)
    {
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(predicate);

        if (indexManager != null &&
            table is IColumnSelectiveTable { IsTransactionalView: false })
        {
            IReadOnlyList<ISecondaryIndex> tableIndexes = indexManager.GetIndexesForTable(table.Name);
            if (tableIndexes.Count > 0 &&
                TrySelectIndexPlan(predicate, tableIndexes, out ISecondaryIndex? selectedIndex, out IReadOnlyCollection<long>? ids, out bool exactMatch) &&
                exactMatch)
            {
                candidateIds = ids;
                usedIndexName = selectedIndex.Name;
                return true;
            }
        }

        candidateIds = null;
        usedIndexName = null;
        return false;
    }

    private static bool TrySelectIndexPlan(
        FilterPredicate predicate,
        IReadOnlyList<ISecondaryIndex> indexes,
        [NotNullWhen(true)] out ISecondaryIndex? selectedIndex,
        [NotNullWhen(true)] out IReadOnlyCollection<long>? candidateIds,
        out bool exactMatch,
        bool preferNarrowEquality = false)
    {
        if (preferNarrowEquality && predicate is AndPredicate)
        {
            int bestCount = int.MaxValue;
            SecondaryIndex? bestIndex = null;
            object? bestValue = null;
            FindNarrowEquality(predicate, indexes, ref bestCount, ref bestIndex, ref bestValue);
            if (bestIndex != null)
            {
                selectedIndex = bestIndex;
                candidateIds = bestIndex.FindEqual(bestValue);
                exactMatch = false;
                return true;
            }
        }

        // Pass 1: Try to find an equality predicate on an indexed column
        if (TryFindIndex(predicate, indexes, equalityOnly: true, out selectedIndex, out candidateIds, out exactMatch))
        {
            return true;
        }

        // Pass 2: Try to combine bounded range predicates on the same indexed column across AND (e.g., Id >= @lo AND Id <= @hi)
        if (predicate is AndPredicate &&
            TryFindCombinedRangeIndex(predicate, indexes, out selectedIndex, out candidateIds, out exactMatch))
        {
            return true;
        }

        // Pass 3: Try single-sided range or null predicates on an indexed column
        if (TryFindIndex(predicate, indexes, equalityOnly: false, out selectedIndex, out candidateIds, out exactMatch))
        {
            return true;
        }

        selectedIndex = null;
        candidateIds = null;
        exactMatch = false;
        return false;
    }

    private static void FindNarrowEquality(FilterPredicate predicate, IReadOnlyList<ISecondaryIndex> indexes,
        ref int bestCount, ref SecondaryIndex? bestIndex, ref object? bestValue)
    {
        if (bestCount == 0) return;
        if (predicate is AndPredicate and)
        {
            FindNarrowEquality(and.Left, indexes, ref bestCount, ref bestIndex, ref bestValue);
            FindNarrowEquality(and.Right, indexes, ref bestCount, ref bestIndex, ref bestValue);
        }
        else if (predicate is ComparisonPredicate { Operator: ComparisonOperator.Equal } comparison &&
            FindValidIndex(indexes, comparison.ColumnName) is SecondaryIndex index)
        {
            int count = index.CountEqual(comparison.Value);
            if (bestIndex == null || count < bestCount)
            {
                bestCount = count;
                bestIndex = index;
                bestValue = comparison.Value;
            }
        }
    }

    private static bool TryFindCombinedRangeIndex(
        FilterPredicate rootPredicate,
        IReadOnlyList<ISecondaryIndex> indexes,
        [NotNullWhen(true)] out ISecondaryIndex? selectedIndex,
        [NotNullWhen(true)] out IReadOnlyCollection<long>? candidateIds,
        out bool exactMatch)
    {
        // Flatten top-level AND conjuncts
        var conjuncts = new List<FilterPredicate>(4);
        CollectAndConjuncts(rootPredicate, conjuncts);

        // Look for any indexed column that has BOTH a lower bound and an upper bound
        for (int idx = 0; idx < indexes.Count; idx++)
        {
            ISecondaryIndex index = indexes[idx];
            if (!index.IsValid) continue;

            object? lower = null;
            bool includeLower = false;
            object? upper = null;
            bool includeUpper = false;
            int matchedTerms = 0;

            for (int c = 0; c < conjuncts.Count; c++)
            {
                if (conjuncts[c] is ComparisonPredicate cmp &&
                    cmp.Value is not null &&
                    string.Equals(cmp.ColumnName, index.ColumnName, StringComparison.OrdinalIgnoreCase))
                {
                    switch (cmp.Operator)
                    {
                        case ComparisonOperator.GreaterThan:
                            if (lower == null) { lower = cmp.Value; includeLower = false; matchedTerms++; }
                            break;
                        case ComparisonOperator.GreaterThanOrEqual:
                            if (lower == null) { lower = cmp.Value; includeLower = true; matchedTerms++; }
                            break;
                        case ComparisonOperator.LessThan:
                            if (upper == null) { upper = cmp.Value; includeUpper = false; matchedTerms++; }
                            break;
                        case ComparisonOperator.LessThanOrEqual:
                            if (upper == null) { upper = cmp.Value; includeUpper = true; matchedTerms++; }
                            break;
                    }
                }
            }

            if (lower != null && upper != null)
            {
                selectedIndex = index;
                candidateIds = index.FindRange(lower, includeLower, upper, includeUpper);
                exactMatch = matchedTerms == conjuncts.Count;
                return true;
            }
        }

        selectedIndex = null;
        candidateIds = null;
        exactMatch = false;
        return false;
    }

    private static void CollectAndConjuncts(FilterPredicate predicate, List<FilterPredicate> output)
    {
        if (predicate is AndPredicate and)
        {
            CollectAndConjuncts(and.Left, output);
            CollectAndConjuncts(and.Right, output);
        }
        else
        {
            output.Add(predicate);
        }
    }

    private static bool TryFindIndex(
        FilterPredicate predicate,
        IReadOnlyList<ISecondaryIndex> indexes,
        bool equalityOnly,
        [NotNullWhen(true)] out ISecondaryIndex? selectedIndex,
        [NotNullWhen(true)] out IReadOnlyCollection<long>? candidateIds,
        out bool exactMatch)
    {
        switch (predicate)
        {
            case ComparisonPredicate cmp:
                ISecondaryIndex? match = FindValidIndex(indexes, cmp.ColumnName);
                if (match == null)
                {
                    break;
                }

                if (cmp.Operator == ComparisonOperator.Equal)
                {
                    selectedIndex = match;
                    candidateIds = match.FindEqual(cmp.Value);
                    exactMatch = true;
                    return true;
                }

                if (!equalityOnly)
                {
                    switch (cmp.Operator)
                    {
                        case ComparisonOperator.GreaterThan:
                            selectedIndex = match;
                            candidateIds = match.FindRange(lowerBound: cmp.Value, includeLower: false, upperBound: null, includeUpper: false);
                            exactMatch = true;
                            return true;

                        case ComparisonOperator.GreaterThanOrEqual:
                            selectedIndex = match;
                            candidateIds = match.FindRange(lowerBound: cmp.Value, includeLower: true, upperBound: null, includeUpper: false);
                            exactMatch = true;
                            return true;

                        case ComparisonOperator.LessThan:
                            selectedIndex = match;
                            candidateIds = match.FindRange(lowerBound: null, includeLower: false, upperBound: cmp.Value, includeUpper: false);
                            exactMatch = true;
                            return true;

                        case ComparisonOperator.LessThanOrEqual:
                            selectedIndex = match;
                            candidateIds = match.FindRange(lowerBound: null, includeLower: false, upperBound: cmp.Value, includeUpper: true);
                            exactMatch = true;
                            return true;
                    }
                }
                break;

            case NullPredicate np when !equalityOnly:
                ISecondaryIndex? nullMatch = FindValidIndex(indexes, np.ColumnName);
                if (nullMatch != null)
                {
                    selectedIndex = nullMatch;
                    candidateIds = np.ExpectNull ? nullMatch.FindNull() : nullMatch.FindNotNull();
                    exactMatch = true;
                    return true;
                }
                break;

            case AndPredicate and:
                // For an AND combination, candidate IDs from either side are a valid super-set filter (not exact).
                if (TryFindIndex(and.Left, indexes, equalityOnly, out selectedIndex, out candidateIds, out _))
                {
                    exactMatch = false;
                    return true;
                }
                if (TryFindIndex(and.Right, indexes, equalityOnly, out selectedIndex, out candidateIds, out _))
                {
                    exactMatch = false;
                    return true;
                }
                break;
        }

        selectedIndex = null;
        candidateIds = null;
        exactMatch = false;
        return false;
    }

    private static ISecondaryIndex? FindValidIndex(IReadOnlyList<ISecondaryIndex> indexes, string columnName)
    {
        for (int i = 0; i < indexes.Count; i++)
        {
            ISecondaryIndex idx = indexes[i];
            if (idx.IsValid && string.Equals(idx.ColumnName, columnName, StringComparison.OrdinalIgnoreCase))
            {
                return idx;
            }
        }
        return null;
    }
}
