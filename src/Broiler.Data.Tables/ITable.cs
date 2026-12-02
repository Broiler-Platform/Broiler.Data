namespace Broiler.Data.Tables;

using System.Diagnostics.CodeAnalysis;

/// <summary>
/// Defines operations on a named, structured table.
/// </summary>
public interface ITable
{
    /// <summary>
    /// Gets the name of the table.
    /// </summary>
    string Name { get; }

    /// <summary>
    /// Gets the schema definition of the table.
    /// </summary>
    TableSchema Schema { get; }

    /// <summary>
    /// Gets the number of records currently contained in the table.
    /// </summary>
    long Count { get; }

    /// <summary>
    /// Inserts a new record into the table and returns its assigned record identifier.
    /// </summary>
    /// <param name="record">The record to insert.</param>
    /// <returns>The assigned stable record identifier.</returns>
    /// <exception cref="ArgumentNullException">Thrown if <paramref name="record"/> is null.</exception>
    /// <exception cref="ArgumentException">Thrown if <paramref name="record"/> fails schema validation.</exception>
    long Insert(Record record);

    /// <summary>
    /// Retrieves a record by its identifier.
    /// </summary>
    /// <param name="recordId">The record identifier.</param>
    /// <returns>The retrieved record.</returns>
    /// <exception cref="KeyNotFoundException">Thrown if the record is not found.</exception>
    Record Get(long recordId);

    /// <summary>
    /// Attempts to retrieve a record by its identifier.
    /// </summary>
    /// <param name="recordId">The record identifier.</param>
    /// <param name="record">When this method returns true, contains the retrieved record; otherwise, null.</param>
    /// <returns>true if the record was found; otherwise, false.</returns>
    bool TryGet(long recordId, [NotNullWhen(true)] out Record? record);

    /// <summary>
    /// Updates an existing record with the specified identifier.
    /// </summary>
    /// <param name="recordId">The record identifier.</param>
    /// <param name="record">The updated record data.</param>
    /// <returns>true if the record was found and updated; false if not found.</returns>
    /// <exception cref="ArgumentNullException">Thrown if <paramref name="record"/> is null.</exception>
    /// <exception cref="ArgumentException">Thrown if <paramref name="record"/> fails schema validation.</exception>
    bool Update(long recordId, Record record);

    /// <summary>
    /// Deletes a record by its identifier.
    /// </summary>
    /// <param name="recordId">The record identifier.</param>
    /// <returns>true if the record was found and deleted; false if not found.</returns>
    bool Delete(long recordId);

    /// <summary>
    /// Determines whether the table contains a record with the specified identifier.
    /// </summary>
    /// <param name="recordId">The record identifier.</param>
    /// <returns>true if the record exists; otherwise, false.</returns>
    bool Contains(long recordId);

    /// <summary>
    /// Enumerates all records in the table.
    /// </summary>
    /// <returns>An enumerable sequence of all records.</returns>
    IEnumerable<Record> EnumerateRecords();

    /// <summary>
    /// Gets the identifiers of all records currently in the table.
    /// </summary>
    /// <returns>An enumerable sequence of record identifiers.</returns>
    IEnumerable<long> GetRecordIds();

    /// <summary>
    /// Occurs after a new record is committed. Observer exceptions do not affect the commit
    /// or prevent other observers from being notified.
    /// </summary>
    event Action<Record>? RecordInserted;

    /// <summary>
    /// Occurs after an update is committed (oldRecord, newRecord). Observer exceptions are isolated.
    /// </summary>
    event Action<Record, Record>? RecordUpdated;

    /// <summary>
    /// Occurs after a deletion is committed. Observer exceptions are isolated.
    /// </summary>
    event Action<Record>? RecordDeleted;
}
