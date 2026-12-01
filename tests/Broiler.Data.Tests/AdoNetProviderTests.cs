namespace Broiler.Data.Tests;

using System.Data;
using System.Data.Common;
using System.Text;
using Broiler.Data.AdoNet;
using Xunit;
using File = System.IO.File;

public class AdoNetProviderTests : IDisposable
{
    private readonly string _tempDirectory;

    public AdoNetProviderTests()
    {
        _tempDirectory = Path.Combine(Path.GetTempPath(), "broiler_adonet_tests_" + Guid.NewGuid().ToString("N"));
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
                // Transient cleanup
            }
        }
    }

    private string GetTempDbPath() =>
        Path.Combine(_tempDirectory, Guid.NewGuid().ToString("N") + ".bdb");

    [Fact]
    public void ConnectionStringBuilder_ParsesCorrectly()
    {
        var builder1 = new BroilerConnectionStringBuilder();
        Assert.Equal(":memory:", builder1.DataSource);
        Assert.True(builder1.IsMemory);

        var builder2 = new BroilerConnectionStringBuilder("Data Source=test.bdb;");
        Assert.Equal("test.bdb", builder2.DataSource);
        Assert.False(builder2.IsMemory);

        var builder3 = new BroilerConnectionStringBuilder("DataSource=my.db");
        Assert.Equal("my.db", builder3.DataSource);

        var builder4 = new BroilerConnectionStringBuilder("Filename=custom.db");
        Assert.Equal("custom.db", builder4.DataSource);

        builder1.DataSource = "file.bdb";
        Assert.Equal("file.bdb", builder1.DataSource);
        Assert.False(builder1.IsMemory);
        Assert.Contains("file.bdb", builder1.ConnectionString);
    }

    [Fact]
    public void DbProviderFactory_CreatesInstances()
    {
        DbProviderFactory factory = BroilerFactory.Instance;
        Assert.NotNull(factory);

        DbConnection? conn = factory.CreateConnection();
        Assert.NotNull(conn);
        Assert.IsType<BroilerConnection>(conn);

        DbCommand? cmd = factory.CreateCommand();
        Assert.NotNull(cmd);
        Assert.IsType<BroilerCommand>(cmd);

        DbParameter? param = factory.CreateParameter();
        Assert.NotNull(param);
        Assert.IsType<BroilerParameter>(param);

        DbConnectionStringBuilder? csb = factory.CreateConnectionStringBuilder();
        Assert.NotNull(csb);
        Assert.IsType<BroilerConnectionStringBuilder>(csb);
    }

    [Fact]
    public void Connection_Lifecycle_OpenAndClose()
    {
        using var conn = new BroilerConnection("Data Source=:memory:");
        Assert.Equal(ConnectionState.Closed, conn.State);
        Assert.Equal(":memory:", conn.Database);
        Assert.Equal(":memory:", conn.DataSource);
        Assert.Equal("0.1.0-preview", conn.ServerVersion);

        conn.Open();
        Assert.Equal(ConnectionState.Open, conn.State);

        // Open when already open is a safe no-op
        conn.Open();
        Assert.Equal(ConnectionState.Open, conn.State);

        // Changing connection string while open throws
        Assert.Throws<InvalidOperationException>(() => conn.ConnectionString = "Data Source=other.bdb");

        conn.Close();
        Assert.Equal(ConnectionState.Closed, conn.State);

        // Changing connection string when closed succeeds
        conn.ConnectionString = "Data Source=other.bdb";
        Assert.Equal("other.bdb", conn.DataSource);
    }

    [Fact]
    public void ExecuteNonQuery_CreatesTable_InsertsUpdatesDeletes()
    {
        using var conn = new BroilerConnection("Data Source=:memory:");
        conn.Open();

        using var cmd = conn.CreateCommand();

        // 1. DDL: CREATE TABLE
        cmd.CommandText = "CREATE TABLE Employees (Id INTEGER NOT NULL, Name TEXT NOT NULL, Salary REAL);";
        int ddlResult = cmd.ExecuteNonQuery();
        Assert.Equal(0, ddlResult);

        // 2. DML: INSERT
        cmd.CommandText = "INSERT INTO Employees (Id, Name, Salary) VALUES (1, 'Alice', 75000.50);";
        int insertResult1 = cmd.ExecuteNonQuery();
        Assert.Equal(1, insertResult1);

        cmd.CommandText = "INSERT INTO Employees (Id, Name, Salary) VALUES (2, 'Bob', 50000.0);";
        int insertResult2 = cmd.ExecuteNonQuery();
        Assert.Equal(1, insertResult2);

        // 3. DML: UPDATE
        cmd.CommandText = "UPDATE Employees SET Salary = 80000.0 WHERE Id = 1;";
        int updateResult = cmd.ExecuteNonQuery();
        Assert.Equal(1, updateResult);

        // 4. DML: DELETE
        cmd.CommandText = "DELETE FROM Employees WHERE Id = 2;";
        int deleteResult = cmd.ExecuteNonQuery();
        Assert.Equal(1, deleteResult);
    }

    [Fact]
    public void ExecuteScalar_ReturnsFirstColumnOfFirstRow()
    {
        using var conn = new BroilerConnection("Data Source=:memory:");
        conn.Open();

        using var cmd = conn.CreateCommand();
        cmd.CommandText = "CREATE TABLE Items (Id INTEGER NOT NULL, Title TEXT NOT NULL, Price REAL);";
        cmd.ExecuteNonQuery();

        cmd.CommandText = "INSERT INTO Items (Id, Title, Price) VALUES (42, 'Widget', 19.99);";
        cmd.ExecuteNonQuery();

        cmd.CommandText = "INSERT INTO Items (Id, Title, Price) VALUES (43, 'Gadget', 29.99);";
        cmd.ExecuteNonQuery();

        // Scalar query returning first column
        cmd.CommandText = "SELECT Id, Title FROM Items ORDER BY Id ASC;";
        object? scalarVal = cmd.ExecuteScalar();
        Assert.NotNull(scalarVal);
        Assert.Equal(42L, Convert.ToInt64(scalarVal));

        // Scalar query returning single projected string
        cmd.CommandText = "SELECT Title FROM Items WHERE Id = 43;";
        object? scalarTitle = cmd.ExecuteScalar();
        Assert.Equal("Gadget", scalarTitle);

        // Scalar on empty query returns null
        cmd.CommandText = "SELECT Title FROM Items WHERE Id = 999;";
        object? emptyScalar = cmd.ExecuteScalar();
        Assert.Null(emptyScalar);
    }

    [Fact]
    public void ExecuteReader_ReadsData_And_TypedGetters()
    {
        byte[] sampleBytes = [0xDE, 0xAD, 0xBE, 0xEF];

        using var conn = new BroilerConnection("Data Source=:memory:");
        conn.Open();

        using var cmd = conn.CreateCommand();
        cmd.CommandText = "CREATE TABLE Products (Id INTEGER NOT NULL, Name TEXT NOT NULL, Price REAL NOT NULL, InStock BOOLEAN NOT NULL, Payload BLOB);";
        cmd.ExecuteNonQuery();

        cmd.CommandText = "INSERT INTO Products (Id, Name, Price, InStock, Payload) VALUES (1, 'Book', 12.50, TRUE, X'DEADBEEF');";
        cmd.ExecuteNonQuery();

        cmd.CommandText = "INSERT INTO Products (Id, Name, Price, InStock, Payload) VALUES (2, 'Pen', 1.99, FALSE, NULL);";
        cmd.ExecuteNonQuery();

        cmd.CommandText = "SELECT Id, Name, Price, InStock, Payload FROM Products ORDER BY Id ASC;";
        using BroilerDataReader reader = cmd.ExecuteReader();

        Assert.True(reader.HasRows);
        Assert.Equal(5, reader.FieldCount);
        Assert.Equal("Id", reader.GetName(0));
        Assert.Equal("Name", reader.GetName(1));
        Assert.Equal(0, reader.GetOrdinal("id"));
        Assert.Equal(1, reader.GetOrdinal("name"));
        Assert.Equal("Integer", reader.GetDataTypeName(0));
        Assert.Equal(typeof(long), reader.GetFieldType(0));
        Assert.Equal(typeof(string), reader.GetFieldType(1));
        Assert.Equal(typeof(double), reader.GetFieldType(2));
        Assert.Equal(typeof(bool), reader.GetFieldType(3));
        Assert.Equal(typeof(byte[]), reader.GetFieldType(4));

        // Row 1
        Assert.True(reader.Read());
        Assert.Equal(1L, reader.GetInt64(0));
        Assert.Equal(1, reader.GetInt32(0));
        Assert.Equal("Book", reader.GetString(1));
        Assert.Equal(12.50, reader.GetDouble(2));
        Assert.True(reader.GetBoolean(3));
        Assert.False(reader.IsDBNull(4));
        byte[] blob = reader.GetFieldValue<byte[]>(4);
        Assert.Equal(sampleBytes, blob);

        // Indexer access
        Assert.Equal(1L, Convert.ToInt64(reader[0]));
        Assert.Equal("Book", reader["Name"]);

        // Row 2
        Assert.True(reader.Read());
        Assert.Equal(2L, reader.GetInt64(0));
        Assert.Equal("Pen", reader.GetString(1));
        Assert.Equal(1.99, reader.GetDouble(2));
        Assert.False(reader.GetBoolean(3));
        Assert.True(reader.IsDBNull(4));
        Assert.Equal(DBNull.Value, reader[4]);

        // End of stream
        Assert.False(reader.Read());
    }

    [Fact]
    public void ExecuteReader_GetValues_And_IsDBNull()
    {
        using var conn = new BroilerConnection("Data Source=:memory:");
        conn.Open();

        using var cmd = conn.CreateCommand();
        cmd.CommandText = "CREATE TABLE Records (A INTEGER, B TEXT, C REAL);";
        cmd.ExecuteNonQuery();

        cmd.CommandText = "INSERT INTO Records (A, B, C) VALUES (10, NULL, 3.14);";
        cmd.ExecuteNonQuery();

        cmd.CommandText = "SELECT A, B, C FROM Records;";
        using BroilerDataReader reader = cmd.ExecuteReader();

        Assert.True(reader.Read());

        object[] values = new object[3];
        int count = reader.GetValues(values);
        Assert.Equal(3, count);
        Assert.Equal(10L, Convert.ToInt64(values[0]));
        Assert.Equal(DBNull.Value, values[1]);
        Assert.Equal(3.14, Convert.ToDouble(values[2]));

        Assert.False(reader.IsDBNull(0));
        Assert.True(reader.IsDBNull(1));
        Assert.False(reader.IsDBNull(2));
    }

    [Fact]
    public void ExecuteReader_GetBytes_And_GetChars()
    {
        byte[] raw = [10, 20, 30, 40, 50];

        using var conn = new BroilerConnection("Data Source=:memory:");
        conn.Open();

        using var cmd = conn.CreateCommand();
        cmd.CommandText = "CREATE TABLE Blobs (Data BLOB, TextCol TEXT);";
        cmd.ExecuteNonQuery();

        cmd.CommandText = "INSERT INTO Blobs (Data, TextCol) VALUES (X'0A141E2832', 'Hello World');";
        cmd.ExecuteNonQuery();

        cmd.CommandText = "SELECT Data, TextCol FROM Blobs;";
        using BroilerDataReader reader = cmd.ExecuteReader();
        Assert.True(reader.Read());

        // GetBytes buffer null query length
        long len = reader.GetBytes(0, 0, null, 0, 0);
        Assert.Equal(5, len);

        // GetBytes copy partial
        byte[] buffer = new byte[3];
        long copied = reader.GetBytes(0, 1, buffer, 0, 3);
        Assert.Equal(3, copied);
        Assert.Equal(20, buffer[0]);
        Assert.Equal(30, buffer[1]);
        Assert.Equal(40, buffer[2]);

        // GetChars buffer null query length
        long charLen = reader.GetChars(1, 0, null, 0, 0);
        Assert.Equal(11, charLen);

        // GetChars partial
        char[] charBuf = new char[5];
        long charsCopied = reader.GetChars(1, 6, charBuf, 0, 5);
        Assert.Equal(5, charsCopied);
        Assert.Equal("World", new string(charBuf));
    }

    [Fact]
    public void DataReader_ThrowsBeforeReadOrAfterEOF()
    {
        using var conn = new BroilerConnection("Data Source=:memory:");
        conn.Open();

        using var cmd = conn.CreateCommand();
        cmd.CommandText = "CREATE TABLE T (Id INTEGER);";
        cmd.ExecuteNonQuery();

        cmd.CommandText = "SELECT Id FROM T;";
        using BroilerDataReader reader = cmd.ExecuteReader();

        // Calling getters before Read() throws InvalidOperationException
        Assert.Throws<InvalidOperationException>(() => reader.GetInt64(0));

        Assert.False(reader.Read()); // Empty result set

        // Calling getters after EOF throws InvalidOperationException
        Assert.Throws<InvalidOperationException>(() => reader.GetInt64(0));

        reader.Close();
        Assert.True(reader.IsClosed);
        Assert.Throws<InvalidOperationException>(() => reader.Read());
    }

    [Fact]
    public void DataReader_DbEnumerator_Works()
    {
        using var conn = new BroilerConnection("Data Source=:memory:");
        conn.Open();

        using var cmd = conn.CreateCommand();
        cmd.CommandText = "CREATE TABLE Counter (Val INTEGER);";
        cmd.ExecuteNonQuery();

        for (int i = 1; i <= 3; i++)
        {
            cmd.CommandText = $"INSERT INTO Counter (Val) VALUES ({i});";
            cmd.ExecuteNonQuery();
        }

        cmd.CommandText = "SELECT Val FROM Counter ORDER BY Val ASC;";
        using BroilerDataReader reader = cmd.ExecuteReader();

        int iterated = 0;
        foreach (IDataRecord record in reader)
        {
            iterated++;
            Assert.Equal(iterated, Convert.ToInt32(record["Val"]));
        }
        Assert.Equal(3, iterated);
    }

    [Fact]
    public void Command_ParameterizedInsertAndQuery()
    {
        using var conn = new BroilerConnection("Data Source=:memory:");
        conn.Open();

        using var cmd = conn.CreateCommand();
        cmd.CommandText = "CREATE TABLE Users (Id INTEGER NOT NULL, Name TEXT NOT NULL, Score REAL, Active BOOLEAN);";
        cmd.ExecuteNonQuery();

        // Parameterized INSERT
        cmd.CommandText = "INSERT INTO Users (Id, Name, Score, Active) VALUES (@id, @name, @score, @active);";
        cmd.Parameters.Add(new BroilerParameter("@id", 100L));
        cmd.Parameters.Add(new BroilerParameter("@name", "Bob"));
        cmd.Parameters.Add(new BroilerParameter("@score", 98.6));
        cmd.Parameters.Add(new BroilerParameter("@active", true));

        int rows = cmd.ExecuteNonQuery();
        Assert.Equal(1, rows);

        // Parameterized SELECT with WHERE
        cmd.Parameters.Clear();
        cmd.CommandText = "SELECT Name, Score FROM Users WHERE Id = @id AND Active = @active;";
        cmd.Parameters.AddWithValue("@id", 100L);
        cmd.Parameters.AddWithValue("@active", true);

        using (BroilerDataReader reader = cmd.ExecuteReader())
        {
            Assert.True(reader.Read());
            Assert.Equal("Bob", reader.GetString(0));
            Assert.Equal(98.6, reader.GetDouble(1));
            Assert.False(reader.Read());
        }
    }

    [Fact]
    public void Command_ParameterNamePrefixTolerance()
    {
        using var conn = new BroilerConnection("Data Source=:memory:");
        conn.Open();

        using var cmd = conn.CreateCommand();
        cmd.CommandText = "CREATE TABLE Settings (Key TEXT NOT NULL, Value TEXT);";
        cmd.ExecuteNonQuery();

        // Parameter in SQL is @k, but parameter added without @
        cmd.CommandText = "INSERT INTO Settings (Key, Value) VALUES (@k, @v);";
        cmd.Parameters.Add(new BroilerParameter("k", "Theme"));
        cmd.Parameters.Add(new BroilerParameter("v", "Dark"));
        int inserted = cmd.ExecuteNonQuery();
        Assert.Equal(1, inserted);

        // Query with @k, parameter provided as @k
        cmd.Parameters.Clear();
        cmd.CommandText = "SELECT Value FROM Settings WHERE Key = @k;";
        cmd.Parameters.Add(new BroilerParameter("@k", "Theme"));

        object? val = cmd.ExecuteScalar();
        Assert.Equal("Dark", val);
    }

    [Fact]
    public void Command_NullParameter_DBNull()
    {
        using var conn = new BroilerConnection("Data Source=:memory:");
        conn.Open();

        using var cmd = conn.CreateCommand();
        cmd.CommandText = "CREATE TABLE Profiles (Id INTEGER NOT NULL, Bio TEXT);";
        cmd.ExecuteNonQuery();

        cmd.CommandText = "INSERT INTO Profiles (Id, Bio) VALUES (@id, @bio);";
        cmd.Parameters.Add(new BroilerParameter("@id", 1L));
        cmd.Parameters.Add(new BroilerParameter("@bio", DBNull.Value));
        int rows = cmd.ExecuteNonQuery();
        Assert.Equal(1, rows);

        cmd.Parameters.Clear();
        cmd.CommandText = "SELECT Bio FROM Profiles WHERE Id = @id;";
        cmd.Parameters.Add(new BroilerParameter("@id", 1L));

        using BroilerDataReader reader = cmd.ExecuteReader();
        Assert.True(reader.Read());
        Assert.True(reader.IsDBNull(0));
        Assert.Equal(DBNull.Value, reader[0]);
    }

    [Fact]
    public void Command_ThrowsOnUnboundParameter()
    {
        using var conn = new BroilerConnection("Data Source=:memory:");
        conn.Open();

        using var cmd = conn.CreateCommand();
        cmd.CommandText = "CREATE TABLE T (Id INTEGER);";
        cmd.ExecuteNonQuery();

        cmd.CommandText = "INSERT INTO T (Id) VALUES (@missing);";
        // Do not add @missing to Parameters
        Assert.ThrowsAny<Exception>(() => cmd.ExecuteNonQuery());
    }

    [Fact]
    public void Transaction_Commit_PersistsChanges()
    {
        using var conn = new BroilerConnection("Data Source=:memory:");
        conn.Open();

        using var cmd = conn.CreateCommand();
        cmd.CommandText = "CREATE TABLE Accounts (Id INTEGER NOT NULL, Balance REAL NOT NULL);";
        cmd.ExecuteNonQuery();

        cmd.CommandText = "INSERT INTO Accounts (Id, Balance) VALUES (1, 1000.0);";
        cmd.ExecuteNonQuery();

        // Begin transaction
        using (BroilerTransaction tx = conn.BeginTransaction())
        {
            cmd.Transaction = tx;

            cmd.CommandText = "UPDATE Accounts SET Balance = 800.0 WHERE Id = 1;";
            cmd.ExecuteNonQuery();

            cmd.CommandText = "INSERT INTO Accounts (Id, Balance) VALUES (2, 200.0);";
            cmd.ExecuteNonQuery();

            tx.Commit();
        }

        // Verify committed changes
        cmd.Transaction = null;
        cmd.CommandText = "SELECT Balance FROM Accounts WHERE Id = 1;";
        Assert.Equal(800.0, Convert.ToDouble(cmd.ExecuteScalar()));

        cmd.CommandText = "SELECT Balance FROM Accounts WHERE Id = 2;";
        Assert.Equal(200.0, Convert.ToDouble(cmd.ExecuteScalar()));
    }

    [Fact]
    public void Transaction_Rollback_DiscardsChanges()
    {
        using var conn = new BroilerConnection("Data Source=:memory:");
        conn.Open();

        using var cmd = conn.CreateCommand();
        cmd.CommandText = "CREATE TABLE Wallets (Id INTEGER NOT NULL, Amount REAL NOT NULL);";
        cmd.ExecuteNonQuery();

        cmd.CommandText = "INSERT INTO Wallets (Id, Amount) VALUES (1, 500.0);";
        cmd.ExecuteNonQuery();

        // Begin transaction and rollback
        using (BroilerTransaction tx = conn.BeginTransaction())
        {
            cmd.Transaction = tx;

            cmd.CommandText = "UPDATE Wallets SET Amount = 0.0 WHERE Id = 1;";
            cmd.ExecuteNonQuery();

            cmd.CommandText = "INSERT INTO Wallets (Id, Amount) VALUES (2, 999.0);";
            cmd.ExecuteNonQuery();

            tx.Rollback();
        }

        cmd.Transaction = null;
        // Verify changes discarded
        cmd.CommandText = "SELECT Amount FROM Wallets WHERE Id = 1;";
        Assert.Equal(500.0, Convert.ToDouble(cmd.ExecuteScalar()));

        cmd.CommandText = "SELECT Amount FROM Wallets WHERE Id = 2;";
        Assert.Null(cmd.ExecuteScalar());
    }

    [Fact]
    public void Transaction_DisposeWithoutCommit_RollsBack()
    {
        using var conn = new BroilerConnection("Data Source=:memory:");
        conn.Open();

        using var cmd = conn.CreateCommand();
        cmd.CommandText = "CREATE TABLE Audit (Log TEXT);";
        cmd.ExecuteNonQuery();

        using (BroilerTransaction tx = conn.BeginTransaction())
        {
            cmd.Transaction = tx;
            cmd.CommandText = "INSERT INTO Audit (Log) VALUES ('Uncommitted Log');";
            cmd.ExecuteNonQuery();
            // Dispose without Commit -> Rollback
        }

        cmd.Transaction = null;
        cmd.CommandText = "SELECT Log FROM Audit;";
        Assert.Null(cmd.ExecuteScalar());
    }

    [Fact]
    public void Transaction_CommandWithoutTransaction_ThrowsWhenTransactionActive()
    {
        using var conn = new BroilerConnection("Data Source=:memory:");
        conn.Open();

        using var cmd = conn.CreateCommand();
        cmd.CommandText = "CREATE TABLE T (Id INTEGER);";
        cmd.ExecuteNonQuery();

        using BroilerTransaction tx = conn.BeginTransaction();

        // Attempting to execute cmd without cmd.Transaction assigned throws
        cmd.CommandText = "INSERT INTO T (Id) VALUES (1);";
        Assert.Throws<InvalidOperationException>(() => cmd.ExecuteNonQuery());

        tx.Rollback();
    }

    [Fact]
    public void Transaction_ParallelTransactions_Throws()
    {
        using var conn = new BroilerConnection("Data Source=:memory:");
        conn.Open();

        using BroilerTransaction tx1 = conn.BeginTransaction();
        Assert.Throws<InvalidOperationException>(() => conn.BeginTransaction());

        tx1.Rollback();
    }

    [Fact]
    public void FilePersistence_PersistsAcrossReopening()
    {
        string dbPath = GetTempDbPath();

        // Session 1: Create table and insert records
        using (var conn = new BroilerConnection($"Data Source={dbPath};"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "CREATE TABLE Messages (Id INTEGER NOT NULL, Subject TEXT NOT NULL, Read BOOLEAN NOT NULL);";
            cmd.ExecuteNonQuery();

            cmd.CommandText = "INSERT INTO Messages (Id, Subject, Read) VALUES (@id, @subj, @read);";
            cmd.Parameters.Add(new BroilerParameter("@id", 1L));
            cmd.Parameters.Add(new BroilerParameter("@subj", "Welcome to Broiler"));
            cmd.Parameters.Add(new BroilerParameter("@read", true));
            cmd.ExecuteNonQuery();

            conn.Close();
        }

        // Session 2: Reopen file database and verify data
        using (var conn2 = new BroilerConnection($"Data Source={dbPath};"))
        {
            conn2.Open();
            using var cmd2 = conn2.CreateCommand();
            cmd2.CommandText = "SELECT Id, Subject, Read FROM Messages WHERE Id = @id;";
            cmd2.Parameters.Add(new BroilerParameter("@id", 1L));

            using BroilerDataReader reader = cmd2.ExecuteReader();
            Assert.True(reader.Read());
            Assert.Equal(1L, reader.GetInt64(0));
            Assert.Equal("Welcome to Broiler", reader.GetString(1));
            Assert.True(reader.GetBoolean(2));
            Assert.False(reader.Read());

            conn2.Close();
        }

        // Clean up
        if (File.Exists(dbPath))
        {
            File.Delete(dbPath);
        }
    }

    [Fact]
    public void StandardDbInterfaces_FullWorkflow()
    {
        // Testing completely through abstract DbConnection, DbCommand, DbDataReader, DbParameter, DbTransaction
        DbProviderFactory factory = BroilerFactory.Instance;

        using DbConnection conn = factory.CreateConnection()!;
        conn.ConnectionString = "Data Source=:memory:";
        conn.Open();

        using DbCommand cmd = conn.CreateCommand();
        cmd.CommandText = "CREATE TABLE Customers (Id INTEGER NOT NULL, Name TEXT NOT NULL, Balance REAL);";
        cmd.ExecuteNonQuery();

        using DbTransaction tx = conn.BeginTransaction();
        cmd.Transaction = tx;

        cmd.CommandText = "INSERT INTO Customers (Id, Name, Balance) VALUES (@id, @name, @bal);";
        DbParameter p1 = cmd.CreateParameter();
        p1.ParameterName = "@id";
        p1.Value = 10L;
        cmd.Parameters.Add(p1);

        DbParameter p2 = cmd.CreateParameter();
        p2.ParameterName = "@name";
        p2.Value = "Alice";
        cmd.Parameters.Add(p2);

        DbParameter p3 = cmd.CreateParameter();
        p3.ParameterName = "@bal";
        p3.Value = 1500.75;
        cmd.Parameters.Add(p3);

        int affected = cmd.ExecuteNonQuery();
        Assert.Equal(1, affected);

        tx.Commit();

        // Query back through DbDataReader
        cmd.Transaction = null;
        cmd.Parameters.Clear();
        cmd.CommandText = "SELECT Id, Name, Balance FROM Customers WHERE Id = @id;";
        DbParameter queryParam = cmd.CreateParameter();
        queryParam.ParameterName = "@id";
        queryParam.Value = 10L;
        cmd.Parameters.Add(queryParam);

        using DbDataReader reader = cmd.ExecuteReader();
        Assert.True(reader.Read());
        Assert.Equal(10L, reader.GetInt64(0));
        Assert.Equal("Alice", reader.GetString(1));
        Assert.Equal(1500.75, reader.GetDouble(2));
        Assert.False(reader.Read());

        conn.Close();
    }
}
