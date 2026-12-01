namespace Broiler.Data.Sql;

/// <summary>
/// Exception thrown when SQL parsing encounters malformed or unsupported syntax.
/// </summary>
public sealed class SqlParseException(string message, int position = 0, int line = 1, int column = 1) : Exception($"{message} (at line {line}, col {column}, pos {position})")
{
    /// <summary>
    /// Gets the character index in the source string where the error occurred.
    /// </summary>
    public int Position { get; } = position;

    /// <summary>
    /// Gets the line number (1-based) where the error occurred.
    /// </summary>
    public int Line { get; } = line;

    /// <summary>
    /// Gets the column number (1-based) where the error occurred.
    /// </summary>
    public int Column { get; } = column;

    public SqlParseException(string message, SqlToken token)
        : this(message, token.Position, token.Line, token.Column)
    {
    }
}
