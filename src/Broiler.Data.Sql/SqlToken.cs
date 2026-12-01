namespace Broiler.Data.Sql;

/// <summary>
/// Represents a lexical token in a SQL string.
/// </summary>
public sealed record SqlToken(
    SqlTokenType Type,
    string Text,
    object? LiteralValue,
    int Position,
    int Line,
    int Column)
{
    public override string ToString() =>
        $"{Type} '{Text}' at Ln {Line}, Col {Column}";
}
