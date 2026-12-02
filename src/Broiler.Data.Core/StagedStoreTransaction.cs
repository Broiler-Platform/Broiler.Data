namespace Broiler.Data.Core;

using System.Diagnostics.CodeAnalysis;

/// <summary>
/// A reusable, thread-safe implementation of <see cref="IStoreTransaction"/> providing
/// memory-staged mutations and read-your-own-writes semantics.
/// </summary>
/// <remarks>
/// Initializes a new instance of the <see cref="StagedStoreTransaction"/> class.
/// </remarks>
/// <param name="store">The underlying store for reading non-staged entries.</param>
/// <param name="onCommit">Callback invoked with staged mutations when the transaction commits.</param>
/// <param name="onRollback">Callback invoked when the transaction rolls back.</param>
public sealed class StagedStoreTransaction(
    IKeyValueStore store,
    Action<IReadOnlyDictionary<string, byte[]>, IReadOnlySet<string>> onCommit,
    Action onRollback) : IStoreTransaction
{
    private readonly IKeyValueStore _store = store ?? throw new ArgumentNullException(nameof(store));
    private readonly Action<IReadOnlyDictionary<string, byte[]>, IReadOnlySet<string>> _onCommit = onCommit ?? throw new ArgumentNullException(nameof(onCommit));
    private readonly Action _onRollback = onRollback ?? throw new ArgumentNullException(nameof(onRollback));
    private readonly Dictionary<string, byte[]> _stagedPuts = new(StringComparer.Ordinal);
    private readonly HashSet<string> _stagedDeletes = new(StringComparer.Ordinal);
    private readonly object _syncLock = new();
    private bool _completed;
    private bool _disposed;

    /// <inheritdoc />
    public bool IsActive
    {
        get
        {
            lock (_syncLock)
            {
                return !_completed && !_disposed;
            }
        }
    }

    /// <inheritdoc />
    public void Put(string key, byte[] value)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(value);

        PutOwned(key, value.Length == 0 ? [] : (byte[])value.Clone());
    }

    // The caller transfers a freshly allocated buffer and must never mutate it after this call.
    internal void PutOwned(string key, byte[] value)
    {
        lock (_syncLock)
        {
            ThrowIfNotActive();
            _stagedPuts[key] = value;
            _stagedDeletes.Remove(key);
        }
    }

    /// <inheritdoc />
    public bool Delete(string key)
    {
        ArgumentNullException.ThrowIfNull(key);

        lock (_syncLock)
        {
            ThrowIfNotActive();
            bool wasStaged = _stagedPuts.Remove(key);
            bool existedInStore = !_stagedDeletes.Contains(key) && _store.Contains(key);

            if (wasStaged || existedInStore)
            {
                _stagedDeletes.Add(key);
                return true;
            }

            return false;
        }
    }

    /// <inheritdoc />
    public byte[] Get(string key)
    {
        if (TryGet(key, out byte[]? value))
        {
            return value;
        }

        throw new KeyNotFoundException($"Key '{key}' was not found in the transaction.");
    }

    /// <inheritdoc />
    public bool TryGet(string key, [NotNullWhen(true)] out byte[]? value)
    {
        ArgumentNullException.ThrowIfNull(key);

        lock (_syncLock)
        {
            ThrowIfNotActive();
            if (_stagedDeletes.Contains(key))
            {
                value = null;
                return false;
            }

            if (_stagedPuts.TryGetValue(key, out byte[]? staged))
            {
                value = staged.Length == 0 ? [] : (byte[])staged.Clone();
                return true;
            }

            return _store.TryGet(key, out value);
        }
    }

    /// <inheritdoc />
    public bool Contains(string key)
    {
        ArgumentNullException.ThrowIfNull(key);

        lock (_syncLock)
        {
            ThrowIfNotActive();
            if (_stagedDeletes.Contains(key))
            {
                return false;
            }

            if (_stagedPuts.ContainsKey(key))
            {
                return true;
            }

            return _store.Contains(key);
        }
    }

    /// <inheritdoc />
    public void Commit()
    {
        lock (_syncLock)
        {
            ThrowIfDisposed();
            if (_completed)
            {
                throw new InvalidOperationException("Transaction has already been completed.");
            }

            _completed = true;
            _onCommit(_stagedPuts, _stagedDeletes);
        }
    }

    /// <inheritdoc />
    public void Rollback()
    {
        lock (_syncLock)
        {
            if (_completed)
            {
                return;
            }

            _completed = true;
            _stagedPuts.Clear();
            _stagedDeletes.Clear();
            _onRollback();
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        lock (_syncLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            if (!_completed)
            {
                _completed = true;
                _stagedPuts.Clear();
                _stagedDeletes.Clear();
                _onRollback();
            }
        }
    }

    private void ThrowIfNotActive()
    {
        ThrowIfDisposed();
        if (_completed)
        {
            throw new InvalidOperationException("Transaction has already been completed.");
        }
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);
}
