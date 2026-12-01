namespace Broiler.Data.IntegrationTests;

using System.Data;
using System.Data.Common;
using System.Text;
using Broiler.Data.AdoNet;
using Xunit;
using File = System.IO.File;

public class EndToEndValidationTests : IDisposable
{
    private readonly string _testDirectory;

    public EndToEndValidationTests()
    {
        _testDirectory = Path.Combine(Path.GetTempPath(), "broiler_e2e_" + Guid.NewGuid().ToString("N"));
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
                // Transient test cleanup
            }
        }
    }

    private string GetDbPath(string fileName = "test.bdb") =>
        Path.Combine(_testDirectory, fileName);

    [Fact]
    public void FullDatabaseLifecycle_EndToEnd_Through_AdoNet()
    {
        string dbPath = GetDbPath("lifecycle.bdb");
        string lockPath = dbPath + ".lock";

        byte[] rawAttachmentBytes = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0xFF, 0x00];
        string unicodeBody = "Guten Tag! こんにちは 世界 🌍 — Unicode email body text with emoji and Cyrillic: Привет мир.";

        // ====================================================================
        // Phase A: Session 1 - Creation, Schema, Transactions, Persistence
        // ====================================================================
        using (DbConnection conn = new BroilerConnection($"Data Source={dbPath};"))
        {
            // 1. Create file-backed database
            conn.Open();
            Assert.Equal(ConnectionState.Open, conn.State);
            Assert.True(File.Exists(dbPath), "Database file should exist after opening.");
            Assert.True(File.Exists(lockPath), "Lock file should exist while database is open.");

            using DbCommand cmd = conn.CreateCommand();

            // 2. Create tables (representing a mail application schema)
            cmd.CommandText = @"
                CREATE TABLE Folders (
                    Id INTEGER NOT NULL,
                    Name TEXT NOT NULL
                );
                CREATE TABLE Messages (
                    Id INTEGER NOT NULL,
                    FolderId INTEGER NOT NULL,
                    Sender TEXT NOT NULL,
                    Subject TEXT NOT NULL,
                    Body TEXT,
                    Attachment BLOB,
                    IsRead BOOLEAN NOT NULL,
                    ReceivedTimestamp INTEGER NOT NULL
                );";
            cmd.ExecuteNonQuery();

            // 7. Create indexes
            cmd.CommandText = @"
                CREATE INDEX idx_msg_sender ON Messages (Sender);
                CREATE INDEX idx_msg_folder ON Messages (FolderId);";
            cmd.ExecuteNonQuery();

            // 3. Insert multiple records via parameterized queries
            cmd.CommandText = @"
                INSERT INTO Folders (Id, Name) VALUES (1, 'Inbox');
                INSERT INTO Folders (Id, Name) VALUES (2, 'Sent');
                INSERT INTO Folders (Id, Name) VALUES (3, 'Trash');";
            cmd.ExecuteNonQuery();

            // 9. Commit transactions: Insert messages atomically
            using (DbTransaction tx = conn.BeginTransaction())
            {
                cmd.Transaction = tx;
                cmd.CommandText = @"
                    INSERT INTO Messages (Id, FolderId, Sender, Subject, Body, Attachment, IsRead, ReceivedTimestamp)
                    VALUES (@id, @folderId, @sender, @subject, @body, @attachment, @isRead, @ts);";

                // Message 1: Full fields, Unicode, Blob
                cmd.Parameters.Clear();
                cmd.Parameters.Add(new BroilerParameter("@id", 101L));
                cmd.Parameters.Add(new BroilerParameter("@folderId", 1L));
                cmd.Parameters.Add(new BroilerParameter("@sender", "alice@example.com"));
                cmd.Parameters.Add(new BroilerParameter("@subject", "Important Project Update"));
                cmd.Parameters.Add(new BroilerParameter("@body", unicodeBody));
                cmd.Parameters.Add(new BroilerParameter("@attachment", rawAttachmentBytes));
                cmd.Parameters.Add(new BroilerParameter("@isRead", false));
                cmd.Parameters.Add(new BroilerParameter("@ts", 1700000000L));
                int rows = cmd.ExecuteNonQuery();
                Assert.Equal(1, rows);

                // Message 2: Null body and null attachment
                cmd.Parameters.Clear();
                cmd.Parameters.Add(new BroilerParameter("@id", 102L));
                cmd.Parameters.Add(new BroilerParameter("@folderId", 1L));
                cmd.Parameters.Add(new BroilerParameter("@sender", "bob@example.com"));
                cmd.Parameters.Add(new BroilerParameter("@subject", "Quick ping"));
                cmd.Parameters.Add(new BroilerParameter("@body", DBNull.Value));
                cmd.Parameters.Add(new BroilerParameter("@attachment", DBNull.Value));
                cmd.Parameters.Add(new BroilerParameter("@isRead", true));
                cmd.Parameters.Add(new BroilerParameter("@ts", 1700000500L));
                rows = cmd.ExecuteNonQuery();
                Assert.Equal(1, rows);

                // Message 3: In Sent folder
                cmd.Parameters.Clear();
                cmd.Parameters.Add(new BroilerParameter("@id", 103L));
                cmd.Parameters.Add(new BroilerParameter("@folderId", 2L));
                cmd.Parameters.Add(new BroilerParameter("@sender", "alice@example.com"));
                cmd.Parameters.Add(new BroilerParameter("@subject", "Re: Quick ping"));
                cmd.Parameters.Add(new BroilerParameter("@body", "Got it, thanks."));
                cmd.Parameters.Add(new BroilerParameter("@attachment", DBNull.Value));
                cmd.Parameters.Add(new BroilerParameter("@isRead", true));
                cmd.Parameters.Add(new BroilerParameter("@ts", 1700000600L));
                rows = cmd.ExecuteNonQuery();
                Assert.Equal(1, rows);

                tx.Commit();
            }

            // 10. Roll back transactions: Staged mutations must be discarded
            cmd.Transaction = null;
            using (DbTransaction rollbackTx = conn.BeginTransaction())
            {
                cmd.Transaction = rollbackTx;
                cmd.CommandText = "INSERT INTO Messages (Id, FolderId, Sender, Subject, Body, Attachment, IsRead, ReceivedTimestamp) VALUES (@id, @f, @s, @sub, @b, @att, @r, @t);";
                cmd.Parameters.Clear();
                cmd.Parameters.Add(new BroilerParameter("@id", 999L));
                cmd.Parameters.Add(new BroilerParameter("@f", 1L));
                cmd.Parameters.Add(new BroilerParameter("@s", "spam@evil.com"));
                cmd.Parameters.Add(new BroilerParameter("@sub", "Phishing"));
                cmd.Parameters.Add(new BroilerParameter("@b", "Click here"));
                cmd.Parameters.Add(new BroilerParameter("@att", DBNull.Value));
                cmd.Parameters.Add(new BroilerParameter("@r", false));
                cmd.Parameters.Add(new BroilerParameter("@t", 1700009999L));
                cmd.ExecuteNonQuery();

                rollbackTx.Rollback();
            }

            cmd.Transaction = null;

            // 5. Update records
            cmd.CommandText = "UPDATE Messages SET IsRead = @newRead WHERE Id = @targetId;";
            cmd.Parameters.Clear();
            cmd.Parameters.Add(new BroilerParameter("@newRead", true));
            cmd.Parameters.Add(new BroilerParameter("@targetId", 101L));
            int updated = cmd.ExecuteNonQuery();
            Assert.Equal(1, updated);

            // 6. Delete records
            cmd.CommandText = "DELETE FROM Folders WHERE Id = @trashId;";
            cmd.Parameters.Clear();
            cmd.Parameters.Add(new BroilerParameter("@trashId", 3L));
            int deleted = cmd.ExecuteNonQuery();
            Assert.Equal(1, deleted);

            // 4 & 8. Parameterized and Indexed query in session 1
            cmd.CommandText = "SELECT Id, Subject, IsRead FROM Messages WHERE Sender = @sender ORDER BY Id ASC;";
            cmd.Parameters.Clear();
            cmd.Parameters.Add(new BroilerParameter("@sender", "alice@example.com"));

            using (DbDataReader reader = cmd.ExecuteReader())
            {
                Assert.True(reader.Read());
                Assert.Equal(101L, reader.GetInt64(0));
                Assert.Equal("Important Project Update", reader.GetString(1));
                Assert.True(reader.GetBoolean(2)); // Updated to true

                Assert.True(reader.Read());
                Assert.Equal(103L, reader.GetInt64(0));
                Assert.Equal("Re: Quick ping", reader.GetString(1));

                Assert.False(reader.Read());
            }

            // 11. Close session 1
            conn.Close();
            Assert.Equal(ConnectionState.Closed, conn.State);
        }

        // 14. Resource cleanup verification: Lock file should be released
        Assert.False(File.Exists(lockPath), "Lock file should be deleted on clean connection close.");

        // ====================================================================
        // Phase B: Session 2 - Reopen, Verify Persisted Data & Indexes
        // ====================================================================
        using (var conn2 = new BroilerConnection($"Data Source={dbPath};"))
        {
            conn2.Open();
            Assert.True(File.Exists(lockPath), "Lock file should be re-acquired on reopen.");

            using DbCommand cmd2 = conn2.CreateCommand();

            // Verify Folders: Trash (Id=3) was deleted, Inbox (1) and Sent (2) remain
            cmd2.CommandText = "SELECT Id, Name FROM Folders ORDER BY Id ASC;";
            using (DbDataReader reader = cmd2.ExecuteReader())
            {
                Assert.True(reader.Read());
                Assert.Equal(1L, reader.GetInt64(0));
                Assert.Equal("Inbox", reader.GetString(1));

                Assert.True(reader.Read());
                Assert.Equal(2L, reader.GetInt64(0));
                Assert.Equal("Sent", reader.GetString(1));

                Assert.False(reader.Read(), "Deleted folder 3 must not appear.");
            }

            // Verify Rolled-back record (Id=999) does not exist
            cmd2.CommandText = "SELECT COUNT(Id) FROM Messages WHERE Id = 999;";
            cmd2.CommandText = "SELECT Id FROM Messages WHERE Id = 999;";
            Assert.Null(cmd2.ExecuteScalar());

            // 12. Verify persisted data with Unicode, Binary Blob, and Nulls
            cmd2.CommandText = "SELECT Id, FolderId, Sender, Subject, Body, Attachment, IsRead, ReceivedTimestamp FROM Messages WHERE Id = 101;";
            using (DbDataReader reader = cmd2.ExecuteReader())
            {
                Assert.True(reader.Read());
                Assert.Equal(101L, reader.GetInt64(0));
                Assert.Equal(1L, reader.GetInt64(1));
                Assert.Equal("alice@example.com", reader.GetString(2));
                Assert.Equal("Important Project Update", reader.GetString(3));
                Assert.Equal(unicodeBody, reader.GetString(4));
                Assert.False(reader.IsDBNull(5));
                byte[] blob = reader.GetFieldValue<byte[]>(5);
                Assert.Equal(rawAttachmentBytes, blob);
                Assert.True(reader.GetBoolean(6)); // Persisted as true
                Assert.Equal(1700000000L, reader.GetInt64(7));
                Assert.False(reader.Read());
            }

            // Verify record 102 with nulls
            cmd2.CommandText = "SELECT Subject, Body, Attachment, IsRead FROM Messages WHERE Id = 102;";
            using (DbDataReader reader = cmd2.ExecuteReader())
            {
                Assert.True(reader.Read());
                Assert.Equal("Quick ping", reader.GetString(0));
                Assert.True(reader.IsDBNull(1));
                Assert.Equal(DBNull.Value, reader[1]);
                Assert.True(reader.IsDBNull(2));
                Assert.Equal(DBNull.Value, reader[2]);
                Assert.True(reader.GetBoolean(3));
                Assert.False(reader.Read());
            }

            // 13. Verify index correctness across reopening
            // Query using indexed column (Sender)
            cmd2.CommandText = "SELECT Id FROM Messages WHERE Sender = @sender ORDER BY Id ASC;";
            cmd2.Parameters.Add(new BroilerParameter("@sender", "bob@example.com"));
            object? bobMsgId = cmd2.ExecuteScalar();
            Assert.NotNull(bobMsgId);
            Assert.Equal(102L, Convert.ToInt64(bobMsgId));

            // Verify that secondary index manager correctly tracked index catalog
            Assert.True(conn2.IndexManager.TryGetIndex("idx_msg_sender", out _));
            Assert.True(conn2.IndexManager.TryGetIndex("idx_msg_folder", out _));

            conn2.Close();
        }

        // Final cleanup verification
        Assert.False(File.Exists(lockPath), "Lock file must be released after second session.");
        File.Delete(dbPath);
        Assert.False(File.Exists(dbPath), "Database file should be deletable without open handle errors.");
    }
}
