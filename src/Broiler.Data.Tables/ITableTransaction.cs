namespace Broiler.Data.Tables;

using System.Diagnostics.CodeAnalysis;

/// <summary>
/// Represents a single-writer transaction across named tables in a <see cref="TableDatabase"/>.
/// </summary>
public interface ITableTransaction : IDisposable
{
    /// <summary>
    /// Gets a value indicating whether this transaction is currently active (not yet committed or rolled back).
    /// </summary>
    bool IsActive { get; }

    /// <summary>
    /// Gets a transactional view of the specified table supporting read-your-own-writes and staged mutations.
    /// </summary>
    /// <param name="tableName">The name of the target table.</param>
    /// <returns>A transactional <see cref="ITable"/> view.</returns>
    ITable GetTable(string tableName);

    /// <summary>
    /// Inserts a new record into the specified table within this transaction.
    /// </summary>
    /// <param name="tableName">The name of the target table.</param>
    /// <param name="record">The record data to insert.</param>
    /// <returns>The assigned stable record identifier.</returns>
    long Insert(string tableName, Record record);

    /// <summary>
    /// Updates an existing record in the specified table within this transaction.
    /// </summary>
    /// <param name="tableName">The name of the target table.</param>
    /// <param name="recordId">The record identifier.</param>
    /// <param name="record">The updated record data.</param>
    /// <returns>true if the record exists and was updated; false if not found.</returns>
    bool Update(string tableName, long recordId, Record record);

    /// <summary>
    /// Deletes a record from the specified table within this transaction.
    /// </summary>
    /// <param name="tableName">The name of the target table.</param>
    /// <param name="recordId">The record identifier.</param>
    /// <returns>true if the record exists and was marked deleted; false if not found.</returns>
    bool Delete(string tableName, long recordId);

    /// <summary>
    /// Retrieves a record from the specified table within this transaction, reflecting staged mutations.
    /// </summary>
    /// <param name="tableName">The name of the target table.</param>
    /// <param name="recordId">The record identifier.</param>
    /// <returns>The retrieved record.</returns>
    Record Get(string tableName, long recordId);

    /// <summary>
    /// Attempts to retrieve a record from the specified table within this transaction, reflecting staged mutations.
    /// </summary>
    /// <param name="tableName">The name of the target table.</param>
    /// <param name="recordId">The record identifier.</param>
    /// <param name="record">When this method returns true, contains the retrieved record; otherwise, null.</param>
    /// <returns>true if the record was found; otherwise, false.</returns>
    bool TryGet(string tableName, long recordId, [NotNullWhen(true)] out Record? record);

    /// <summary>
    /// Determines whether the specified table contains a record with the given identifier within this transaction.
    /// </summary>
    /// <param name="tableName">The name of the target table.</param>
    /// <param name="recordId">The record identifier.</param>
    /// <returns>true if the record exists; otherwise, false.</returns>
    bool Contains(string tableName, long recordId);

    /// <summary>
    /// Enumerates all active records for the specified table, reflecting staged inserts, updates, and deletes.
    /// </summary>
    /// <param name="tableName">The name of the target table.</param>
    /// <returns>An enumerable of active records within this transaction.</returns>
    IEnumerable<Record> EnumerateRecords(string tableName);

    /// <summary>
    /// Atomically commits all staged table and record mutations across all modified tables.
    /// </summary>
    void Commit();

    /// <summary>
    /// Discards all staged table and record mutations.
    /// </summary>
    void Rollback();
}
