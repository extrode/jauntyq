using Extrode.JauntyQ.SqlParser.Tokens;

namespace Extrode.JauntyQ.SqlParser;

public readonly struct Token
{
    public TokenType Type { get; }
    public string Value { get; }

    /// <summary>True for an identifier written in double quotes or backticks, whose case the database keeps as written.</summary>
    public bool IsQuoted { get; }

    /// <summary>True for a string literal whose backslashes are escapes (a Postgres <c>E'...'</c> string, or any MySQL string), so its raw <see cref="Value"/> is not its text.</summary>
    public bool BackslashEscapes { get; }

    public Token(TokenType type, string value)
        : this(type, value, false)
    {
    }

    public Token(TokenType type, string value, bool isQuoted)
        : this(type, value, isQuoted, false)
    {
    }

    public Token(TokenType type, string value, bool isQuoted, bool backslashEscapes)
    {
        Type = type;
        Value = value;
        IsQuoted = isQuoted;
        BackslashEscapes = backslashEscapes;
    }

    /// <summary>The sentinel that ends every token list, including the sub-lists sliced for CTE and subquery bodies.</summary>
    internal static Token End => new(TokenType.End, string.Empty);

    public override string ToString() => $"{Type}({Value})";
}
