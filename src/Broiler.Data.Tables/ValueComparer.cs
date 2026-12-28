namespace Broiler.Data.Tables;

/// <summary>
/// The single ordering of non-null column values, shared by filters, sorting, and secondary indexes.
/// </summary>
internal static class ValueComparer
{
    public static int Compare(object x, object y, DataType dataType) => dataType switch
    {
        DataType.Integer => (x is long lx ? lx : Convert.ToInt64(x)).CompareTo(y is long ly ? ly : Convert.ToInt64(y)),
        DataType.Real => (x is double dx ? dx : Convert.ToDouble(x)).CompareTo(y is double dy ? dy : Convert.ToDouble(y)),
        DataType.Text => string.CompareOrdinal((string)x, (string)y),
        DataType.Blob => ((byte[])x).AsSpan().SequenceCompareTo((byte[])y),
        DataType.Boolean => ((bool)x).CompareTo((bool)y),
        _ => throw new InvalidOperationException($"Unsupported data type {dataType}.")
    };
}
