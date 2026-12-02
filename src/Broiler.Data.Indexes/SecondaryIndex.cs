namespace Broiler.Data.Indexes;

using Broiler.Data.Tables;

internal sealed class SecondaryIndex : ISecondaryIndex
{
    private readonly struct IndexEntry(object key, List<long>? ids)
    {
        public object Key { get; } = key;
        public List<long>? Ids { get; } = ids;
    }

    private sealed class IndexEntryComparer(IndexKeyComparer keyComparer) : IComparer<IndexEntry>
    {
        public int Compare(IndexEntry x, IndexEntry y) => keyComparer.Compare(x.Key, y.Key);
    }

    private readonly IndexKeyComparer _comparer;
    private readonly IndexEntryComparer _entryComparer;
    private readonly SortedSet<IndexEntry> _entries;
    private readonly List<long> _nullRecordIds = [];
    private readonly Lock _syncLock = new();
    private readonly int _columnIndex;
    private readonly DataType _dataType;
    private bool _isBuilt;
    internal Table Table { get; }

    public string Name { get; }
    public string TableName { get; }
    public string ColumnName { get; }
    public bool IsValid { get; private set; } = true;
    internal int ColumnIndex => _columnIndex;

    public SecondaryIndex(string name, Table table, string columnName, bool lazy = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(columnName);
        Table = table;
        TableSchema schema = table.Schema;

        Name = name;
        TableName = schema.TableName;
        ColumnName = columnName;

        _columnIndex = schema.GetColumnIndex(columnName);
        _dataType = schema.Columns[_columnIndex].DataType;
        _comparer = new IndexKeyComparer(_dataType);
        _entryComparer = new IndexEntryComparer(_comparer);
        _entries = new SortedSet<IndexEntry>(_entryComparer);
        _isBuilt = !lazy;
    }

    private void EnsureBuiltLocked()
    {
        Table.ThrowIfUnavailable();
        if (!_isBuilt && IsValid)
        {
            RebuildLocked(Table);
        }
    }

    public IReadOnlyCollection<long> FindEqual(object? value)
    {
        lock (_syncLock)
        {
            if (!IsValid)
            {
                return [];
            }

            EnsureBuiltLocked();

            return FindEqualIdsLocked(value)?.ToArray() ?? [];
        }
    }

    internal int CountEqual(object? value)
    {
        lock (_syncLock)
        {
            if (!IsValid) return 0;
            EnsureBuiltLocked();
            return FindEqualIdsLocked(value)?.Count ?? 0;
        }
    }

    private List<long>? FindEqualIdsLocked(object? value)
    {
        if (value is null) return _nullRecordIds;
        return _entries.TryGetValue(new IndexEntry(NormalizeValue(value), null), out IndexEntry found)
            ? found.Ids
            : null;
    }

    public IReadOnlyCollection<long> FindRange(object? lowerBound, bool includeLower, object? upperBound, bool includeUpper)
    {
        lock (_syncLock)
        {
            if (!IsValid)
            {
                return [];
            }

            EnsureBuiltLocked();

            if (_entries.Count == 0)
            {
                return [];
            }

            object? normLower = lowerBound != null ? NormalizeValue(lowerBound) : null;
            object? normUpper = upperBound != null ? NormalizeValue(upperBound) : null;

            IndexEntry minEntry = normLower != null ? new IndexEntry(normLower, null) : _entries.Min;
            IndexEntry maxEntry = normUpper != null ? new IndexEntry(normUpper, null) : _entries.Max;

            // Empty interval guard (SortedSet.GetViewBetween throws if min > max)
            int boundCmp = _entryComparer.Compare(minEntry, maxEntry);
            if (boundCmp > 0)
            {
                return [];
            }
            if (boundCmp == 0 && ((normLower != null && !includeLower) || (normUpper != null && !includeUpper)))
            {
                return [];
            }

            // O(log N + K) Red-Black tree range seek via BCL SortedSet.GetViewBetween
            var result = new List<long>();
            foreach (IndexEntry entry in _entries.GetViewBetween(minEntry, maxEntry))
            {
                if (normLower != null && !includeLower && _comparer.Compare(entry.Key, normLower) == 0)
                {
                    continue;
                }

                if (normUpper != null && !includeUpper && _comparer.Compare(entry.Key, normUpper) == 0)
                {
                    break;
                }

                if (entry.Ids != null)
                {
                    result.AddRange(entry.Ids);
                }
            }

            return result;
        }
    }

    public IReadOnlyCollection<long> FindNull()
    {
        lock (_syncLock)
        {
            if (!IsValid)
            {
                return [];
            }

            EnsureBuiltLocked();
            return _nullRecordIds.Count == 0 ? [] : _nullRecordIds.ToArray();
        }
    }

    public IReadOnlyCollection<long> FindNotNull()
    {
        lock (_syncLock)
        {
            if (!IsValid)
            {
                return [];
            }

            EnsureBuiltLocked();

            var result = new List<long>();
            foreach (IndexEntry entry in _entries)
            {
                if (entry.Ids != null)
                {
                    result.AddRange(entry.Ids);
                }
            }
            return result;
        }
    }

    public void OnRecordInserted(Record record)
    {
        lock (_syncLock)
        {
            if (!IsValid || !_isBuilt) return;

            try
            {
                InsertRecordLocked(record);
            }
            catch
            {
                Invalidate();
            }
        }
    }

    private void InsertRecordLocked(Record record)
    {
        object? val = record.Values[_columnIndex];
        if (val is null)
        {
            AddSortedUnique(_nullRecordIds, record.Id);
        }
        else
        {
            object normalized = NormalizeValue(val);
            var lookup = new IndexEntry(normalized, null);
            if (_entries.TryGetValue(lookup, out IndexEntry existing) && existing.Ids != null)
            {
                AddSortedUnique(existing.Ids, record.Id);
            }
            else
            {
                var ids = new List<long>(1) { record.Id };
                _entries.Add(new IndexEntry(normalized, ids));
            }
        }
    }

    public void OnRecordDeleted(Record record)
    {
        lock (_syncLock)
        {
            if (!IsValid || !_isBuilt) return;

            try
            {
                DeleteRecordLocked(record);
            }
            catch
            {
                Invalidate();
            }
        }
    }

    private void DeleteRecordLocked(Record record)
    {
        object? val = record.Values[_columnIndex];
        if (val is null)
        {
            RemoveSorted(_nullRecordIds, record.Id);
        }
        else
        {
            object normalized = NormalizeValue(val);
            var lookup = new IndexEntry(normalized, null);
            if (_entries.TryGetValue(lookup, out IndexEntry existing) && existing.Ids != null)
            {
                RemoveSorted(existing.Ids, record.Id);
                if (existing.Ids.Count == 0)
                {
                    _entries.Remove(lookup);
                }
            }
        }
    }

    public void OnRecordUpdated(Record oldRecord, Record newRecord)
    {
        lock (_syncLock)
        {
            if (!IsValid || !_isBuilt) return;

            try
            {
                object? oldVal = oldRecord.Values[_columnIndex];
                object? newVal = newRecord.Values[_columnIndex];

                if (oldVal is null && newVal is null)
                {
                    return;
                }

                if (oldVal is not null && newVal is not null)
                {
                    object normOld = NormalizeValue(oldVal);
                    object normNew = NormalizeValue(newVal);
                    if (_comparer.Compare(normOld, normNew) == 0)
                    {
                        return;
                    }
                }

                DeleteRecordLocked(oldRecord);
                InsertRecordLocked(newRecord);
            }
            catch
            {
                Invalidate();
            }
        }
    }

    internal void ResetForRebuild()
    {
        lock (_syncLock)
        {
            _entries.Clear();
            _nullRecordIds.Clear();
            IsValid = true;
            _isBuilt = true;
        }
    }

    public void Rebuild(ITable table)
    {
        ArgumentNullException.ThrowIfNull(table);

        lock (_syncLock)
        {
            RebuildLocked(table);
        }
    }

    private void RebuildLocked(ITable table)
    {
        _entries.Clear();
        _nullRecordIds.Clear();
        IsValid = true;
        _isBuilt = true;

        if (table is IColumnSelectiveTable selectiveTable)
        {
            bool[] mask = new bool[table.Schema.Columns.Count];
            mask[_columnIndex] = true;
            foreach (long id in table.GetRecordIds())
            {
                if (selectiveTable.TryGetColumns(id, mask, out Record? record))
                {
                    InsertRecordLocked(record);
                }
            }
        }
        else
        {
            foreach (Record record in table.EnumerateRecords())
            {
                InsertRecordLocked(record);
            }
        }
    }

    public void Invalidate()
    {
        lock (_syncLock)
        {
            IsValid = false;
            _isBuilt = false;
            _entries.Clear();
            _nullRecordIds.Clear();
        }
    }

    private object NormalizeValue(object value) => _dataType switch
    {
        DataType.Integer => value is long ? value : Convert.ToInt64(value),
        DataType.Real => value is double ? value : Convert.ToDouble(value),
        _ => value
    };

    private static void AddSortedUnique(List<long> list, long id)
    {
        int count = list.Count;
        if (count == 0 || id > list[count - 1])
        {
            list.Add(id);
            return;
        }

        int idx = list.BinarySearch(id);
        if (idx < 0)
        {
            list.Insert(~idx, id);
        }
    }

    private static void RemoveSorted(List<long> list, long id)
    {
        int idx = list.BinarySearch(id);
        if (idx >= 0)
        {
            list.RemoveAt(idx);
        }
    }
}
