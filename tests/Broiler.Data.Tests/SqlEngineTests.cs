namespace Broiler.Data.Tests;

using System.Text;
using Broiler.Data.Core;
using Broiler.Data.File;
using Broiler.Data.Indexes;
using Broiler.Data.Memory;
using Broiler.Data.Query;
using Broiler.Data.Sql;
using Broiler.Data.Tables;
using Xunit;
using File = System.IO.File;
using Record = Broiler.Data.Tables.Record;

public class SqlEngineTests : IDisposable
{
    private readonly string _tempDirectory;

    public SqlEngineTests()
    {
        _tempDirectory = Path.Combine(Path.GetTempPath(), "broiler_sql_tests_" + Guid.NewGuid().ToString("N"));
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
                // Transient test cleanup
            }
        }
    }

    private string GetTempDbPath() =>
        Path.Combine(_tempDirectory, Guid.NewGuid().ToString("N") + ".bdf");

    [Fact]
    public void CreateTable_And_Insert_And_Select_Succeeds()
    {
        using IKeyValueStore store = new MemoryKeyValueStore();
        using var db = new TableDatabase(store);
        using var sql = new SqlEngine(db);

        sql.Execute("CREATE TABLE Users (Id INTEGER NOT NULL, Name TEXT NOT NULL, Age INTEGER);");

        SqlResult insertRes1 = sql.Execute("INSERT INTO Users VALUES (1, 'Alice', 30);");
        Assert.Equal(1, insertRes1.RowsAffected);
        Assert.Equal(1L, insertRes1.LastInsertedId);

        SqlResult insertRes2 = sql.Execute("INSERT INTO Users VALUES (2, 'Bob', 25);");
        Assert.Equal(1, insertRes2.RowsAffected);

        SqlResult selectRes = sql.Execute("SELECT * FROM Users;");
        var rows = selectRes.ToList();
        Assert.Equal(2, rows.Count);
        Assert.Equal("Alice", rows[0].GetString(1));
        Assert.Equal(30L, rows[0].GetInt64(2));
        Assert.Equal("Bob", rows[1].GetString(1));
        Assert.Equal(25L, rows[1].GetInt64(2));
    }

    [Fact]
    public void Insert_ExplicitColumns_MapsValuesAndNullsCorrectly()
    {
        using IKeyValueStore store = new MemoryKeyValueStore();
        using var db = new TableDatabase(store);
        using var sql = new SqlEngine(db);

        sql.Execute("CREATE TABLE Items (Id INTEGER NOT NULL, Title TEXT NOT NULL, Price REAL, Notes TEXT);");

        sql.Execute("INSERT INTO Items (Id, Title, Price) VALUES (10, 'Book', 19.99);");

        SqlResult selectRes = sql.Execute("SELECT Id, Title, Price, Notes FROM Items WHERE Id = 10;");
        Record r = Assert.Single(selectRes);
        Assert.Equal(10L, r.GetInt64(0));
        Assert.Equal("Book", r.GetString(1));
        Assert.Equal(19.99, r.GetDouble(2));
        Assert.True(r.IsNull(3));
    }

    [Fact]
    public void Select_Where_Comparisons_AllOperators()
    {
        using IKeyValueStore store = new MemoryKeyValueStore();
        using var db = new TableDatabase(store);
        using var sql = new SqlEngine(db);

        sql.Execute("CREATE TABLE Scores (Player TEXT NOT NULL, Points INTEGER NOT NULL);");
        sql.Execute("INSERT INTO Scores VALUES ('Alice', 100);");
        sql.Execute("INSERT INTO Scores VALUES ('Bob', 80);");
        sql.Execute("INSERT INTO Scores VALUES ('Charlie', 60);");

        // Equal
        Assert.Single(sql.Execute("SELECT * FROM Scores WHERE Points = 100;"));
        // Not Equal
        Assert.Equal(2, sql.Execute("SELECT * FROM Scores WHERE Points != 100;").Count());
        Assert.Equal(2, sql.Execute("SELECT * FROM Scores WHERE Points <> 100;").Count());
        // Greater Than
        Assert.Equal(2, sql.Execute("SELECT * FROM Scores WHERE Points > 60;").Count());
        // Greater Than or Equal
        Assert.Equal(3, sql.Execute("SELECT * FROM Scores WHERE Points >= 60;").Count());
        // Less Than
        Assert.Single(sql.Execute("SELECT * FROM Scores WHERE Points < 80;"));
        // Less Than or Equal
        Assert.Equal(2, sql.Execute("SELECT * FROM Scores WHERE Points <= 80;").Count());
        // Literal on left side: 80 = Points
        Assert.Single(sql.Execute("SELECT * FROM Scores WHERE 80 = Points;"));
    }

    [Fact]
    public void Select_Where_LogicalOperators_And_Or_Not()
    {
        using IKeyValueStore store = new MemoryKeyValueStore();
        using var db = new TableDatabase(store);
        using var sql = new SqlEngine(db);

        sql.Execute("CREATE TABLE Products (Name TEXT NOT NULL, Category TEXT NOT NULL, Price REAL NOT NULL);");
        sql.Execute("INSERT INTO Products VALUES ('P1', 'Electronics', 500.0);");
        sql.Execute("INSERT INTO Products VALUES ('P2', 'Electronics', 50.0);");
        sql.Execute("INSERT INTO Products VALUES ('P3', 'Books', 20.0);");

        // AND
        Assert.Single(sql.Execute("SELECT * FROM Products WHERE Category = 'Electronics' AND Price > 100.0;"));

        // OR
        Assert.Equal(2, sql.Execute("SELECT * FROM Products WHERE Category = 'Books' OR Price > 400.0;").Count());

        // NOT
        Assert.Equal(2, sql.Execute("SELECT * FROM Products WHERE NOT Category = 'Books';").Count());

        // Nested parentheses
        Assert.Single(sql.Execute("SELECT * FROM Products WHERE (Category = 'Electronics' AND Price < 100.0) OR Price > 1000.0;"));
    }

    [Fact]
    public void Select_Where_IsNull_And_IsNotNull()
    {
        using IKeyValueStore store = new MemoryKeyValueStore();
        using var db = new TableDatabase(store);
        using var sql = new SqlEngine(db);

        sql.Execute("CREATE TABLE Logs (Id INTEGER NOT NULL, Message TEXT, Level TEXT);");
        sql.Execute("INSERT INTO Logs VALUES (1, 'Started', 'INFO');");
        sql.Execute("INSERT INTO Logs VALUES (2, NULL, 'WARN');");
        sql.Execute("INSERT INTO Logs VALUES (3, 'Stopped', NULL);");

        // IS NULL
        var nullMessages = sql.Execute("SELECT * FROM Logs WHERE Message IS NULL;").ToList();
        Assert.Single(nullMessages);
        Assert.Equal(2L, nullMessages[0].GetInt64(0));

        // IS NOT NULL
        var notNullMessages = sql.Execute("SELECT * FROM Logs WHERE Message IS NOT NULL;").ToList();
        Assert.Equal(2, notNullMessages.Count);
    }

    [Fact]
    public void Select_OrderBy_AscendingAndDescending()
    {
        using IKeyValueStore store = new MemoryKeyValueStore();
        using var db = new TableDatabase(store);
        using var sql = new SqlEngine(db);

        sql.Execute("CREATE TABLE Students (Name TEXT NOT NULL, Grade INTEGER NOT NULL);");
        sql.Execute("INSERT INTO Students VALUES ('Charlie', 85);");
        sql.Execute("INSERT INTO Students VALUES ('Alice', 95);");
        sql.Execute("INSERT INTO Students VALUES ('Bob', 85);");

        // ASC
        var asc = sql.Execute("SELECT Name, Grade FROM Students ORDER BY Grade ASC, Name ASC;").ToList();
        Assert.Equal("Bob", asc[0].GetString(0));
        Assert.Equal("Charlie", asc[1].GetString(0));
        Assert.Equal("Alice", asc[2].GetString(0));

        // DESC
        var desc = sql.Execute("SELECT Name, Grade FROM Students ORDER BY Grade DESC, Name ASC;").ToList();
        Assert.Equal("Alice", desc[0].GetString(0));
        Assert.Equal("Bob", desc[1].GetString(0));
        Assert.Equal("Charlie", desc[2].GetString(0));
    }

    [Fact]
    public void Select_Limit_And_Offset()
    {
        using IKeyValueStore store = new MemoryKeyValueStore();
        using var db = new TableDatabase(store);
        using var sql = new SqlEngine(db);

        sql.Execute("CREATE TABLE Nums (Val INTEGER NOT NULL);");
        for (int i = 1; i <= 10; i++)
        {
            sql.Execute($"INSERT INTO Nums VALUES ({i});");
        }

        // Limit
        Assert.Equal(3, sql.Execute("SELECT * FROM Nums ORDER BY Val ASC LIMIT 3;").Count());

        // Offset & Limit
        var page = sql.Execute("SELECT * FROM Nums ORDER BY Val ASC LIMIT 2 OFFSET 4;").ToList();
        Assert.Equal(2, page.Count);
        Assert.Equal(5L, page[0].GetInt64(0));
        Assert.Equal(6L, page[1].GetInt64(0));
    }

    [Fact]
    public void Update_WithWhere_UpdatesTargetRecordsOnly()
    {
        using IKeyValueStore store = new MemoryKeyValueStore();
        using var db = new TableDatabase(store);
        using var sql = new SqlEngine(db);

        sql.Execute("CREATE TABLE Users (Id INTEGER NOT NULL, Status TEXT NOT NULL);");
        sql.Execute("INSERT INTO Users VALUES (1, 'pending');");
        sql.Execute("INSERT INTO Users VALUES (2, 'active');");
        sql.Execute("INSERT INTO Users VALUES (3, 'pending');");

        SqlResult res = sql.Execute("UPDATE Users SET Status = 'approved' WHERE Status = 'pending';");
        Assert.Equal(2, res.RowsAffected);

        var approved = sql.Execute("SELECT * FROM Users WHERE Status = 'approved';").ToList();
        Assert.Equal(2, approved.Count);

        var active = sql.Execute("SELECT * FROM Users WHERE Status = 'active';").ToList();
        Assert.Single(active);
    }

    [Fact]
    public void Update_WithoutWhere_UpdatesAllRecords()
    {
        using IKeyValueStore store = new MemoryKeyValueStore();
        using var db = new TableDatabase(store);
        using var sql = new SqlEngine(db);

        sql.Execute("CREATE TABLE Counters (Val INTEGER NOT NULL);");
        sql.Execute("INSERT INTO Counters VALUES (1);");
        sql.Execute("INSERT INTO Counters VALUES (2);");

        SqlResult res = sql.Execute("UPDATE Counters SET Val = 99;");
        Assert.Equal(2, res.RowsAffected);

        var all = sql.Execute("SELECT * FROM Counters;").ToList();
        Assert.All(all, r => Assert.Equal(99L, r.GetInt64(0)));
    }

    [Fact]
    public void Delete_WithWhere_DeletesTargetRecordsOnly()
    {
        using IKeyValueStore store = new MemoryKeyValueStore();
        using var db = new TableDatabase(store);
        using var sql = new SqlEngine(db);

        sql.Execute("CREATE TABLE Tasks (Id INTEGER NOT NULL, Completed BOOLEAN NOT NULL);");
        sql.Execute("INSERT INTO Tasks VALUES (1, TRUE);");
        sql.Execute("INSERT INTO Tasks VALUES (2, FALSE);");
        sql.Execute("INSERT INTO Tasks VALUES (3, TRUE);");

        SqlResult res = sql.Execute("DELETE FROM Tasks WHERE Completed = TRUE;");
        Assert.Equal(2, res.RowsAffected);

        var remaining = sql.Execute("SELECT * FROM Tasks;").ToList();
        var task = Assert.Single(remaining);
        Assert.Equal(2L, task.GetInt64(0));
    }

    [Fact]
    public void Delete_WithoutWhere_DeletesAllRecords()
    {
        using IKeyValueStore store = new MemoryKeyValueStore();
        using var db = new TableDatabase(store);
        using var sql = new SqlEngine(db);

        sql.Execute("CREATE TABLE Temp (Id INTEGER NOT NULL);");
        sql.Execute("INSERT INTO Temp VALUES (1);");
        sql.Execute("INSERT INTO Temp VALUES (2);");

        SqlResult res = sql.Execute("DELETE FROM Temp;");
        Assert.Equal(2, res.RowsAffected);

        Assert.Empty(sql.Execute("SELECT * FROM Temp;"));
    }

    [Fact]
    public void CreateIndex_And_DropIndex_WorksAndAcceleratesQueries()
    {
        using IKeyValueStore store = new MemoryKeyValueStore();
        using var db = new TableDatabase(store);
        using var indexManager = new IndexManager(db, store);
        using var sql = new SqlEngine(db, indexManager);

        sql.Execute("CREATE TABLE Employees (Id INTEGER NOT NULL, Dept TEXT NOT NULL);");
        sql.Execute("INSERT INTO Employees VALUES (1, 'Engineering');");
        sql.Execute("INSERT INTO Employees VALUES (2, 'Sales');");

        // Create index via SQL
        sql.Execute("CREATE INDEX idx_emp_dept ON Employees (Dept);");
        Assert.Contains("idx_emp_dept", indexManager.GetIndexNames());

        // Accelerated query uses the index
        var res = sql.Execute("SELECT * FROM Employees WHERE Dept = 'Engineering';");
        Assert.Equal("idx_emp_dept", res.UsedIndexName);
        Assert.Single(res);

        // Drop index via SQL
        sql.Execute("DROP INDEX idx_emp_dept;");
        Assert.DoesNotContain("idx_emp_dept", indexManager.GetIndexNames());

        // Subsequent query falls back to full table scan
        var resScan = sql.Execute("SELECT * FROM Employees WHERE Dept = 'Engineering';");
        Assert.Null(resScan.UsedIndexName);
        Assert.Single(resScan);
    }

    [Fact]
    public void SqlTransactions_Begin_Commit_Rollback()
    {
        using IKeyValueStore store = new MemoryKeyValueStore();
        using var db = new TableDatabase(store);
        using var sql = new SqlEngine(db);

        sql.Execute("CREATE TABLE Accounts (Id INTEGER NOT NULL, Balance REAL NOT NULL);");
        sql.Execute("INSERT INTO Accounts VALUES (1, 1000.0);");

        // 1. Transaction with Commit
        sql.Execute("BEGIN TRANSACTION;");
        Assert.True(sql.IsTransactionActive);
        sql.Execute("INSERT INTO Accounts VALUES (2, 500.0);");
        sql.Execute("UPDATE Accounts SET Balance = 900.0 WHERE Id = 1;");
        sql.Execute("COMMIT;");
        Assert.False(sql.IsTransactionActive);

        var accountsAfterCommit = sql.Execute("SELECT * FROM Accounts;").ToList();
        Assert.Equal(2, accountsAfterCommit.Count);

        // 2. Transaction with Rollback
        sql.Execute("BEGIN;");
        sql.Execute("INSERT INTO Accounts VALUES (3, 200.0);");
        sql.Execute("DELETE FROM Accounts WHERE Id = 1;");
        var uncommittedInTx = sql.Execute("SELECT * FROM Accounts;").ToList();
        Assert.Equal(2, uncommittedInTx.Count); // Id 2 and Id 3 (Id 1 was deleted in tx)
        Assert.DoesNotContain(uncommittedInTx, r => r.GetInt64(0) == 1L);
        Assert.Contains(uncommittedInTx, r => r.GetInt64(0) == 2L);
        Assert.Contains(uncommittedInTx, r => r.GetInt64(0) == 3L);
        sql.Execute("ROLLBACK;");

        var accountsAfterRollback = sql.Execute("SELECT * FROM Accounts;").ToList();
        Assert.Equal(2, accountsAfterRollback.Count); // Unchanged: accounts 1 and 2 exist
    }

    [Fact]
    public void EscapedStringLiterals_HandledCorrectly()
    {
        using IKeyValueStore store = new MemoryKeyValueStore();
        using var db = new TableDatabase(store);
        using var sql = new SqlEngine(db);

        sql.Execute("CREATE TABLE Quotes (Author TEXT NOT NULL, Quote TEXT NOT NULL);");

        // 'O''Reilly' and 'It''s fine'
        sql.Execute("INSERT INTO Quotes VALUES ('Tim O''Reilly', 'It''s open source!');");

        var res = sql.Execute("SELECT * FROM Quotes WHERE Author = 'Tim O''Reilly';");
        Record r = Assert.Single(res);
        Assert.Equal("Tim O'Reilly", r.GetString(0));
        Assert.Equal("It's open source!", r.GetString(1));
    }

    [Fact]
    public void BlobLiterals_HexEncoding_HandledCorrectly()
    {
        using IKeyValueStore store = new MemoryKeyValueStore();
        using var db = new TableDatabase(store);
        using var sql = new SqlEngine(db);

        sql.Execute("CREATE TABLE BinaryData (Id INTEGER NOT NULL, Data BLOB NOT NULL);");
        sql.Execute("INSERT INTO BinaryData VALUES (1, X'CAFEBABE');");

        var res = sql.Execute("SELECT * FROM BinaryData WHERE Id = 1;");
        Record r = Assert.Single(res);
        byte[] expected = [0xCA, 0xFE, 0xBA, 0xBE];
        Assert.Equal(expected, r.GetBlob(1));
    }

    [Fact]
    public void InvalidSql_ThrowsSqlParseException_WithDescriptiveMessage()
    {
        using IKeyValueStore store = new MemoryKeyValueStore();
        using var db = new TableDatabase(store);
        using var sql = new SqlEngine(db);

        // Invalid keyword / syntax
        Assert.Throws<SqlParseException>(() => sql.Execute("FOOBAR Users;"));

        // Incomplete statement
        Assert.Throws<SqlParseException>(() => sql.Execute("SELECT FROM;"));

        // Unterminated string literal
        Assert.Throws<SqlParseException>(() => sql.Execute("SELECT * FROM Users WHERE Name = 'unclosed;"));

        // Invalid comparison operator
        Assert.Throws<SqlParseException>(() => sql.Execute("SELECT * FROM Users WHERE Name !! 'test';"));
    }

    [Fact]
    public void UnknownTable_Or_UnknownColumn_ThrowsHelpfulError()
    {
        using IKeyValueStore store = new MemoryKeyValueStore();
        using var db = new TableDatabase(store);
        using var sql = new SqlEngine(db);

        sql.Execute("CREATE TABLE ValidTable (Col1 TEXT);");

        // Non-existent table
        Assert.Throws<KeyNotFoundException>(() => sql.Execute("SELECT * FROM NoSuchTable;"));

        // Non-existent column in SELECT
        Assert.Throws<ArgumentException>(() => sql.Execute("SELECT NonExistent FROM ValidTable;"));

        // Non-existent column in WHERE
        Assert.Throws<ArgumentException>(() => sql.Execute("SELECT * FROM ValidTable WHERE NonExistent = 1;"));
    }

    [Fact]
    public void TypeMismatch_ThrowsArgumentException()
    {
        using IKeyValueStore store = new MemoryKeyValueStore();
        using var db = new TableDatabase(store);
        using var sql = new SqlEngine(db);

        sql.Execute("CREATE TABLE StrictTypes (Num INTEGER NOT NULL);");

        // Incompatible string into integer column
        Assert.Throws<ArgumentException>(() => sql.Execute("INSERT INTO StrictTypes VALUES ('not_a_number');"));
    }

    [Fact]
    public void Persistence_SqlOperationsSurviveStoreReopening_WithFileKeyValueStore()
    {
        string dbPath = GetTempDbPath();

        // 1. Create table, insert data, and create index via SQL on file store
        using (var store = new FileKeyValueStore(dbPath))
        {
            using var db = new TableDatabase(store);
            using var indexManager = new IndexManager(db, store);
            using var sql = new SqlEngine(db, indexManager);

            sql.Execute("CREATE TABLE Customers (Id INTEGER NOT NULL, Name TEXT NOT NULL, City TEXT NOT NULL);");
            sql.Execute("INSERT INTO Customers VALUES (1, 'Alice', 'Berlin');");
            sql.Execute("INSERT INTO Customers VALUES (2, 'Bob', 'Munich');");
            sql.Execute("CREATE INDEX idx_city ON Customers (City);");
        }

        // 2. Reopen store, database, and index manager
        using (var store = new FileKeyValueStore(dbPath))
        {
            using var db = new TableDatabase(store);
            using var indexManager = new IndexManager(db, store);
            using var sql = new SqlEngine(db, indexManager);

            var result = sql.Execute("SELECT * FROM Customers WHERE City = 'Berlin';");
            Assert.Equal("idx_city", result.UsedIndexName);
            Record r = Assert.Single(result);
            Assert.Equal("Alice", r.GetString(1));
        }
    }

    [Fact]
    public void Equivalence_SqlResult_MatchesDirectApiResult_Identically()
    {
        using IKeyValueStore store = new MemoryKeyValueStore();
        using var db = new TableDatabase(store);
        using var indexManager = new IndexManager(db, store);
        using var sql = new SqlEngine(db, indexManager);

        sql.Execute("CREATE TABLE Products (Id INTEGER NOT NULL, Name TEXT NOT NULL, Price REAL NOT NULL);");
        for (int i = 1; i <= 20; i++)
        {
            sql.Execute(FormattableString.Invariant($"INSERT INTO Products VALUES ({i}, 'Prod_{i}', {i * 10.5});"));
        }
        sql.Execute("CREATE INDEX idx_price ON Products (Price);");

        // Execute via SQL
        var sqlResult = sql.Execute("SELECT Id, Name, Price FROM Products WHERE Price > 100.0 ORDER BY Price DESC LIMIT 5;").ToList();

        // Execute via Direct Query API
        ITable table = db.GetTable("Products");
        var directResult = Query.From("Products")
            .Select("Id", "Name", "Price")
            .Where("Price", ComparisonOperator.GreaterThan, 100.0)
            .OrderByDescending("Price")
            .Limit(5)
            .Execute(table, indexManager)
            .ToList();

        Assert.Equal(directResult.Count, sqlResult.Count);
        for (int i = 0; i < directResult.Count; i++)
        {
            Assert.Equal(directResult[i].Id, sqlResult[i].Id);
            Assert.Equal(directResult[i].Values, sqlResult[i].Values);
        }
    }

    [Fact]
    public void ExecuteScript_MultipleStatementsSeparatedBySemicolons()
    {
        using IKeyValueStore store = new MemoryKeyValueStore();
        using var db = new TableDatabase(store);
        using var sql = new SqlEngine(db);

        string script = """
            CREATE TABLE T (Id INTEGER NOT NULL);
            INSERT INTO T VALUES (1);
            INSERT INTO T VALUES (2);
            UPDATE T SET Id = 10 WHERE Id = 1;
            SELECT * FROM T ORDER BY Id ASC;
            """;

        var results = sql.ExecuteScript(script);
        Assert.Equal(5, results.Count);

        var selectResult = results[4].ToList();
        Assert.Equal(2, selectResult.Count);
        Assert.Equal(2L, selectResult[0].GetInt64(0));
        Assert.Equal(10L, selectResult[1].GetInt64(0));
    }
}
