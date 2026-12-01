namespace Broiler.Data.Sql;

/// <summary>
/// Exception thrown when SQL parsing encounters malformed or unsupported syntax.
/// </summary>
public sealed class SqlParseException : Exception
{
    /// <summary>
    /// Gets the character index in the source string where the error occurred.
    /// </summary>
    public int Position { get; }

    /// <summary>
    /// Gets the line number (1-based) where the error occurred.
    /// </summary>
    public int Line { get; }

    /// <summary>
    /// Gets the column number (1-based) where the error occurred.
    /// </summary>
    public int Column { get; }

    public SqlParseException(string message, int position = 0, int line = 1, int column = 1)
        : base($"{message} (at line {line}, col {column}, pos {position})")
    {
        Position = position;
        Line = line;
        Column = column;
    }

    public SqlParseException(string message, SqlToken token)
        : this(message, token.Position, token.Line, token.Column)
    {
    }
}
