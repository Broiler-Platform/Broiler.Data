namespace Broiler.Data.Tests;

using System.Text;
using Broiler.Data.Core;
using Broiler.Data.File;
using Broiler.Data.Memory;
using Broiler.Data.Tables;
using Xunit;
using File = System.IO.File;
using Record = Broiler.Data.Tables.Record;

public class TableDatabaseTests : IDisposable
{
    private readonly string _tempDirectory;

    public TableDatabaseTests()
    {
        _tempDirectory = Path.Combine(Path.GetTempPath(), "broiler_table_tests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDirectory);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDirectory))
        {
            try
            {
                Directory.Delete(_tempDirectory, recursive: true);
            }
            catch
            {
                // Ignore transient cleanup errors
            }
        }
    }

    private string GetTempDbPath() =>
        Path.Combine(_tempDirectory, Guid.NewGuid().ToString("N") + ".bdf");

    [Fact]
    public void TableCreation_AndSchema_PreservedCorrectly()
    {
        using IKeyValueStore store = new MemoryKeyValueStore();
        using var db = new TableDatabase(store);

        var schema = new TableSchema("Products",
        [
            new ColumnDefinition("Id", DataType.Integer),
            new ColumnDefinition("Name", DataType.Text),
            new ColumnDefinition("Price", DataType.Real)
        ]);

        ITable table = db.CreateTable(schema);

        Assert.Equal("Products", table.Name);
        Assert.Equal(3, table.Schema.Columns.Count);
        Assert.Equal(0, table.Count);
        Assert.True(db.TableExists("Products"));
        Assert.True(db.TableExists("products")); // Case-insensitive lookup
    }

    [Fact]
    public void InvalidSchema_ThrowsArgumentException()
    {
        // 1. Empty column list
        Assert.Throws<ArgumentException>(() => new TableSchema("Empty", []));

        // 2. Duplicate column names (case-insensitive)
        Assert.Throws<ArgumentException>(() => new TableSchema("Dupes",
        [
            new ColumnDefinition("Col1", DataType.Text),
            new ColumnDefinition("col1", DataType.Integer)
        ]));

        // 3. Null or whitespace table name
        Assert.Throws<ArgumentException>(() => new TableSchema("", [new ColumnDefinition("Col", DataType.Text)]));
    }

    [Fact]
    public void TypedRecordInsertion_AndRetrieval_AllDataTypes()
    {
        using IKeyValueStore store = new MemoryKeyValueStore();
        using var db = new TableDatabase(store);

        var schema = new TableSchema("AllTypes",
        [
            new ColumnDefinition("IntCol", DataType.Integer),
            new ColumnDefinition("RealCol", DataType.Real),
            new ColumnDefinition("TextCol", DataType.Text),
            new ColumnDefinition("BlobCol", DataType.Blob),
            new ColumnDefinition("BoolCol", DataType.Boolean)
        ]);

        ITable table = db.CreateTable(schema);

        byte[] blobData = [0xAA, 0xBB, 0x00, 0xFF];
        var inputRecord = new Record(42L, 3.14159, "hello world", blobData, true);

        long id = table.Insert(inputRecord);
        Assert.True(id > 0);
        Assert.Equal(1, table.Count);

        Record retrieved = table.Get(id);
        Assert.Equal(id, retrieved.Id);
        Assert.Equal(42L, retrieved.GetInt64(0));
        Assert.Equal(3.14159, retrieved.GetDouble(1));
        Assert.Equal("hello world", retrieved.GetString(2));
        Assert.Equal(blobData, retrieved.GetBlob(3));
        Assert.True(retrieved.GetBoolean(4));
    }

    [Fact]
    public void NullableColumns_AcceptNullAndNonNullValues()
    {
        using IKeyValueStore store = new MemoryKeyValueStore();
        using var db = new TableDatabase(store);

        var schema = new TableSchema("NullableTable",
        [
            new ColumnDefinition("RequiredId", DataType.Integer, isNullable: false),
            new ColumnDefinition("OptionalNotes", DataType.Text, isNullable: true),
            new ColumnDefinition("OptionalAvatar", DataType.Blob, isNullable: true)
        ]);

        ITable table = db.CreateTable(schema);

        // Record with nulls in nullable columns
        long id1 = table.Insert(new Record(100L, null, null));
        Record rec1 = table.Get(id1);

        Assert.Equal(100L, rec1.GetInt64(0));
        Assert.True(rec1.IsNull(1));
        Assert.True(rec1.IsNull(2));

        // Inserting null in non-nullable column must throw
        Assert.Throws<ArgumentException>(() => table.Insert(new Record(null, "Notes", null)));
    }

    [Fact]
    public void TypeValidation_ThrowsArgumentExceptionOnMismatch()
    {
        using IKeyValueStore store = new MemoryKeyValueStore();
        using var db = new TableDatabase(store);

        var schema = new TableSchema("ValidationTable",
        [
            new ColumnDefinition("Number", DataType.Integer),
            new ColumnDefinition("Name", DataType.Text)
        ]);

        ITable table = db.CreateTable(schema);

        // Wrong column count
        Assert.Throws<ArgumentException>(() => table.Insert(new Record(1L)));
        Assert.Throws<ArgumentException>(() => table.Insert(new Record(1L, "A", "Extra")));

        // Type mismatch: String passed for Integer
        Assert.Throws<ArgumentException>(() => table.Insert(new Record("NotANumber", "Alice")));

        // Type mismatch: Integer passed for Text
        Assert.Throws<ArgumentException>(() => table.Insert(new Record(123L, 999L)));
    }

    [Fact]
    public void RecordUpdate_ModifiesRecordDataSuccessfully()
    {
        using IKeyValueStore store = new MemoryKeyValueStore();
        using var db = new TableDatabase(store);

        var schema = new TableSchema("Updatable",
        [
            new ColumnDefinition("Title", DataType.Text),
            new ColumnDefinition("Views", DataType.Integer)
        ]);

        ITable table = db.CreateTable(schema);

        long id = table.Insert(new Record("Original Title", 10L));
        Assert.Equal("Original Title", table.Get(id).GetString(0));

        // Update record
        bool updated = table.Update(id, new Record("Updated Title", 25L));
        Assert.True(updated);
        Assert.Equal(1, table.Count);

        Record retrieved = table.Get(id);
        Assert.Equal("Updated Title", retrieved.GetString(0));
        Assert.Equal(25L, retrieved.GetInt64(1));

        // Update missing record
        bool updatedMissing = table.Update(9999L, new Record("Ghost", 0L));
        Assert.False(updatedMissing);
    }

    [Fact]
    public void RecordDeletion_RemovesRecordAndDecrementsCount()
    {
        using IKeyValueStore store = new MemoryKeyValueStore();
        using var db = new TableDatabase(store);

        var schema = new TableSchema("Deletable",
        [
            new ColumnDefinition("Val", DataType.Text)
        ]);

        ITable table = db.CreateTable(schema);

        long id1 = table.Insert(new Record("First"));
        long id2 = table.Insert(new Record("Second"));
        Assert.Equal(2, table.Count);

        bool deleted = table.Delete(id1);
        Assert.True(deleted);
        Assert.Equal(1, table.Count);
        Assert.False(table.Contains(id1));
        Assert.True(table.Contains(id2));

        Assert.Throws<KeyNotFoundException>(() => table.Get(id1));
        Assert.False(table.TryGet(id1, out _));

        // Deleting already deleted key
        Assert.False(table.Delete(id1));
    }

    [Fact]
    public void BinaryValues_MutationIsolationPreserved()
    {
        using IKeyValueStore store = new MemoryKeyValueStore();
        using var db = new TableDatabase(store);

        var schema = new TableSchema("BlobIsolation",
        [
            new ColumnDefinition("Data", DataType.Blob)
        ]);

        ITable table = db.CreateTable(schema);
        byte[] inputBuffer = [1, 2, 3];

        long id = table.Insert(new Record((object)inputBuffer));

        // Mutate caller input array
        inputBuffer[0] = 99;

        // Verify stored value is isolated
        Record rec1 = table.Get(id);
        Assert.Equal([1, 2, 3], rec1.GetBlob(0));

        // Mutate retrieved array
        rec1.GetBlob(0)[0] = 88;

        // Verify second retrieval is still unmodified
        Record rec2 = table.Get(id);
        Assert.Equal([1, 2, 3], rec2.GetBlob(0));
    }

    [Fact]
    public void TableEnumeration_ListsAllTables()
    {
        using IKeyValueStore store = new MemoryKeyValueStore();
        using var db = new TableDatabase(store);

        var schemaA = new TableSchema("TableA", [new ColumnDefinition("C", DataType.Text)]);
        var schemaB = new TableSchema("TableB", [new ColumnDefinition("C", DataType.Text)]);
        var schemaC = new TableSchema("TableC", [new ColumnDefinition("C", DataType.Text)]);

        db.CreateTable(schemaA);
        db.CreateTable(schemaB);
        db.CreateTable(schemaC);

        IReadOnlyList<string> tableNames = db.GetTableNames();
        Assert.Equal(3, tableNames.Count);
        Assert.Contains("TableA", tableNames);
        Assert.Contains("TableB", tableNames);
        Assert.Contains("TableC", tableNames);

        // Drop TableB
        bool dropped = db.DropTable("TableB");
        Assert.True(dropped);
        Assert.False(db.TableExists("TableB"));
        Assert.Equal(2, db.GetTableNames().Count);
    }

    [Fact]
    public void RecordEnumeration_IteratesAllActiveRecords()
    {
        using IKeyValueStore store = new MemoryKeyValueStore();
        using var db = new TableDatabase(store);

        var schema = new TableSchema("Items",
        [
            new ColumnDefinition("Code", DataType.Text)
        ]);

        ITable table = db.CreateTable(schema);
        long id1 = table.Insert(new Record("Item1"));
        long id2 = table.Insert(new Record("Item2"));
        long id3 = table.Insert(new Record("Item3"));

        table.Delete(id2);

        List<Record> records = [.. table.EnumerateRecords()];
        Assert.Equal(2, records.Count);
        Assert.Contains(records, r => r.Id == id1 && r.GetString(0) == "Item1");
        Assert.Contains(records, r => r.Id == id3 && r.GetString(0) == "Item3");

        List<long> ids = [.. table.GetRecordIds()];
        Assert.Equal([id1, id3], ids);
    }

    [Fact]
    public void Persistence_AcrossReopeningFileBackedStore()
    {
        string path = GetTempDbPath();

        // 1. Create table and insert records using FileKeyValueStore
        using (var store = new FileKeyValueStore(path))
        using (var db = new TableDatabase(store))
        {
            var schema = new TableSchema("Customers",
            [
                new ColumnDefinition("Id", DataType.Integer),
                new ColumnDefinition("Name", DataType.Text),
                new ColumnDefinition("Balance", DataType.Real)
            ]);

            ITable table = db.CreateTable(schema);
            table.Insert(new Record(1L, "Alice", 100.50));
            table.Insert(new Record(2L, "Bob", 250.75));
        }

        // 2. Reopen and verify persisted state
        using (var store = new FileKeyValueStore(path))
        using (var db = new TableDatabase(store))
        {
            Assert.True(db.TableExists("Customers"));
            ITable table = db.GetTable("Customers");
            Assert.Equal(2, table.Count);

            Record r1 = table.Get(1L);
            Assert.Equal("Alice", r1.GetString(1));
            Assert.Equal(100.50, r1.GetDouble(2));

            Record r2 = table.Get(2L);
            Assert.Equal("Bob", r2.GetString(1));
            Assert.Equal(250.75, r2.GetDouble(2));

            // Delete 1 record and close
            table.Delete(1L);
        }

        // 3. Reopen again and verify deletion persisted
        using (var store = new FileKeyValueStore(path))
        using (var db = new TableDatabase(store))
        {
            ITable table = db.GetTable("Customers");
            Assert.Equal(1, table.Count);
            Assert.False(table.Contains(1L));
            Assert.True(table.Contains(2L));
        }
    }

    [Fact]
    public void IsolationBetweenTables()
    {
        using IKeyValueStore store = new MemoryKeyValueStore();
        using var db = new TableDatabase(store);

        var schemaA = new TableSchema("TableA", [new ColumnDefinition("Val", DataType.Text)]);
        var schemaB = new TableSchema("TableB", [new ColumnDefinition("Val", DataType.Text)]);

        ITable tableA = db.CreateTable(schemaA);
        ITable tableB = db.CreateTable(schemaB);

        tableA.Insert(new Record("ValueForA"));

        Assert.Equal(1, tableA.Count);
        Assert.Equal(0, tableB.Count);

        tableB.Insert(new Record("ValueForB"));
        Assert.Equal(1, tableA.Count);
        Assert.Equal(1, tableB.Count);
    }

    [Fact]
    public void MalformedSerializedData_ThrowsInvalidDataException()
    {
        using IKeyValueStore store = new MemoryKeyValueStore();
        var schema = new TableSchema("CorruptTest", [new ColumnDefinition("V", DataType.Text)]);

        // 1. Truncated record payload
        Assert.Throws<InvalidDataException>(() => RecordSerializer.Deserialize([1, 2], 1L, schema));

        // 2. Wrong record magic header
        byte[] badMagic = [(byte)'X', (byte)'X', (byte)'X', (byte)'X', 0, 0, 0, 0];
        Assert.Throws<InvalidDataException>(() => RecordSerializer.Deserialize(badMagic, 1L, schema));

        // 3. Truncated catalog payload
        Assert.Throws<InvalidDataException>(() => TableMetadataSerializer.DeserializeCatalog([1, 2]));

        // 4. Truncated schema payload
        Assert.Throws<InvalidDataException>(() => TableMetadataSerializer.DeserializeSchema("CorruptTest", [1, 2]));
    }
}
