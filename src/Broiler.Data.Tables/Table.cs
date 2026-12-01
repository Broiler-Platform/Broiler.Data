namespace Broiler.Data.Tables;

using System.Diagnostics.CodeAnalysis;
using Broiler.Data.Core;

internal sealed class Table : IColumnSelectiveTable
{
    private readonly IKeyValueStore _store;
    private readonly ISpanReadableStore? _spanStore;
    private readonly IImmutablePayloadStore? _immutableStore;
    private readonly string _recordKeyPrefix;
    private readonly object _syncLock = new();
    private readonly Dictionary<long, string> _recordKeys;
    private long _nextRecordId;

    public string Name => Schema.TableName;
    public TableSchema Schema { get; }
    public bool IsTransactionalView => false;

    public event Action<Record>? RecordInserted;
    public event Action<Record, Record>? RecordUpdated;
    public event Action<Record>? RecordDeleted;

    public long Count
    {
        get
        {
            lock (_syncLock)
            {
                return _recordKeys.Count;
            }
        }
    }

    public Table(IKeyValueStore store, TableSchema schema, long nextRecordId, HashSet<long> recordIds)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _spanStore = store as ISpanReadableStore;
        _immutableStore = store as IImmutablePayloadStore;
        Schema = schema ?? throw new ArgumentNullException(nameof(schema));
        _recordKeyPrefix = $"data.{schema.TableName}.rec.";
        _nextRecordId = nextRecordId;

        if (recordIds != null && recordIds.Count > 0)
        {
            _recordKeys = new Dictionary<long, string>(recordIds.Count);
            foreach (long id in recordIds)
            {
                _recordKeys[id] = string.Concat(_recordKeyPrefix, id);
            }
        }
        else
        {
            _recordKeys = [];
        }
    }

    internal Func<bool>? IsTransactionActive { get; set; }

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

    internal void ApplyCommitted(long nextRecordId, HashSet<long> recordIds)
    {
        lock (_syncLock)
        {
            _nextRecordId = nextRecordId;

            // Remove deleted IDs
            if (_recordKeys.Count > 0)
            {
                List<long>? toRemove = null;
                foreach (long existingId in _recordKeys.Keys)
                {
                    if (!recordIds.Contains(existingId))
                    {
                        toRemove ??= [];
                        toRemove.Add(existingId);
                    }
                }
                if (toRemove != null)
                {
                    foreach (long id in toRemove)
                    {
                        _recordKeys.Remove(id);
                    }
                }
            }

            // Add newly inserted IDs without reallocating keys for unchanged records
            foreach (long id in recordIds)
            {
                if (!_recordKeys.ContainsKey(id))
                {
                    _recordKeys[id] = string.Concat(_recordKeyPrefix, id);
                }
            }
        }
    }

    internal void FireInserted(Record record) => RecordInserted?.Invoke(record);
    internal void FireUpdated(Record oldRecord, Record newRecord) => RecordUpdated?.Invoke(oldRecord, newRecord);
    internal void FireDeleted(Record record) => RecordDeleted?.Invoke(record);

    public static string RecordKey(string tableName, long recordId) =>
        $"data.{tableName}.rec.{recordId}";

    public static string SchemaKey(string tableName) =>
        $"sys.table.{tableName}";

    public long Insert(Record record)
    {
        if (IsTransactionActive?.Invoke() == true)
        {
            throw new InvalidOperationException("Cannot perform direct table mutation while a transaction is active on the database.");
        }

        Record validated = SchemaValidator.ValidateAndClone(record, Schema);
        byte[] payload = RecordSerializer.Serialize(validated, Schema);

        lock (_syncLock)
        {
            long newId = _nextRecordId++;
            validated.Id = newId;
            string key = string.Concat(_recordKeyPrefix, newId);

            // 1. Write record payload first
            _store.Put(key, payload);

            // 2. Update table metadata second
            _recordKeys[newId] = key;
            SaveMetadata();

            RecordInserted?.Invoke(validated);

            return newId;
        }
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
        if (IsTransactionActive?.Invoke() == true)
        {
            throw new InvalidOperationException("Cannot perform direct table mutation while a transaction is active on the database.");
        }

        Record validated = SchemaValidator.ValidateAndClone(record, Schema);
        validated.Id = recordId;
        byte[] payload = RecordSerializer.Serialize(validated, Schema);

        Record? oldRecord = null;
        lock (_syncLock)
        {
            if (!_recordKeys.TryGetValue(recordId, out string? key))
            {
                return false;
            }

            if (RecordUpdated != null)
            {
                if (_spanStore != null)
                {
                    _spanStore.TryRead(
                        key,
                        (recordId, Schema),
                        static (data, state) => RecordSerializer.Deserialize(data, state.recordId, state.Schema),
                        out oldRecord);
                }
                else if (_store.TryGet(key, out byte[]? oldBytes))
                {
                    oldRecord = RecordSerializer.Deserialize(oldBytes, recordId, Schema);
                }
            }

            _store.Put(key, payload);
        }

        if (oldRecord != null)
        {
            RecordUpdated?.Invoke(oldRecord, validated);
        }

        return true;
    }

    public bool Delete(long recordId)
    {
        if (IsTransactionActive?.Invoke() == true)
        {
            throw new InvalidOperationException("Cannot perform direct table mutation while a transaction is active on the database.");
        }

        Record? oldRecord = null;
        lock (_syncLock)
        {
            if (!_recordKeys.Remove(recordId, out string? key))
            {
                return false;
            }

            if (RecordDeleted != null)
            {
                if (_spanStore != null)
                {
                    _spanStore.TryRead(
                        key,
                        (recordId, Schema),
                        static (data, state) => RecordSerializer.Deserialize(data, state.recordId, state.Schema),
                        out oldRecord);
                }
                else if (_store.TryGet(key, out byte[]? oldBytes))
                {
                    oldRecord = RecordSerializer.Deserialize(oldBytes, recordId, Schema);
                }
            }

            // 1. Update metadata first so record is removed from active IDs
            SaveMetadata();

            // 2. Remove record payload second
            _store.Delete(key);
        }

        if (oldRecord != null)
        {
            RecordDeleted?.Invoke(oldRecord);
        }

        return true;
    }

    public bool Contains(long recordId)
    {
        lock (_syncLock)
        {
            return _recordKeys.ContainsKey(recordId);
        }
    }

    public IEnumerable<Record> EnumerateRecords()
    {
        long[] ids;
        lock (_syncLock)
        {
            ids = [.. _recordKeys.Keys];
        }

        foreach (long id in ids)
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
            return [.. _recordKeys.Keys];
        }
    }

    internal void SaveMetadata()
    {
        byte[] schemaBytes = TableMetadataSerializer.SerializeSchema(Schema, _nextRecordId, _recordKeys.Keys);
        _store.Put(SchemaKey(Name), schemaBytes);
    }

    internal void DeleteAllRecordsAndMetadata()
    {
        lock (_syncLock)
        {
            foreach (string key in _recordKeys.Values)
            {
                _store.Delete(key);
            }
            _recordKeys.Clear();
            _store.Delete(SchemaKey(Name));
        }
    }
}
