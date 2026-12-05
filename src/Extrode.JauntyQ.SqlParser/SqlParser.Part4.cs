using Extrode.JauntyQ.SqlParser.IR;
using Extrode.JauntyQ.SqlParser.Tokens;

namespace Extrode.JauntyQ.SqlParser;

public static partial class SqlParser
{
    /// <summary>
    /// Captures WHERE-clause patterns that defeat indexes: a function call
    /// wrapping a column that is compared to something (non-sargable), and
    /// LIKE with a leading wildcard. Token-level analysis, WHERE region only:
    /// a function in the SELECT list is fine.
    /// </summary>
    private static void ExtractPerfHints(List<Token> tokens, QueryModel model)
    {
        // Bound the WHERE region: from WHERE to GROUP/ORDER/HAVING or end. Depth-
        // gated (only a top-level, depth-0 keyword counts) so a projection-list
        // EXISTS(...) subquery -- a supported Feature A expression whose own
        // inner SELECT is deliberately left in the token stream (it is neither
        // lifted by ExtractPredicateSubqueries, which only handles WHERE-clause
        // IN/EXISTS predicates, nor flagged unsupported by DetectUnsupportedConstructs,
        // which explicitly excludes it) -- can't have its own nested WHERE/GROUP/
        // ORDER/HAVING keywords mistaken for the enclosing statement's own. Mirrors
        // the same scanDepth convention already used by ExtractPredicateSubqueries.
        int start = -1;
        int end = tokens.Count;
        int boundaryDepth = 0;
        for (int i = 0; i < tokens.Count; i++)
        {
            if (tokens[i].Type == TokenType.Symbol && tokens[i].Value == "(")
                boundaryDepth++;
            if (tokens[i].Type == TokenType.Symbol && tokens[i].Value == ")")
                boundaryDepth--;
            if (tokens[i].Type != TokenType.Keyword || boundaryDepth != 0)
                continue;
            if (start == -1)
            {
                if (tokens[i].Value == "WHERE")
                    start = i + 1;
            }
            else if (tokens[i].Value is "GROUP" or "ORDER" or "HAVING")
            {
                end = i;
                break;
            }
        }
        if (start == -1)
            return;

        for (int i = start; i < end; i++)
        {
            // fn( ... column ... ) <op> ...   or   ... <op> fn( ... column ... )
            bool isFunctionHead =
                (tokens[i].Type == TokenType.Identifier ||
                 (tokens[i].Type == TokenType.Keyword && FunctionKeywords.Contains(tokens[i].Value))) &&
                i + 1 < end && tokens[i + 1].Type == TokenType.Symbol && tokens[i + 1].Value == "(";

            if (isFunctionHead)
            {
                int close = FindMatchingParen(tokens, i + 1, end);
                if (close == -1)
                    continue;

                bool comparedAfter = close + 1 < end && tokens[close + 1].Type == TokenType.Symbol &&
                                     ComparisonOperators.Contains(tokens[close + 1].Value);
                // No i - 1 >= start bound: start is always the index just past
                // the WHERE keyword, so at i == start tokens[i - 1] is that
                // keyword -- in range, and never a comparison Symbol.
                bool comparedBefore = tokens[i - 1].Type == TokenType.Symbol &&
                                      ComparisonOperators.Contains(tokens[i - 1].Value);
                if (!comparedAfter && !comparedBefore)
                {
                    i = close;
                    continue;
                }

                // first identifier inside the call is the wrapped column;
                // no identifier means the function is on the value side.
                // != rather than <: close >= i + 2 always (tokens[i + 1] is the
                // call's own "(" and close its match), and tokens[close] is ")"
                // -- never an Identifier -- so j < close and j <= close would be
                // indistinguishable.
                for (int j = i + 2; j != close; j++)
                {
                    if (tokens[j].Type == TokenType.Identifier)
                    {
                        var (tableAlias, columnName) = SplitQualifiedName(tokens[j].Value);
                        model.PerfHints.Add(new PerfHint
                        {
                            Kind = PerfHintKind.FunctionOnColumn,
                            FunctionName = tokens[i].Value,
                            BoundTableAlias = tableAlias,
                            BoundColumnName = columnName
                        });
                        break;
                    }
                }
                i = close;
            }

            // column [NOT] LIKE '<pattern starting with % or _>'
            if (tokens[i].Type == TokenType.Identifier)
            {
                int k = i + 1;
                if (k < end && tokens[k].Type == TokenType.Keyword && tokens[k].Value == "NOT")
                    k++;
                if (k < end && tokens[k].Type == TokenType.Keyword && tokens[k].Value == "LIKE" &&
                    k + 1 < end && tokens[k + 1].Type == TokenType.Literal &&
                    tokens[k + 1].Value.Length > 0 &&
                    (tokens[k + 1].Value[0] == '%' || tokens[k + 1].Value[0] == '_'))
                {
                    var (tableAlias, columnName) = SplitQualifiedName(tokens[i].Value);
                    model.PerfHints.Add(new PerfHint
                    {
                        Kind = PerfHintKind.LeadingWildcardLike,
                        BoundTableAlias = tableAlias,
                        BoundColumnName = columnName,
                        Detail = tokens[k + 1].Value
                    });
                }

                // column = column : an implicit join / correlated back-reference
                // (e.g. a predicate subquery's `atg.article_id = a.id`, where `a`
                // is the enclosing statement's alias). Explicit JOIN...ON columns
                // never reach here — that clause sits before WHERE, outside this
                // bounded region — so this only catches WHERE-clause shapes an
                // explicit join can't already surface.
                if (i + 2 < end &&
                    tokens[i + 1].Type == TokenType.Symbol && tokens[i + 1].Value == "=" &&
                    tokens[i + 2].Type == TokenType.Identifier &&
                    !(i + 3 < end && tokens[i + 3].Type == TokenType.Symbol && tokens[i + 3].Value == "("))
                {
                    var (leftAlias, leftColumn) = SplitQualifiedName(tokens[i].Value);
                    var (rightAlias, rightColumn) = SplitQualifiedName(tokens[i + 2].Value);
                    model.PerfHints.Add(new PerfHint
                    {
                        Kind = PerfHintKind.ColumnComparedToColumn,
                        BoundTableAlias = leftAlias,
                        BoundColumnName = leftColumn
                    });
                    model.PerfHints.Add(new PerfHint
                    {
                        Kind = PerfHintKind.ColumnComparedToColumn,
                        BoundTableAlias = rightAlias,
                        BoundColumnName = rightColumn
                    });
                    i += 2;
                }
            }
        }
    }

    /// <summary>
    /// Splits the WHERE region into top-level AND-conjuncts and records each as
    /// a <see cref="PredicateAtom"/> of classified tokens. Read-only over
    /// <paramref name="tokens"/>; the stream it sees is the one every other
    /// extractor sees.
    ///
    /// Runs BEFORE <c>ExtractPredicateSubqueries</c>, deliberately: that pass
    /// removes the whole <c>[NOT] IN (SELECT ...)</c> / <c>[NOT] EXISTS
    /// (SELECT ...)</c> span including its leading NOT, and <see cref="SubqueryRef"/>
    /// has no negation flag — so after it runs, EXISTS and NOT EXISTS are
    /// indistinguishable. Reading the region first is the only place the NOT is
    /// still there to record.
    ///
    /// Two conservatisms, both erring toward one large atom rather than several
    /// wrong ones:
    /// <list type="bullet">
    /// <item>a depth-0 OR anywhere in the region makes the ENTIRE region a single
    /// atom — a disjunction does not decompose into conjuncts, and reasoning
    /// about the boolean algebra is out of scope;</item>
    /// <item>BETWEEN's own AND is not a splitter, so <c>x BETWEEN @lo AND @hi</c>
    /// stays one atom rather than becoming "x BETWEEN @lo" and a stray "@hi".</item>
    /// </list>
    /// </summary>
    private static void ExtractPredicateAtoms(List<Token> tokens, QueryModel model)
    {
        // WHERE to the first clause after it or end, depth-gated so a
        // projection-list EXISTS(...) subquery's own clause keywords are never
        // mistaken for this statement's. LIMIT, OFFSET, RETURNING and a locking
        // FOR UPDATE/SHARE also end it, as do an upsert's ON CONFLICT or ON
        // DUPLICATE KEY after an INSERT...SELECT's WHERE, a statement-ending `;`, FETCH
        // FIRST/NEXT, SQL Server's OPTION (...) and a WINDOW clause: left in,
        // they join the last conjunct, and the tenant-scope proof
        // `tenant_id = @t limit 10` no longer reads as an equality. The words
        // that are not keywords need their next token too, so a column named
        // `option` or `window` is still a column.
        int start = -1;
        int end = tokens.Count;
        int boundaryDepth = 0;
        for (int i = 0; i < tokens.Count; i++)
        {
            if (tokens[i].Type == TokenType.Symbol && tokens[i].Value == "(")
                boundaryDepth++;
            if (tokens[i].Type == TokenType.Symbol && tokens[i].Value == ")")
                boundaryDepth--;
            if (boundaryDepth != 0)
                continue;
            if (start != -1 && (IsTrailingClause(tokens, i)
                || (tokens[i].Type == TokenType.Symbol && tokens[i].Value == ";")))
            {
                end = i;
                break;
            }
            if (tokens[i].Type != TokenType.Keyword)
                continue;
            if (start == -1)
            {
                if (tokens[i].Value == "WHERE")
                    start = i + 1;
            }
            else if (tokens[i].Value is "GROUP" or "ORDER" or "HAVING" or "LIMIT" or "OFFSET" or "RETURNING" or "ON")
            {
                end = i;
                break;
            }
        }
        if (start == -1)
            return;

        SplitIntoAtoms(tokens, start, end, model.PredicateAtoms);
    }

    private static bool IsTrailingClause(List<Token> tokens, int i)
    {
        if (tokens[i].Type != TokenType.Identifier)
            return false;
        string word = tokens[i].Value;
        if (string.Equals(word, "FOR", StringComparison.OrdinalIgnoreCase))
            return true;
        // Stryker disable once Boolean : tokens[i] is an identifier here, and the only token with no successor is the End sentinel
        if (i + 1 >= tokens.Count)
            return false;
        var next = tokens[i + 1];
        if (string.Equals(word, "FETCH", StringComparison.OrdinalIgnoreCase))
            return next.Type == TokenType.Identifier
                && (string.Equals(next.Value, "FIRST", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(next.Value, "NEXT", StringComparison.OrdinalIgnoreCase));
        if (string.Equals(word, "OPTION", StringComparison.OrdinalIgnoreCase))
            return next.Type == TokenType.Symbol && next.Value == "(";
        if (string.Equals(word, "WINDOW", StringComparison.OrdinalIgnoreCase))
            return next.Type == TokenType.Identifier;
        return false;
    }

    /// <summary>
    /// Splits <c>tokens[start..end)</c> into top-level AND-conjuncts, appending
    /// each to <paramref name="target"/>. Shared by the WHERE clause and each
    /// join's ON clause (<see cref="TableRef.OnAtoms"/>), under the same two
    /// conservatisms described on <see cref="ExtractPredicateAtoms"/>.
    /// </summary>
    private static void SplitIntoAtoms(List<Token> tokens, int start, int end, List<PredicateAtom> target)
    {
        bool hasTopLevelOr = false;
        int scanDepth = 0;
        for (int i = start; i < end; i++)
        {
            var t = tokens[i];
            if (t.Type == TokenType.Symbol && t.Value == "(")
                scanDepth++;
            else if (t.Type == TokenType.Symbol && t.Value == ")")
                scanDepth--;
            else if (scanDepth == 0 && t.Type == TokenType.Keyword && t.Value == "OR")
                hasTopLevelOr = true;
        }

        var current = new PredicateAtom();
        int depth = 0;
        bool inBetween = false;
        for (int i = start; i < end; i++)
        {
            var t = tokens[i];

            // The End sentinel closes the stream; it carries an empty value and
            // would otherwise land in the last atom as a blank term, so two
            // otherwise-identical clauses would differ by whichever one had the
            // predicate in final position.
            if (t.Type == TokenType.End)
                break;

            if (t.Type == TokenType.Symbol && t.Value == "(")
                depth++;
            else if (t.Type == TokenType.Symbol && t.Value == ")")
                depth--;
            else if (depth == 0 && t.Type == TokenType.Keyword && t.Value == "BETWEEN")
                inBetween = true;
            else if (depth == 0 && t.Type == TokenType.Keyword && t.Value == "AND")
            {
                if (inBetween)
                {
                    // BETWEEN's second operand: part of this atom, not a split.
                    inBetween = false;
                }
                else if (!hasTopLevelOr)
                {
                    if (current.Terms.Count > 0)
                        target.Add(current);
                    current = new PredicateAtom();
                    continue;
                }
            }

            current.Terms.Add(ClassifyAtomTerm(t));
        }
        if (current.Terms.Count > 0)
            target.Add(current);
    }

    /// <summary>
    /// Classifies one WHERE-region token for <see cref="ExtractPredicateAtoms"/>.
    /// Identifiers keep their qualifier separately so the comparison can resolve
    /// <c>b.user_id</c> and a bare <c>user_id</c> to the same column; everything
    /// else is kept as written, with keywords upper-cased so two files that
    /// disagree only on casing still compare equal.
    /// </summary>
    private static AtomTerm ClassifyAtomTerm(Token token)
    {
        switch (token.Type)
        {
            case TokenType.Identifier:
                var (tableAlias, columnName) = SplitQualifiedName(token.Value);
                return new AtomTerm { Kind = AtomTermKind.Column, Text = columnName, TableAlias = tableAlias };

            case TokenType.Parameter:
                // The tokenizer drops the leading '@'; put it back so the
                // canonical form reads like the SQL the author wrote when it is
                // quoted in a diagnostic message.
                return new AtomTerm
                {
                    Kind = AtomTermKind.Parameter,
                    Text = token.Value.StartsWith("@") ? token.Value : "@" + token.Value,
                    TableAlias = string.Empty
                };

            case TokenType.Literal:
            case TokenType.Number:
                return new AtomTerm { Kind = AtomTermKind.Literal, Text = token.Value, TableAlias = string.Empty };

            case TokenType.Symbol:
                return new AtomTerm { Kind = AtomTermKind.Operator, Text = token.Value, TableAlias = string.Empty };

            default:
                // The tokenizer already upper-cases keyword values, so for the
                // keywords this branch mostly sees, ToUpperInvariant is a
                // no-op -- verified by mutation: removing it reddens
                // nothing. It stays for the degenerate token types that also
                // land here (Unterminated, TooLarge, Unknown), whose text is
                // whatever the input held.
                return new AtomTerm
                {
                    Kind = AtomTermKind.Keyword,
                    Text = token.Value.ToUpperInvariant(),
                    TableAlias = string.Empty
                };
        }
    }

    private static int FindMatchingParen(List<Token> tokens, int openIndex, int end)
    {
        int depth = 0;
        for (int i = openIndex; i < end; i++)
        {
            if (tokens[i].Type != TokenType.Symbol)
                continue;
            if (tokens[i].Value == "(")
                depth++;
            else if (tokens[i].Value == ")" && --depth == 0)
                return i;
        }
        return -1;
    }

}
