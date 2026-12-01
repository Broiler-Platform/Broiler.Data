# MVP-0 Specification: Minimal Key-Value Storage Engine

## 1. Overview

**MVP-0** establishes the bedrock storage foundation for the `Broiler.Data` repository. It provides a minimal, fully managed, in-memory key-value store with deterministic behavior, binary-safe values, mutation isolation, explicit ownership, and simple error handling.

MVP-0 avoids all speculative abstractions and implements only the essential primitives required to store, retrieve, check, and delete binary values by string keys.

---

## 2. Component Architecture

### `Broiler.Data.Core`
Defines the storage contract:

```csharp
namespace Broiler.Data.Core;

/// <summary>
/// Defines a minimal, deterministic key-value store.
/// </summary>
public interface IKeyValueStore : IDisposable
{
    /// <summary>
    /// Stores the specified binary value under the given key.
    /// If the key already exists, its value is overwritten.
    /// </summary>
    /// <param name="key">The unique key. Cannot be null.</param>
    /// <param name="value">The binary value. Cannot be null.</param>
    /// <exception cref="ArgumentNullException">Thrown if <paramref name="key"/> or <paramref name="value"/> is null.</exception>
    /// <exception cref="ObjectDisposedException">Thrown if the store has been disposed.</exception>
    void Put(string key, byte[] value);

    /// <summary>
    /// Retrieves the binary value associated with the specified key.
    /// </summary>
    /// <param name="key">The key to look up. Cannot be null.</param>
    /// <returns>A copy of the stored binary value.</returns>
    /// <exception cref="ArgumentNullException">Thrown if <paramref name="key"/> is null.</exception>
    /// <exception cref="KeyNotFoundException">Thrown if the key is not found in the store.</exception>
    /// <exception cref="ObjectDisposedException">Thrown if the store has been disposed.</exception>
    byte[] Get(string key);

    /// <summary>
    /// Attempts to retrieve the binary value associated with the specified key.
    /// </summary>
    /// <param name="key">The key to look up. Cannot be null.</param>
    /// <param name="value">When this method returns true, contains a copy of the binary value; otherwise, null.</param>
    /// <returns>true if the key was found; otherwise, false.</returns>
    /// <exception cref="ArgumentNullException">Thrown if <paramref name="key"/> is null.</exception>
    /// <exception cref="ObjectDisposedException">Thrown if the store has been disposed.</exception>
    bool TryGet(string key, [NotNullWhen(true)] out byte[]? value);

    /// <summary>
    /// Determines whether the store contains an entry with the specified key.
    /// </summary>
    /// <param name="key">The key to locate. Cannot be null.</param>
    /// <returns>true if the key exists; otherwise, false.</returns>
    /// <exception cref="ArgumentNullException">Thrown if <paramref name="key"/> is null.</exception>
    /// <exception cref="ObjectDisposedException">Thrown if the store has been disposed.</exception>
    bool Contains(string key);

    /// <summary>
    /// Removes the entry with the specified key from the store.
    /// </summary>
    /// <param name="key">The key to remove. Cannot be null.</param>
    /// <returns>true if the key was found and removed; false if the key was missing.</returns>
    /// <exception cref="ArgumentNullException">Thrown if <paramref name="key"/> is null.</exception>
    /// <exception cref="ObjectDisposedException">Thrown if the store has been disposed.</exception>
    bool Delete(string key);

    /// <summary>
    /// Gets the number of key-value pairs currently stored.
    /// </summary>
    /// <exception cref="ObjectDisposedException">Thrown if the store has been disposed.</exception>
    int Count { get; }
}
```

### `Broiler.Data.Memory`
Provides `MemoryKeyValueStore`, backed by `ConcurrentDictionary<string, byte[]>` initialized with `StringComparer.Ordinal`.

---

## 3. Behavioral Guarantees

### Deterministic Key Comparison
- Keys are compared ordinally (`StringComparer.Ordinal`).
- No culture-sensitive transformations or case conversions.
- Keys `"item"` and `"Item"` are distinct.
- Empty string `""` is a valid key.

### Binary-Safe Values
- Values are opaque `byte[]` arrays.
- Any byte content (null bytes `0x00`, negative signed bytes, high ASCII, arbitrary binary payloads) is supported without transformation or data loss.
- Zero-byte array (`new byte[0]`) is a valid value.

### Defensive Mutation Isolation
- When `Put(key, value)` is called, the store clones the array. Mutating the input array afterwards does not affect the stored value.
- When `Get(key)` or `TryGet(key, out value)` is called, the store returns a fresh clone. Mutating the returned array does not corrupt the store or affect other readers.

### Clear Missing-Key Semantics
- `Get(missingKey)` throws `KeyNotFoundException`.
- `TryGet(missingKey, out value)` returns `false` with `value = null`.
- `Contains(missingKey)` returns `false`.
- `Delete(missingKey)` returns `false` and performs no mutation.

### Explicit Lifecycle and Disposal
- `MemoryKeyValueStore` implements `IDisposable`.
- Upon `Dispose()`, internal resources are cleared and the store is marked disposed.
- Subsequent calls to any store method (except `Dispose()`) throw `ObjectDisposedException`.
- `Dispose()` is idempotent and safe to invoke multiple times.

---

## 4. Usage Example

```csharp
using Broiler.Data.Core;
using Broiler.Data.Memory;
using System.Text;

// 1. Initialize the storage engine
using IKeyValueStore store = new MemoryKeyValueStore();

// 2. Put: Store binary values
byte[] payload = Encoding.UTF8.GetBytes("Hello, Broiler!");
store.Put("greeting", payload);

// 3. Contains: Verify existence
bool exists = store.Contains("greeting"); // true

// 4. Get: Retrieve a copy of the value
byte[] retrieved = store.Get("greeting");
string message = Encoding.UTF8.GetString(retrieved);
Console.WriteLine(message); // "Hello, Broiler!"

// 5. TryGet: Safely attempt retrieval
if (store.TryGet("greeting", out byte[]? value))
{
    Console.WriteLine($"Found {value.Length} bytes.");
}

// 6. Delete: Remove the entry
bool deleted = store.Delete("greeting"); // true
bool deletedAgain = store.Delete("greeting"); // false

// 7. Missing-key behavior
bool stillExists = store.Contains("greeting"); // false
```

---

## 5. Acceptance Checklist

- [x] Solution builds with zero errors and warnings under .NET 10 (`TreatWarningsAsErrors=true`).
- [x] Unit tests cover all operations, missing keys, binary values, mutation isolation, null arguments, and disposal.
- [x] Zero third-party runtime dependencies.
- [x] All 10 architectural facets documented.
