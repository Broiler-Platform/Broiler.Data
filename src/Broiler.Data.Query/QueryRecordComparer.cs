namespace Broiler.Data.Query;

using Broiler.Data.Tables;

internal sealed class QueryRecordComparer : IComparer<Record>
{
    private readonly (int ColumnIndex, ColumnDefinition Column, SortDirection Direction)[] _clauses;

    public QueryRecordComparer(IReadOnlyList<OrderByClause> orderings, TableSchema schema)
    {
        ArgumentNullException.ThrowIfNull(orderings);
        ArgumentNullException.ThrowIfNull(schema);

        _clauses = new (int, ColumnDefinition, SortDirection)[orderings.Count];
        for (int i = 0; i < orderings.Count; i++)
        {
            OrderByClause clause = orderings[i];
            int colIndex = schema.GetColumnIndex(clause.ColumnName);
            _clauses[i] = (colIndex, schema.Columns[colIndex], clause.Direction);
        }
    }

    public int Compare(Record? x, Record? y)
    {
        if (ReferenceEquals(x, y)) return 0;
        if (x is null) return -1;
        if (y is null) return 1;

        foreach (var (colIndex, col, direction) in _clauses)
        {
            object? valA = x.Values[colIndex];
            object? valB = y.Values[colIndex];

            int cmp;
            if (valA is null && valB is null)
            {
                cmp = 0;
            }
            else if (valA is null)
            {
                cmp = -1; // Nulls sort first in ascending
            }
            else if (valB is null)
            {
                cmp = 1;
            }
            else
            {
                cmp = col.DataType switch
                {
                    DataType.Integer => ((long)valA).CompareTo((long)valB),
                    DataType.Real => ((double)valA).CompareTo((double)valB),
                    DataType.Text => string.CompareOrdinal((string)valA, (string)valB),
                    DataType.Blob => ((byte[])valA).AsSpan().SequenceCompareTo(((byte[])valB).AsSpan()),
                    DataType.Boolean => ((bool)valA).CompareTo((bool)valB),
                    _ => 0,
                };
            }

            if (direction == SortDirection.Descending)
            {
                cmp = -cmp;
            }

            if (cmp != 0)
            {
                return cmp;
            }
        }

        // Deterministic tie-breaker: always sort by Record.Id ascending
        return x.Id.CompareTo(y.Id);
    }
}
