namespace Broiler.Data.Tables;

using System.Diagnostics.CodeAnalysis;

/// <summary>
/// Optional internal/advanced capability allowing callers (such as query execution or index rebuilding)
/// to deserialize only the required columns of a record without allocating skipped text/blob payloads.
/// </summary>
public interface IColumnSelectiveTable : ITable
{
    /// <summary>
    /// Gets a value indicating whether this table view contains uncommitted transactional mutations
    /// not yet reflected in committed secondary indexes.
    /// </summary>
    bool IsTransactionalView { get; }

    /// <summary>
    /// Attempts to retrieve a record by ID, materializing only columns whose corresponding entry
    /// in <paramref name="columnMask"/> is <c>true</c>. Columns with <c>false</c> remain <c>null</c>.
    /// </summary>
    bool TryGetColumns(long recordId, bool[]? columnMask, [NotNullWhen(true)] out Record? record);

    /// <summary>
    /// Attempts to retrieve a record by ID, directly materializing a projected record containing only
    /// the columns at <paramref name="projectionIndices"/> in a single allocation.
    /// </summary>
    bool TryGetProjected(long recordId, int[] projectionIndices, [NotNullWhen(true)] out Record? record);

    /// <summary>
    /// Attempts to retrieve the immutable raw serialized payload for <paramref name="recordId"/> without cloning.
    /// Returns <c>false</c> when the underlying store does not guarantee immutable payloads or inside a transaction.
    /// </summary>
    bool TryGetRawPayload(long recordId, [NotNullWhen(true)] out byte[]? payload);
}
