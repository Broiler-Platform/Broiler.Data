namespace Broiler.Data.AdoNet;

using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using Broiler.Data.Sql;

/// <summary>
/// Represents a SQL statement to execute against a Broiler.Data database.
/// </summary>
public sealed class BroilerCommand : DbCommand
{
    private string _commandText = string.Empty;
    private IReadOnlyList<SqlStatement>? _cachedStatements;
    private int _commandTimeout = 30;
    private CommandType _commandType = CommandType.Text;
    private BroilerConnection? _connection;
    private BroilerTransaction? _transaction;
    private readonly BroilerParameterCollection _parameters = [];
    private bool _designTimeVisible = true;
    private UpdateRowSource _updatedRowSource = UpdateRowSource.Both;

    /// <inheritdoc />
    [AllowNull]
    public override string CommandText
    {
        get => _commandText;
        set
        {
            string normalized = value ?? string.Empty;
            if (!string.Equals(_commandText, normalized, StringComparison.Ordinal))
            {
                _commandText = normalized;
                _cachedStatements = null;
            }
        }
    }

    /// <inheritdoc />
    public override int CommandTimeout
    {
        get => _commandTimeout;
        set => _commandTimeout = value;
    }

    /// <inheritdoc />
    public override CommandType CommandType
    {
        get => _commandType;
        set
        {
            if (value != CommandType.Text)
            {
                throw new NotSupportedException($"Only CommandType.Text is supported by Broiler.Data; received {value}.");
            }
            _commandType = value;
        }
    }

    /// <summary>
    /// Gets or sets the <see cref="BroilerConnection"/> used by this instance of the <see cref="BroilerCommand"/>.
    /// </summary>
    public new BroilerConnection? Connection
    {
        get => _connection;
        set => _connection = value;
    }

    /// <inheritdoc />
    protected override DbConnection? DbConnection
    {
        get => Connection;
        set => Connection = value as BroilerConnection;
    }

    /// <summary>
    /// Gets or sets the <see cref="BroilerTransaction"/> within which the <see cref="BroilerCommand"/> executes.
    /// </summary>
    public new BroilerTransaction? Transaction
    {
        get => _transaction;
        set => _transaction = value;
    }

    /// <inheritdoc />
    protected override DbTransaction? DbTransaction
    {
        get => Transaction;
        set => Transaction = value as BroilerTransaction;
    }

    /// <summary>
    /// Gets the collection of <see cref="BroilerParameter"/> objects.
    /// </summary>
    public new BroilerParameterCollection Parameters => _parameters;

    /// <inheritdoc />
    protected override DbParameterCollection DbParameterCollection => Parameters;

    /// <inheritdoc />
    public override bool DesignTimeVisible
    {
        get => _designTimeVisible;
        set => _designTimeVisible = value;
    }

    /// <inheritdoc />
    public override UpdateRowSource UpdatedRowSource
    {
        get => _updatedRowSource;
        set => _updatedRowSource = value;
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="BroilerCommand"/> class.
    /// </summary>
    public BroilerCommand()
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="BroilerCommand"/> class with command text.
    /// </summary>
    public BroilerCommand(string commandText)
    {
        CommandText = commandText;
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="BroilerCommand"/> class with command text and connection.
    /// </summary>
    public BroilerCommand(string commandText, BroilerConnection connection)
    {
        CommandText = commandText;
        Connection = connection;
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="BroilerCommand"/> class with command text, connection, and transaction.
    /// </summary>
    public BroilerCommand(string commandText, BroilerConnection connection, BroilerTransaction transaction)
    {
        CommandText = commandText;
        Connection = connection;
        Transaction = transaction;
    }

    /// <inheritdoc />
    public override void Cancel()
    {
        // No-op for synchronous in-process execution
    }

    /// <summary>
    /// Creates a new instance of a <see cref="BroilerParameter"/> object.
    /// </summary>
    public new BroilerParameter CreateParameter() => new();

    /// <inheritdoc />
    protected override DbParameter CreateDbParameter() => CreateParameter();

    /// <inheritdoc />
    public override void Prepare()
    {
        ValidateConnection();
        _cachedStatements = ParseStatements();
    }

    /// <inheritdoc />
    public override int ExecuteNonQuery()
    {
        ValidateExecutionState();
        IReadOnlyList<SqlStatement> statements = GetOrParseStatements();
        IReadOnlyDictionary<string, object?>? parameters = _parameters.AsReadOnlyView();

        if (statements.Count == 1)
        {
            return _connection!.SqlEngine.Execute(statements[0], parameters).RowsAffected;
        }

        IReadOnlyList<SqlResult> results = _connection!.SqlEngine.ExecuteStatements(statements, parameters);
        int totalRows = 0;
        for (int i = 0; i < results.Count; i++)
        {
            totalRows += results[i].RowsAffected;
        }
        return totalRows;
    }

    /// <inheritdoc />
    public override object? ExecuteScalar()
    {
        ValidateExecutionState();
        IReadOnlyList<SqlStatement> statements = GetOrParseStatements();
        IReadOnlyDictionary<string, object?>? parameters = _parameters.AsReadOnlyView();

        if (statements.Count == 1)
        {
            SqlResult single = _connection!.SqlEngine.Execute(statements[0], parameters);
            if (single.Records.Count > 0 && single.Records[0].Values.Length > 0)
            {
                return single.Records[0].Values[0] ?? DBNull.Value;
            }
            return null;
        }

        IReadOnlyList<SqlResult> results = _connection!.SqlEngine.ExecuteStatements(statements, parameters);

        for (int i = 0; i < results.Count; i++)
        {
            SqlResult result = results[i];
            if (result.Records.Count > 0 && result.Records[0].Values.Length > 0)
            {
                object? val = result.Records[0].Values[0];
                return val ?? DBNull.Value;
            }
        }

        return null;
    }

    /// <summary>
    /// Executes the <see cref="CommandText"/> against the <see cref="Connection"/> and returns a <see cref="BroilerDataReader"/>.
    /// </summary>
    public new BroilerDataReader ExecuteReader(CommandBehavior behavior = CommandBehavior.Default)
    {
        ValidateExecutionState();
        IReadOnlyList<SqlStatement> statements = GetOrParseStatements();
        IReadOnlyDictionary<string, object?>? parameters = _parameters.AsReadOnlyView();

        if (statements.Count == 1)
        {
            return new BroilerDataReader(_connection!.SqlEngine.Execute(statements[0], parameters));
        }

        IReadOnlyList<SqlResult> results = _connection!.SqlEngine.ExecuteStatements(statements, parameters);
        return new BroilerDataReader(results);
    }

    /// <inheritdoc />
    protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior) =>
        ExecuteReader(behavior);

    private IReadOnlyList<SqlStatement> GetOrParseStatements()
    {
        if (_cachedStatements != null)
        {
            return _cachedStatements;
        }

        _cachedStatements = ParseStatements();
        return _cachedStatements;
    }

    private IReadOnlyList<SqlStatement> ParseStatements()
    {
        var parser = new SqlParser(_commandText);
        return parser.ParseStatements();
    }

    private void ValidateConnection()
    {
        if (_connection == null)
        {
            throw new InvalidOperationException("Connection property has not been initialized.");
        }

        if (_connection.State != ConnectionState.Open)
        {
            throw new InvalidOperationException($"Connection must be Open to execute. Current state: {_connection.State}.");
        }
    }

    private void ValidateExecutionState()
    {
        ValidateConnection();

        if (string.IsNullOrWhiteSpace(CommandText))
        {
            throw new InvalidOperationException("CommandText property cannot be null or empty.");
        }

        if (_connection!.CurrentTransaction != null)
        {
            if (_transaction == null)
            {
                throw new InvalidOperationException(
                    "Execute requires the Command object to have a Transaction object when the Connection assigned to the command is in a pending local transaction.");
            }

            if (_transaction != _connection.CurrentTransaction)
            {
                throw new InvalidOperationException(
                    "The transaction associated with this command is not the connection's active transaction.");
            }
        }

        if (_transaction != null && !_transaction.IsActive)
        {
            throw new InvalidOperationException("The transaction associated with this command is no longer active.");
        }
    }
}
