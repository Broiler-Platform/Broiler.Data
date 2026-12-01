namespace Broiler.Data.AdoNet;

using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;

/// <summary>
/// Represents a parameter to a <see cref="BroilerCommand"/>.
/// </summary>
public sealed class BroilerParameter : DbParameter
{
    private string _parameterName = string.Empty;
    private object? _value;
    private DbType? _dbType;
    private ParameterDirection _direction = ParameterDirection.Input;
    private bool _isNullable = true;
    private int _size;
    private string _sourceColumn = string.Empty;
    private bool _sourceColumnNullMapping;
    private DataRowVersion _sourceVersion = DataRowVersion.Current;

    /// <inheritdoc />
    public override DbType DbType
    {
        get
        {
            if (_dbType.HasValue)
            {
                return _dbType.Value;
            }

            return InferDbType(_value);
        }
        set => _dbType = value;
    }

    /// <inheritdoc />
    public override ParameterDirection Direction
    {
        get => _direction;
        set => _direction = value;
    }

    /// <inheritdoc />
    public override bool IsNullable
    {
        get => _isNullable;
        set => _isNullable = value;
    }

    /// <inheritdoc />
    [AllowNull]
    public override string ParameterName
    {
        get => _parameterName;
        set => _parameterName = value ?? string.Empty;
    }

    /// <inheritdoc />
    public override int Size
    {
        get => _size;
        set => _size = value;
    }

    /// <inheritdoc />
    [AllowNull]
    public override string SourceColumn
    {
        get => _sourceColumn;
        set => _sourceColumn = value ?? string.Empty;
    }

    /// <inheritdoc />
    public override bool SourceColumnNullMapping
    {
        get => _sourceColumnNullMapping;
        set => _sourceColumnNullMapping = value;
    }

    /// <inheritdoc />
    public override DataRowVersion SourceVersion
    {
        get => _sourceVersion;
        set => _sourceVersion = value;
    }

    /// <inheritdoc />
    public override object? Value
    {
        get => _value;
        set => _value = value;
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="BroilerParameter"/> class.
    /// </summary>
    public BroilerParameter()
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="BroilerParameter"/> class with a name and value.
    /// </summary>
    public BroilerParameter(string parameterName, object? value)
    {
        ParameterName = parameterName;
        Value = value;
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="BroilerParameter"/> class with a name and data type.
    /// </summary>
    public BroilerParameter(string parameterName, DbType dbType)
    {
        ParameterName = parameterName;
        DbType = dbType;
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="BroilerParameter"/> class with a name, data type, and source column.
    /// </summary>
    public BroilerParameter(string parameterName, DbType dbType, string sourceColumn)
    {
        ParameterName = parameterName;
        DbType = dbType;
        SourceColumn = sourceColumn;
    }

    /// <inheritdoc />
    public override void ResetDbType()
    {
        _dbType = null;
    }

    private static DbType InferDbType(object? value)
    {
        if (value is null or DBNull)
        {
            return DbType.String;
        }

        return Type.GetTypeCode(value.GetType()) switch
        {
            TypeCode.Boolean => DbType.Boolean,
            TypeCode.Byte => DbType.Byte,
            TypeCode.SByte => DbType.SByte,
            TypeCode.Int16 => DbType.Int16,
            TypeCode.UInt16 => DbType.UInt16,
            TypeCode.Int32 => DbType.Int32,
            TypeCode.UInt32 => DbType.UInt32,
            TypeCode.Int64 => DbType.Int64,
            TypeCode.UInt64 => DbType.UInt64,
            TypeCode.Single => DbType.Single,
            TypeCode.Double => DbType.Double,
            TypeCode.Decimal => DbType.Decimal,
            TypeCode.DateTime => DbType.DateTime,
            TypeCode.String or TypeCode.Char => DbType.String,
            _ => value is byte[] ? DbType.Binary : DbType.Object
        };
    }
}
