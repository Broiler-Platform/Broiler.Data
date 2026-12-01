# MVP-2 Specification: Tables & Typed Records

## 1. Overview and Objective

**MVP-2** introduces a structured, table-oriented data layer to `Broiler.Data` via `Broiler.Data.Tables`. It composes on top of the minimal `IKeyValueStore` contract without modifying or referencing concrete storage engine implementations (`MemoryKeyValueStore` or `FileKeyValueStore`).

The table layer provides named tables, explicit typed column schemas, nullable/non-nullable columns, stable auto-incrementing record IDs, deterministic binary serialization, schema validation, and table/record enumeration.

---

## 2. Core Concepts and Public API

### Data Types
Supported primitive types (`DataType` enum):
- `Integer`: 64-bit signed integer (`System.Int64`)
- `Real`: 64-bit double-precision IEEE 754 floating point (`System.Double`)
- `Text`: UTF-8 encoded string (`System.String`)
- `Blob`: Binary byte array (`System.Byte[]`)
- `Boolean`: 1-byte boolean (`System.Boolean`)

### Column and Schema Definitions
- `ColumnDefinition`: Defines column `Name`, `DataType`, and `IsNullable` flag.
- `TableSchema`: Named collection of unique, non-empty `ColumnDefinition` instances.

### Records
- `Record`: Represents a typed row with an assigned stable `long Id` and array of `object?` values matching the schema.
- Includes typed accessors (`GetInt64`, `GetDouble`, `GetString`, `GetBlob`, `GetBoolean`, `IsNull`) and indexed property lookups.

### Database and Table Contracts
```csharp
namespace Broiler.Data.Tables;

public interface ITable
{
    string Name { get; }
    TableSchema Schema { get; }
    long Count { get; }

    long Insert(Record record);
    Record Get(long recordId);
    bool TryGet(long recordId, [NotNullWhen(true)] out Record? record);
    bool Update(long recordId, Record record);
    bool Delete(long recordId);
    bool Contains(long recordId);

    IEnumerable<Record> EnumerateRecords();
    IEnumerable<long> GetRecordIds();
}

public sealed class TableDatabase : IDisposable
{
    public TableDatabase(IKeyValueStore store);

    public ITable CreateTable(TableSchema schema);
    public ITable GetTable(string tableName);
    public bool TryGetTable(string tableName, [NotNullWhen(true)] out ITable? table);
    public bool TableExists(string tableName);
    public bool DropTable(string tableName);
    public IReadOnlyList<string> GetTableNames();
    public IEnumerable<ITable> EnumerateTables();
}
```

---

## 3. Storage Architecture and Key Namespaces

To prevent collisions between system metadata, table definitions, and records, all keys stored in `IKeyValueStore` use strict, prefixed namespaces:

| Component | Key Format | Description |
| :--- | :--- | :--- |
| **Catalog** | `sys.catalog.tables` | Stores the serialized list of all active table names |
| **Table Metadata** | `sys.table.{tableName}` | Stores table schema, column definitions, `NextRecordId`, and active record ID list |
| **Record Data** | `data.{tableName}.rec.{recordId}` | Stores the serialized binary representation of a single record |

---

## 4. Deterministic Binary Serialization Formats

### 4.1. Record Binary Format (`"REC1"`)
```
+-------------------------------------------------------------+
| Magic: "REC1" (0x52, 0x45, 0x43, 0x31) (4 bytes)            |
+-------------------------------------------------------------+
| Null Bitmap: ((ColumnCount + 7) / 8) bytes                  |
|   Bit i is 1 if Column i is null; 0 if non-null             |
+-------------------------------------------------------------+
| Non-Null Values (ordered by column index):                  |
|   - Integer: 8 bytes (int64, little-endian)                 |
|   - Real:    8 bytes (double, little-endian)                |
|   - Text:    4 bytes (int32 length) + UTF-8 payload bytes   |
|   - Blob:    4 bytes (int32 length) + binary bytes          |
|   - Boolean: 1 byte (0 = false, 1 = true)                   |
+-------------------------------------------------------------+
```

### 4.2. Table Metadata Binary Format (`"SCH1"`)
```
+-------------------------------------------------------------+
| Magic: "SCH1" (0x53, 0x43, 0x48, 0x31) (4 bytes)            |
+-------------------------------------------------------------+
| Column Count: int32 (4 bytes)                               |
+-------------------------------------------------------------+
| For each column:                                            |
|   - Name Length: int32 (4 bytes) + UTF-8 string bytes       |
|   - Data Type:   1 byte (enum value)                        |
|   - Is Nullable: 1 byte (0 = false, 1 = true)               |
+-------------------------------------------------------------+
| Next Record ID: int64 (8 bytes, monotonic counter)          |
+-------------------------------------------------------------+
| Active Record Count: int32 (4 bytes)                        |
+-------------------------------------------------------------+
| Active Record IDs: RecordCount * int64 (8 bytes each)       |
+-------------------------------------------------------------+
```

### 4.3. Catalog Binary Format (`"CAT1"`)
```
+-------------------------------------------------------------+
| Magic: "CAT1" (0x43, 0x41, 0x54, 0x31) (4 bytes)            |
+-------------------------------------------------------------+
| Table Count: int32 (4 bytes)                                |
+-------------------------------------------------------------+
| For each table:                                             |
|   - Table Name Length: int32 (4 bytes) + UTF-8 string bytes |
+-------------------------------------------------------------+
```

---

## 5. Storage Abstraction Limitations & Design Rationale

### Storage Interface Limitations
The underlying `IKeyValueStore` interface provides point lookups (`Get`, `Put`, `Delete`, `Contains`), but explicitly does **not** provide:
1. Native key range enumeration (e.g. `Scan(prefix)`).
2. Multi-key atomic transactions.

### Evaluation of Alternatives
- *Alternative A: Adding Range/Scan to `IKeyValueStore`.*
  - *Evaluation:* Modifying `IKeyValueStore` would break backward compatibility with the MVP-0/MVP-1 storage engines and introduce speculative complexity before persistent index engines exist.
- *Alternative B: Catalog & Record ID Tracking in Table Metadata (Chosen).*
  - *Evaluation:* In relational engines, tables and schemas are tracked in system catalog metadata. Storing table schemas and active record IDs in `sys.catalog.tables` and `sys.table.{tableName}` allows the table layer to work against *any* standard key-value store, whether in-memory, file-backed, or remote, while keeping all existing projects unmodified.

---

## 6. Consistency and Failure Ordering

Because underlying key-value stores do not support multi-key atomic transactions, mutations follow an explicit ordering to prevent dangling references or corrupt state:

1. **Insert:**
   - Step 1: Write record payload to `data.{table}.rec.{newId}`.
   - Step 2: Update and write table metadata with `newId` in active IDs and incremented `NextRecordId`.
   - *Failure safety:* If interrupted between Step 1 and Step 2, the table metadata does not reference the orphaned record, maintaining catalog consistency upon reopening.
2. **Delete:**
   - Step 1: Remove `recordId` from active IDs in table metadata and save metadata.
   - Step 2: Delete `data.{table}.rec.{recordId}` from the store.
   - *Failure safety:* If interrupted between Step 1 and Step 2, the record is already omitted from the table metadata and will not be enumerated or accessible.
3. **Update:**
   - Single-key overwrite on `data.{table}.rec.{recordId}`.

---

## 7. Schema Evolution Limitations

In MVP-2:
- Column schemas are immutable after creation.
- Adding, renaming, or modifying column types on existing tables is a non-goal for MVP-2 and reserved for future schema evolution milestones.

---

## 8. Usage Example

```csharp
using Broiler.Data.File;
using Broiler.Data.Tables;

// 1. Open storage and database
using var store = new FileKeyValueStore("app.bdf");
using var db = new TableDatabase(store);

// 2. Define schema
var schema = new TableSchema("Users",
[
    new ColumnDefinition("Id", DataType.Integer),
    new ColumnDefinition("Username", DataType.Text),
    new ColumnDefinition("Balance", DataType.Real),
    new ColumnDefinition("Avatar", DataType.Blob, isNullable: true),
    new ColumnDefinition("IsActive", DataType.Boolean)
]);

// 3. Create table
ITable table = db.CreateTable(schema);

// 4. Insert record
long userId = table.Insert(new Record(0L, "alice", 150.75, null, true));

// 5. Retrieve record
Record record = table.Get(userId);
Console.WriteLine($"User: {record.GetString(1)}, Balance: {record.GetDouble(2)}");

// 6. Update record
table.Update(userId, new Record(userId, "alice_smith", 200.00, null, true));

// 7. Enumerate records
foreach (Record r in table.EnumerateRecords())
{
    Console.WriteLine($"Record #{r.Id}: {r.GetString(1)}");
}
```
