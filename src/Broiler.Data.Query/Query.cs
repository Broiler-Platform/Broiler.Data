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
        TableSchema resultSchema;
        int[]? projectionIndices = null;

        if (_projectedColumns != null && _projectedColumns.Count > 0)
        {
            var projectedCols = new List<ColumnDefinition>(_projectedColumns.Count);
            projectionIndices = new int[_projectedColumns.Count];

            for (int i = 0; i < _projectedColumns.Count; i++)
            {
                int index = table.Schema.GetColumnIndex(_projectedColumns[i]);
                projectionIndices[i] = index;
                projectedCols.Add(table.Schema.Columns[index]);
            }

            resultSchema = new TableSchema(table.Name, projectedCols);
        }
        else
        {
            resultSchema = table.Schema;
        }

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

        // 5. Determine required column mask for selective deserialization (skip unreferenced Text/Blob columns)
        bool[]? columnMask = null;
        if (selectiveTable != null && !canDirectProject && (projectionIndices != null || useLateMaterialization))
        {
            int totalCols = table.Schema.Columns.Count;
            bool[] mask = new bool[totalCols];
            if (!useLateMaterialization && projectionIndices != null)
            {
                for (int i = 0; i < projectionIndices.Length; i++)
                {
                    mask[projectionIndices[i]] = true;
                }
            }
            if (!canSkipPredicate)
            {
                Predicate?.CollectColumns(table.Schema, mask);
            }
            for (int i = 0; i < _orderings.Count; i++)
            {
                mask[table.Schema.GetColumnIndex(_orderings[i].ColumnName)] = true;
            }

            // Only use mask when at least one column can actually be skipped
            for (int i = 0; i < totalCols; i++)
            {
                if (!mask[i])
                {
                    columnMask = mask;
                    break;
                }
            }
        }

        var results = candidateIds != null
            ? new List<Record>(limit.HasValue && !needsSort ? Math.Min(candidateIds.Count, limit.Value) : candidateIds.Count)
            : new List<Record>();

        QueryRecordComparer? sortComparer = needsSort ? new QueryRecordComparer(_orderings, table.Schema) : null;
        long keep = limit.HasValue ? (long)offset + limit.Value : long.MaxValue;
        long trimAt = keep <= int.MaxValue / 2 ? Math.Max(256, keep * 2) : long.MaxValue;

        if (candidateIds != null)
        {
            int skipped = 0;
            if (canDirectProject)
            {
                foreach (long id in candidateIds)
                {
                    if (skipped < offset)
                    {
                        if (table.Contains(id))
                        {
                            skipped++;
                        }
                        continue;
                    }

                    if (selectiveTable!.TryGetProjected(id, projectionIndices!, out Record? projected))
                    {
                        results.Add(projected);
                        if (limit.HasValue && results.Count >= limit.Value)
                        {
                            break;
                        }
                    }
                }
            }
            else
            {
                // Filter staged rows before detaching the values that the query result will expose.
                Func<Record, bool>? transactionFilter = transactionTable != null && Predicate != null && candidateIds.Count > 0
                    ? record => Predicate.Evaluate(record, table.Schema)
                    : null;
                foreach (long id in candidateIds)
                {
                    Record? record;
                    bool found = transactionTable != null
                        ? transactionTable.TryGetMatchingColumns(id, columnMask, transactionFilter, out record)
                        : columnMask != null
                            ? selectiveTable!.TryGetColumns(id, columnMask, out record)
                            : table.TryGet(id, out record);

                    if (!found || record == null)
                    {
                        continue;
                    }

                    if (transactionTable == null && !canSkipPredicate && Predicate != null && !Predicate.Evaluate(record, table.Schema))
                    {
                        continue;
                    }

                    if (!needsSort)
                    {
                        if (skipped < offset)
                        {
                            skipped++;
                            continue;
                        }

                        results.Add(projectionIndices != null ? ProjectRecord(record, projectionIndices) : record);
                        if (limit.HasValue && results.Count >= limit.Value)
                        {
                            break;
                        }
                    }
                    else
                    {
                        AddSortCandidate(record);
                    }
                }
            }
        }
        else if (canDirectProject)
        {
            int skipped = 0;
            foreach (long id in table.GetRecordIds())
            {
                if (skipped < offset)
                {
                    skipped++;
                    continue;
                }

                if (selectiveTable!.TryGetProjected(id, projectionIndices!, out Record? projected))
                {
                    results.Add(projected);
                    if (limit.HasValue && results.Count >= limit.Value)
                    {
                        break;
                    }
                }
            }
        }
        else if (columnMask != null && selectiveTable != null)
        {
            int skipped = 0;
            foreach (long id in table.GetRecordIds())
            {
                if (!selectiveTable.TryGetColumns(id, columnMask, out Record? record))
                {
                    continue;
                }

                if (Predicate != null && !Predicate.Evaluate(record, table.Schema))
                {
                    continue;
                }

                if (!needsSort)
                {
                    if (skipped < offset)
                    {
                        skipped++;
                        continue;
                    }

                    results.Add(projectionIndices != null ? ProjectRecord(record, projectionIndices) : record);
                    if (limit.HasValue && results.Count >= limit.Value)
                    {
                        break;
                    }
                }
                else
                {
                    AddSortCandidate(record);
                }
            }
        }
        else
        {
            int skipped = 0;
            foreach (Record record in table.EnumerateRecords())
            {
                if (Predicate != null && !Predicate.Evaluate(record, table.Schema))
                {
                    continue;
                }

                if (!needsSort)
                {
                    if (skipped < offset)
                    {
                        skipped++;
                        continue;
                    }

                    results.Add(projectionIndices != null ? ProjectRecord(record, projectionIndices) : record);
                    if (limit.HasValue && results.Count >= limit.Value)
                    {
                        break;
                    }
                }
                else
                {
                    AddSortCandidate(record);
                }
            }
        }

        if (needsSort)
        {
            results.Sort(sortComparer);

            int start = Math.Min(offset, results.Count);
            int count = limit.HasValue ? Math.Min(limit.Value, results.Count - start) : results.Count - start;

            if (useLateMaterialization)
            {
                var finalResults = new List<Record>(count);
                for (int i = 0; i < count; i++)
                {
                    if (selectiveTable!.TryGetProjected(results[start + i].Id, projectionIndices!, out Record? projected))
                    {
                        finalResults.Add(projected);
                    }
                }
                results = finalResults;
            }
            else if (projectionIndices != null || start > 0 || count < results.Count)
            {
                var finalResults = new List<Record>(count);
                for (int i = 0; i < count; i++)
                {
                    Record rec = results[start + i];
                    finalResults.Add(projectionIndices != null ? ProjectRecord(rec, projectionIndices) : rec);
                }
                results = finalResults;
            }
        }

        return new QueryResult(resultSchema, results, usedIndexName);

        // ORDER BY ... LIMIT K keeps only the best rows. The comparer breaks ties by ID, so trimming is exact.
        void AddSortCandidate(Record candidate)
        {
            results.Add(candidate);
            if (results.Count >= trimAt)
            {
                results.Sort(sortComparer);
                results.RemoveRange((int)keep, results.Count - (int)keep);
            }
        }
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

    private static Record ProjectRecord(Record record, int[] indices)
    {
        object?[] projectedValues = new object?[indices.Length];
        for (int i = 0; i < indices.Length; i++)
        {
            projectedValues[i] = record.Values[indices[i]];
        }
        return new Record(record.Id, projectedValues);
    }
}
