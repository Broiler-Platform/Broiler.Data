namespace Broiler.Data.IntegrationTests;

using System.Data;
using System.Data.Common;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using Broiler.Data.AdoNet;
using Broiler.Data.Core;
using Broiler.Data.File;
using Broiler.Data.Sql;
using Xunit;
using File = System.IO.File;

public class FailureAndRecoveryTests : IDisposable
{
    private readonly string _testDirectory;

    public FailureAndRecoveryTests()
    {
        _testDirectory = Path.Combine(Path.GetTempPath(), "broiler_failures_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_testDirectory);
    }

    public void Dispose()
    {
        if (Directory.Exists(_testDirectory))
        {
            try
            {
                Directory.Delete(_testDirectory, recursive: true);
            }
            catch
            {
                // Transient cleanup
            }
        }
    }

    private string GetDbPath(string fileName = "fail_test.bdb") =>
        Path.Combine(_testDirectory, fileName);

    [Fact]
    public void InvalidSql_ThrowsParseException()
    {
        using var conn = new BroilerConnection("Data Source=:memory:");
        conn.Open();

        using var cmd = conn.CreateCommand();

        // Syntax error: gibberish keyword
        cmd.CommandText = "FOOBAR TABLE Foo;";
        Assert.Throws<SqlParseException>(() => cmd.ExecuteNonQuery());

        // Syntax error: missing right parenthesis
        cmd.CommandText = "CREATE TABLE T (Id INTEGER NOT NULL, Name TEXT;";
        Assert.Throws<SqlParseException>(() => cmd.ExecuteNonQuery());

        // Syntax error: missing values list
        cmd.CommandText = "INSERT INTO T VALUES;";
        Assert.Throws<SqlParseException>(() => cmd.ExecuteNonQuery());

        // Syntax error: incomplete WHERE clause
        cmd.CommandText = "SELECT * FROM T WHERE;";
        Assert.Throws<SqlParseException>(() => cmd.ExecuteReader());
    }

    [Fact]
    public void MissingTable_ThrowsDescriptiveException()
    {
        using var conn = new BroilerConnection("Data Source=:memory:");
        conn.Open();

        using var cmd = conn.CreateCommand();

        // Querying non-existent table
        cmd.CommandText = "SELECT * FROM NoSuchTable;";
        Assert.Throws<KeyNotFoundException>(() => cmd.ExecuteReader());

        // Updating non-existent table
        cmd.CommandText = "UPDATE NoSuchTable SET X = 1;";
        Assert.Throws<KeyNotFoundException>(() => cmd.ExecuteNonQuery());

        // Deleting from non-existent table
        cmd.CommandText = "DELETE FROM NoSuchTable WHERE Id = 1;";
        Assert.Throws<KeyNotFoundException>(() => cmd.ExecuteNonQuery());
    }

    [Fact]
    public void InvalidSchema_ThrowsOnDuplicateColumnsOrTables()
    {
        using var conn = new BroilerConnection("Data Source=:memory:");
        conn.Open();

        using var cmd = conn.CreateCommand();

        // Duplicate column names in CREATE TABLE
        cmd.CommandText = "CREATE TABLE DupCols (ColA INTEGER, ColA TEXT);";
        Assert.Throws<SqlParseException>(() => cmd.ExecuteNonQuery());

        // Duplicate table name
        cmd.CommandText = "CREATE TABLE TableX (Id INTEGER);";
        cmd.ExecuteNonQuery();

        cmd.CommandText = "CREATE TABLE TableX (Id INTEGER);";
        Assert.Throws<InvalidOperationException>(() => cmd.ExecuteNonQuery());
    }

    [Fact]
    public void InvalidParameters_ThrowsOnMissingOrUnbound()
    {
        using var conn = new BroilerConnection("Data Source=:memory:");
        conn.Open();

        using var cmd = conn.CreateCommand();
        cmd.CommandText = "CREATE TABLE Items (Id INTEGER, Code TEXT);";
        cmd.ExecuteNonQuery();

        // Parameter in SQL but absent in Parameters collection
        cmd.CommandText = "INSERT INTO Items (Id, Code) VALUES (@id, @missingParam);";
        cmd.Parameters.Add(new BroilerParameter("@id", 1L));

        Assert.Throws<KeyNotFoundException>(() => cmd.ExecuteNonQuery());
    }

    [Fact]
    public void MalformedDatabase_InvalidMagicHeader_ThrowsInvalidDataException()
    {
        string path = GetDbPath("bad_magic.bdb");

        // Write file with wrong magic header
        byte[] payload = [(byte)'N', (byte)'O', (byte)'P', (byte)'E', 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, (byte)'E', (byte)'N', (byte)'D', (byte)'F'];
        byte[] hash = SHA256.HashData(payload);
        byte[] complete = [.. payload, .. hash];
        File.WriteAllBytes(path, complete);

        using var conn = new BroilerConnection($"Data Source={path};");
        Assert.Throws<InvalidDataException>(() => conn.Open());
    }

    [Fact]
    public void MalformedDatabase_TruncatedFile_ThrowsInvalidDataException()
    {
        string path = GetDbPath("truncated.bdb");

        // Write insufficient bytes (< minimum 52 bytes)
        File.WriteAllBytes(path, [1, 2, 3, 4, 5, 6]);

        using var conn = new BroilerConnection($"Data Source={path};");
        Assert.Throws<InvalidDataException>(() => conn.Open());
    }

    [Fact]
    public void MalformedDatabase_CorruptedChecksum_ThrowsInvalidDataException()
    {
        string path = GetDbPath("tampered.bdb");

        // 1. Create a valid database
        using (var conn = new BroilerConnection($"Data Source={path};"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "CREATE TABLE Data (Val TEXT); INSERT INTO Data VALUES ('Secure');";
            cmd.ExecuteNonQuery();
            conn.Close();
        }

        // 2. Tamper with a content byte in the file without updating checksum
        byte[] fileBytes = File.ReadAllBytes(path);
        fileBytes[10] = (byte)(fileBytes[10] ^ 0xFF); // Flip bits
        File.WriteAllBytes(path, fileBytes);

        // 3. Opening tampered file must detect checksum mismatch
        using (var conn = new BroilerConnection($"Data Source={path};"))
        {
            var ex = Assert.Throws<InvalidDataException>(() => conn.Open());
            Assert.Contains("Checksum mismatch", ex.Message);
        }
    }

    [Fact]
    public void Disposal_DuringActiveTransaction_RollsBackAndReleasesLock()
    {
        string path = GetDbPath("dispose_tx.bdb");
        string lockPath = path + ".lock";

        // Open connection and begin transaction
        var conn = new BroilerConnection($"Data Source={path};");
        conn.Open();

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "CREATE TABLE Status (Id INTEGER, Note TEXT);";
            cmd.ExecuteNonQuery();
        }

        var tx = conn.BeginTransaction();
        using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = "INSERT INTO Status VALUES (1, 'PendingUncommitted');";
            cmd.ExecuteNonQuery();
        }

        // Abruptly dispose connection without commit
        conn.Dispose();

        // Lock file must be cleaned up
        Assert.False(File.Exists(lockPath), "Lock file must be released on connection dispose.");

        // Reopen to verify transaction was cleanly rolled back
        using (var conn2 = new BroilerConnection($"Data Source={path};"))
        {
            conn2.Open();
            using var cmd2 = conn2.CreateCommand();
            cmd2.CommandText = "SELECT COUNT(Id) FROM Status;";
            cmd2.CommandText = "SELECT Note FROM Status WHERE Id = 1;";
            Assert.Null(cmd2.ExecuteScalar());
        }
    }

    [Fact]
    public void ConcurrentFileLocking_SecondInstanceBlocked()
    {
        string path = GetDbPath("locked_exclusive.bdb");

        using var conn1 = new BroilerConnection($"Data Source={path};");
        conn1.Open();

        using var conn2 = new BroilerConnection($"Data Source={path};");
        // Attempting to open second connection to same file throws IOException due to exclusive lock
        Assert.Throws<IOException>(() => conn2.Open());
    }

    [Fact]
    public void InvalidIndexMetadata_CatalogRecoversGracefully()
    {
        string path = GetDbPath("corrupt_index_meta.bdb");

        // 1. Create table and index
        using (var conn = new BroilerConnection($"Data Source={path};"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "CREATE TABLE Accounts (Id INTEGER, Email TEXT);";
            cmd.ExecuteNonQuery();
            cmd.CommandText = "CREATE INDEX idx_email ON Accounts (Email);";
            cmd.ExecuteNonQuery();
            cmd.CommandText = "INSERT INTO Accounts VALUES (1, 'test@example.com');";
            cmd.ExecuteNonQuery();
            conn.Close();
        }

        // 2. Open underlying store and corrupt the index metadata key
        using (var store = new FileKeyValueStore(path))
        {
            // Corrupt the metadata entry for idx_email
            store.Put("sys.index.idx_email", [0x00, 0x01, 0x02]); // Invalid serialized metadata
        }

        // 3. Reopening connection: TableDatabase & IndexManager must recover gracefully
        // The corrupted index is skipped, table remains fully queryable via full scan
        using (var conn2 = new BroilerConnection($"Data Source={path};"))
        {
            conn2.Open();
            using var cmd2 = conn2.CreateCommand();
            cmd2.CommandText = "SELECT Id FROM Accounts WHERE Email = 'test@example.com';";
            object? res = cmd2.ExecuteScalar();
            Assert.NotNull(res);
            Assert.Equal(1L, Convert.ToInt64(res));
        }
    }
}
