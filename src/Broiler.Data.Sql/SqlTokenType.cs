namespace Broiler.Data.Sql;

/// <summary>
/// Defines the types of tokens produced by the SQL tokenizer.
/// </summary>
public enum SqlTokenType
{
    // Special
    EndOfFile,
    Invalid,

    // Literals & Identifiers
    Identifier,
    Parameter,
    StringLiteral,
    IntegerLiteral,
    RealLiteral,

    // Punctuation & Operators
    Comma,
    Semicolon,
    LeftParen,
    RightParen,
    Asterisk,
    Equal,
    NotEqual,
    LessThan,
    LessThanOrEqual,
    GreaterThan,
    GreaterThanOrEqual,

    // Keywords
    Select,
    From,
    Where,
    And,
    Or,
    Not,
    Order,
    By,
    Asc,
    Desc,
    Limit,
    Offset,

    Create,
    Table,
    Index,
    Drop,
    On,
    Insert,
    Into,
    Values,
    Update,
    Set,
    Delete,

    Begin,
    Commit,
    Rollback,
    Transaction,

    Null,
    True,
    False,
    Is,
    If,
    Exists,

    // Data Type Keywords
    IntegerType,
    RealType,
    TextType,
    BlobType,
    BooleanType
}
