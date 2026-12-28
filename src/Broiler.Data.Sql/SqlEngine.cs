namespace Broiler.Data.Sql;

using Broiler.Data.Indexes;
using Broiler.Data.Query;
using Broiler.Data.Tables;

/// <summary>
/// Executes SQL statements by translating them to underlying Broiler.Data table, query, index, and transaction operations.
/// </summary>
/// <remarks>
/// Initializes a new instance of the <see cref="SqlEngine"/> class.
/// </remarks>
/// <param name="database">The target table database.</param>
/// <param name="indexManager">Optional index manager for secondary index acceleration and DDL.</param>
public sealed class SqlEngine(TableDatabase database, IndexManager? indexManager = null) : IDisposable
{
    private readonly TableDatabase _database = database ?? throw new ArgumentNullException(nameof(database));
    private readonly object _syncLock = new();
    private ITableTransaction? _activeTransaction;
    private bool _disposed;

    /// <summary>
    /// Gets a value indicating whether a SQL transaction is currently active in this engine.
    /// </summary>
    public bool IsTransactionActive
    {
        get
        {
            lock (_syncLock)
            {
                return _activeTransaction != null && _activeTransaction.IsActive;
            }
        }
    }

    /// <summary>
    /// Gets or sets the active table transaction for this SQL session.
    /// </summary>
    public ITableTransaction? ActiveTransaction
    {
        get
        {
            lock (_syncLock)
            {
                return _activeTransaction;
            }
        }
        set
        {
            lock (_syncLock)
            {
                _activeTransaction = value;
            }
        }
    }

    /// <summary>
    /// Parses and executes a single SQL statement string with optional named parameters.
    /// </summary>
    /// <param name="sql">The SQL statement string.</param>
    /// <param name="parameters">Optional dictionary of parameter names and runtime values.</param>
    /// <returns>The execution result.</returns>
    public SqlResult Execute(string sql, IReadOnlyDictionary<string, object?>? parameters = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sql);
        var parser = new SqlParser(sql, parameters);
        SqlStatement stmt = parser.ParseStatement();
        return Execute(stmt, parameters);
    }

    /// <summary>
    /// Parses and executes multiple SQL statements separated by semicolons with optional named parameters.
    /// </summary>
    /// <param name="sqlScript">The SQL script string containing multiple statements.</param>
    /// <param name="parameters">Optional dictionary of parameter names and runtime values.</param>
    /// <returns>A collection of results, one per executed statement.</returns>
    public IReadOnlyList<SqlResult> ExecuteScript(string sqlScript, IReadOnlyDictionary<string, object?>? parameters = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sqlScript);
        var parser = new SqlParser(sqlScript, parameters);
        IReadOnlyList<SqlStatement> statements = parser.ParseStatements();
        return ExecuteStatements(statements, parameters);
    }

    /// <summary>
    /// Executes a pre-parsed sequence of SQL statements with optional named parameters.
    /// </summary>
    public IReadOnlyList<SqlResult> ExecuteStatements(
        IReadOnlyList<SqlStatement> statements,
        IReadOnlyDictionary<string, object?>? parameters = null)
    {
        ArgumentNullException.ThrowIfNull(statements);
        var results = new List<SqlResult>(statements.Count);
        for (int i = 0; i < statements.Count; i++)
        {
            results.Add(Execute(statements[i], parameters));
        }
        return results;
    }

    /// <summary>
    /// Executes a pre-parsed SQL statement AST node with optional named parameters.
    /// </summary>
    /// <param name="statement">The parsed SQL statement AST node.</param>
    /// <param name="parameters">Optional dictionary of parameter names and runtime values.</param>
    /// <returns>The execution result.</returns>
    public SqlResult Execute(SqlStatement statement, IReadOnlyDictionary<string, object?>? parameters = null)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(statement);

        if (parameters != null && parameters.Count > 0)
        {
            statement = statement.BindParameters(parameters);
        }

        lock (_syncLock)
        {
            ThrowIfDisposed();
            return statement switch
            {
                CreateTableStatement createTable => ExecuteCreateTable(createTable),
                CreateIndexStatement createIndex => ExecuteCreateIndex(createIndex),
                DropIndexStatement dropIndex => ExecuteDropIndex(dropIndex),
                InsertStatement insert => ExecuteMutation(insert.TableName, (table, _) => ExecuteInsert(insert, table)),
                UpdateStatement update => ExecuteMutation(update.TableName, (table, source) => ExecuteUpdate(update, table, source)),
                DeleteStatement delete => ExecuteMutation(delete.TableName, (table, source) => ExecuteDelete(delete, table, source)),
                SelectStatement select => ExecuteSelect(select),
                BeginStatement begin => ExecuteBegin(begin),
                CommitStatement commit => ExecuteCommit(commit),
                RollbackStatement rollback => ExecuteRollback(rollback),
                _ => throw new InvalidOperationException($"Unsupported statement type: {statement.GetType().Name}")
            };
        }
    }

    private SqlResult ExecuteCreateTable(CreateTableStatement stmt)
    {
        var cols = new List<ColumnDefinition>(stmt.Columns.Count);
        foreach (ColumnSpec col in stmt.Columns)
        {
            cols.Add(new ColumnDefinition(col.Name, col.DataType, col.IsNullable));
        }

        var schema = new TableSchema(stmt.TableName, cols);
        _database.CreateTable(schema);
        return SqlResult.Command($"Table '{stmt.TableName}' created.");
    }

    private SqlResult ExecuteCreateIndex(CreateIndexStatement stmt)
    {
        if (indexManager == null)
        {
            throw new InvalidOperationException("Index operations require an IndexManager to be configured on the SqlEngine.");
        }

        if (stmt.IfNotExists && indexManager.TryGetIndex(stmt.IndexName, out _))
        {
            return SqlResult.Command($"Index '{stmt.IndexName}' already exists.");
        }

        indexManager.CreateIndex(stmt.IndexName, stmt.TableName, stmt.ColumnName);
        return SqlResult.Command($"Index '{stmt.IndexName}' created on '{stmt.TableName}({stmt.ColumnName})'.");
    }

    private SqlResult ExecuteDropIndex(DropIndexStatement stmt)
    {
        if (indexManager == null)
        {
            throw new InvalidOperationException("Index operations require an IndexManager to be configured on the SqlEngine.");
        }

        if (indexManager.DropIndex(stmt.IndexName))
        {
            return SqlResult.Command($"Index '{stmt.IndexName}' dropped.");
        }

        if (stmt.IfExists)
        {
            return SqlResult.Command($"Index '{stmt.IndexName}' does not exist.");
        }

        throw new KeyNotFoundException($"Index '{stmt.IndexName}' was not found.");
    }

    private SqlResult ExecuteMutation(string tableName, Func<ITable, ITable, SqlResult> execute)
    {
        if (_activeTransaction?.IsActive == true)
        {
            ITable table = _activeTransaction.GetTable(tableName);
            return execute(table, table);
        }

        using ITableTransaction transaction = _database.BeginTransaction();
        // A new transaction has no staged rows. Committed indexes can select this statement's candidates.
        SqlResult result = execute(transaction.GetTable(tableName), _database.GetTable(tableName));
        transaction.Commit();
        return result;
    }

    private SqlResult ExecuteInsert(InsertStatement stmt, ITable table)
    {
        TableSchema schema = table.Schema;

        object?[] recordValues = new object?[schema.Columns.Count];

        if (stmt.ColumnNames == null || stmt.ColumnNames.Count == 0)
        {
            // Positional insertion matching full schema
            if (stmt.Values.Count != schema.Columns.Count)
            {
                throw new ArgumentException(
                    $"Table '{table.Name}' defines {schema.Columns.Count} columns, but {stmt.Values.Count} values were supplied in INSERT.");
            }

            for (int i = 0; i < stmt.Values.Count; i++)
            {
                recordValues[i] = CoerceValueForColumn(stmt.Values[i], schema.Columns[i]);
            }
        }
        else
        {
            // Named column mapping
            var assigned = new HashSet<int>();
            for (int i = 0; i < stmt.ColumnNames.Count; i++)
            {
                string colName = stmt.ColumnNames[i];
                int colIndex = schema.GetColumnIndex(colName);
                recordValues[colIndex] = CoerceValueForColumn(stmt.Values[i], schema.Columns[colIndex]);
                assigned.Add(colIndex);
            }

            // Verify unassigned columns are nullable
            for (int i = 0; i < schema.Columns.Count; i++)
            {
                if (!assigned.Contains(i))
                {
                    if (!schema.Columns[i].IsNullable)
                    {
                        throw new ArgumentException(
                            $"Column '{schema.Columns[i].Name}' is not nullable and was omitted from the INSERT statement.");
                    }
                    recordValues[i] = null;
                }
            }
        }

        var record = new Record(recordValues);
        long newId = table.Insert(record);

        return SqlResult.Mutation(rowsAffected: 1, lastInsertedId: newId);
    }

    private SqlResult ExecuteUpdate(UpdateStatement stmt, ITable table, ITable source)
    {
        TableSchema schema = table.Schema;

        // 1. Validate assignment column names
        int[] targetIndices = new int[stmt.Assignments.Count];
        for (int i = 0; i < stmt.Assignments.Count; i++)
        {
            targetIndices[i] = schema.GetColumnIndex(stmt.Assignments[i].ColumnName);
        }

        // 2. Locate matching records (using index acceleration when available)
        IReadOnlyList<Record> matching;
        if (stmt.WhereClause != null)
        {
            var query = Query.From(stmt.TableName).Where(stmt.WhereClause);
            matching = query.Execute(source, indexManager).ToList();
        }
        else
        {
            matching = source.EnumerateRecords().ToList();
        }

        // 3. Update records
        foreach (Record rec in matching)
        {
            object?[] updatedValues = (object?[])rec.Values.Clone();
            for (int i = 0; i < stmt.Assignments.Count; i++)
            {
                int colIdx = targetIndices[i];
                updatedValues[colIdx] = CoerceValueForColumn(stmt.Assignments[i].Value, schema.Columns[colIdx]);
            }

            var updatedRecord = new Record(rec.Id, updatedValues);
            table.Update(rec.Id, updatedRecord);
        }

        return SqlResult.Mutation(rowsAffected: matching.Count);
    }

    private SqlResult ExecuteDelete(DeleteStatement stmt, ITable table, ITable source)
    {

        // 1. Locate matching records (using index acceleration when available)
        List<long> recordIds;
        if (stmt.WhereClause != null)
        {
            var query = Query.From(stmt.TableName).Where(stmt.WhereClause);
            recordIds = query.Execute(source, indexManager).Select(r => r.Id).ToList();
        }
        else
        {
            recordIds = source.GetRecordIds().ToList();
        }

        // 2. Delete matching records
        foreach (long id in recordIds)
        {
            table.Delete(id);
        }

        return SqlResult.Mutation(rowsAffected: recordIds.Count);
    }

    private SqlResult ExecuteSelect(SelectStatement stmt)
    {
        ITable table = GetTargetTable(stmt.TableName);

        // Fast zero-materialization path for committed single-table SELECT without ORDER BY
        // when the immutable raw payload can be streamed directly by BroilerDataReader.
        if (stmt.Orderings.Count == 0 &&
            table is IColumnSelectiveTable { IsTransactionalView: false } selectiveTable)
        {
            stmt.WhereClause?.Validate(table.Schema);

            IReadOnlyCollection<long>? candidateIds = null;
            string? usedIndexName = null;
            bool canUseRawPath = false;

            if (stmt.WhereClause == null)
            {
                canUseRawPath = true;
            }
            else if (Query.TryResolveExactIndexCandidates(table, stmt.WhereClause, indexManager, out candidateIds, out usedIndexName))
            {
                canUseRawPath = true;
            }

            if (canUseRawPath)
            {
                TableSchema resultSchema;
                int[]? projectionIndices = null;

                if (stmt.ProjectedColumns != null && stmt.ProjectedColumns.Count > 0)
                {
                    int projCount = stmt.ProjectedColumns.Count;
                    var projectedCols = new ColumnDefinition[projCount];
                    projectionIndices = new int[projCount];
                    for (int i = 0; i < projCount; i++)
                    {
                        int colIdx = table.Schema.GetColumnIndex(stmt.ProjectedColumns[i]);
                        projectionIndices[i] = colIdx;
                        projectedCols[i] = table.Schema.Columns[colIdx];
                    }
                    resultSchema = new TableSchema(table.Name, projectedCols);
                }
                else
                {
                    resultSchema = table.Schema;
                }

                int offset = stmt.Offset ?? 0;
                int? limit = stmt.Limit;
                IEnumerable<long> idSource = limit switch
                {
                    0 => [],
                    int count when candidateIds == null && table is Table committed =>
                        committed.GetRecordIds((int)Math.Min((long)offset + count, int.MaxValue)),
                    _ => candidateIds ?? table.GetRecordIds()
                };
                int capacity = candidateIds != null
                    ? (limit.HasValue ? Math.Min(candidateIds.Count, limit.Value) : candidateIds.Count)
                    : (limit.HasValue ? Math.Min(limit.Value, 64) : 16);

                var ids = new List<long>(capacity);
                var payloads = new List<byte[]>(capacity);
                int skipped = 0;
                bool supported = true;

                foreach (long id in idSource)
                {
                    if (skipped < offset)
                    {
                        if (table.Contains(id))
                        {
                            skipped++;
                        }
                        continue;
                    }

                    if (!selectiveTable.TryGetRawPayload(id, out byte[]? payload))
                    {
                        if (table.Contains(id))
                        {
                            // Underlying store does not support immutable raw payloads; fall back cleanly.
                            supported = false;
                            break;
                        }
                        continue;
                    }

                    ids.Add(id);
                    payloads.Add(payload);
                    if (limit.HasValue && payloads.Count >= limit.Value)
                    {
                        break;
                    }
                }

                if (supported)
                {
                    return SqlResult.RawQuery(resultSchema, table.Schema, projectionIndices, ids, payloads, usedIndexName);
                }
            }
        }

        var query = Query.From(stmt.TableName);

        if (stmt.ProjectedColumns != null && stmt.ProjectedColumns.Count > 0)
        {
            query.Select(stmt.ProjectedColumns.ToArray());
        }

        if (stmt.WhereClause != null)
        {
            query.Where(stmt.WhereClause);
        }

        if (stmt.Orderings.Count > 0)
        {
            query.OrderBy(stmt.Orderings[0].ColumnName, stmt.Orderings[0].Direction);
            for (int i = 1; i < stmt.Orderings.Count; i++)
            {
                query.ThenBy(stmt.Orderings[i].ColumnName, stmt.Orderings[i].Direction);
            }
        }

        if (stmt.Limit.HasValue)
        {
            query.Limit(stmt.Limit.Value);
        }

        if (stmt.Offset.HasValue)
        {
            query.Offset(stmt.Offset.Value);
        }

        QueryResult queryResult = query.Execute(table, indexManager);

        return SqlResult.Query(queryResult.Schema, queryResult.ToList(), queryResult.UsedIndexName);
    }

    private SqlResult ExecuteBegin(BeginStatement stmt)
    {
        if (_activeTransaction != null && _activeTransaction.IsActive)
        {
            throw new InvalidOperationException("A transaction is already active in this SQL session.");
        }

        _activeTransaction = _database.BeginTransaction();
        return SqlResult.Command("Transaction started.");
    }

    private SqlResult ExecuteCommit(CommitStatement stmt)
    {
        if (_activeTransaction == null || !_activeTransaction.IsActive)
        {
            throw new InvalidOperationException("No transaction is currently active to commit.");
        }

        _activeTransaction.Commit();
        _activeTransaction = null;
        return SqlResult.Command("Transaction committed.");
    }

    private SqlResult ExecuteRollback(RollbackStatement stmt)
    {
        if (_activeTransaction == null || !_activeTransaction.IsActive)
        {
            throw new InvalidOperationException("No transaction is currently active to rollback.");
        }

        _activeTransaction.Rollback();
        _activeTransaction = null;
        return SqlResult.Command("Transaction rolled back.");
    }

    private ITable GetTargetTable(string tableName)
    {
        if (_activeTransaction != null && _activeTransaction.IsActive)
        {
            return _activeTransaction.GetTable(tableName);
        }

        return _database.GetTable(tableName);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        lock (_syncLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            if (_activeTransaction != null && _activeTransaction.IsActive)
            {
                _activeTransaction.Rollback();
            }
            _activeTransaction = null;
        }
    }

    private static object? CoerceValueForColumn(object? value, ColumnDefinition col)
    {
        if (value is null or DBNull)
        {
            return null;
        }

        if (value is SqlParameterReference pref)
        {
            throw new InvalidOperationException($"Parameter '{pref.Name}' was not bound before statement execution.");
        }

        if (col.DataType == DataType.Real)
        {
            if (value is double d) return d;
            if (value is float f) return (double)f;
            if (value is long l) return (double)l;
            if (value is int i) return (double)i;
            if (value is short s) return (double)s;
            if (value is byte b) return (double)b;
            if (value is decimal m) return (double)m;
        }

        if (col.DataType == DataType.Integer)
        {
            if (value is long l) return l;
            if (value is int i) return (long)i;
            if (value is short s) return (long)s;
            if (value is byte b) return (long)b;
            if (value is sbyte sb) return (long)sb;
            if (value is uint ui) return (long)ui;
            if (value is ushort us) return (long)us;
        }

        return value;
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);
}
