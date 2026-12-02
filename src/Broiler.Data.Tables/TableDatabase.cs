namespace Broiler.Data.Tables;

using System.Diagnostics.CodeAnalysis;
using Broiler.Data.Core;

/// <summary>
/// Manages named tables and system catalog metadata on top of an <see cref="IKeyValueStore"/>,
/// providing single-writer transaction coordination.
/// </summary>
public sealed class TableDatabase : IDisposable
{
    private const string CatalogKey = "sys.catalog.tables";
    private readonly IKeyValueStore _store;
    private readonly Dictionary<string, Table> _tables;
    private readonly Lock _syncLock = new();
    private TableTransaction? _activeTransaction;
    private bool _disposed;

    /// <summary>
    /// Gets a value indicating whether a single-writer transaction is currently active on this database.
    /// </summary>
    public bool IsTransactionActive
    {
        get
        {
            lock (_syncLock)
            {
                return _activeTransaction != null;
            }
        }
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="TableDatabase"/> class over the specified storage engine.
    /// </summary>
    /// <param name="store">The underlying key-value store. Cannot be null.</param>
    public TableDatabase(IKeyValueStore store)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _tables = new Dictionary<string, Table>(StringComparer.OrdinalIgnoreCase);

        LoadCatalog();
    }

    private void LoadCatalog()
    {
        if (_store.TryGet(CatalogKey, out byte[]? catalogBytes))
        {
            List<string> tableNames = TableMetadataSerializer.DeserializeCatalog(catalogBytes);
            foreach (string tableName in tableNames)
            {
                string schemaKey = Table.SchemaKey(tableName);
                if (_store.TryGet(schemaKey, out byte[]? schemaBytes))
                {
                    var (schema, nextRecordId, recordIds) = TableMetadataSerializer.DeserializeSchema(tableName, schemaBytes);
                    var table = new Table(this, _store, schema, nextRecordId, recordIds);
                    _tables[tableName] = table;
                }
            }
        }
    }

    /// <summary>
    /// Begins a new single-writer transaction across all tables in this database.
    /// </summary>
    /// <returns>An active <see cref="ITableTransaction"/> instance.</returns>
    /// <exception cref="InvalidOperationException">Thrown if a transaction is already active.</exception>
    public ITableTransaction BeginTransaction()
    {
        ThrowIfDisposed();
        lock (_syncLock)
        {
            ThrowIfDisposed();
            if (_activeTransaction != null)
            {
                throw new InvalidOperationException("A transaction is already active. Only a single writer transaction is permitted.");
            }

            IStoreTransaction storeTx = BeginStoreTransaction(_store);
            var tx = new TableTransaction(this, storeTx);
            _activeTransaction = tx;
            return tx;
        }
    }

    internal static IStoreTransaction BeginStoreTransaction(IKeyValueStore store)
    {
        return store is ITransactionalStore transactional
            ? transactional.BeginTransaction()
            : new StagedStoreTransaction(
                store,
                onCommit: (puts, deletes) =>
                {
                    foreach (var (key, value) in puts) store.Put(key, value);
                    foreach (string key in deletes) store.Delete(key);
                },
                onRollback: () => { });
    }

    internal ITableTransaction BeginTableMutation(Table table)
    {
        lock (_syncLock)
        {
            ThrowIfDisposed();
            if (!_tables.TryGetValue(table.Name, out Table? current) || !ReferenceEquals(current, table))
            {
                throw new InvalidOperationException("The table is no longer part of this database.");
            }
            return BeginTransaction();
        }
    }

    internal void OnTransactionCompleted(TableTransaction tx)
    {
        lock (_syncLock)
        {
            if (ReferenceEquals(_activeTransaction, tx))
            {
                _activeTransaction = null;
            }
        }
    }

    /// <summary>
    /// Creates a new table with the specified schema.
    /// </summary>
    /// <param name="schema">The schema definition for the new table.</param>
    /// <returns>The created table instance.</returns>
    /// <exception cref="ArgumentNullException">Thrown if <paramref name="schema"/> is null.</exception>
    /// <exception cref="InvalidOperationException">Thrown if a transaction is active or if a table with the same name already exists.</exception>
    public ITable CreateTable(TableSchema schema)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(schema);

        lock (_syncLock)
        {
            ThrowIfDisposed();
            if (IsTransactionActive)
            {
                throw new InvalidOperationException("Cannot perform schema modifications while a database transaction is active.");
            }

            if (_tables.ContainsKey(schema.TableName))
            {
                throw new InvalidOperationException($"Table '{schema.TableName}' already exists.");
            }

            var table = new Table(this, _store, schema, nextRecordId: 1L, recordIds: []);
            using IStoreTransaction transaction = BeginStoreTransaction(_store);
            table.StageCreation(transaction);
            transaction.Put(CatalogKey, TableMetadataSerializer.SerializeCatalog(_tables.Keys.Append(schema.TableName)));
            _tables.EnsureCapacity(_tables.Count + 1);
            transaction.Commit();
            _tables.Add(schema.TableName, table);

            return table;
        }
    }

    /// <summary>
    /// Retrieves an existing table by name.
    /// </summary>
    /// <param name="tableName">The name of the table to retrieve.</param>
    /// <returns>The table instance.</returns>
    /// <exception cref="KeyNotFoundException">Thrown if the table does not exist.</exception>
    public ITable GetTable(string tableName)
    {
        ThrowIfDisposed();
        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);

        lock (_syncLock)
        {
            ThrowIfDisposed();
            if (_tables.TryGetValue(tableName, out Table? table))
            {
                return table;
            }
        }

        throw new KeyNotFoundException($"Table '{tableName}' was not found.");
    }

    internal Table GetTableInternal(string tableName)
    {
        ThrowIfDisposed();
        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);

        lock (_syncLock)
        {
            ThrowIfDisposed();
            if (_tables.TryGetValue(tableName, out Table? table))
            {
                return table;
            }
        }

        throw new KeyNotFoundException($"Table '{tableName}' was not found.");
    }

    /// <summary>
    /// Attempts to retrieve an existing table by name.
    /// </summary>
    /// <param name="tableName">The name of the table to retrieve.</param>
    /// <param name="table">When this method returns true, contains the table; otherwise, null.</param>
    /// <returns>true if the table was found; otherwise, false.</returns>
    public bool TryGetTable(string tableName, [NotNullWhen(true)] out ITable? table)
    {
        ThrowIfDisposed();
        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);

        lock (_syncLock)
        {
            ThrowIfDisposed();
            if (_tables.TryGetValue(tableName, out Table? t))
            {
                table = t;
                return true;
            }
        }

        table = null;
        return false;
    }

    /// <summary>
    /// Determines whether a table with the specified name exists.
    /// </summary>
    /// <param name="tableName">The table name.</param>
    /// <returns>true if the table exists; otherwise, false.</returns>
    public bool TableExists(string tableName)
    {
        ThrowIfDisposed();
        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);

        lock (_syncLock)
        {
            ThrowIfDisposed();
            return _tables.ContainsKey(tableName);
        }
    }

    /// <summary>
    /// Drops the specified table, deleting all its records and metadata.
    /// </summary>
    /// <param name="tableName">The table name to drop.</param>
    /// <returns>true if the table was found and dropped; otherwise, false.</returns>
    public bool DropTable(string tableName)
    {
        ThrowIfDisposed();
        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);

        lock (_syncLock)
        {
            ThrowIfDisposed();
            if (IsTransactionActive)
            {
                throw new InvalidOperationException("Cannot perform schema modifications while a database transaction is active.");
            }

            if (!_tables.TryGetValue(tableName, out Table? table))
            {
                return false;
            }

            using IStoreTransaction transaction = BeginStoreTransaction(_store);
            transaction.Put(CatalogKey, TableMetadataSerializer.SerializeCatalog(
                _tables.Keys.Where(name => !StringComparer.OrdinalIgnoreCase.Equals(name, tableName))));
            table.StageDeletion(transaction);
            transaction.Commit();
            _tables.Remove(tableName);
            table.ClearRecords();

            return true;
        }
    }

    /// <summary>
    /// Gets the names of all tables currently registered in the database.
    /// </summary>
    /// <returns>An ordered list of table names.</returns>
    public IReadOnlyList<string> GetTableNames()
    {
        ThrowIfDisposed();
        lock (_syncLock)
        {
            ThrowIfDisposed();
            return [.. _tables.Keys];
        }
    }

    /// <summary>
    /// Enumerates all tables in the database.
    /// </summary>
    /// <returns>An enumerable sequence of table instances.</returns>
    public IEnumerable<ITable> EnumerateTables()
    {
        ThrowIfDisposed();
        List<ITable> tables;
        lock (_syncLock)
        {
            ThrowIfDisposed();
            tables = [.. _tables.Values];
        }

        return tables;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        TableTransaction? transaction;
        lock (_syncLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            transaction = _activeTransaction;
            _activeTransaction = null;
            _tables.Clear();
        }
        transaction?.Rollback();
    }

    internal void ThrowIfStoreUnavailable()
    {
        if (_store is IStoreAvailability availability)
        {
            availability.ThrowIfUnavailable();
        }
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ThrowIfStoreUnavailable();
    }
}
