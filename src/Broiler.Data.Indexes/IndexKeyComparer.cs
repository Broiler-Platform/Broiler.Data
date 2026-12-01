namespace Broiler.Data.Indexes;

using Broiler.Data.Tables;

internal sealed class IndexKeyComparer : IComparer<object>
{
    private readonly DataType _dataType;

    public IndexKeyComparer(DataType dataType)
    {
        _dataType = dataType;
    }

    public int Compare(object? x, object? y)
    {
        if (ReferenceEquals(x, y)) return 0;
        if (x is null) return -1;
        if (y is null) return 1;

        return _dataType switch
        {
            DataType.Integer => (x is long lx ? lx : Convert.ToInt64(x)).CompareTo(y is long ly ? ly : Convert.ToInt64(y)),
            DataType.Real => (x is double dx ? dx : Convert.ToDouble(x)).CompareTo(y is double dy ? dy : Convert.ToDouble(y)),
            DataType.Text => string.CompareOrdinal((string)x, (string)y),
            DataType.Blob => ((byte[])x).AsSpan().SequenceCompareTo(((byte[])y).AsSpan()),
            DataType.Boolean => ((bool)x).CompareTo((bool)y),
            _ => throw new InvalidOperationException($"Unsupported data type {_dataType} for index key comparison.")
        };
    }
}
