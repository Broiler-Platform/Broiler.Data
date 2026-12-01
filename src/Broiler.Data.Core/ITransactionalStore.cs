namespace Broiler.Data.Core;

/// <summary>
/// Defines a key-value store that supports single-writer atomic transactions.
/// </summary>
public interface ITransactionalStore : IKeyValueStore
{
    /// <summary>
    /// Gets a value indicating whether a transaction is currently active on this store.
    /// </summary>
    bool IsTransactionActive { get; }

    /// <summary>
    /// Begins a new single-writer transaction.
    /// </summary>
    /// <returns>An active <see cref="IStoreTransaction"/> instance.</returns>
    /// <exception cref="InvalidOperationException">Thrown if a transaction is already active.</exception>
    IStoreTransaction BeginTransaction();
}
