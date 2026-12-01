namespace Broiler.Data.Core;

using System.Diagnostics.CodeAnalysis;

/// <summary>
/// Defines a minimal, deterministic key-value storage engine contract.
/// </summary>
public interface IKeyValueStore : IDisposable
{
    /// <summary>
    /// Stores the specified binary value under the given key.
    /// If the key already exists, its value is overwritten.
    /// </summary>
    /// <param name="key">The key under which to store the value. Cannot be null.</param>
    /// <param name="value">The binary value to store. Cannot be null.</param>
    /// <exception cref="ArgumentNullException">Thrown if <paramref name="key"/> or <paramref name="value"/> is null.</exception>
    /// <exception cref="ObjectDisposedException">Thrown if the store has been disposed.</exception>
    void Put(string key, byte[] value);

    /// <summary>
    /// Retrieves a copy of the binary value associated with the specified key.
    /// </summary>
    /// <param name="key">The key whose value to retrieve. Cannot be null.</param>
    /// <returns>A defensive copy of the stored binary value.</returns>
    /// <exception cref="ArgumentNullException">Thrown if <paramref name="key"/> is null.</exception>
    /// <exception cref="KeyNotFoundException">Thrown if the key is not present in the store.</exception>
    /// <exception cref="ObjectDisposedException">Thrown if the store has been disposed.</exception>
    byte[] Get(string key);

    /// <summary>
    /// Attempts to retrieve a copy of the binary value associated with the specified key.
    /// </summary>
    /// <param name="key">The key whose value to retrieve. Cannot be null.</param>
    /// <param name="value">When this method returns true, contains a copy of the stored value; otherwise, null.</param>
    /// <returns>true if the key was found; otherwise, false.</returns>
    /// <exception cref="ArgumentNullException">Thrown if <paramref name="key"/> is null.</exception>
    /// <exception cref="ObjectDisposedException">Thrown if the store has been disposed.</exception>
    bool TryGet(string key, [NotNullWhen(true)] out byte[]? value);

    /// <summary>
    /// Determines whether the store contains an entry with the specified key.
    /// </summary>
    /// <param name="key">The key to locate. Cannot be null.</param>
    /// <returns>true if the store contains an entry with the key; otherwise, false.</returns>
    /// <exception cref="ArgumentNullException">Thrown if <paramref name="key"/> is null.</exception>
    /// <exception cref="ObjectDisposedException">Thrown if the store has been disposed.</exception>
    bool Contains(string key);

    /// <summary>
    /// Removes the entry with the specified key from the store.
    /// </summary>
    /// <param name="key">The key to remove. Cannot be null.</param>
    /// <returns>true if the entry was found and removed; false if the key was not found.</returns>
    /// <exception cref="ArgumentNullException">Thrown if <paramref name="key"/> is null.</exception>
    /// <exception cref="ObjectDisposedException">Thrown if the store has been disposed.</exception>
    bool Delete(string key);

    /// <summary>
    /// Gets the number of key-value pairs currently contained in the store.
    /// </summary>
    /// <exception cref="ObjectDisposedException">Thrown if the store has been disposed.</exception>
    int Count { get; }
}
