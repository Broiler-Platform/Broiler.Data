namespace Broiler.Data.Tests;

using System.Text;
using Broiler.Data.Core;
using Broiler.Data.Memory;
using Xunit;

public class MemoryKeyValueStoreTests
{
    [Fact]
    public void PutAndGet_ValidKeyAndValue_ReturnsStoredValue()
    {
        using IKeyValueStore store = new MemoryKeyValueStore();
        byte[] expected = [1, 2, 3, 4, 5];

        store.Put("key1", expected);
        byte[] actual = store.Get("key1");

        Assert.Equal(expected, actual);
        Assert.Equal(1, store.Count);
    }

    [Fact]
    public void Put_DuplicateKey_ReplacesExistingValue()
    {
        using IKeyValueStore store = new MemoryKeyValueStore();
        byte[] initial = [10, 20];
        byte[] updated = [30, 40, 50];

        store.Put("item", initial);
        Assert.Equal(initial, store.Get("item"));
        Assert.Equal(1, store.Count);

        store.Put("item", updated);
        Assert.Equal(updated, store.Get("item"));
        Assert.Equal(1, store.Count);
    }

    [Fact]
    public void TryGet_ExistingKey_ReturnsTrueAndDefensiveCopy()
    {
        using IKeyValueStore store = new MemoryKeyValueStore();
        byte[] payload = [42, 99];
        store.Put("exists", payload);

        bool found = store.TryGet("exists", out byte[]? value);

        Assert.True(found);
        Assert.NotNull(value);
        Assert.Equal(payload, value);
    }

    [Fact]
    public void TryGet_MissingKey_ReturnsFalseAndNullValue()
    {
        using IKeyValueStore store = new MemoryKeyValueStore();

        bool found = store.TryGet("nonexistent", out byte[]? value);

        Assert.False(found);
        Assert.Null(value);
    }

    [Fact]
    public void Get_MissingKey_ThrowsKeyNotFoundException()
    {
        using IKeyValueStore store = new MemoryKeyValueStore();

        KeyNotFoundException ex = Assert.Throws<KeyNotFoundException>(() => store.Get("missing_key"));
        Assert.Contains("missing_key", ex.Message);
    }

    [Fact]
    public void Contains_ExistingAndMissingKeys_ReturnsExpectedResults()
    {
        using IKeyValueStore store = new MemoryKeyValueStore();
        store.Put("k1", [1]);

        Assert.True(store.Contains("k1"));
        Assert.False(store.Contains("k2"));
    }

    [Fact]
    public void Delete_ExistingKey_RemovesKeyAndReturnsTrue()
    {
        using IKeyValueStore store = new MemoryKeyValueStore();
        store.Put("k1", [1, 2, 3]);

        bool removed = store.Delete("k1");

        Assert.True(removed);
        Assert.False(store.Contains("k1"));
        Assert.Equal(0, store.Count);
    }

    [Fact]
    public void Delete_MissingKey_ReturnsFalse()
    {
        using IKeyValueStore store = new MemoryKeyValueStore();

        bool removed = store.Delete("never_added");

        Assert.False(removed);
    }

    [Fact]
    public void PutAndGet_EmptyAndArbitraryBinaryValues_PreservedExactly()
    {
        using IKeyValueStore store = new MemoryKeyValueStore();

        // 1. Empty byte array
        byte[] emptyValue = [];
        store.Put("empty_val", emptyValue);
        Assert.Equal(emptyValue, store.Get("empty_val"));

        // 2. Empty string key
        byte[] valForEmptyKey = [7, 8, 9];
        store.Put("", valForEmptyKey);
        Assert.Equal(valForEmptyKey, store.Get(""));

        // 3. Binary payload with null bytes (0x00), high bytes (0xFF), full byte spectrum
        byte[] allBytes = new byte[256];
        for (int i = 0; i < 256; i++)
        {
            allBytes[i] = (byte)i;
        }

        store.Put("binary_spectrum", allBytes);
        byte[] retrieved = store.Get("binary_spectrum");
        Assert.Equal(allBytes, retrieved);
    }

    [Fact]
    public void OrdinalKeyComparison_IsDeterministicAndCaseSensitive()
    {
        using IKeyValueStore store = new MemoryKeyValueStore();
        store.Put("alpha", [1]);
        store.Put("Alpha", [2]);
        store.Put("ALPHA", [3]);

        Assert.Equal(3, store.Count);
        Assert.Equal([1], store.Get("alpha"));
        Assert.Equal([2], store.Get("Alpha"));
        Assert.Equal([3], store.Get("ALPHA"));
    }

    [Fact]
    public void NullArguments_ThrowArgumentNullException()
    {
        using IKeyValueStore store = new MemoryKeyValueStore();

        Assert.Throws<ArgumentNullException>("key", () => store.Put(null!, [1]));
        Assert.Throws<ArgumentNullException>("value", () => store.Put("k", null!));
        Assert.Throws<ArgumentNullException>("key", () => store.Get(null!));
        Assert.Throws<ArgumentNullException>("key", () => store.TryGet(null!, out _));
        Assert.Throws<ArgumentNullException>("key", () => store.Contains(null!));
        Assert.Throws<ArgumentNullException>("key", () => store.Delete(null!));
    }

    [Fact]
    public void MutationIsolation_MutatingCallerArrayAfterPut_DoesNotAffectStoredValue()
    {
        using IKeyValueStore store = new MemoryKeyValueStore();
        byte[] callerBuffer = [1, 2, 3];

        store.Put("isolated", callerBuffer);

        // Mutate caller's local buffer
        callerBuffer[0] = 99;
        callerBuffer[1] = 88;

        // Store value must remain unmodified
        byte[] stored = store.Get("isolated");
        Assert.Equal([1, 2, 3], stored);
    }

    [Fact]
    public void MutationIsolation_MutatingReturnedArrayAfterGet_DoesNotAffectStoredValue()
    {
        using IKeyValueStore store = new MemoryKeyValueStore();
        store.Put("isolated", [10, 20, 30]);

        byte[] firstRead = store.Get("isolated");
        firstRead[0] = 99;

        byte[] secondRead = store.Get("isolated");
        Assert.Equal(10, secondRead[0]);
    }

    [Fact]
    public void MutationIsolation_MutatingReturnedArrayAfterTryGet_DoesNotAffectStoredValue()
    {
        using IKeyValueStore store = new MemoryKeyValueStore();
        store.Put("isolated", [100, 200]);

        Assert.True(store.TryGet("isolated", out byte[]? firstRead));
        firstRead![0] = 0;

        Assert.True(store.TryGet("isolated", out byte[]? secondRead));
        Assert.Equal(100, secondRead![0]);
    }

    [Fact]
    public void Disposal_ClearsResourcesAndThrowsObjectDisposedExceptionOnSubsequentCalls()
    {
        IKeyValueStore store = new MemoryKeyValueStore();
        store.Put("k1", [1, 2]);

        store.Dispose();

        Assert.Throws<ObjectDisposedException>(() => store.Put("k2", [3]));
        Assert.Throws<ObjectDisposedException>(() => store.Get("k1"));
        Assert.Throws<ObjectDisposedException>(() => store.TryGet("k1", out _));
        Assert.Throws<ObjectDisposedException>(() => store.Contains("k1"));
        Assert.Throws<ObjectDisposedException>(() => store.Delete("k1"));
        Assert.Throws<ObjectDisposedException>(() => _ = store.Count);
    }

    [Fact]
    public void Disposal_IsIdempotent()
    {
        IKeyValueStore store = new MemoryKeyValueStore();
        store.Dispose();
        store.Dispose(); // Should not throw
    }

    [Fact]
    public void ConcurrentOperations_AreThreadSafe()
    {
        using IKeyValueStore store = new MemoryKeyValueStore();
        const int iterations = 1000;
        const int workers = 4;

        Parallel.For(0, workers, workerId =>
        {
            for (int i = 0; i < iterations; i++)
            {
                string key = $"worker_{workerId}_key_{i}";
                byte[] val = BitConverter.GetBytes(i);

                store.Put(key, val);
                Assert.True(store.Contains(key));

                byte[] retrieved = store.Get(key);
                Assert.Equal(val, retrieved);

                bool deleted = store.Delete(key);
                Assert.True(deleted);
            }
        });

        Assert.Equal(0, store.Count);
    }
}
