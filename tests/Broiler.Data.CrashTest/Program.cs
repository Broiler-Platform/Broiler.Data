using Broiler.Data.File;
using Broiler.Data.Tables;

if (args.Length < 2)
{
    return 1;
}

string dbPath = args[0];
string action = args[1];

try
{
    using var store = new FileKeyValueStore(dbPath);
    using var db = new TableDatabase(store);

    var schema = new TableSchema("CrashTable", [new ColumnDefinition("Val", DataType.Text)]);
    ITable table = db.TableExists("CrashTable") ? db.GetTable("CrashTable") : db.CreateTable(schema);

    using var tx = db.BeginTransaction();
    tx.Insert("CrashTable", new Record("staged_value_1"));
    tx.Insert("CrashTable", new Record("staged_value_2"));

    if (action == "crash-uncommitted")
    {
        // Abruptly terminate process without calling Commit or Dispose
        Environment.FailFast("Simulated process crash prior to transaction commit.");
    }
    else if (action == "crash-committed")
    {
        tx.Commit();
        // Abruptly terminate process immediately after commit
        Environment.FailFast("Simulated process crash immediately after transaction commit.");
    }
}
catch
{
    return 2;
}

return 0;
