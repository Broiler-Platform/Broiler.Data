namespace Broiler.Data.Tables;

using System.Diagnostics.CodeAnalysis;
using Broiler.Data.Core;

/// <summary>
/// A single-writer transaction across tables in a <see cref="TableDatabase"/>, providing
/// read-your-own-writes isolation, atomic multi-table commit, and crash recovery.
/// </summary>
public sealed class TableTransaction : ITableTransaction
{
    private abstract record MutationEvent;
    private sealed record InsertEvent(Record Record) : MutationEvent;
    private sealed record UpdateEvent(Record OldRecord, Record NewRecord) : MutationEvent;
    private sealed record DeleteEvent(Record OldRecord) : MutationEvent;

    private sealed class TableStagingState
    {
        public Table Table { get; }
        public long NextRecordId { get; set; }
        public HashSet<long> AddedIds { get; } = [];
        public HashSet<long> RemovedIds { get; } = [];
        public Dictionary<long, Record> StagedRecords { get; } = [];
        public List<MutationEvent> MutationEvents { get; } = [];

        public TableStagingState(Table table)
        {
            Table = table;
            NextRecordId = table.NextRecordId;
        }
    }

    private readonly TableDatabase _database;
    private readonly IStoreTransaction _storeTx;
    private readonly Dictionary<string, TableStagingState> _stagedTables;
    private readonly Dictionary<string, TransactionalTable> _transactionalViews;
    private readonly object _syncLock = new();
    private bool _completed;
    private bool _disposed;

    /// <inheritdoc />
    public bool IsActive
    {
        get
        {
            lock (_syncLock)
            {
                return !_completed && !_disposed;
            }
        }
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="TableTransaction"/> class.
    /// </summary>
    /// <param name="database">The owning database instance.</param>
    /// <param name="storeTx">The underlying store transaction.</param>
    internal TableTransaction(TableDatabase database, IStoreTransaction storeTx)
    {
        _database = database ?? throw new ArgumentNullException(nameof(database));
        _storeTx = storeTx ?? throw new ArgumentNullException(nameof(storeTx));
        _stagedTables = new Dictionary<string, TableStagingState>(StringComparer.OrdinalIgnoreCase);
        _transactionalViews = new Dictionary<string, TransactionalTable>(StringComparer.OrdinalIgnoreCase);
    }

    /// <inheritdoc />
    public ITable GetTable(string tableName)
    {
        ThrowIfInactive();
        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);

        lock (_syncLock)
        {
            ThrowIfInactive();
            if (!_transactionalViews.TryGetValue(tableName, out TransactionalTable? view))
            {
                Table table = _database.GetTableInternal(tableName);
                view = new TransactionalTable(this, table);
                _transactionalViews[tableName] = view;
            }

            return view;
        }
    }

    /// <inheritdoc />
    public long Insert(string tableName, Record record)
    {
        ThrowIfInactive();
        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);
        ArgumentNullException.ThrowIfNull(record);

        lock (_syncLock)
        {
            ThrowIfInactive();
            TableStagingState staging = GetOrCreateStaging(tableName);
            Record validated = SchemaValidator.ValidateAndClone(record, staging.Table.Schema);

            long newId = staging.NextRecordId++;
            validated.Id = newId;

            byte[] payload = RecordSerializer.Serialize(validated, staging.Table.Schema);
            _storeTx.Put(staging.Table.GetKeyForRecord(newId), payload);

            staging.AddedIds.Add(newId);
            staging.RemovedIds.Remove(newId);
            staging.StagedRecords[newId] = validated;
            staging.MutationEvents.Add(new InsertEvent(validated));

            return newId;
        }
    }

    /// <inheritdoc />
    public bool Update(string tableName, long recordId, Record record)
    {
        ThrowIfInactive();
        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);
        ArgumentNullException.ThrowIfNull(record);

        lock (_syncLock)
        {
            ThrowIfInactive();
            TableStagingState staging = GetOrCreateStaging(tableName);
            if (!ContainsInternal(tableName, recordId, staging))
            {
                return false;
            }

            Record oldRecord = GetInternal(tableName, recordId, staging);
            Record validated = SchemaValidator.ValidateAndClone(record, staging.Table.Schema);
            validated.Id = recordId;

            byte[] payload = RecordSerializer.Serialize(validated, staging.Table.Schema);
            _storeTx.Put(staging.Table.GetKeyForRecord(recordId), payload);

            staging.StagedRecords[recordId] = validated;
            staging.MutationEvents.Add(new UpdateEvent(oldRecord, validated));

            return true;
        }
    }

    /// <inheritdoc />
    public bool Delete(string tableName, long recordId)
    {
        ThrowIfInactive();
        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);

        lock (_syncLock)
        {
            ThrowIfInactive();
            TableStagingState staging = GetOrCreateStaging(tableName);
            if (!ContainsInternal(tableName, recordId, staging))
            {
                return false;
            }

            Record oldRecord = GetInternal(tableName, recordId, staging);
            _storeTx.Delete(staging.Table.GetKeyForRecord(recordId));

            staging.RemovedIds.Add(recordId);
            staging.AddedIds.Remove(recordId);
            staging.StagedRecords.Remove(recordId);
            staging.MutationEvents.Add(new DeleteEvent(oldRecord));

            return true;
        }
    }

    /// <inheritdoc />
    public Record Get(string tableName, long recordId)
    {
        if (TryGet(tableName, recordId, out Record? record))
        {
            return record;
        }

        throw new KeyNotFoundException($"Record with ID {recordId} was not found in table '{tableName}'.");
    }

    /// <inheritdoc />
    public bool TryGet(string tableName, long recordId, [NotNullWhen(true)] out Record? record) =>
        TryGetColumns(tableName, recordId, columnMask: null, out record);

    internal bool TryGetColumns(string tableName, long recordId, bool[]? columnMask, [NotNullWhen(true)] out Record? record)
    {
        ThrowIfInactive();
        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);

        lock (_syncLock)
        {
            ThrowIfInactive();
            TableStagingState? staging = _stagedTables.GetValueOrDefault(tableName);
            return TryGetInternal(tableName, recordId, staging, columnMask, out record);
        }
    }

    /// <inheritdoc />
    public bool Contains(string tableName, long recordId)
    {
        ThrowIfInactive();
        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);

        lock (_syncLock)
        {
            ThrowIfInactive();
            TableStagingState? staging = _stagedTables.GetValueOrDefault(tableName);
            return ContainsInternal(tableName, recordId, staging);
        }
    }

    /// <inheritdoc />
    public IEnumerable<Record> EnumerateRecords(string tableName)
    {
        ThrowIfInactive();
        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);

        List<long> recordIds;
        lock (_syncLock)
        {
            ThrowIfInactive();
            recordIds = [.. GetRecordIds(tableName)];
        }

        foreach (long id in recordIds)
        {
            if (TryGet(tableName, id, out Record? record))
            {
                yield return record;
            }
        }
    }

    /// <summary>
    /// Gets all active record IDs for the specified table within this transaction.
    /// </summary>
    internal IEnumerable<long> GetRecordIds(string tableName)
    {
        lock (_syncLock)
        {
            Table table = _database.GetTableInternal(tableName);
            var ids = new HashSet<long>(table.GetRecordIds());

            if (_stagedTables.TryGetValue(tableName, out TableStagingState? staging))
            {
                ids.UnionWith(staging.AddedIds);
                ids.ExceptWith(staging.RemovedIds);
            }

            return ids.Order();
        }
    }

    /// <summary>
    /// Gets the number of active records for the specified table within this transaction.
    /// </summary>
    internal long GetRecordCount(string tableName)
    {
        lock (_syncLock)
        {
            return GetRecordIds(tableName).Count();
        }
    }

    /// <inheritdoc />
    public void Commit()
    {
        lock (_syncLock)
        {
            ThrowIfDisposed();
            if (_completed)
            {
                throw new InvalidOperationException("Transaction has already been completed.");
            }

            _completed = true;

            try
            {
                // 1. Stage updated table schema metadata for all modified tables (compute finalIds once per table)
                List<(TableStagingState Staging, HashSet<long>? FinalIds)> stagedCommits = new(_stagedTables.Count);
                foreach (TableStagingState staging in _stagedTables.Values)
                {
                    bool idsChanged = staging.AddedIds.Count > 0 || staging.RemovedIds.Count > 0;
                    if (idsChanged)
                    {
                        var finalIds = new HashSet<long>(staging.Table.GetRecordIds());
                        finalIds.UnionWith(staging.AddedIds);
                        finalIds.ExceptWith(staging.RemovedIds);

                        byte[] schemaBytes = TableMetadataSerializer.SerializeSchema(
                            staging.Table.Schema,
                            staging.NextRecordId,
                            finalIds);

                        _storeTx.Put(Table.SchemaKey(staging.Table.Name), schemaBytes);
                        stagedCommits.Add((staging, finalIds));
                    }
                    else
                    {
                        stagedCommits.Add((staging, null));
                    }
                }

                // 2. Commit store transaction atomically
                _storeTx.Commit();

                // 3. Update table in-memory state and replay events to update secondary indexes
                foreach (var (staging, finalIds) in stagedCommits)
                {
                    if (finalIds != null)
                    {
                        staging.Table.ApplyCommitted(staging.NextRecordId, finalIds);
                    }

                    foreach (MutationEvent ev in staging.MutationEvents)
                    {
                        switch (ev)
                        {
                            case InsertEvent ins:
                                staging.Table.FireInserted(ins.Record);
                                break;
                            case UpdateEvent upd:
                                staging.Table.FireUpdated(upd.OldRecord, upd.NewRecord);
                                break;
                            case DeleteEvent del:
                                staging.Table.FireDeleted(del.OldRecord);
                                break;
                        }
                    }
                }
            }
            finally
            {
                _database.OnTransactionCompleted(this);
            }
        }
    }

    /// <inheritdoc />
    public void Rollback()
    {
        lock (_syncLock)
        {
            if (_completed)
            {
                return;
            }

            _completed = true;

            try
            {
                _storeTx.Rollback();
                _stagedTables.Clear();
            }
            finally
            {
                _database.OnTransactionCompleted(this);
            }
        }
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

            if (!_completed)
            {
                Rollback();
            }

            _storeTx.Dispose();
        }
    }

    private TableStagingState GetOrCreateStaging(string tableName)
    {
        if (!_stagedTables.TryGetValue(tableName, out TableStagingState? staging))
        {
            Table table = _database.GetTableInternal(tableName);
            staging = new TableStagingState(table);
            _stagedTables[tableName] = staging;
        }

        return staging;
    }

    private bool TryGetInternal(
        string tableName,
        long recordId,
        TableStagingState? staging,
        bool[]? columnMask,
        [NotNullWhen(true)] out Record? record)
    {
        if (staging != null)
        {
            if (staging.RemovedIds.Contains(recordId))
            {
                record = null;
                return false;
            }

            if (staging.StagedRecords.TryGetValue(recordId, out record))
            {
                return true;
            }
        }

        Table table = _database.GetTableInternal(tableName);
        return table.TryGetColumns(recordId, columnMask, out record);
    }

    private Record GetInternal(string tableName, long recordId, TableStagingState staging)
    {
        if (TryGetInternal(tableName, recordId, staging, columnMask: null, out Record? record))
        {
            return record;
        }

        throw new KeyNotFoundException($"Record with ID {recordId} was not found in table '{tableName}'.");
    }

    private bool ContainsInternal(string tableName, long recordId, TableStagingState? staging)
    {
        if (staging != null)
        {
            if (staging.RemovedIds.Contains(recordId))
            {
                return false;
            }

            if (staging.AddedIds.Contains(recordId) || staging.StagedRecords.ContainsKey(recordId))
            {
                return true;
            }
        }

        Table table = _database.GetTableInternal(tableName);
        return table.Contains(recordId);
    }

    private void ThrowIfInactive()
    {
        ThrowIfDisposed();
        if (_completed)
        {
            throw new InvalidOperationException("Transaction has already been completed.");
        }
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);
}
