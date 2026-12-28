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

    private sealed class TableStagingState(Table table)
    {
        public Table Table { get; } = table;
        public long NextRecordId { get; set; } = table.NextRecordId;
        public Dictionary<long, string> AddedKeys { get; } = [];
        public HashSet<long> RemovedIds { get; } = [];
        public Dictionary<long, Record> StagedRecords { get; } = [];
        public List<MutationEvent> MutationEvents { get; } = [];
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

            staging.AddedKeys[newId] = StageRecord(staging.Table, validated);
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

            StageRecord(staging.Table, validated);

            staging.StagedRecords[recordId] = validated;
            staging.MutationEvents.Add(new UpdateEvent(oldRecord, validated));

            return true;
        }
    }

    private string StageRecord(Table table, Record record)
    {
        string key = table.GetKeyForRecord(record.Id);
        byte[] payload = RecordSerializer.Serialize(record, table.Schema);
        if (_storeTx is StagedStoreTransaction staged)
        {
            staged.PutOwned(key, payload);
        }
        else
        {
            _storeTx.Put(key, payload);
        }
        return key;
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
            staging.AddedKeys.Remove(recordId);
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

    internal bool TryGetColumns(string tableName, long recordId, bool[]? columnMask, [NotNullWhen(true)] out Record? record,
        Func<Record, bool>? filter = null)
    {
        ThrowIfInactive();
        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);

        lock (_syncLock)
        {
            ThrowIfInactive();
            TableStagingState? staging = _stagedTables.GetValueOrDefault(tableName);
            return TryGetInternal(tableName, recordId, staging, columnMask, out record, detachStaged: true, filter: filter);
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
                ids.UnionWith(staging.AddedKeys.Keys);
                ids.ExceptWith(staging.RemovedIds);
            }

            return ids.Order();
        }
    }

    internal IReadOnlyCollection<long> MergeIndexCandidates(string tableName, IReadOnlyCollection<long> committedIds)
    {
        lock (_syncLock)
        {
            ThrowIfInactive();
            if (!_stagedTables.TryGetValue(tableName, out TableStagingState? staging))
            {
                return committedIds.Count <= 1 ? committedIds : committedIds.Order().ToArray();
            }

            var ids = new HashSet<long>(committedIds);
            ids.UnionWith(staging.StagedRecords.Keys);
            ids.ExceptWith(staging.RemovedIds);
            // Match transaction scan order, including queries with an unordered LIMIT or OFFSET.
            return ids.Order().ToArray();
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

            bool storeCommitStarted = false;
            try
            {
                var stagedCommits = new List<(TableStagingState Staging, Dictionary<long, string> RecordKeys, bool Derived)>(_stagedTables.Count);
                var additions = new List<TableStagingState>();
                foreach (TableStagingState staging in _stagedTables.Values)
                {
                    bool idsChanged = staging.AddedKeys.Count > 0 || staging.RemovedIds.Count > 0;
                    if (idsChanged && staging.RemovedIds.Count == 0 && staging.Table.HasDerivedMembership)
                    {
                        // Insert-only commits append their own rows instead of rebuilding the whole membership.
                        _storeTx.Put(Table.SchemaKey(staging.Table.Name), TableMetadataSerializer.SerializeSchema(
                            staging.Table.Schema, staging.NextRecordId, recordIds: null));
                        staging.Table.ReserveAdditions(staging.AddedKeys.Count);
                        additions.Add(staging);
                    }
                    else if (idsChanged)
                    {
                        var finalIds = new HashSet<long>(staging.Table.GetRecordIds());
                        finalIds.UnionWith(staging.AddedKeys.Keys);
                        finalIds.ExceptWith(staging.RemovedIds);

                        Table table = staging.Table;
                        bool derived = table.CanDeriveMembership;
                        bool migrating = derived && !table.HasDerivedMembership;
                        if (migrating) table.StageMembershipMigration(_storeTx, staging.NextRecordId, finalIds);
                        if (!derived || migrating || staging.NextRecordId != table.NextRecordId)
                        {
                            byte[] schemaBytes = TableMetadataSerializer.SerializeSchema(
                                table.Schema, staging.NextRecordId, derived ? null : finalIds);
                            _storeTx.Put(Table.SchemaKey(table.Name), schemaBytes);
                        }

                        stagedCommits.Add((staging, table.PrepareCommittedRecords(finalIds, staging.AddedKeys), derived));
                    }
                }

                storeCommitStarted = true;
                _storeTx.Commit();

                foreach (var (staging, recordKeys, derived) in stagedCommits)
                {
                    staging.Table.ApplyCommitted(staging.NextRecordId, recordKeys, derived);
                }
                foreach (TableStagingState staging in additions)
                {
                    staging.Table.ApplyAdditions(staging.NextRecordId, staging.AddedKeys);
                }
                NotifyMutations(indexes: true);
            }
            catch when (!storeCommitStarted)
            {
                _storeTx.Rollback();
                throw;
            }
            finally
            {
                _database.OnTransactionCompleted(this);
            }
        }

        NotifyMutations(indexes: false);
    }

    private void NotifyMutations(bool indexes)
    {
        foreach (TableStagingState staging in _stagedTables.Values)
        {
            foreach (MutationEvent mutation in staging.MutationEvents)
            {
                switch (mutation)
                {
                    case InsertEvent insert:
                        if (indexes) staging.Table.IndexInserted(insert.Record);
                        else staging.Table.FireInserted(insert.Record);
                        break;
                    case UpdateEvent update:
                        if (indexes) staging.Table.IndexUpdated(update.OldRecord, update.NewRecord);
                        else staging.Table.FireUpdated(update.OldRecord, update.NewRecord);
                        break;
                    case DeleteEvent delete:
                        if (indexes) staging.Table.IndexDeleted(delete.OldRecord);
                        else staging.Table.FireDeleted(delete.OldRecord);
                        break;
                }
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
        [NotNullWhen(true)] out Record? record,
        bool detachStaged = false,
        Func<Record, bool>? filter = null)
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
                if (filter != null && !filter(record))
                {
                    record = null;
                    return false;
                }
                if (detachStaged) record = record.Copy(columnMask);
                return true;
            }
        }

        Table table = _database.GetTableInternal(tableName);
        if (table.TryGetColumns(recordId, columnMask, out record) && (filter == null || filter(record))) return true;
        record = null;
        return false;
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

            if (staging.AddedKeys.ContainsKey(recordId) || staging.StagedRecords.ContainsKey(recordId))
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
