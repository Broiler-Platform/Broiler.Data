namespace Broiler.Data.Tables;

using System.Diagnostics.CodeAnalysis;

/// <summary>
/// Represents a transactional view of an <see cref="ITable"/>, reflecting staged mutations
/// and providing read-your-own-writes isolation within the enclosing transaction.
/// </summary>
/// <remarks>
/// Initializes a new instance of the <see cref="TransactionalTable"/> class.
/// </remarks>
/// <param name="transaction">The enclosing transaction.</param>
/// <param name="table">The underlying table definition.</param>
internal sealed class TransactionalTable(TableTransaction transaction, Table table) : IColumnSelectiveTable
{
    private readonly TableTransaction _transaction = transaction ?? throw new ArgumentNullException(nameof(transaction));
    private readonly Table _table = table ?? throw new ArgumentNullException(nameof(table));

    /// <inheritdoc />
    public string Name => _table.Name;

    /// <inheritdoc />
    public TableSchema Schema => _table.Schema;

    /// <inheritdoc />
    public bool IsTransactionalView => true;

    internal Table CommittedTable => _table;

    internal IReadOnlyCollection<long> MergeIndexCandidates(IReadOnlyCollection<long> committedIds) =>
        _transaction.MergeIndexCandidates(Name, committedIds);

    /// <inheritdoc />
    public event Action<Record>? RecordInserted
    {
        add => _table.RecordInserted += value;
        remove => _table.RecordInserted -= value;
    }

    /// <inheritdoc />
    public event Action<Record, Record>? RecordUpdated
    {
        add => _table.RecordUpdated += value;
        remove => _table.RecordUpdated -= value;
    }

    /// <inheritdoc />
    public event Action<Record>? RecordDeleted
    {
        add => _table.RecordDeleted += value;
        remove => _table.RecordDeleted -= value;
    }

    /// <inheritdoc />
    public long Count => _transaction.GetRecordCount(Name);

    /// <inheritdoc />
    public long Insert(Record record) => _transaction.Insert(Name, record);

    /// <inheritdoc />
    public Record Get(long recordId) => _transaction.Get(Name, recordId);

    /// <inheritdoc />
    public bool TryGet(long recordId, [NotNullWhen(true)] out Record? record) =>
        _transaction.TryGet(Name, recordId, out record);

    /// <inheritdoc />
    public bool TryGetColumns(long recordId, bool[]? columnMask, [NotNullWhen(true)] out Record? record) =>
        _transaction.TryGetColumns(Name, recordId, columnMask, out record);

    internal bool TryGetMatchingColumns(long recordId, bool[]? columnMask, Func<Record, bool>? filter,
        [NotNullWhen(true)] out Record? record) =>
        _transaction.TryGetColumns(Name, recordId, columnMask, out record, filter);

    /// <inheritdoc />
    public bool TryGetProjected(long recordId, int[] projectionIndices, [NotNullWhen(true)] out Record? record)
    {
        if (_transaction.TryGet(Name, recordId, out Record? full))
        {
            object?[] projected = new object?[projectionIndices.Length];
            for (int i = 0; i < projectionIndices.Length; i++)
            {
                projected[i] = full.Values[projectionIndices[i]];
            }
            record = new Record(full.Id, projected);
            return true;
        }

        record = null;
        return false;
    }

    /// <inheritdoc />
    public bool TryGetRawPayload(long recordId, [NotNullWhen(true)] out byte[]? payload)
    {
        payload = null;
        return false;
    }

    /// <inheritdoc />
    public bool Update(long recordId, Record record) => _transaction.Update(Name, recordId, record);

    /// <inheritdoc />
    public bool Delete(long recordId) => _transaction.Delete(Name, recordId);

    /// <inheritdoc />
    public bool Contains(long recordId) => _transaction.Contains(Name, recordId);

    /// <inheritdoc />
    public IEnumerable<Record> EnumerateRecords() => _transaction.EnumerateRecords(Name);

    /// <inheritdoc />
    public IEnumerable<long> GetRecordIds() => _transaction.GetRecordIds(Name);
}
