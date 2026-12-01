namespace Broiler.Data.Core;

using System.Diagnostics.CodeAnalysis;

/// <summary>
/// Defines a single-writer transaction over a key-value store, supporting atomic multi-key mutations.
/// </summary>
public interface IStoreTransaction : IDisposable
{
    /// <summary>
    /// Gets a value indicating whether this transaction is currently active.
    /// </summary>
    bool IsActive { get; }

    /// <summary>
    /// Stores the specified binary value under the given key within this transaction.
    /// </summary>
    /// <param name="key">The key under which to store the value.</param>
    /// <param name="value">The binary value to store.</param>
    void Put(string key, byte[] value);

    /// <summary>
    /// Retrieves a copy of the binary value associated with the specified key within this transaction.
    /// </summary>
    /// <param name="key">The key whose value to retrieve.</param>
    /// <returns>A copy of the stored binary value.</returns>
    byte[] Get(string key);

    /// <summary>
    /// Attempts to retrieve a copy of the binary value associated with the specified key within this transaction.
    /// </summary>
    /// <param name="key">The key whose value to retrieve.</param>
    /// <param name="value">When this method returns true, contains a copy of the stored value; otherwise, null.</param>
    /// <returns>true if the key was found; otherwise, false.</returns>
    bool TryGet(string key, [NotNullWhen(true)] out byte[]? value);

    /// <summary>
    /// Determines whether the store contains an entry with the specified key within this transaction.
    /// </summary>
    /// <param name="key">The key to locate.</param>
    /// <returns>true if the key exists; otherwise, false.</returns>
    bool Contains(string key);

    /// <summary>
    /// Removes the entry with the specified key from the store within this transaction.
    /// </summary>
    /// <param name="key">The key to remove.</param>
    /// <returns>true if the entry was found and removed; false if not found.</returns>
    bool Delete(string key);

    /// <summary>
    /// Atomically commits all staged key-value mutations to the underlying storage engine.
    /// </summary>
    void Commit();

    /// <summary>
    /// Discards all staged key-value mutations.
    /// </summary>
    void Rollback();
}
