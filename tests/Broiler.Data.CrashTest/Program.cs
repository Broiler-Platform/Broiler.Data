using Broiler.Data.File;
using Broiler.Data.Tables;

if (args.Length < 2)
{
    return 1;
}

string dbPath = args[0];
string action = args[1];

if (action.StartsWith("checkpoint-", StringComparison.Ordinal))
{
    string boundary = action["checkpoint-".Length..];
    if (!Enum.TryParse<CheckpointStage>(boundary, out var crashAt)) return 4;
    using var store = new FileKeyValueStore(dbPath);
    store.Checkpoint(stage =>
    {
        if (stage != crashAt) return;
        Console.WriteLine(boundary);
        Console.Out.Flush();
        Console.ReadLine();
        throw new InvalidOperationException("The parent should terminate the child at this boundary.");
    });
    return 3;
}

if (action.StartsWith("journal-", StringComparison.Ordinal))
{
    string boundary = action["journal-".Length..];
    bool instrumented = Enum.TryParse<JournalStage>(boundary, out var crashAt);
    using var journal = new FileKeyValueStore(dbPath, beforeSnapshotWrite: null, useJournal: true, journalFault: stage =>
    {
        if (instrumented && stage == crashAt) Pause();
    });
    using var transaction = journal.BeginTransaction();
    transaction.Put("first", [2]);
    transaction.Delete("old");
    if (args.Length == 3)
    {
        int length = int.Parse(args[2], System.Globalization.CultureInfo.InvariantCulture);
        if (length is < 1 or > 5 * 1024 * 1024) return 4;
        var binary = new byte[length];
        for (int i = 0; i < binary.Length; i++) binary[i] = (byte)(i % 251);
        transaction.Put("large", binary);
    }
    if (boundary == "BeforeAppend") Pause();
    transaction.Commit();
    if (boundary == "AfterPublication") Pause();
    return 3;

    void Pause()
    {
        Console.WriteLine(boundary);
        Console.Out.Flush();
        Console.ReadLine();
        throw new InvalidOperationException("The parent should terminate the child at this boundary.");
    }
}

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
