namespace Broiler.Data.AdoNet;

using System.Collections;
using System.Data.Common;

/// <summary>
/// Represents a collection of parameters associated with a <see cref="BroilerCommand"/>.
/// </summary>
public sealed class BroilerParameterCollection : DbParameterCollection
{
    private readonly List<BroilerParameter> _parameters = [];

    /// <inheritdoc />
    public override int Count => _parameters.Count;

    /// <inheritdoc />
    public override object SyncRoot => ((ICollection)_parameters).SyncRoot;

    /// <inheritdoc />
    public override bool IsFixedSize => false;

    /// <inheritdoc />
    public override bool IsReadOnly => false;

    /// <inheritdoc />
    public override bool IsSynchronized => false;

    /// <summary>
    /// Gets or sets the parameter at the specified index.
    /// </summary>
    public new BroilerParameter this[int index]
    {
        get => _parameters[index];
        set
        {
            ArgumentNullException.ThrowIfNull(value);
            _parameters[index] = value;
        }
    }

    /// <summary>
    /// Gets or sets the parameter with the specified name.
    /// </summary>
    public new BroilerParameter this[string parameterName]
    {
        get
        {
            int index = IndexOf(parameterName);
            if (index < 0)
            {
                throw new IndexOutOfRangeException($"Parameter '{parameterName}' not found in collection.");
            }
            return _parameters[index];
        }
        set
        {
            ArgumentNullException.ThrowIfNull(value);
            int index = IndexOf(parameterName);
            if (index < 0)
            {
                throw new IndexOutOfRangeException($"Parameter '{parameterName}' not found in collection.");
            }
            _parameters[index] = value;
        }
    }

    /// <summary>
    /// Adds a <see cref="BroilerParameter"/> to the collection.
    /// </summary>
    public BroilerParameter Add(BroilerParameter parameter)
    {
        ArgumentNullException.ThrowIfNull(parameter);
        _parameters.Add(parameter);
        return parameter;
    }

    /// <summary>
    /// Adds a parameter with the specified name and value.
    /// </summary>
    public BroilerParameter AddWithValue(string parameterName, object? value)
    {
        var parameter = new BroilerParameter(parameterName, value);
        _parameters.Add(parameter);
        return parameter;
    }

    /// <inheritdoc />
    public override int Add(object value)
    {
        if (value is not BroilerParameter param)
        {
            throw new ArgumentException("Value must be a BroilerParameter", nameof(value));
        }

        _parameters.Add(param);
        return _parameters.Count - 1;
    }

    /// <inheritdoc />
    public override void AddRange(Array values)
    {
        ArgumentNullException.ThrowIfNull(values);
        foreach (object value in values)
        {
            Add(value);
        }
    }

    /// <inheritdoc />
    public override void Clear() => _parameters.Clear();

    /// <inheritdoc />
    public override bool Contains(object value) =>
        value is BroilerParameter param && _parameters.Contains(param);

    /// <inheritdoc />
    public override bool Contains(string value) => IndexOf(value) >= 0;

    /// <inheritdoc />
    public override void CopyTo(Array array, int index) =>
        ((ICollection)_parameters).CopyTo(array, index);

    /// <inheritdoc />
    public override IEnumerator GetEnumerator() => _parameters.GetEnumerator();

    /// <inheritdoc />
    public override int IndexOf(object value) =>
        value is BroilerParameter param ? _parameters.IndexOf(param) : -1;

    /// <inheritdoc />
    public override int IndexOf(string parameterName)
    {
        if (string.IsNullOrEmpty(parameterName))
        {
            return -1;
        }

        string cleanName = parameterName.TrimStart('@', ':', '$');

        // First pass: exact match
        for (int i = 0; i < _parameters.Count; i++)
        {
            if (string.Equals(_parameters[i].ParameterName, parameterName, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        // Second pass: match ignoring leading prefix
        for (int i = 0; i < _parameters.Count; i++)
        {
            string pClean = _parameters[i].ParameterName.TrimStart('@', ':', '$');
            if (string.Equals(pClean, cleanName, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        return -1;
    }

    /// <inheritdoc />
    public override void Insert(int index, object value)
    {
        if (value is not BroilerParameter param)
        {
            throw new ArgumentException("Value must be a BroilerParameter", nameof(value));
        }
        _parameters.Insert(index, param);
    }

    /// <inheritdoc />
    public override void Remove(object value)
    {
        if (value is BroilerParameter param)
        {
            _parameters.Remove(param);
        }
    }

    /// <inheritdoc />
    public override void RemoveAt(int index) => _parameters.RemoveAt(index);

    /// <inheritdoc />
    public override void RemoveAt(string parameterName)
    {
        int index = IndexOf(parameterName);
        if (index >= 0)
        {
            _parameters.RemoveAt(index);
        }
    }

    /// <inheritdoc />
    protected override DbParameter GetParameter(int index) => _parameters[index];

    /// <inheritdoc />
    protected override DbParameter GetParameter(string parameterName) => this[parameterName];

    /// <inheritdoc />
    protected override void SetParameter(int index, DbParameter value)
    {
        if (value is not BroilerParameter param)
        {
            throw new ArgumentException("Value must be a BroilerParameter", nameof(value));
        }
        _parameters[index] = param;
    }

    /// <inheritdoc />
    protected override void SetParameter(string parameterName, DbParameter value)
    {
        if (value is not BroilerParameter param)
        {
            throw new ArgumentException("Value must be a BroilerParameter", nameof(value));
        }
        this[parameterName] = param;
    }

    /// <summary>
    /// Converts the collection of parameters into a dictionary suitable for SQL execution.
    /// </summary>
    public IReadOnlyDictionary<string, object?> ToDictionary()
    {
        var dict = new Dictionary<string, object?>(_parameters.Count, StringComparer.OrdinalIgnoreCase);
        foreach (BroilerParameter param in _parameters)
        {
            dict[param.ParameterName] = param.Value;
        }
        return dict;
    }

    internal IReadOnlyDictionary<string, object?>? AsReadOnlyView() =>
        _parameters.Count == 0 ? null : _readOnlyView ??= new ParameterDictionaryView(this);

    private ParameterDictionaryView? _readOnlyView;

    private sealed class ParameterDictionaryView(BroilerParameterCollection owner) : IReadOnlyDictionary<string, object?>
    {
        public int Count => owner._parameters.Count;

        public IEnumerable<string> Keys => owner._parameters.Select(p => p.ParameterName);

        public IEnumerable<object?> Values => owner._parameters.Select(p => p.Value);

        public object? this[string key] =>
            TryGetValue(key, out object? value)
                ? value
                : throw new KeyNotFoundException($"Parameter '{key}' was not found.");

        public bool ContainsKey(string key) => owner.IndexOf(key) >= 0;

        public bool TryGetValue(string key, out object? value)
        {
            List<BroilerParameter> list = owner._parameters;
            for (int i = 0; i < list.Count; i++)
            {
                if (string.Equals(list[i].ParameterName, key, StringComparison.OrdinalIgnoreCase))
                {
                    value = list[i].Value;
                    return true;
                }
            }

            int idx = owner.IndexOf(key);
            if (idx >= 0)
            {
                value = list[idx].Value;
                return true;
            }

            value = null;
            return false;
        }

        public IEnumerator<KeyValuePair<string, object?>> GetEnumerator()
        {
            foreach (BroilerParameter p in owner._parameters)
            {
                yield return new KeyValuePair<string, object?>(p.ParameterName, p.Value);
            }
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
