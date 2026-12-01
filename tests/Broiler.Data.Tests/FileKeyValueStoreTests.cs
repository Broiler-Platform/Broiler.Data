namespace Broiler.Data.Tests;

using System.Text;
using Broiler.Data.Core;
using Broiler.Data.File;
using Xunit;
using File = System.IO.File;

public class FileKeyValueStoreTests : IDisposable
{
    private readonly string _tempDirectory;

    public FileKeyValueStoreTests()
    {
        _tempDirectory = Path.Combine(Path.GetTempPath(), "broiler_file_tests_" + Guid.NewGuid().ToString("N"));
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

    private string GetTempDbPath(string? name = null) =>
        Path.Combine(_tempDirectory, (name ?? Guid.NewGuid().ToString("N")) + ".bdf");

    [Fact]
    public void Persistence_AcrossReopen_RestoresStoredData()
    {
        string path = GetTempDbPath();
        byte[] val1 = [1, 2, 3];
        byte[] val2 = [4, 5, 6, 7];

        using (IKeyValueStore store = new FileKeyValueStore(path))
        {
            store.Put("alpha", val1);
            store.Put("beta", val2);
            Assert.Equal(2, store.Count);
        }

        // Reopen the database from disk
        using (IKeyValueStore store = new FileKeyValueStore(path))
        {
            Assert.Equal(2, store.Count);
            Assert.True(store.Contains("alpha"));
            Assert.True(store.Contains("beta"));
            Assert.Equal(val1, store.Get("alpha"));
            Assert.Equal(val2, store.Get("beta"));
        }
    }

    [Fact]
    public void ReplacingValues_PersistsUpdatedValueAcrossReopen()
    {
        string path = GetTempDbPath();

        using (IKeyValueStore store = new FileKeyValueStore(path))
        {
            store.Put("key", [10, 20]);
        }

        using (IKeyValueStore store = new FileKeyValueStore(path))
        {
            Assert.Equal([10, 20], store.Get("key"));
            store.Put("key", [99, 88, 77]);
        }

        using (IKeyValueStore store = new FileKeyValueStore(path))
        {
            Assert.Equal(1, store.Count);
            Assert.Equal([99, 88, 77], store.Get("key"));
        }
    }

    [Fact]
    public void DeletingValues_PersistsDeletionAcrossReopen()
    {
        string path = GetTempDbPath();

        using (IKeyValueStore store = new FileKeyValueStore(path))
        {
            store.Put("k1", [1]);
            store.Put("k2", [2]);
        }

        using (IKeyValueStore store = new FileKeyValueStore(path))
        {
            bool removed = store.Delete("k1");
            Assert.True(removed);
            bool removedAgain = store.Delete("k1");
            Assert.False(removedAgain);
        }

        using (IKeyValueStore store = new FileKeyValueStore(path))
        {
            Assert.Equal(1, store.Count);
            Assert.False(store.Contains("k1"));
            Assert.True(store.Contains("k2"));
            Assert.Throws<KeyNotFoundException>(() => store.Get("k1"));
            Assert.False(store.TryGet("k1", out _));
            Assert.Equal([2], store.Get("k2"));
        }
    }

    [Fact]
    public void EmptyAndBinaryValues_PersistCorrectly()
    {
        string path = GetTempDbPath();
        byte[] emptyValue = [];
        byte[] emptyKeyValue = [11, 22];

        byte[] spectrum = new byte[256];
        for (int i = 0; i < 256; i++)
        {
            spectrum[i] = (byte)i;
        }

        using (IKeyValueStore store = new FileKeyValueStore(path))
        {
            store.Put("empty_val", emptyValue);
            store.Put("", emptyKeyValue);
            store.Put("spectrum", spectrum);
        }

        using (IKeyValueStore store = new FileKeyValueStore(path))
        {
            Assert.Equal(3, store.Count);
            Assert.Equal(emptyValue, store.Get("empty_val"));
            Assert.Equal(emptyKeyValue, store.Get(""));
            Assert.Equal(spectrum, store.Get("spectrum"));
        }
    }

    [Fact]
    public void MalformedFile_WrongMagic_ThrowsInvalidDataException()
    {
        string path = GetTempDbPath();

        using (IKeyValueStore store = new FileKeyValueStore(path))
        {
            store.Put("k", [1]);
        }

        // Corrupt magic bytes
        byte[] bytes = File.ReadAllBytes(path);
        bytes[0] = (byte)'X';
        bytes[1] = (byte)'X';
        bytes[2] = (byte)'X';
        bytes[3] = (byte)'X';
        File.WriteAllBytes(path, bytes);

        Assert.Throws<InvalidDataException>(() => new FileKeyValueStore(path));
    }

    [Fact]
    public void MalformedFile_UnsupportedVersion_ThrowsInvalidDataException()
    {
        string path = GetTempDbPath();

        using (IKeyValueStore store = new FileKeyValueStore(path))
        {
            store.Put("k", [1]);
        }

        // Overwrite version field (bytes 4..7) with version 99
        byte[] bytes = File.ReadAllBytes(path);
        bytes[4] = 99;
        bytes[5] = 0;
        bytes[6] = 0;
        bytes[7] = 0;
        File.WriteAllBytes(path, bytes);

        Assert.Throws<InvalidDataException>(() => new FileKeyValueStore(path));
    }

    [Fact]
    public void MalformedFile_CorruptedPayloadChecksumMismatch_ThrowsInvalidDataException()
    {
        string path = GetTempDbPath();

        using (IKeyValueStore store = new FileKeyValueStore(path))
        {
            store.Put("k", [1, 2, 3, 4]);
        }

        // Modify a payload byte (invalidates SHA-256)
        byte[] bytes = File.ReadAllBytes(path);
        bytes[20] ^= 0xFF;
        File.WriteAllBytes(path, bytes);

        Assert.Throws<InvalidDataException>(() => new FileKeyValueStore(path));
    }

    [Fact]
    public void TruncatedFiles_ThrowInvalidDataException()
    {
        // 1. Zero-byte file
        string path1 = GetTempDbPath("truncated_zero");
        File.WriteAllBytes(path1, []);
        Assert.Throws<InvalidDataException>(() => new FileKeyValueStore(path1));

        // 2. Truncated header (e.g. 10 bytes)
        string path2 = GetTempDbPath("truncated_header");
        File.WriteAllBytes(path2, new byte[10]);
        Assert.Throws<InvalidDataException>(() => new FileKeyValueStore(path2));

        // 3. Valid file truncated by stripping trailing 16 bytes
        string path3 = GetTempDbPath("truncated_body");
        using (IKeyValueStore store = new FileKeyValueStore(path3))
        {
            store.Put("key1", [1, 2, 3, 4, 5]);
        }
        byte[] fullBytes = File.ReadAllBytes(path3);
        byte[] truncatedBytes = fullBytes[..^16];
        File.WriteAllBytes(path3, truncatedBytes);

        Assert.Throws<InvalidDataException>(() => new FileKeyValueStore(path3));
    }

    [Fact]
    public void FileAccessFailures_ConcurrentOpen_ThrowsIOException()
    {
        string path = GetTempDbPath();

        using IKeyValueStore store1 = new FileKeyValueStore(path);

        // Attempting to open the same database concurrently must throw IOException
        IOException ex = Assert.Throws<IOException>(() => new FileKeyValueStore(path));
        Assert.Contains("exclusive lock", ex.Message);
    }

    [Fact]
    public void DisposalBehavior_ThrowsObjectDisposedException_AndReleasesLock()
    {
        string path = GetTempDbPath();

        IKeyValueStore store = new FileKeyValueStore(path);
        store.Put("k1", [1]);

        store.Dispose();

        Assert.Throws<ObjectDisposedException>(() => store.Put("k2", [2]));
        Assert.Throws<ObjectDisposedException>(() => store.Get("k1"));
        Assert.Throws<ObjectDisposedException>(() => store.TryGet("k1", out _));
        Assert.Throws<ObjectDisposedException>(() => store.Contains("k1"));
        Assert.Throws<ObjectDisposedException>(() => store.Delete("k1"));
        Assert.Throws<ObjectDisposedException>(() => _ = store.Count);

        // Idempotent dispose
        store.Dispose();

        // Lock must be released, so a new store can now be opened
        using IKeyValueStore store2 = new FileKeyValueStore(path);
        Assert.Equal([1], store2.Get("k1"));
    }

    [Fact]
    public void IsolationBetweenDifferentDatabaseFiles()
    {
        string pathA = GetTempDbPath("db_a");
        string pathB = GetTempDbPath("db_b");

        using (IKeyValueStore storeA = new FileKeyValueStore(pathA))
        using (IKeyValueStore storeB = new FileKeyValueStore(pathB))
        {
            storeA.Put("item", [1]);
            storeB.Put("item", [2]);

            Assert.Equal([1], storeA.Get("item"));
            Assert.Equal([2], storeB.Get("item"));

            storeA.Delete("item");
            Assert.False(storeA.Contains("item"));
            Assert.True(storeB.Contains("item"));
            Assert.Equal([2], storeB.Get("item"));
        }
    }

    [Fact]
    public void Demonstration_FileStore_PutGetDeleteAcrossReopen()
    {
        string path = GetTempDbPath("demo");

        // 1. Initial write
        using (IKeyValueStore store = new FileKeyValueStore(path))
        {
            store.Put("message", Encoding.UTF8.GetBytes("Persisted across sessions"));
            Assert.True(store.Contains("message"));
        }

        // 2. Reopen and read
        using (IKeyValueStore store = new FileKeyValueStore(path))
        {
            byte[] bytes = store.Get("message");
            Assert.Equal("Persisted across sessions", Encoding.UTF8.GetString(bytes));

            // 3. Delete
            bool deleted = store.Delete("message");
            Assert.True(deleted);
        }

        // 4. Verify deletion persisted
        using (IKeyValueStore store = new FileKeyValueStore(path))
        {
            Assert.False(store.Contains("message"));
            Assert.Throws<KeyNotFoundException>(() => store.Get("message"));
        }
    }
}
