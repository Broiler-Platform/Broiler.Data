namespace Broiler.Data.Tests;

using System.Text;
using Broiler.Data.Core;
using Broiler.Data.Memory;
using Xunit;

public class ExampleUsageTests
{
    [Fact]
    public void Example_DemonstratingPutGetAndDelete()
    {
        // 1. Initialize store
        using IKeyValueStore store = new MemoryKeyValueStore();

        // 2. Put: Insert binary data
        byte[] payload = Encoding.UTF8.GetBytes("Hello, Broiler.Data!");
        store.Put("greeting", payload);

        // 3. Contains: Verify key exists
        Assert.True(store.Contains("greeting"));

        // 4. Get: Retrieve data
        byte[] retrieved = store.Get("greeting");
        string message = Encoding.UTF8.GetString(retrieved);
        Assert.Equal("Hello, Broiler.Data!", message);

        // 5. TryGet: Non-throwing retrieval pattern
        bool found = store.TryGet("greeting", out byte[]? tryRetrieved);
        Assert.True(found);
        Assert.NotNull(tryRetrieved);
        Assert.Equal("Hello, Broiler.Data!", Encoding.UTF8.GetString(tryRetrieved));

        // 6. Delete: Remove the key
        bool deleted = store.Delete("greeting");
        Assert.True(deleted);

        // 7. Verify missing-key semantics after deletion
        Assert.False(store.Contains("greeting"));
        Assert.Throws<KeyNotFoundException>(() => store.Get("greeting"));
        Assert.False(store.TryGet("greeting", out _));
        Assert.False(store.Delete("greeting")); // Deleting missing key returns false
    }
}
