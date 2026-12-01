namespace Broiler.Data.AdoNet;

using System.Collections;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using Broiler.Data.Sql;
using Broiler.Data.Tables;

/// <summary>
/// Provides a means of reading a forward-only stream of rows from a Broiler.Data SQL query result.
/// </summary>
public sealed class BroilerDataReader : DbDataReader
{
    private readonly IReadOnlyList<SqlResult>? _results;
    private int _resultIndex;
    private IReadOnlyList<Record> _records = [];
    private RawRowSet? _rawRows;
    private TableSchema? _schema;
    private int _recordsAffected;
    private int _currentIndex = -1;
    private int _rowCount;
    private bool _isClosed;

    /// <inheritdoc />
    public override int FieldCount => _schema?.Columns.Count ?? 0;

    /// <inheritdoc />
    public override bool HasRows => _rowCount > 0;

    /// <inheritdoc />
    public override bool IsClosed => _isClosed;

    /// <inheritdoc />
    public override int RecordsAffected => _recordsAffected;

    /// <inheritdoc />
    public override int Depth => 0;

    /// <inheritdoc />
    public override object this[int ordinal] => GetValue(ordinal);

    /// <inheritdoc />
    public override object this[string name] => GetValue(GetOrdinal(name));

    /// <summary>
    /// Initializes a new instance of the <see cref="BroilerDataReader"/> class for a single result.
    /// </summary>
    public BroilerDataReader(SqlResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        _results = null;
        _resultIndex = 0;
        LoadResult(result);
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="BroilerDataReader"/> class for multiple result sets.
    /// </summary>
    public BroilerDataReader(IReadOnlyList<SqlResult> results)
    {
        ArgumentNullException.ThrowIfNull(results);
        if (results.Count == 1)
        {
            _results = null;
            _resultIndex = 0;
            LoadResult(results[0]);
        }
        else
        {
            _results = results.Count > 0 ? results : [new SqlResult(null)];
            _resultIndex = 0;
            LoadResult(_results[0]);
        }
    }

    private void LoadResult(SqlResult current)
    {
        _rawRows = current.RawRows;
        if (_rawRows != null)
        {
            _records = [];
            _rowCount = _rawRows.Payloads.Count;
        }
        else
        {
            _records = current.Records;
            _rowCount = _records.Count;
        }
        _schema = current.Schema;
        _recordsAffected = current.RowsAffected;
        _currentIndex = -1;
    }

    /// <inheritdoc />
    public override bool Read()
    {
        ThrowIfClosed();
        if (_currentIndex + 1 < _rowCount)
        {
            _currentIndex++;
            if (_rawRows != null)
            {
                RecordPayloadReader.ValidateHeader(_rawRows.Payloads[_currentIndex], _rawRows.SourceSchema);
            }
            return true;
        }

        _currentIndex = _rowCount;
        return false;
    }

    /// <inheritdoc />
    public override bool NextResult()
    {
        ThrowIfClosed();
        if (_results != null && _resultIndex + 1 < _results.Count)
        {
            _resultIndex++;
            LoadResult(_results[_resultIndex]);
            return true;
        }

        return false;
    }

    /// <inheritdoc />
    public override void Close()
    {
        _isClosed = true;
    }

    /// <inheritdoc />
    public override string GetName(int ordinal)
    {
        ValidateOrdinal(ordinal);
        return _schema!.Columns[ordinal].Name;
    }

    /// <inheritdoc />
    public override int GetOrdinal(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (_schema != null)
        {
            IReadOnlyList<ColumnDefinition> cols = _schema.Columns;
            for (int i = 0; i < cols.Count; i++)
            {
                if (string.Equals(cols[i].Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    return i;
                }
            }
        }

        throw new IndexOutOfRangeException($"Column '{name}' was not found in the query result.");
    }

    /// <inheritdoc />
    public override string GetDataTypeName(int ordinal)
    {
        ValidateOrdinal(ordinal);
        return _schema!.Columns[ordinal].DataType.ToString();
    }

    /// <inheritdoc />
    [return: DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicFields | DynamicallyAccessedMemberTypes.PublicProperties)]
    public override Type GetFieldType(int ordinal)
    {
        ValidateOrdinal(ordinal);
        return _schema!.Columns[ordinal].DataType switch
        {
            DataType.Integer => typeof(long),
            DataType.Real => typeof(double),
            DataType.Text => typeof(string),
            DataType.Blob => typeof(byte[]),
            DataType.Boolean => typeof(bool),
            _ => typeof(object)
        };
    }

    /// <inheritdoc />
    public override object GetValue(int ordinal)
    {
        EnsureRowAvailable();
        ValidateOrdinal(ordinal);

        if (_rawRows != null)
        {
            int schemaCol = MapToSourceColumn(ordinal);
            object? rawVal = RecordPayloadReader.ReadValue(_rawRows.Payloads[_currentIndex], _rawRows.SourceSchema, schemaCol);
            return rawVal ?? DBNull.Value;
        }

        object? val = _records[_currentIndex].Values[ordinal];
        return val ?? DBNull.Value;
    }

    /// <inheritdoc />
    public override int GetValues(object[] values)
    {
        ArgumentNullException.ThrowIfNull(values);
        EnsureRowAvailable();

        int count = Math.Min(values.Length, FieldCount);
        for (int i = 0; i < count; i++)
        {
            values[i] = GetValue(i);
        }
        return count;
    }

    /// <inheritdoc />
    public override bool IsDBNull(int ordinal)
    {
        EnsureRowAvailable();
        ValidateOrdinal(ordinal);

        if (_rawRows != null)
        {
            int schemaCol = MapToSourceColumn(ordinal);
            return RecordPayloadReader.IsNull(_rawRows.Payloads[_currentIndex], _rawRows.SourceSchema, schemaCol);
        }

        return _records[_currentIndex].Values[ordinal] is null;
    }

    /// <inheritdoc />
    public override bool GetBoolean(int ordinal)
    {
        EnsureRowAvailable();
        ValidateOrdinal(ordinal);

        if (_rawRows != null)
        {
            int schemaCol = MapToSourceColumn(ordinal);
            if (_rawRows.SourceSchema.Columns[schemaCol].DataType == DataType.Boolean)
            {
                return RecordPayloadReader.ReadBoolean(_rawRows.Payloads[_currentIndex], _rawRows.SourceSchema, schemaCol);
            }
        }
        else if (_records[_currentIndex].Values[ordinal] is bool b)
        {
            return b;
        }

        return Convert.ToBoolean(GetValue(ordinal));
    }

    /// <inheritdoc />
    public override byte GetByte(int ordinal) => Convert.ToByte(GetValue(ordinal));

    /// <inheritdoc />
    public override char GetChar(int ordinal) => Convert.ToChar(GetValue(ordinal));

    /// <inheritdoc />
    public override DateTime GetDateTime(int ordinal) => Convert.ToDateTime(GetValue(ordinal));

    /// <inheritdoc />
    public override decimal GetDecimal(int ordinal) => Convert.ToDecimal(GetValue(ordinal));

    /// <inheritdoc />
    public override double GetDouble(int ordinal)
    {
        EnsureRowAvailable();
        ValidateOrdinal(ordinal);

        if (_rawRows != null)
        {
            int schemaCol = MapToSourceColumn(ordinal);
            if (_rawRows.SourceSchema.Columns[schemaCol].DataType == DataType.Real)
            {
                return RecordPayloadReader.ReadDouble(_rawRows.Payloads[_currentIndex], _rawRows.SourceSchema, schemaCol);
            }
        }
        else if (_records[_currentIndex].Values[ordinal] is double d)
        {
            return d;
        }

        return Convert.ToDouble(GetValue(ordinal));
    }

    /// <inheritdoc />
    public override float GetFloat(int ordinal) => Convert.ToSingle(GetValue(ordinal));

    /// <inheritdoc />
    public override Guid GetGuid(int ordinal) => Guid.Parse(GetString(ordinal));

    /// <inheritdoc />
    public override short GetInt16(int ordinal) => Convert.ToInt16(GetValue(ordinal));

    /// <inheritdoc />
    public override int GetInt32(int ordinal) => Convert.ToInt32(GetValue(ordinal));

    /// <inheritdoc />
    public override long GetInt64(int ordinal)
    {
        EnsureRowAvailable();
        ValidateOrdinal(ordinal);

        if (_rawRows != null)
        {
            int schemaCol = MapToSourceColumn(ordinal);
            if (_rawRows.SourceSchema.Columns[schemaCol].DataType == DataType.Integer)
            {
                return RecordPayloadReader.ReadInt64(_rawRows.Payloads[_currentIndex], _rawRows.SourceSchema, schemaCol);
            }
        }
        else if (_records[_currentIndex].Values[ordinal] is long l)
        {
            return l;
        }

        return Convert.ToInt64(GetValue(ordinal));
    }

    /// <inheritdoc />
    public override string GetString(int ordinal)
    {
        EnsureRowAvailable();
        ValidateOrdinal(ordinal);

        if (_rawRows != null)
        {
            int schemaCol = MapToSourceColumn(ordinal);
            if (_rawRows.SourceSchema.Columns[schemaCol].DataType == DataType.Text)
            {
                return RecordPayloadReader.ReadString(_rawRows.Payloads[_currentIndex], _rawRows.SourceSchema, schemaCol);
            }
        }
        else if (_records[_currentIndex].Values[ordinal] is string s)
        {
            return s;
        }

        object val = GetValue(ordinal);
        if (val is DBNull)
        {
            throw new InvalidCastException($"Column '{GetName(ordinal)}' is null.");
        }
        return val.ToString() ?? string.Empty;
    }

    private int MapToSourceColumn(int ordinal) =>
        _rawRows!.ProjectionIndices != null ? _rawRows.ProjectionIndices[ordinal] : ordinal;

    /// <inheritdoc />
    public override T GetFieldValue<T>(int ordinal)
    {
        object val = GetValue(ordinal);
        if (val is DBNull)
        {
            if (default(T) is null)
            {
                return default!;
            }
            throw new InvalidCastException($"Cannot cast DBNull to non-nullable type '{typeof(T).Name}'.");
        }

        if (val is T exact)
        {
            return exact;
        }

        return (T)Convert.ChangeType(val, typeof(T));
    }

    /// <inheritdoc />
    public override long GetBytes(int ordinal, long dataOffset, byte[]? buffer, int bufferOffset, int length)
    {
        object val = GetValue(ordinal);
        if (val is DBNull)
        {
            return 0;
        }

        if (val is not byte[] bytes)
        {
            throw new InvalidCastException($"Column '{GetName(ordinal)}' is not a byte array.");
        }

        if (buffer == null)
        {
            return bytes.Length;
        }

        if (dataOffset < 0 || dataOffset >= bytes.Length)
        {
            return 0;
        }

        int available = (int)(bytes.Length - dataOffset);
        int toCopy = Math.Min(length, available);
        if (toCopy <= 0)
        {
            return 0;
        }

        Array.Copy(bytes, (int)dataOffset, buffer, bufferOffset, toCopy);
        return toCopy;
    }

    /// <inheritdoc />
    public override long GetChars(int ordinal, long dataOffset, char[]? buffer, int bufferOffset, int length)
    {
        string s = GetString(ordinal);
        if (buffer == null)
        {
            return s.Length;
        }

        if (dataOffset < 0 || dataOffset >= s.Length)
        {
            return 0;
        }

        int available = (int)(s.Length - dataOffset);
        int toCopy = Math.Min(length, available);
        if (toCopy <= 0)
        {
            return 0;
        }

        s.CopyTo((int)dataOffset, buffer, bufferOffset, toCopy);
        return toCopy;
    }

    /// <inheritdoc />
    public override IEnumerator GetEnumerator() => new DbEnumerator(this, closeReader: false);

    private void EnsureRowAvailable()
    {
        ThrowIfClosed();
        if (_currentIndex < 0 || _currentIndex >= _rowCount)
        {
            throw new InvalidOperationException("No current row. Read() must be called first.");
        }
    }

    private void ValidateOrdinal(int ordinal)
    {
        if (_schema == null || ordinal < 0 || ordinal >= _schema.Columns.Count)
        {
            throw new IndexOutOfRangeException($"Column ordinal {ordinal} is outside the valid range 0..{FieldCount - 1}.");
        }
    }

    private void ThrowIfClosed()
    {
        if (_isClosed)
        {
            throw new InvalidOperationException("The DataReader has been closed.");
        }
    }
}
