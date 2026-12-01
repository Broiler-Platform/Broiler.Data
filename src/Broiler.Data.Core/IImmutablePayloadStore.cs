namespace Broiler.Data.Core;

using System.Diagnostics.CodeAnalysis;

/// <summary>
/// Optional capability for stores whose internally held value buffers are immutable once stored
/// (mutations replace the dictionary entry with a new array rather than mutating existing arrays in place).
/// Allows snapshot-safe zero-copy reads for streaming data readers without cloning byte arrays.
/// </summary>
public interface IImmutablePayloadStore : ISpanReadableStore
{
    /// <summary>
    /// Attempts to retrieve the immutable stored byte buffer for <paramref name="key"/> without cloning.
    /// Callers MUST treat the returned array as strictly read-only.
    /// </summary>
    bool TryGetImmutablePayload(string key, [NotNullWhen(true)] out byte[]? payload);
}
