namespace Broiler.Data.Core;

using System.Diagnostics.CodeAnalysis;

/// <summary>
/// Callback delegate that reads directly from a read-only byte span without allocating a copy.
/// </summary>
public delegate TResult SpanReader<TState, out TResult>(ReadOnlySpan<byte> data, TState state);

/// <summary>
/// Optional extension to <see cref="IKeyValueStore"/> allowing zero-copy read access to stored payloads
/// while preserving immutability of the underlying byte buffer.
/// </summary>
public interface ISpanReadableStore : IKeyValueStore
{
    /// <summary>
    /// Attempts to read a stored entry directly via a read-only span callback without cloning the byte array.
    /// </summary>
    bool TryRead<TState, TResult>(
        string key,
        TState state,
        SpanReader<TState, TResult> reader,
        [MaybeNullWhen(false)] out TResult result);
}
