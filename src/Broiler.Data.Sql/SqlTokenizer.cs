namespace Broiler.Data.Sql;

using System.Globalization;
using System.Text;

/// <summary>
/// Tokenizes SQL statement strings into a stream of <see cref="SqlToken"/> instances.
/// </summary>
public sealed class SqlTokenizer
{
    private static readonly Dictionary<string, SqlTokenType> Keywords = new(StringComparer.OrdinalIgnoreCase)
    {
        ["SELECT"] = SqlTokenType.Select,
        ["FROM"] = SqlTokenType.From,
        ["WHERE"] = SqlTokenType.Where,
        ["AND"] = SqlTokenType.And,
        ["OR"] = SqlTokenType.Or,
        ["NOT"] = SqlTokenType.Not,
        ["ORDER"] = SqlTokenType.Order,
        ["BY"] = SqlTokenType.By,
        ["ASC"] = SqlTokenType.Asc,
        ["DESC"] = SqlTokenType.Desc,
        ["LIMIT"] = SqlTokenType.Limit,
        ["OFFSET"] = SqlTokenType.Offset,

        ["CREATE"] = SqlTokenType.Create,
        ["TABLE"] = SqlTokenType.Table,
        ["INDEX"] = SqlTokenType.Index,
        ["DROP"] = SqlTokenType.Drop,
        ["ON"] = SqlTokenType.On,
        ["INSERT"] = SqlTokenType.Insert,
        ["INTO"] = SqlTokenType.Into,
        ["VALUES"] = SqlTokenType.Values,
        ["UPDATE"] = SqlTokenType.Update,
        ["SET"] = SqlTokenType.Set,
        ["DELETE"] = SqlTokenType.Delete,

        ["BEGIN"] = SqlTokenType.Begin,
        ["COMMIT"] = SqlTokenType.Commit,
        ["ROLLBACK"] = SqlTokenType.Rollback,
        ["TRANSACTION"] = SqlTokenType.Transaction,

        ["NULL"] = SqlTokenType.Null,
        ["TRUE"] = SqlTokenType.True,
        ["FALSE"] = SqlTokenType.False,
        ["IS"] = SqlTokenType.Is,
        ["IF"] = SqlTokenType.If,
        ["EXISTS"] = SqlTokenType.Exists,

        // Data types
        ["INTEGER"] = SqlTokenType.IntegerType,
        ["INT"] = SqlTokenType.IntegerType,
        ["BIGINT"] = SqlTokenType.IntegerType,
        ["SMALLINT"] = SqlTokenType.IntegerType,
        ["TINYINT"] = SqlTokenType.IntegerType,

        ["REAL"] = SqlTokenType.RealType,
        ["FLOAT"] = SqlTokenType.RealType,
        ["DOUBLE"] = SqlTokenType.RealType,

        ["TEXT"] = SqlTokenType.TextType,
        ["VARCHAR"] = SqlTokenType.TextType,
        ["STRING"] = SqlTokenType.TextType,
        ["CHAR"] = SqlTokenType.TextType,

        ["BLOB"] = SqlTokenType.BlobType,
        ["BINARY"] = SqlTokenType.BlobType,
        ["BYTES"] = SqlTokenType.BlobType,

        ["BOOLEAN"] = SqlTokenType.BooleanType,
        ["BOOL"] = SqlTokenType.BooleanType
    };

    private readonly string _source;
    private int _pos;
    private int _line = 1;
    private int _col = 1;

    public SqlTokenizer(string source)
    {
        _source = source ?? string.Empty;
    }

    /// <summary>
    /// Scans and returns all tokens from the SQL source string.
    /// </summary>
    public IReadOnlyList<SqlToken> Tokenize()
    {
        var tokens = new List<SqlToken>();
        while (true)
        {
            SqlToken token = NextToken();
            tokens.Add(token);
            if (token.Type == SqlTokenType.EndOfFile)
            {
                break;
            }
        }
        return tokens;
    }

    private SqlToken NextToken()
    {
        SkipWhitespaceAndComments();

        if (_pos >= _source.Length)
        {
            return new SqlToken(SqlTokenType.EndOfFile, string.Empty, null, _pos, _line, _col);
        }

        int startPos = _pos;
        int startLine = _line;
        int startCol = _col;
        char c = _source[_pos];

        // 1. Punctuation
        switch (c)
        {
            case ',':
                Advance();
                return new SqlToken(SqlTokenType.Comma, ",", null, startPos, startLine, startCol);
            case ';':
                Advance();
                return new SqlToken(SqlTokenType.Semicolon, ";", null, startPos, startLine, startCol);
            case '(':
                Advance();
                return new SqlToken(SqlTokenType.LeftParen, "(", null, startPos, startLine, startCol);
            case ')':
                Advance();
                return new SqlToken(SqlTokenType.RightParen, ")", null, startPos, startLine, startCol);
            case '*':
                Advance();
                return new SqlToken(SqlTokenType.Asterisk, "*", null, startPos, startLine, startCol);
            case '=':
                Advance();
                return new SqlToken(SqlTokenType.Equal, "=", null, startPos, startLine, startCol);
            case '!':
                if (Peek(1) == '=')
                {
                    Advance(2);
                    return new SqlToken(SqlTokenType.NotEqual, "!=", null, startPos, startLine, startCol);
                }
                throw new SqlParseException($"Unexpected character '!' (expected '!=')", startPos, startLine, startCol);
            case '<':
                if (Peek(1) == '=')
                {
                    Advance(2);
                    return new SqlToken(SqlTokenType.LessThanOrEqual, "<=", null, startPos, startLine, startCol);
                }
                if (Peek(1) == '>')
                {
                    Advance(2);
                    return new SqlToken(SqlTokenType.NotEqual, "<>", null, startPos, startLine, startCol);
                }
                Advance();
                return new SqlToken(SqlTokenType.LessThan, "<", null, startPos, startLine, startCol);
            case '>':
                if (Peek(1) == '=')
                {
                    Advance(2);
                    return new SqlToken(SqlTokenType.GreaterThanOrEqual, ">=", null, startPos, startLine, startCol);
                }
                Advance();
                return new SqlToken(SqlTokenType.GreaterThan, ">", null, startPos, startLine, startCol);
        }

        // 2. String literal: '...' with '' escaped quote
        if (c == '\'')
        {
            return ReadStringLiteral(startPos, startLine, startCol);
        }

        // 3. Hex blob literal: X'...' or x'...'
        if ((c == 'X' || c == 'x') && Peek(1) == '\'')
        {
            return ReadBlobLiteral(startPos, startLine, startCol);
        }

        // 4. Bracket or double-quote enclosed identifier: [id] or "id"
        if (c is '"' or '[')
        {
            return ReadDelimitedIdentifier(startPos, startLine, startCol, c == '[' ? ']' : '"');
        }

        // 5. Parameter: @name, :name, or $name
        if (c is '@' or ':' or '$')
        {
            return ReadParameter(startPos, startLine, startCol);
        }

        // 6. Numeric literal (integer or real, with optional leading sign)
        if (char.IsAsciiDigit(c) ||
            ((c == '-' || c == '+') && (char.IsAsciiDigit(Peek(1)) || (Peek(1) == '.' && char.IsAsciiDigit(Peek(2))))) ||
            (c == '.' && char.IsAsciiDigit(Peek(1))))
        {
            return ReadNumericLiteral(startPos, startLine, startCol);
        }

        // 7. Identifier or Keyword
        if (char.IsAsciiLetter(c) || c == '_')
        {
            return ReadIdentifierOrKeyword(startPos, startLine, startCol);
        }

        throw new SqlParseException($"Unexpected character '{c}'", startPos, startLine, startCol);
    }

    private SqlToken ReadStringLiteral(int startPos, int startLine, int startCol)
    {
        Advance(); // Skip opening quote
        var sb = new StringBuilder();

        while (_pos < _source.Length)
        {
            char ch = _source[_pos];
            if (ch == '\'')
            {
                if (Peek(1) == '\'')
                {
                    // Escaped single quote
                    sb.Append('\'');
                    Advance(2);
                }
                else
                {
                    // Closing quote
                    Advance();
                    string fullText = _source[startPos.._pos];
                    return new SqlToken(SqlTokenType.StringLiteral, fullText, sb.ToString(), startPos, startLine, startCol);
                }
            }
            else
            {
                sb.Append(ch);
                Advance();
            }
        }

        throw new SqlParseException("Unterminated string literal", startPos, startLine, startCol);
    }

    private SqlToken ReadBlobLiteral(int startPos, int startLine, int startCol)
    {
        Advance(2); // Skip X' or x'
        int hexStart = _pos;

        while (_pos < _source.Length && _source[_pos] != '\'')
        {
            Advance();
        }

        if (_pos >= _source.Length)
        {
            throw new SqlParseException("Unterminated blob literal", startPos, startLine, startCol);
        }

        string hex = _source[hexStart.._pos];
        Advance(); // Skip closing quote

        if (hex.Length % 2 != 0)
        {
            throw new SqlParseException($"Blob literal has odd number of hex digits: '{hex}'", startPos, startLine, startCol);
        }

        byte[] bytes = Convert.FromHexString(hex);
        string text = _source[startPos.._pos];
        return new SqlToken(SqlTokenType.StringLiteral, text, bytes, startPos, startLine, startCol);
    }

    private SqlToken ReadParameter(int startPos, int startLine, int startCol)
    {
        char prefix = _source[_pos];
        Advance(); // Skip prefix
        int nameStart = _pos;
        while (_pos < _source.Length && (char.IsAsciiLetterOrDigit(_source[_pos]) || _source[_pos] == '_'))
        {
            Advance();
        }

        if (_pos == nameStart)
        {
            throw new SqlParseException($"Expected parameter name after '{prefix}'", startPos, startLine, startCol);
        }

        string fullParam = _source[startPos.._pos];
        return new SqlToken(SqlTokenType.Parameter, fullParam, fullParam, startPos, startLine, startCol);
    }

    private SqlToken ReadDelimitedIdentifier(int startPos, int startLine, int startCol, char closingDelimiter)
    {
        Advance(); // Skip opening quote/bracket
        int contentStart = _pos;

        while (_pos < _source.Length && _source[_pos] != closingDelimiter)
        {
            Advance();
        }

        if (_pos >= _source.Length)
        {
            throw new SqlParseException($"Unterminated identifier, expected '{closingDelimiter}'", startPos, startLine, startCol);
        }

        string content = _source[contentStart.._pos];
        Advance(); // Skip closing delimiter
        return new SqlToken(SqlTokenType.Identifier, content, content, startPos, startLine, startCol);
    }

    private SqlToken ReadNumericLiteral(int startPos, int startLine, int startCol)
    {
        bool hasDecimal = false;
        bool hasExponent = false;

        if (_pos < _source.Length && (_source[_pos] == '+' || _source[_pos] == '-'))
        {
            Advance();
        }

        while (_pos < _source.Length)
        {
            char ch = _source[_pos];
            if (char.IsAsciiDigit(ch))
            {
                Advance();
            }
            else if (ch == '.' && !hasDecimal && !hasExponent)
            {
                hasDecimal = true;
                Advance();
            }
            else if ((ch == 'e' || ch == 'E') && !hasExponent)
            {
                hasExponent = true;
                Advance();
                if (_pos < _source.Length && (_source[_pos] == '+' || _source[_pos] == '-'))
                {
                    Advance();
                }
            }
            else
            {
                break;
            }
        }

        string text = _source[startPos.._pos];
        if (hasDecimal || hasExponent)
        {
            if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double realVal))
            {
                throw new SqlParseException($"Invalid real number literal: '{text}'", startPos, startLine, startCol);
            }
            return new SqlToken(SqlTokenType.RealLiteral, text, realVal, startPos, startLine, startCol);
        }

        if (!long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out long intVal))
        {
            throw new SqlParseException($"Invalid integer literal: '{text}'", startPos, startLine, startCol);
        }
        return new SqlToken(SqlTokenType.IntegerLiteral, text, intVal, startPos, startLine, startCol);
    }

    private SqlToken ReadIdentifierOrKeyword(int startPos, int startLine, int startCol)
    {
        while (_pos < _source.Length && (char.IsAsciiLetterOrDigit(_source[_pos]) || _source[_pos] == '_'))
        {
            Advance();
        }

        string word = _source[startPos.._pos];
        if (Keywords.TryGetValue(word, out SqlTokenType keywordType))
        {
            object? litValue = keywordType switch
            {
                SqlTokenType.True => true,
                SqlTokenType.False => false,
                SqlTokenType.Null => null,
                _ => null
            };
            return new SqlToken(keywordType, word, litValue, startPos, startLine, startCol);
        }

        return new SqlToken(SqlTokenType.Identifier, word, word, startPos, startLine, startCol);
    }

    private void SkipWhitespaceAndComments()
    {
        while (_pos < _source.Length)
        {
            char c = _source[_pos];
            if (char.IsWhiteSpace(c))
            {
                Advance();
            }
            else if (c == '-' && Peek(1) == '-')
            {
                // Single-line comment: skip until newline
                while (_pos < _source.Length && _source[_pos] != '\n')
                {
                    Advance();
                }
            }
            else if (c == '/' && Peek(1) == '*')
            {
                // Multi-line comment: skip until */
                Advance(2);
                while (_pos < _source.Length && !(_source[_pos] == '*' && Peek(1) == '/'))
                {
                    Advance();
                }
                if (_pos < _source.Length)
                {
                    Advance(2); // Skip */
                }
            }
            else
            {
                break;
            }
        }
    }

    private char Peek(int offset)
    {
        int target = _pos + offset;
        return target < _source.Length ? _source[target] : '\0';
    }

    private void Advance(int count = 1)
    {
        for (int i = 0; i < count && _pos < _source.Length; i++)
        {
            if (_source[_pos] == '\n')
            {
                _line++;
                _col = 1;
            }
            else
            {
                _col++;
            }
            _pos++;
        }
    }
}
