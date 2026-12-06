namespace Broiler.Data.File;

// Journal v3 records stay in the committed file. Snapshot stores and older journals retain their current read behavior.
internal readonly record struct StoredValue(byte[]? Bytes, long Offset, int Length)
{
    internal StoredValue(byte[] bytes) : this(bytes, 0, bytes.Length) { }
    internal StoredValue(long offset, int length) : this(null, offset, length) { }

    internal byte[] Read(TransactionJournal? journal) =>
        Bytes ?? (journal ?? throw new InvalidOperationException("The value has no backing journal.")).ReadValue(Offset, Length);
}
