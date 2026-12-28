namespace Broiler.Data.Memory;

using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using Broiler.Data.Core;

/// <summary>
/// A fully managed, thread-safe, in-memory implementation of <see cref="ITransactionalStore"/>.
/// </summary>
public sealed class MemoryKeyValueStore : ITransactionalStore, IImmutablePayloadStore, IDerivedTableMembershipStore
{
    private readonly ConcurrentDictionary<string, byte[]> _entries;
    private readonly Lock _txLock = new();
    private StagedStoreTransaction? _activeTransaction;
    private bool _disposed;

    /// <summary>
    /// Initializes a new instance of the <see cref="MemoryKeyValueStore"/> class with ordinal key comparison.
    /// </summary>
    public MemoryKeyValueStore() => _entries = new ConcurrentDictionary<string, byte[]>(StringComparer.Ordinal);

    /// <inheritdoc />
    public bool IsTransactionActive
    {
        get
        {
            lock (_txLock)
            {
                return _activeTransaction != null && _activeTransaction.IsActive;
            }
        }
    }

    /// <inheritdoc />
    public IStoreTransaction BeginTransaction()
    {
        ThrowIfDisposed();
        lock (_txLock)
        {
            ThrowIfDisposed();
            if (_activeTransaction != null && _activeTransaction.IsActive)
            {
                throw new InvalidOperationException("A transaction is already active. Only a single writer transaction is permitted.");
            }

            var tx = new StagedStoreTransaction(
                this,
                onCommit: (puts, deletes) =>
                {
                    lock (_txLock)
                    {
                        foreach (var (k, v) in puts)
                        {
                            _entries[k] = v;
                        }
                        foreach (string k in deletes)
                        {
                            _entries.TryRemove(k, out _);
                        }
                        _activeTransaction = null;
                    }
                },
                onRollback: () =>
                {
                    lock (_txLock)
                    {
                        _activeTransaction = null;
                    }
                });

            _activeTransaction = tx;
            return tx;
        }
    }

    /// <inheritdoc />
    public void Put(string key, byte[] value)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(value);

        lock (_txLock)
        {
            ThrowIfDisposed();
            if (_activeTransaction != null && _activeTransaction.IsActive)
            {
                throw new InvalidOperationException("Cannot perform direct store operation while a transaction is active.");
            }

            // Defensive copy on write: callers cannot mutate internal storage.
            byte[] copy = value.Length == 0 ? [] : (byte[])value.Clone();
            _entries[key] = copy;
        }
    }

    /// <inheritdoc />
    public byte[] Get(string key)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(key);

        if (_entries.TryGetValue(key, out byte[]? stored))
        {
            // Defensive copy on read: callers cannot mutate internal storage.
            return stored.Length == 0 ? [] : (byte[])stored.Clone();
        }

        throw new KeyNotFoundException($"Key '{key}' was not found in the store.");
    }

    /// <inheritdoc />
    public bool TryGet(string key, [NotNullWhen(true)] out byte[]? value)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(key);

        if (_entries.TryGetValue(key, out byte[]? stored))
        {
            value = stored.Length == 0 ? [] : (byte[])stored.Clone();
            return true;
        }

        value = null;
        return false;
    }

    /// <inheritdoc />
    public bool TryRead<TState, TResult>(
        string key,
        TState state,
        SpanReader<TState, TResult> reader,
        [MaybeNullWhen(false)] out TResult result)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(reader);

        if (_entries.TryGetValue(key, out byte[]? stored))
        {
            result = reader(stored, state);
            return true;
        }

        result = default;
        return false;
    }

    /// <inheritdoc />
    public bool TryGetImmutablePayload(string key, [NotNullWhen(true)] out byte[]? payload)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(key);

        return _entries.TryGetValue(key, out payload);
    }

    /// <inheritdoc />
    public bool Contains(string key)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(key);

        return _entries.ContainsKey(key);
    }

    /// <inheritdoc />
    public bool Delete(string key)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(key);

        lock (_txLock)
        {
            ThrowIfDisposed();
            if (_activeTransaction != null && _activeTransaction.IsActive)
            {
                throw new InvalidOperationException("Cannot perform direct store operation while a transaction is active.");
            }

            return _entries.TryRemove(key, out _);
        }
    }

    /// <inheritdoc />
    public int Count
    {
        get
        {
            ThrowIfDisposed();
            return _entries.Count;
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        lock (_txLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            if (_activeTransaction != null && _activeTransaction.IsActive)
            {
                _activeTransaction.Rollback();
            }
            _activeTransaction = null;
            _entries.Clear();
        }
    }

    bool IDerivedTableMembershipStore.SupportsDerivedTableMembership => true;

    IReadOnlyList<string> IDerivedTableMembershipStore.GetCommittedKeys(string prefix)
    {
        ThrowIfDisposed();
        return _entries.Keys.Where(key => key.StartsWith(prefix, StringComparison.Ordinal)).ToArray();
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);
}
