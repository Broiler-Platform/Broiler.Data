namespace Broiler.Data.AdoNet;

using System.Data;
using System.Data.Common;
using Broiler.Data.Tables;

/// <summary>
/// Represents a database transaction to be made against a Broiler.Data database.
/// </summary>
public sealed class BroilerTransaction : DbTransaction
{
    private readonly BroilerConnection _connection;
    private readonly ITableTransaction _tableTransaction;
    private readonly IsolationLevel _isolationLevel;
    private bool _isCompleted;

    /// <summary>
    /// Gets the <see cref="BroilerConnection"/> associated with the transaction.
    /// </summary>
    public new BroilerConnection? Connection => _isCompleted ? null : _connection;

    /// <inheritdoc />
    protected override DbConnection? DbConnection => Connection;

    /// <inheritdoc />
    public override IsolationLevel IsolationLevel => _isolationLevel;

    /// <summary>
    /// Gets the underlying table transaction.
    /// </summary>
    public ITableTransaction TableTransaction => _tableTransaction;

    /// <summary>
    /// Gets a value indicating whether this transaction is currently active.
    /// </summary>
    public bool IsActive => !_isCompleted && _tableTransaction.IsActive;

    internal BroilerTransaction(
        BroilerConnection connection,
        ITableTransaction tableTransaction,
        IsolationLevel isolationLevel = IsolationLevel.ReadCommitted)
    {
        _connection = connection ?? throw new ArgumentNullException(nameof(connection));
        _tableTransaction = tableTransaction ?? throw new ArgumentNullException(nameof(tableTransaction));
        _isolationLevel = isolationLevel;
    }

    /// <inheritdoc />
    public override void Commit()
    {
        ThrowIfCompleted();
        try
        {
            _tableTransaction.Commit();
        }
        finally
        {
            _isCompleted = true;
            _connection.NotifyTransactionCompleted(this);
        }
    }

    /// <inheritdoc />
    public override void Rollback()
    {
        ThrowIfCompleted();
        try
        {
            _tableTransaction.Rollback();
        }
        finally
        {
            _isCompleted = true;
            _connection.NotifyTransactionCompleted(this);
        }
    }

    /// <inheritdoc />
    protected override void Dispose(bool disposing)
    {
        if (disposing && !_isCompleted)
        {
            try
            {
                Rollback();
            }
            catch
            {
                // Suppress rollback errors during dispose
            }
        }
        base.Dispose(disposing);
    }

    private void ThrowIfCompleted()
    {
        if (_isCompleted)
        {
            throw new InvalidOperationException("This BroilerTransaction has already completed; it is no longer usable.");
        }
    }
}
