namespace Broiler.Data.Sql;

using Broiler.Data.Query;
using Broiler.Data.Tables;

/// <summary>
/// Recursive-descent SQL parser translating token sequences into executable AST statements.
/// </summary>
public sealed class SqlParser
{
    private readonly IReadOnlyList<SqlToken> _tokens;
    private readonly IReadOnlyDictionary<string, object?>? _parameters;
    private int _current;

    public SqlParser(IReadOnlyList<SqlToken> tokens, IReadOnlyDictionary<string, object?>? parameters = null)
    {
        _tokens = tokens ?? throw new ArgumentNullException(nameof(tokens));
        _parameters = parameters;
    }

    public SqlParser(string sql, IReadOnlyDictionary<string, object?>? parameters = null)
    {
        ArgumentNullException.ThrowIfNull(sql);
        var tokenizer = new SqlTokenizer(sql);
        _tokens = tokenizer.Tokenize();
        _parameters = parameters;
    }

    /// <summary>
    /// Parses all SQL statements in the token stream (separated by optional semicolons).
    /// </summary>
    public IReadOnlyList<SqlStatement> ParseStatements()
    {
        var statements = new List<SqlStatement>();
        while (!IsAtEnd())
        {
            if (Match(SqlTokenType.Semicolon))
            {
                continue;
            }

            statements.Add(ParseStatement());
            Match(SqlTokenType.Semicolon); // Optional statement terminator
        }
        return statements;
    }

    /// <summary>
    /// Parses a single SQL statement from the token stream.
    /// </summary>
    public SqlStatement ParseStatement()
    {
        if (IsAtEnd())
        {
            throw new SqlParseException("Unexpected end of input; expected SQL statement.", Peek());
        }

        SqlToken token = Peek();
        return token.Type switch
        {
            SqlTokenType.Create => ParseCreate(),
            SqlTokenType.Drop => ParseDrop(),
            SqlTokenType.Insert => ParseInsert(),
            SqlTokenType.Update => ParseUpdate(),
            SqlTokenType.Delete => ParseDelete(),
            SqlTokenType.Select => ParseSelect(),
            SqlTokenType.Begin => ParseBegin(),
            SqlTokenType.Commit => ParseCommit(),
            SqlTokenType.Rollback => ParseRollback(),
            _ => throw new SqlParseException($"Unsupported or unrecognized SQL statement starting with '{token.Text}'", token)
        };
    }

    #region Schema Statements

    private SqlStatement ParseCreate()
    {
        Consume(SqlTokenType.Create, "Expected 'CREATE'");

        if (Match(SqlTokenType.Table))
        {
            return ParseCreateTable();
        }

        if (Match(SqlTokenType.Index))
        {
            return ParseCreateIndex();
        }

        throw new SqlParseException($"Expected 'TABLE' or 'INDEX' after 'CREATE', found '{Peek().Text}'", Peek());
    }

    private CreateTableStatement ParseCreateTable()
    {
        string tableName = ConsumeIdentifier("Expected table name after 'CREATE TABLE'");
        Consume(SqlTokenType.LeftParen, "Expected '(' after table name");

        var columns = new List<ColumnSpec>();
        var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        while (true)
        {
            string colName = ConsumeIdentifier("Expected column name in CREATE TABLE");
            if (!seenNames.Add(colName))
            {
                throw new SqlParseException($"Duplicate column name '{colName}' in CREATE TABLE", Peek());
            }

            DataType dataType = ParseDataType();

            bool isNullable = true;
            if (Match(SqlTokenType.Not))
            {
                Consume(SqlTokenType.Null, "Expected 'NULL' after 'NOT'");
                isNullable = false;
            }
            else if (Match(SqlTokenType.Null))
            {
                isNullable = true;
            }

            columns.Add(new ColumnSpec(colName, dataType, isNullable));

            if (!Match(SqlTokenType.Comma))
            {
                break;
            }
        }

        Consume(SqlTokenType.RightParen, "Expected ')' after column definitions");
        return new CreateTableStatement(tableName, columns);
    }

    private CreateIndexStatement ParseCreateIndex()
    {
        bool ifNotExists = false;
        if (Match(SqlTokenType.If))
        {
            Consume(SqlTokenType.Not, "Expected 'NOT' after 'IF'");
            Consume(SqlTokenType.Exists, "Expected 'EXISTS' after 'NOT'");
            ifNotExists = true;
        }

        string indexName = ConsumeIdentifier("Expected index name");
        Consume(SqlTokenType.On, "Expected 'ON' after index name");
        string tableName = ConsumeIdentifier("Expected table name after 'ON'");
        Consume(SqlTokenType.LeftParen, "Expected '(' before indexed column");
        string columnName = ConsumeIdentifier("Expected column name to index");
        Consume(SqlTokenType.RightParen, "Expected ')' after indexed column");

        return new CreateIndexStatement(indexName, tableName, columnName, ifNotExists);
    }

    private SqlStatement ParseDrop()
    {
        Consume(SqlTokenType.Drop, "Expected 'DROP'");

        if (Match(SqlTokenType.Index))
        {
            bool ifExists = false;
            if (Match(SqlTokenType.If))
            {
                Consume(SqlTokenType.Exists, "Expected 'EXISTS' after 'IF'");
                ifExists = true;
            }

            string indexName = ConsumeIdentifier("Expected index name to drop");
            return new DropIndexStatement(indexName, ifExists);
        }

        throw new SqlParseException($"Expected 'INDEX' after 'DROP', found '{Peek().Text}'", Peek());
    }

    private DataType ParseDataType()
    {
        SqlToken token = Advance();
        return token.Type switch
        {
            SqlTokenType.IntegerType => DataType.Integer,
            SqlTokenType.RealType => DataType.Real,
            SqlTokenType.TextType => DataType.Text,
            SqlTokenType.BlobType => DataType.Blob,
            SqlTokenType.BooleanType => DataType.Boolean,
            _ => throw new SqlParseException($"Expected data type (INTEGER, REAL, TEXT, BLOB, BOOLEAN), found '{token.Text}'", token)
        };
    }

    #endregion

    #region Data Modification Statements

    private InsertStatement ParseInsert()
    {
        Consume(SqlTokenType.Insert, "Expected 'INSERT'");
        Consume(SqlTokenType.Into, "Expected 'INTO' after 'INSERT'");
        string tableName = ConsumeIdentifier("Expected table name after 'INSERT INTO'");

        List<string>? columnNames = null;
        if (Match(SqlTokenType.LeftParen))
        {
            columnNames = [];
            while (true)
            {
                columnNames.Add(ConsumeIdentifier("Expected column name in INSERT column list"));
                if (!Match(SqlTokenType.Comma))
                {
                    break;
                }
            }
            Consume(SqlTokenType.RightParen, "Expected ')' after column list");
        }

        Consume(SqlTokenType.Values, "Expected 'VALUES'");
        Consume(SqlTokenType.LeftParen, "Expected '(' before value list");

        var values = new List<object?>();
        while (true)
        {
            values.Add(ParseLiteralOrParameter());
            if (!Match(SqlTokenType.Comma))
            {
                break;
            }
        }

        Consume(SqlTokenType.RightParen, "Expected ')' after value list");

        if (columnNames != null && columnNames.Count != values.Count)
        {
            throw new SqlParseException(
                $"Column count ({columnNames.Count}) does not match value count ({values.Count}) in INSERT",
                Peek());
        }

        return new InsertStatement(tableName, columnNames, values);
    }

    private UpdateStatement ParseUpdate()
    {
        Consume(SqlTokenType.Update, "Expected 'UPDATE'");
        string tableName = ConsumeIdentifier("Expected table name after 'UPDATE'");
        Consume(SqlTokenType.Set, "Expected 'SET' after table name in UPDATE");

        var assignments = new List<ColumnAssignment>();
        while (true)
        {
            string colName = ConsumeIdentifier("Expected column name in SET clause");
            Consume(SqlTokenType.Equal, "Expected '=' in column assignment");
            object? val = ParseLiteralOrParameter();
            assignments.Add(new ColumnAssignment(colName, val));

            if (!Match(SqlTokenType.Comma))
            {
                break;
            }
        }

        FilterPredicate? whereClause = null;
        if (Match(SqlTokenType.Where))
        {
            whereClause = ParseExpression();
        }

        return new UpdateStatement(tableName, assignments, whereClause);
    }

    private DeleteStatement ParseDelete()
    {
        Consume(SqlTokenType.Delete, "Expected 'DELETE'");
        Consume(SqlTokenType.From, "Expected 'FROM' after 'DELETE'");
        string tableName = ConsumeIdentifier("Expected table name after 'DELETE FROM'");

        FilterPredicate? whereClause = null;
        if (Match(SqlTokenType.Where))
        {
            whereClause = ParseExpression();
        }

        return new DeleteStatement(tableName, whereClause);
    }

    #endregion

    #region Query Statements

    private SelectStatement ParseSelect()
    {
        Consume(SqlTokenType.Select, "Expected 'SELECT'");

        List<string>? projectedColumns = null;
        if (!Match(SqlTokenType.Asterisk))
        {
            projectedColumns = [];
            while (true)
            {
                projectedColumns.Add(ConsumeIdentifier("Expected column name in SELECT projection list"));
                if (!Match(SqlTokenType.Comma))
                {
                    break;
                }
            }
        }

        Consume(SqlTokenType.From, "Expected 'FROM' after SELECT projection list");
        string tableName = ConsumeIdentifier("Expected table name after 'FROM'");

        FilterPredicate? whereClause = null;
        if (Match(SqlTokenType.Where))
        {
            whereClause = ParseExpression();
        }

        var orderings = new List<OrderByClause>();
        if (Match(SqlTokenType.Order))
        {
            Consume(SqlTokenType.By, "Expected 'BY' after 'ORDER'");
            while (true)
            {
                string sortCol = ConsumeIdentifier("Expected column name in ORDER BY clause");
                SortDirection dir = SortDirection.Ascending;
                if (Match(SqlTokenType.Desc))
                {
                    dir = SortDirection.Descending;
                }
                else if (Match(SqlTokenType.Asc))
                {
                    dir = SortDirection.Ascending;
                }

                orderings.Add(new OrderByClause(sortCol, dir));

                if (!Match(SqlTokenType.Comma))
                {
                    break;
                }
            }
        }

        int? limit = null;
        SqlParameterReference? limitParameter = null;
        if (Match(SqlTokenType.Limit))
        {
            if (Check(SqlTokenType.Parameter))
            {
                object? val = ParseLiteralOrParameter();
                if (val is SqlParameterReference pref)
                {
                    limitParameter = pref;
                }
                else
                {
                    limit = Convert.ToInt32(val);
                }
            }
            else
            {
                SqlToken limitToken = Consume(SqlTokenType.IntegerLiteral, "Expected non-negative integer after 'LIMIT'");
                limit = Convert.ToInt32(limitToken.LiteralValue);
            }

            if (limit < 0)
            {
                throw new SqlParseException("LIMIT must be non-negative", Peek());
            }
        }

        int? offset = null;
        SqlParameterReference? offsetParameter = null;
        if (Match(SqlTokenType.Offset))
        {
            if (Check(SqlTokenType.Parameter))
            {
                object? val = ParseLiteralOrParameter();
                if (val is SqlParameterReference pref)
                {
                    offsetParameter = pref;
                }
                else
                {
                    offset = Convert.ToInt32(val);
                }
            }
            else
            {
                SqlToken offsetToken = Consume(SqlTokenType.IntegerLiteral, "Expected non-negative integer after 'OFFSET'");
                offset = Convert.ToInt32(offsetToken.LiteralValue);
            }

            if (offset < 0)
            {
                throw new SqlParseException("OFFSET must be non-negative", Peek());
            }
        }

        return new SelectStatement(tableName, projectedColumns, whereClause, orderings, limit, offset, limitParameter, offsetParameter);
    }

    #endregion

    #region Transaction Statements

    private BeginStatement ParseBegin()
    {
        Consume(SqlTokenType.Begin, "Expected 'BEGIN'");
        Match(SqlTokenType.Transaction); // Optional 'TRANSACTION'
        return new BeginStatement();
    }

    private CommitStatement ParseCommit()
    {
        Consume(SqlTokenType.Commit, "Expected 'COMMIT'");
        Match(SqlTokenType.Transaction); // Optional 'TRANSACTION'
        return new CommitStatement();
    }

    private RollbackStatement ParseRollback()
    {
        Consume(SqlTokenType.Rollback, "Expected 'ROLLBACK'");
        Match(SqlTokenType.Transaction); // Optional 'TRANSACTION'
        return new RollbackStatement();
    }

    #endregion

    #region Expression Parsing (Filter Predicates)

    /// <summary>
    /// Parses a boolean predicate expression (OR -> AND -> NOT -> Atom).
    /// </summary>
    public FilterPredicate ParseExpression() => ParseOrExpression();

    private FilterPredicate ParseOrExpression()
    {
        FilterPredicate left = ParseAndExpression();
        while (Match(SqlTokenType.Or))
        {
            FilterPredicate right = ParseAndExpression();
            left = FilterPredicate.Or(left, right);
        }
        return left;
    }

    private FilterPredicate ParseAndExpression()
    {
        FilterPredicate left = ParseNotExpression();
        while (Match(SqlTokenType.And))
        {
            FilterPredicate right = ParseNotExpression();
            left = FilterPredicate.And(left, right);
        }
        return left;
    }

    private FilterPredicate ParseNotExpression()
    {
        if (Match(SqlTokenType.Not))
        {
            FilterPredicate inner = ParseNotExpression();
            return FilterPredicate.Not(inner);
        }
        return ParsePredicateAtom();
    }

    private FilterPredicate ParsePredicateAtom()
    {
        // 1. Parenthesized expression: ( expr )
        if (Match(SqlTokenType.LeftParen))
        {
            FilterPredicate inner = ParseExpression();
            Consume(SqlTokenType.RightParen, "Expected ')' after parenthesized expression");
            return inner;
        }

        // 2. Binary comparison or IS [NOT] NULL
        if (Check(SqlTokenType.Identifier))
        {
            string colName = ConsumeIdentifier();

            // IS [NOT] NULL
            if (Match(SqlTokenType.Is))
            {
                if (Match(SqlTokenType.Not))
                {
                    Consume(SqlTokenType.Null, "Expected 'NULL' after 'IS NOT'");
                    return FilterPredicate.IsNotNull(colName);
                }
                Consume(SqlTokenType.Null, "Expected 'NULL' after 'IS'");
                return FilterPredicate.IsNull(colName);
            }

            // Comparison operator
            SqlTokenType opType = Peek().Type;
            if (IsComparisonOperator(opType))
            {
                Advance();
                object? val = ParseLiteralOrParameter();
                return opType switch
                {
                    SqlTokenType.Equal => FilterPredicate.Equal(colName, val),
                    SqlTokenType.NotEqual => FilterPredicate.NotEqual(colName, val),
                    SqlTokenType.LessThan => FilterPredicate.LessThan(colName, val!),
                    SqlTokenType.LessThanOrEqual => FilterPredicate.LessThanOrEqual(colName, val!),
                    SqlTokenType.GreaterThan => FilterPredicate.GreaterThan(colName, val!),
                    SqlTokenType.GreaterThanOrEqual => FilterPredicate.GreaterThanOrEqual(colName, val!),
                    _ => throw new SqlParseException($"Unsupported comparison operator '{opType}'", Peek())
                };
            }

            throw new SqlParseException($"Expected comparison operator or 'IS NULL' after column '{colName}', found '{Peek().Text}'", Peek());
        }

        // 3. Literal or parameter on left side: 'val' = col or @p = col
        if (IsLiteralOrParameterToken(Peek().Type))
        {
            object? litVal = ParseLiteralOrParameter();
            SqlTokenType opType = Peek().Type;
            if (!IsComparisonOperator(opType))
            {
                throw new SqlParseException($"Expected comparison operator after literal or parameter, found '{Peek().Text}'", Peek());
            }

            Advance();
            string colName = ConsumeIdentifier("Expected column name on right side of comparison");

            // Invert relative operators: '10' < col -> col > 10
            return opType switch
            {
                SqlTokenType.Equal => FilterPredicate.Equal(colName, litVal),
                SqlTokenType.NotEqual => FilterPredicate.NotEqual(colName, litVal),
                SqlTokenType.LessThan => FilterPredicate.GreaterThan(colName, litVal!),
                SqlTokenType.LessThanOrEqual => FilterPredicate.GreaterThanOrEqual(colName, litVal!),
                SqlTokenType.GreaterThan => FilterPredicate.LessThan(colName, litVal!),
                SqlTokenType.GreaterThanOrEqual => FilterPredicate.LessThanOrEqual(colName, litVal!),
                _ => throw new SqlParseException($"Unsupported comparison operator '{opType}'", Peek())
            };
        }

        throw new SqlParseException($"Expected column name, literal, parameter, or '(' in expression, found '{Peek().Text}'", Peek());
    }

    private object? ParseLiteralOrParameter()
    {
        if (Check(SqlTokenType.Parameter))
        {
            SqlToken token = Advance();
            string paramName = token.Text;
            if (_parameters != null)
            {
                return ParameterBinder.ResolveParameterValue(_parameters, paramName);
            }
            return new SqlParameterReference(paramName);
        }

        return ParseLiteralValue();
    }

    private object? ParseLiteralValue()
    {
        SqlToken token = Advance();
        return token.Type switch
        {
            SqlTokenType.StringLiteral => token.LiteralValue,
            SqlTokenType.IntegerLiteral => token.LiteralValue,
            SqlTokenType.RealLiteral => token.LiteralValue,
            SqlTokenType.True => true,
            SqlTokenType.False => false,
            SqlTokenType.Null => null,
            _ => throw new SqlParseException($"Expected literal value (string, integer, real, boolean, or NULL), found '{token.Text}'", token)
        };
    }

    #endregion

    #region Helper Methods

    private string ConsumeIdentifier(string errorMessage = "Expected identifier")
    {
        if (Check(SqlTokenType.Identifier))
        {
            return Advance().Text;
        }

        throw new SqlParseException(errorMessage, Peek());
    }

    private SqlToken Consume(SqlTokenType type, string errorMessage)
    {
        if (Check(type))
        {
            return Advance();
        }

        throw new SqlParseException($"{errorMessage}, found '{Peek().Text}'", Peek());
    }

    private bool Match(SqlTokenType type)
    {
        if (Check(type))
        {
            Advance();
            return true;
        }
        return false;
    }

    private bool Check(SqlTokenType type)
    {
        if (IsAtEnd()) return type == SqlTokenType.EndOfFile;
        return Peek().Type == type;
    }

    private SqlToken Advance()
    {
        if (!IsAtEnd())
        {
            _current++;
        }
        return _tokens[_current - 1];
    }

    private bool IsAtEnd() => Peek().Type == SqlTokenType.EndOfFile;

    private SqlToken Peek()
    {
        return _current < _tokens.Count ? _tokens[_current] : _tokens[^1];
    }

    private static bool IsComparisonOperator(SqlTokenType type) =>
        type is SqlTokenType.Equal
            or SqlTokenType.NotEqual
            or SqlTokenType.LessThan
            or SqlTokenType.LessThanOrEqual
            or SqlTokenType.GreaterThan
            or SqlTokenType.GreaterThanOrEqual;

    private static bool IsLiteralToken(SqlTokenType type) =>
        type is SqlTokenType.StringLiteral
            or SqlTokenType.IntegerLiteral
            or SqlTokenType.RealLiteral
            or SqlTokenType.True
            or SqlTokenType.False
            or SqlTokenType.Null;

    private static bool IsLiteralOrParameterToken(SqlTokenType type) =>
        IsLiteralToken(type) || type == SqlTokenType.Parameter;

    #endregion
}
