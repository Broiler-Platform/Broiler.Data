namespace Broiler.Data.AdoNet;

using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using Broiler.Data.Core;
using Broiler.Data.File;
using Broiler.Data.Indexes;
using Broiler.Data.Memory;
using Broiler.Data.Sql;
using Broiler.Data.Tables;

/// <summary>
/// Represents an open connection to a Broiler.Data database.
/// </summary>
public sealed class BroilerConnection : DbConnection
{
    private string _connectionString = string.Empty;
    private ConnectionState _state = ConnectionState.Closed;

    private IKeyValueStore? _store;
    private TableDatabase? _database;
    private IndexManager? _indexManager;
    private SqlEngine? _sqlEngine;
    private BroilerTransaction? _currentTransaction;
    private bool _ownsStore = true;

    /// <inheritdoc />
    [AllowNull]
    public override string ConnectionString
    {
        get => _connectionString;
        set
        {
            if (_state == ConnectionState.Open)
            {
                throw new InvalidOperationException("Cannot change the connection string while the connection is Open.");
            }
            _connectionString = value ?? string.Empty;
        }
    }

    /// <inheritdoc />
    public override string Database
    {
        get
        {
            var builder = new BroilerConnectionStringBuilder(_connectionString);
            return builder.DataSource;
        }
    }

    /// <inheritdoc />
    public override string DataSource => Database;

    /// <inheritdoc />
    public override string ServerVersion => "0.1.0-preview";

    /// <inheritdoc />
    public override ConnectionState State => _state;

    /// <summary>
    /// Gets the underlying <see cref="TableDatabase"/> for this connection.
    /// </summary>
    public TableDatabase TableDatabase
    {
        get
        {
            ThrowIfNotOpen();
            return _database!;
        }
    }

    /// <summary>
    /// Gets the underlying <see cref="IndexManager"/> for this connection.
    /// </summary>
    public IndexManager IndexManager
    {
        get
        {
            ThrowIfNotOpen();
            return _indexManager!;
        }
    }

    /// <summary>
    /// Gets the underlying <see cref="SqlEngine"/> for this connection.
    /// </summary>
    public SqlEngine SqlEngine
    {
        get
        {
            ThrowIfNotOpen();
            return _sqlEngine!;
        }
    }

    /// <summary>
    /// Gets the currently active transaction on this connection, or null if none.
    /// </summary>
    public BroilerTransaction? CurrentTransaction => _currentTransaction;

    /// <summary>
    /// Initializes a new instance of the <see cref="BroilerConnection"/> class.
    /// </summary>
    public BroilerConnection()
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="BroilerConnection"/> class with a connection string.
    /// </summary>
    /// <param name="connectionString">The connection string defining the database location or in-memory mode.</param>
    public BroilerConnection(string connectionString) => ConnectionString = connectionString;

    /// <summary>
    /// Initializes a new instance of the <see cref="BroilerConnection"/> class backed by an existing <see cref="IKeyValueStore"/>.
    /// </summary>
    /// <param name="store">The existing storage engine.</param>
    public BroilerConnection(IKeyValueStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        _store = store;
        _ownsStore = false;
        _connectionString = "Data Source=:memory:";
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="BroilerConnection"/> class backed by an existing <see cref="TableDatabase"/>.
    /// </summary>
    /// <param name="database">The existing table database.</param>
    /// <param name="indexManager">Optional existing index manager.</param>
    public BroilerConnection(TableDatabase database, IndexManager? indexManager = null)
    {
        ArgumentNullException.ThrowIfNull(database);
        _database = database;
        _indexManager = indexManager;
        _ownsStore = false;
        _connectionString = "Data Source=:memory:";
    }

    /// <inheritdoc />
    public override void Open()
    {
        if (_state == ConnectionState.Open)
        {
            return;
        }

        var builder = new BroilerConnectionStringBuilder(_connectionString);

        if (_database == null)
        {
            if (_store == null)
            {
                if (builder.IsMemory)
                {
                    _store = new MemoryKeyValueStore();
                }
                else
                {
                    _store = new FileKeyValueStore(builder.DataSource, builder.UseJournal, builder.UseLargeJournal);
                }
                _ownsStore = true;
            }

            try
            {
                _database = new TableDatabase(_store!);
                _indexManager = new IndexManager(_database, _store!);
            }
            catch
            {
                _database?.Dispose();
                _database = null;
                if (_ownsStore)
                {
                    _store?.Dispose();
                    _store = null;
                }
                throw;
            }
        }

        if (_indexManager == null && _store != null)
        {
            _indexManager = new IndexManager(_database!, _store);
        }

        _sqlEngine = new SqlEngine(_database, _indexManager);
        _state = ConnectionState.Open;
    }

    /// <inheritdoc />
    public override void Close()
    {
        if (_state == ConnectionState.Closed)
        {
            return;
        }

        if (_currentTransaction != null)
        {
            try
            {
                _currentTransaction.Rollback();
            }
            catch
            {
                // Suppress rollback errors during close
            }
            _currentTransaction = null;
        }

        _sqlEngine?.Dispose();
        _sqlEngine = null;

        if (_ownsStore && _store is IDisposable disposableStore)
        {
            disposableStore.Dispose();
            _store = null;
            _database = null;
            _indexManager = null;
        }

        _state = ConnectionState.Closed;
    }

    /// <summary>
    /// Checkpoints an open journal-backed file database between transactions.
    /// </summary>
    /// <param name="minimumJournalBytes">Minimum existing journal suffix size before a checkpoint is performed.</param>
    /// <param name="maximumTemporaryBytes">Maximum logical length of the temporary checkpoint candidate.</param>
    /// <returns>True if the checkpoint was installed, otherwise false when the journal is below the threshold or empty.</returns>
    public bool Checkpoint(long minimumJournalBytes = 1, long maximumTemporaryBytes = long.MaxValue)
    {
        ThrowIfNotOpen();
        if (_store is not FileKeyValueStore fileStore)
            throw new InvalidOperationException("Checkpoint requires a file-backed connection with journaling enabled.");
        return fileStore.Checkpoint(minimumJournalBytes, maximumTemporaryBytes);
    }

    /// <summary>Sets the committed file size limit for the current open file-backed database.</summary>
    public void SetMaximumFileBytes(long maximumFileBytes)
    {
        ThrowIfNotOpen();
        if (_store is not FileKeyValueStore fileStore)
            throw new InvalidOperationException("A file size limit requires a file-backed connection.");
        fileStore.MaximumFileBytes = maximumFileBytes;
    }

    /// <summary>Exports a verified copy of committed data from the current file-backed database.</summary>
    public void ExportSnapshot(string destinationPath, long maximumBytes = long.MaxValue,
        CancellationToken cancellationToken = default)
    {
        ThrowIfNotOpen();
        if (_store is not FileKeyValueStore fileStore)
            throw new InvalidOperationException("Snapshot export requires a file-backed connection.");
        fileStore.ExportSnapshot(destinationPath, maximumBytes, cancellationToken);
    }

    /// <summary>
    /// Begins a database transaction.
    /// </summary>
    public new BroilerTransaction BeginTransaction() =>
        (BroilerTransaction)BeginDbTransaction(IsolationLevel.ReadCommitted);

    /// <summary>
    /// Begins a database transaction with the specified isolation level.
    /// </summary>
    public new BroilerTransaction BeginTransaction(IsolationLevel isolationLevel) =>
        (BroilerTransaction)BeginDbTransaction(isolationLevel);

    /// <inheritdoc />
    protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel)
    {
        ThrowIfNotOpen();

        if (_currentTransaction != null && _currentTransaction.IsActive)
        {
            throw new InvalidOperationException("A transaction is already active on this connection. Parallel transactions are not supported.");
        }

        ITableTransaction tableTx = _database!.BeginTransaction();
        _sqlEngine!.ActiveTransaction = tableTx;

        var tx = new BroilerTransaction(this, tableTx, isolationLevel);
        _currentTransaction = tx;
        return tx;
    }

    /// <summary>
    /// Creates and returns a <see cref="BroilerCommand"/> associated with the connection.
    /// </summary>
    public new BroilerCommand CreateCommand() => new(string.Empty, this);

    /// <inheritdoc />
    protected override DbCommand CreateDbCommand() => CreateCommand();

    /// <inheritdoc />
    public override void ChangeDatabase(string databaseName) => throw new NotSupportedException("Changing databases dynamically on an open connection is not supported.");

    /// <inheritdoc />
    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            Close();
        }
        base.Dispose(disposing);
    }

    internal void NotifyTransactionCompleted(BroilerTransaction transaction)
    {
        if (ReferenceEquals(_currentTransaction, transaction))
        {
            _currentTransaction = null;
            _sqlEngine?.ActiveTransaction = null;
        }
    }

    private void ThrowIfNotOpen()
    {
        if (_state != ConnectionState.Open)
        {
            throw new InvalidOperationException($"The connection is not open. Current state: {_state}.");
        }
    }
}
