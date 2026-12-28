namespace Broiler.Data.Tables;

using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Broiler.Data.Core;

internal sealed class Table : IColumnSelectiveTable
{
    private readonly IKeyValueStore _store;
    private readonly ISpanReadableStore? _spanStore;
    private readonly IImmutablePayloadStore? _immutableStore;
    private readonly string _recordKeyPrefix;
    private readonly object _syncLock = new();
    private Dictionary<long, string> _recordKeys;
    private readonly TableDatabase _database;
    private long _nextRecordId;

    public string Name => Schema.TableName;
    public TableSchema Schema { get; }
    public bool IsTransactionalView => false;
    internal void ThrowIfUnavailable() => _database.ThrowIfStoreUnavailable();
    internal bool HasDerivedMembership { get; private set; }
    internal bool CanDeriveMembership => _store is IDerivedTableMembershipStore { SupportsDerivedTableMembership: true };

    public event Action<Record>? RecordInserted;
    public event Action<Record, Record>? RecordUpdated;
    public event Action<Record>? RecordDeleted;

    internal event Action<Record>? IndexRecordInserted;
    internal event Action<Record, Record>? IndexRecordUpdated;
    internal event Action<Record>? IndexRecordDeleted;

    public long Count
    {
        get
        {
            lock (_syncLock)
            {
                _database.ThrowIfStoreUnavailable();
                return _recordKeys.Count;
            }
        }
    }

    public Table(TableDatabase database, IKeyValueStore store, TableSchema schema, long nextRecordId, HashSet<long>? recordIds)
    {
        _database = database;
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _spanStore = store as ISpanReadableStore;
        _immutableStore = store as IImmutablePayloadStore;
        Schema = schema ?? throw new ArgumentNullException(nameof(schema));
        _recordKeyPrefix = $"data.{schema.TableName}.rec.";
        _nextRecordId = nextRecordId;

        if (recordIds == null)
        {
            HasDerivedMembership = true;
            _recordKeys = ReadDerivedRecords();
        }
        else
        {
            _recordKeys = new Dictionary<long, string>(recordIds.Count);
            foreach (long id in recordIds)
            {
                _recordKeys[id] = string.Concat(_recordKeyPrefix, id);
            }
        }
    }

    internal long NextRecordId
    {
        get
        {
            lock (_syncLock)
            {
                return _nextRecordId;
            }
        }
    }

    internal string GetKeyForRecord(long recordId)
    {
        lock (_syncLock)
        {
            if (_recordKeys.TryGetValue(recordId, out string? key))
            {
                return key;
            }
        }

        return string.Concat(_recordKeyPrefix, recordId);
    }

    internal Dictionary<long, string> PrepareCommittedRecords(HashSet<long> recordIds, Dictionary<long, string> addedKeys)
    {
        lock (_syncLock)
        {
            var keys = new Dictionary<long, string>(recordIds.Count);
            foreach (long id in recordIds)
            {
                keys[id] = _recordKeys.TryGetValue(id, out string? key) ? key : addedKeys[id];
            }
            return keys;
        }
    }

    internal void ApplyCommitted(long nextRecordId, Dictionary<long, string> recordKeys, bool derived)
    {
        lock (_syncLock)
        {
            _nextRecordId = nextRecordId;
            _recordKeys = recordKeys;
            HasDerivedMembership = derived;
        }
    }

    // Reserving before the store commit keeps ApplyAdditions free of allocation failures.
    internal void ReserveAdditions(int count)
    {
        lock (_syncLock)
        {
            int required = checked(_recordKeys.Count + count);
            if (required > _recordKeys.Capacity)
            {
                // Grow geometrically. EnsureCapacity alone can grow by a single slot for very large tables.
                _recordKeys.EnsureCapacity((int)Math.Min(Math.Max(required, _recordKeys.Count * 2L), Array.MaxLength));
            }
        }
    }

    // Only valid without removals: a freed dictionary slot would be reused and change the scan order.
    internal void ApplyAdditions(long nextRecordId, Dictionary<long, string> addedKeys)
    {
        lock (_syncLock)
        {
            _nextRecordId = nextRecordId;
            foreach (var (id, key) in addedKeys)
            {
                _recordKeys.Add(id, key);
            }
        }
    }

    internal void IndexInserted(Record record) => IndexRecordInserted?.Invoke(record);
    internal void IndexUpdated(Record oldRecord, Record newRecord) => IndexRecordUpdated?.Invoke(oldRecord, newRecord);
    internal void IndexDeleted(Record record) => IndexRecordDeleted?.Invoke(record);

    // Observers receive detached records and cannot alter the outcome or an index key.
    internal void FireInserted(Record record) => Notify(RecordInserted, record);
    internal void FireUpdated(Record oldRecord, Record newRecord)
    {
        foreach (Action<Record, Record> observer in Delegate.EnumerateInvocationList(RecordUpdated))
        {
            try
            {
                RecordObserverScope.Enter();
                try { observer(oldRecord.Copy(), newRecord.Copy()); }
                finally { RecordObserverScope.Exit(); }
            }
            catch (Exception) { }
        }
    }

    internal void FireDeleted(Record record) => Notify(RecordDeleted, record);

    private static void Notify(Action<Record>? observers, Record record)
    {
        foreach (Action<Record> observer in Delegate.EnumerateInvocationList(observers))
        {
            try
            {
                RecordObserverScope.Enter();
                try { observer(record.Copy()); }
                finally { RecordObserverScope.Exit(); }
            }
            catch (Exception) { }
        }
    }

    public static string RecordKey(string tableName, long recordId) =>
        $"data.{tableName}.rec.{recordId}";

    public static string SchemaKey(string tableName) =>
        $"sys.table.{tableName}";

    public long Insert(Record record)
    {
        using ITableTransaction transaction = _database.BeginTableMutation(this);
        long id = transaction.Insert(Name, record);
        transaction.Commit();
        return id;
    }

    public Record Get(long recordId)
    {
        if (TryGet(recordId, out Record? record))
        {
            return record;
        }

        throw new KeyNotFoundException($"Record with ID {recordId} was not found in table '{Name}'.");
    }

    public bool TryGet(long recordId, [NotNullWhen(true)] out Record? record) =>
        TryGetColumns(recordId, columnMask: null, out record);

    public bool TryGetColumns(long recordId, bool[]? columnMask, [NotNullWhen(true)] out Record? record)
    {
        lock (_syncLock)
        {
            ThrowIfUnavailable();
            if (!_recordKeys.TryGetValue(recordId, out string? key))
            {
                record = null;
                return false;
            }

            if (_spanStore != null)
            {
                return _spanStore.TryRead(
                    key,
                    (recordId, Schema, columnMask),
                    static (data, state) => RecordSerializer.Deserialize(
                        data,
                        state.recordId,
                        state.Schema,
                        state.columnMask == null ? ReadOnlySpan<bool>.Empty : state.columnMask.AsSpan()),
                    out record);
            }

            if (_store.TryGet(key, out byte[]? bytes))
            {
                record = RecordSerializer.Deserialize(
                    bytes,
                    recordId,
                    Schema,
                    columnMask == null ? ReadOnlySpan<bool>.Empty : columnMask.AsSpan());
                return true;
            }

            record = null;
            return false;
        }
    }

    public bool TryGetProjected(long recordId, int[] projectionIndices, [NotNullWhen(true)] out Record? record)
    {
        lock (_syncLock)
        {
            ThrowIfUnavailable();
            if (!_recordKeys.TryGetValue(recordId, out string? key))
            {
                record = null;
                return false;
            }

            if (_spanStore != null)
            {
                return _spanStore.TryRead(
                    key,
                    (recordId, Schema, projectionIndices),
                    static (data, state) => RecordSerializer.DeserializeProjected(
                        data,
                        state.recordId,
                        state.Schema,
                        state.projectionIndices),
                    out record);
            }

            if (_store.TryGet(key, out byte[]? bytes))
            {
                record = RecordSerializer.DeserializeProjected(bytes, recordId, Schema, projectionIndices);
                return true;
            }

            record = null;
            return false;
        }
    }

    public bool TryGetRawPayload(long recordId, [NotNullWhen(true)] out byte[]? payload)
    {
        if (_immutableStore == null)
        {
            payload = null;
            return false;
        }

        lock (_syncLock)
        {
            ThrowIfUnavailable();
            if (!_recordKeys.TryGetValue(recordId, out string? key))
            {
                payload = null;
                return false;
            }

            return _immutableStore.TryGetImmutablePayload(key, out payload);
        }
    }

    public bool Update(long recordId, Record record)
    {
        using ITableTransaction transaction = _database.BeginTableMutation(this);
        bool updated = transaction.Update(Name, recordId, record);
        transaction.Commit();
        return updated;
    }

    public bool Delete(long recordId)
    {
        using ITableTransaction transaction = _database.BeginTableMutation(this);
        bool deleted = transaction.Delete(Name, recordId);
        transaction.Commit();
        return deleted;
    }

    public bool Contains(long recordId)
    {
        lock (_syncLock)
        {
            _database.ThrowIfStoreUnavailable();
            return _recordKeys.ContainsKey(recordId);
        }
    }

    public IEnumerable<Record> EnumerateRecords()
    {
        foreach (long id in GetRecordIds())
        {
            if (TryGet(id, out Record? record))
            {
                yield return record;
            }
        }
    }

    public IEnumerable<long> GetRecordIds()
    {
        lock (_syncLock)
        {
            _database.ThrowIfStoreUnavailable();
            return [.. _recordKeys.Keys];
        }
    }

    // Copies only the first IDs in scan order, so a bounded scan does not copy the whole table's IDs.
    internal IEnumerable<long> GetRecordIds(int maximum)
    {
        lock (_syncLock)
        {
            _database.ThrowIfStoreUnavailable();
            return _recordKeys.Keys.Take(maximum).ToArray();
        }
    }

    internal void StageCreation(IStoreTransaction transaction)
    {
        HasDerivedMembership = CanDeriveMembership;
        if (HasDerivedMembership) StageMembershipMigration(transaction, _nextRecordId, []);
        byte[] schemaBytes = TableMetadataSerializer.SerializeSchema(
            Schema, _nextRecordId, HasDerivedMembership ? null : _recordKeys.Keys);
        transaction.Put(SchemaKey(Name), schemaBytes);
    }

    internal void StageMembershipMigration(IStoreTransaction transaction, long nextRecordId, HashSet<long> finalIds)
    {
        // A legacy schema was authoritative. Unlisted payloads must not become visible after migration.
        foreach (var (id, key) in GetPhysicalRecords())
        {
            if (!finalIds.Contains(id)) transaction.Delete(key);
        }

        foreach (long id in finalIds)
        {
            if (id <= 0 || id >= nextRecordId ||
                (_recordKeys.TryGetValue(id, out string? key) && !_store.Contains(key)))
            {
                throw new InvalidDataException($"Invalid legacy membership for record {id} in table '{Name}'.");
            }
        }
    }

    private Dictionary<long, string> ReadDerivedRecords()
    {
        var records = new Dictionary<long, string>();
        foreach (var (id, key) in GetPhysicalRecords().OrderBy(record => record.Id))
        {
            if (id >= _nextRecordId)
            {
                throw new InvalidDataException($"Record {id} in table '{Name}' is beyond the allocated ID range.");
            }

            records.Add(id, key);
        }
        return records;
    }

    private IEnumerable<(long Id, string Key)> GetPhysicalRecords()
    {
        if (_store is not IDerivedTableMembershipStore { SupportsDerivedTableMembership: true } store)
        {
            throw new InvalidDataException($"Derived membership for table '{Name}' requires a journal store.");
        }

        foreach (string key in store.GetCommittedKeys(_recordKeyPrefix))
        {
            ReadOnlySpan<char> suffix = key.AsSpan(_recordKeyPrefix.Length);
            // Exclude noncanonical keys and record keys from table names sharing this prefix.
            if (!suffix.IsEmpty && suffix[0] is >= '1' and <= '9' &&
                long.TryParse(suffix, NumberStyles.None, CultureInfo.InvariantCulture, out long id) &&
                suffix.IndexOfAnyExceptInRange('0', '9') < 0)
            {
                yield return (id, key);
            }
        }
    }

    internal void StageDeletion(IStoreTransaction transaction)
    {
        lock (_syncLock)
        {
            foreach (string key in _recordKeys.Values)
            {
                transaction.Delete(key);
            }
            transaction.Delete(SchemaKey(Name));
        }
    }

    internal void ClearRecords()
    {
        lock (_syncLock)
        {
            _recordKeys.Clear();
        }
    }
}
