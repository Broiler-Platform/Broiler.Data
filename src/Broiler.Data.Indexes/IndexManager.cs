namespace Broiler.Data.Indexes;

using System.Diagnostics.CodeAnalysis;
using Broiler.Data.Core;
using Broiler.Data.Tables;

/// <summary>
/// Manages the lifecycle, persistence, and maintenance of secondary indexes.
/// </summary>
public sealed class IndexManager : IDisposable
{
    private const string CatalogKey = "sys.catalog.indexes";
    private readonly TableDatabase _database;
    private readonly IKeyValueStore _store;
    private readonly Dictionary<string, SecondaryIndex> _indexes;
    private readonly Dictionary<string, IReadOnlyList<ISecondaryIndex>> _indexesByTable;
    private readonly Lock _syncLock = new();
    private bool _disposed;

    /// <summary>
    /// Initializes a new instance of the <see cref="IndexManager"/> class.
    /// </summary>
    /// <param name="database">The table database instance.</param>
    /// <param name="store">The underlying key-value storage engine.</param>
    public IndexManager(TableDatabase database, IKeyValueStore store)
    {
        _database = database ?? throw new ArgumentNullException(nameof(database));
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _indexes = new Dictionary<string, SecondaryIndex>(StringComparer.OrdinalIgnoreCase);
        _indexesByTable = new Dictionary<string, IReadOnlyList<ISecondaryIndex>>(StringComparer.OrdinalIgnoreCase);

        LoadCatalogAndRebuild();
    }

    private void LoadCatalogAndRebuild()
    {
        if (!_store.TryGet(CatalogKey, out byte[]? catalogBytes))
        {
            return;
        }

        try
        {
            List<string> indexNames = IndexMetadataSerializer.DeserializeCatalog(catalogBytes);
            foreach (string indexName in indexNames)
            {
                string metaKey = $"sys.index.{indexName}";
                if (_store.TryGet(metaKey, out byte[]? metaBytes))
                {
                    try
                    {
                        var meta = IndexMetadataSerializer.DeserializeIndex(metaBytes);
                        if (_database.TryGetTable(meta.TableName, out ITable? table))
                        {
                            // Register lazily: each index materializes on first query against it,
                            // keeping reopen O(metadata) instead of scanning all records for unused indexes.
                            var index = new SecondaryIndex(meta.IndexName, (Table)table, meta.ColumnName, lazy: true);
                            _indexes[meta.IndexName] = index;

                            index.Table.IndexRecordInserted += index.OnRecordInserted;
                            index.Table.IndexRecordUpdated += index.OnRecordUpdated;
                            index.Table.IndexRecordDeleted += index.OnRecordDeleted;
                        }
                    }
                    catch
                    {
                        // In case of corrupt index metadata, omit corrupt index
                    }
                }
            }

            RefreshTableIndexCache();
        }
        catch
        {
            // In case of corrupt catalog, omit
        }
    }

    private static void RebuildTableIndexesSinglePass(ITable table, List<SecondaryIndex> indexes)
    {
        foreach (SecondaryIndex idx in indexes)
        {
            idx.ResetForRebuild();
        }

        if (table is IColumnSelectiveTable selectiveTable)
        {
            bool[] mask = new bool[table.Schema.Columns.Count];
            foreach (SecondaryIndex idx in indexes)
            {
                mask[idx.ColumnIndex] = true;
            }

            foreach (long id in table.GetRecordIds())
            {
                if (selectiveTable.TryGetColumns(id, mask, out Record? record))
                {
                    for (int i = 0; i < indexes.Count; i++)
                    {
                        indexes[i].OnRecordInserted(record);
                    }
                }
            }
        }
        else
        {
            foreach (Record record in table.EnumerateRecords())
            {
                for (int i = 0; i < indexes.Count; i++)
                {
                    indexes[i].OnRecordInserted(record);
                }
            }
        }
    }

    private void RefreshTableIndexCache()
    {
        _indexesByTable.Clear();
        var grouped = new Dictionary<string, List<ISecondaryIndex>>(StringComparer.OrdinalIgnoreCase);
        foreach (SecondaryIndex idx in _indexes.Values)
        {
            if (!grouped.TryGetValue(idx.TableName, out List<ISecondaryIndex>? list))
            {
                list = [];
                grouped[idx.TableName] = list;
            }
            list.Add(idx);
        }

        foreach (var (tableName, list) in grouped)
        {
            _indexesByTable[tableName] = list.AsReadOnly();
        }
    }

    /// <summary>
    /// Creates a new secondary index on the specified table column and populates it.
    /// </summary>
    /// <param name="indexName">The unique name for the index.</param>
    /// <param name="tableName">The name of the target table.</param>
    /// <param name="columnName">The name of the column to index.</param>
    /// <returns>The created index instance.</returns>
    public ISecondaryIndex CreateIndex(string indexName, string tableName, string columnName)
    {
        ThrowIfDisposed();
        ArgumentException.ThrowIfNullOrWhiteSpace(indexName);
        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);
        ArgumentException.ThrowIfNullOrWhiteSpace(columnName);

        lock (_syncLock)
        {
            ThrowIfDisposed();
            if (_indexes.ContainsKey(indexName))
            {
                throw new InvalidOperationException($"Index '{indexName}' already exists.");
            }

            Table table = _database.GetTableInternal(tableName);
            using IStoreTransaction transaction = BeginMetadataTransaction();

            var index = new SecondaryIndex(indexName, table, columnName);
            index.Rebuild(table);

            var meta = new IndexMetadata(indexName, tableName, columnName);
            transaction.Put($"sys.index.{indexName}", IndexMetadataSerializer.SerializeIndex(meta));
            transaction.Put(CatalogKey, IndexMetadataSerializer.SerializeCatalog(_indexes.Keys.Append(indexName)));
            _indexes.EnsureCapacity(_indexes.Count + 1);
            transaction.Commit();

            index.Table.IndexRecordInserted += index.OnRecordInserted;
            index.Table.IndexRecordUpdated += index.OnRecordUpdated;
            index.Table.IndexRecordDeleted += index.OnRecordDeleted;

            _indexes.Add(indexName, index);
            RefreshTableIndexCache();

            return index;
        }
    }

    /// <summary>
    /// Retrieves an existing index by name.
    /// </summary>
    public ISecondaryIndex GetIndex(string indexName)
    {
        ThrowIfDisposed();
        ArgumentException.ThrowIfNullOrWhiteSpace(indexName);

        lock (_syncLock)
        {
            ThrowIfDisposed();
            if (_indexes.TryGetValue(indexName, out SecondaryIndex? idx))
            {
                return idx;
            }
        }

        throw new KeyNotFoundException($"Index '{indexName}' was not found.");
    }

    /// <summary>
    /// Attempts to retrieve an existing index by name.
    /// </summary>
    public bool TryGetIndex(string indexName, [NotNullWhen(true)] out ISecondaryIndex? index)
    {
        ThrowIfDisposed();
        ArgumentException.ThrowIfNullOrWhiteSpace(indexName);

        lock (_syncLock)
        {
            ThrowIfDisposed();
            if (_indexes.TryGetValue(indexName, out SecondaryIndex? idx))
            {
                index = idx;
                return true;
            }
        }

        index = null;
        return false;
    }

    /// <summary>
    /// Removes an existing index and cleans up its metadata.
    /// </summary>
    public bool DropIndex(string indexName)
    {
        ThrowIfDisposed();
        ArgumentException.ThrowIfNullOrWhiteSpace(indexName);

        lock (_syncLock)
        {
            ThrowIfDisposed();
            if (!_indexes.TryGetValue(indexName, out SecondaryIndex? idx))
            {
                return false;
            }

            using IStoreTransaction transaction = BeginMetadataTransaction();
            transaction.Delete($"sys.index.{idx.Name}");
            transaction.Put(CatalogKey, IndexMetadataSerializer.SerializeCatalog(
                _indexes.Keys.Where(name => !StringComparer.OrdinalIgnoreCase.Equals(name, idx.Name))));
            transaction.Commit();

            _indexes.Remove(idx.Name);
            idx.Table.IndexRecordInserted -= idx.OnRecordInserted;
            idx.Table.IndexRecordUpdated -= idx.OnRecordUpdated;
            idx.Table.IndexRecordDeleted -= idx.OnRecordDeleted;

            idx.Invalidate();
            RefreshTableIndexCache();

            return true;
        }
    }

    /// <summary>
    /// Gets all secondary indexes registered for the specified table.
    /// </summary>
    public IReadOnlyList<ISecondaryIndex> GetIndexesForTable(string tableName)
    {
        ThrowIfDisposed();
        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);

        lock (_syncLock)
        {
            ThrowIfDisposed();
            return _indexesByTable.TryGetValue(tableName, out IReadOnlyList<ISecondaryIndex>? list)
                ? list
                : Array.Empty<ISecondaryIndex>();
        }
    }

    internal IReadOnlyList<ISecondaryIndex> GetIndexesForTable(Table table)
    {
        IReadOnlyList<ISecondaryIndex> indexes = GetIndexesForTable(table.Name);
        foreach (SecondaryIndex index in indexes)
        {
            if (!ReferenceEquals(index.Table, table)) return [];
        }

        return indexes;
    }

    /// <summary>
    /// Gets the names of all registered secondary indexes.
    /// </summary>
    public IReadOnlyList<string> GetIndexNames()
    {
        ThrowIfDisposed();
        lock (_syncLock)
        {
            ThrowIfDisposed();
            return [.. _indexes.Keys];
        }
    }

    /// <summary>
    /// Rebuilds all indexes across all tables.
    /// </summary>
    public void RebuildAllIndexes()
    {
        ThrowIfDisposed();
        lock (_syncLock)
        {
            ThrowIfDisposed();
            var grouped = new Dictionary<string, (ITable Table, List<SecondaryIndex> Indexes)>(StringComparer.OrdinalIgnoreCase);
            foreach (SecondaryIndex idx in _indexes.Values)
            {
                if (_database.TryGetTable(idx.TableName, out ITable? table))
                {
                    if (!grouped.TryGetValue(table.Name, out var group))
                    {
                        group = (table, new List<SecondaryIndex>());
                        grouped[table.Name] = group;
                    }
                    group.Indexes.Add(idx);
                }
            }

            foreach (var (_, (table, indexes)) in grouped)
            {
                RebuildTableIndexesSinglePass(table, indexes);
            }
        }
    }

    private IStoreTransaction BeginMetadataTransaction()
    {
        if (_database.IsTransactionActive)
        {
            throw new InvalidOperationException("Cannot perform schema modifications while a database transaction is active.");
        }
        return TableDatabase.BeginStoreTransaction(_store);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        lock (_syncLock)
        {
            if (_disposed) return;
            _disposed = true;

            foreach (SecondaryIndex idx in _indexes.Values)
            {
                idx.Table.IndexRecordInserted -= idx.OnRecordInserted;
                idx.Table.IndexRecordUpdated -= idx.OnRecordUpdated;
                idx.Table.IndexRecordDeleted -= idx.OnRecordDeleted;
            }

            _indexes.Clear();
        }
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);
}
