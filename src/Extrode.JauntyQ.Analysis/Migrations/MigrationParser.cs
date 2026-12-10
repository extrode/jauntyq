using Extrode.JauntyQ.Schema;
using Extrode.JauntyQ.SqlParser;
using Extrode.JauntyQ.SqlParser.Tokens;

namespace Extrode.JauntyQ.Analysis.Migrations;

/// <summary>
/// Minimal DDL parser for migration files. Understands the statements that
/// change the table/column model (CREATE TABLE, DROP TABLE, ALTER TABLE
/// ADD/DROP/ALTER COLUMN, MySQL MODIFY, PostgreSQL ALTER COLUMN ... TYPE)
/// and classifies everything else as Ignored (cannot affect the model) or
/// Unsupported (JNT9001: the effective schema may be incomplete).
/// Statements split on top-level ';' and standalone GO.
/// </summary>
public static class MigrationParser
{
    public static List<MigrationStatement> Parse(string sql) => Parse(sql, null);

    /// <summary>
    /// Parses <paramref name="sql"/> with the quoting rules of
    /// <paramref name="dialect"/> (the schema dialect name), the same rules
    /// query files are tokenized with: MySQL backslash escapes and Postgres
    /// <c>E'...'</c> strings, so <c>'it\'s'</c> does not end the literal early.
    /// </summary>
    public static List<MigrationStatement> Parse(string sql, string? dialect)
    {
        var statements = new List<MigrationStatement>();
        var tokens = SqlTokenizer.Tokenize(sql, dialect);

        var current = new List<Token>();
        int depth = 0;
        foreach (var token in tokens)
        {
            if (token.Type == TokenType.End)
                break;
            if (token.Type == TokenType.Symbol && token.Value == "(")
                depth++;
            if (token.Type == TokenType.Symbol && token.Value == ")")
                depth--;
            if (token.Type == TokenType.Symbol && token.Value == ";" && depth == 0)
            {
                FlushStatement(current, statements);
                continue;
            }
            // GO batch separator: statements are commonly unterminated before
            // it, so it splits like ';'. Only at paren depth 0 and unquoted —
            // inside a column list, or written in quotes, "go" is a legitimate name.
            if (depth == 0 && !token.IsQuoted && token.Type == TokenType.Identifier &&
                string.Equals(token.Value, "GO", StringComparison.OrdinalIgnoreCase))
            {
                FlushStatement(current, statements);
                continue;
            }
            current.Add(token);
        }
        FlushStatement(current, statements);

        return statements;
    }

    private static void FlushStatement(List<Token> tokens, List<MigrationStatement> statements)
    {
        if (tokens.Count == 0)
            return;
        statements.AddRange(ParseStatement(tokens));
        tokens.Clear();
    }

    private static List<MigrationStatement> ParseStatement(List<Token> tokens)
    {
        var tokenValues = new List<string>(tokens.Count);
        foreach (var t in tokens)
            tokenValues.Add(t.Value);
        string raw = string.Join(" ", tokenValues);

        if (Is(tokens, 0, "CREATE") && Is(tokens, 1, "TABLE"))
            return ParseCreateTable(tokens, raw);

        if (Is(tokens, 0, "DROP") && Is(tokens, 1, "TABLE"))
            return ParseDropTable(tokens, raw);

        // A single ALTER TABLE can carry several comma-separated actions
        // (ALTER TABLE t ADD a int, DROP COLUMN b, ADD c varchar(10)), each
        // independently applicable to the effective schema -- so this
        // expands into one MigrationStatement per action instead of one for
        // the whole clause.
        if (Is(tokens, 0, "ALTER") && Is(tokens, 1, "TABLE"))
            return ParseAlterTable(tokens, raw);

        if (Is(tokens, 0, "DROP") && Is(tokens, 1, "INDEX"))
            return ParseDropIndex(tokens, raw);

        // Statements that cannot change the table/column model.
        if ((Is(tokens, 0, "CREATE") && (Is(tokens, 1, "INDEX") || Is(tokens, 1, "UNIQUE"))) ||
            Is(tokens, 0, "SET") || Is(tokens, 0, "USE") ||
            Is(tokens, 0, "BEGIN") || Is(tokens, 0, "COMMIT") || Is(tokens, 0, "ROLLBACK") ||
            Is(tokens, 0, "GRANT") || Is(tokens, 0, "REVOKE") || Is(tokens, 0, "DENY"))
        {
            return new List<MigrationStatement> { new MigrationStatement { Kind = MigrationStatementKind.Ignored, RawText = raw } };
        }

        return new List<MigrationStatement> { new MigrationStatement { Kind = MigrationStatementKind.Unsupported, RawText = raw } };
    }

    private static List<MigrationStatement> ParseCreateTable(List<Token> tokens, string raw)
    {
        var stmt = new MigrationStatement { Kind = MigrationStatementKind.CreateTable, RawText = raw };
        int pos = 2;
        if (Is(tokens, pos, "IF") && Is(tokens, pos + 1, "NOT") && Is(tokens, pos + 2, "EXISTS"))
        {
            stmt.IfNotExists = true;
            pos += 3;
        }
        stmt.TableName = ReadObjectName(tokens, ref pos);
        stmt.TableNameQuoted = tokens[pos - 1].IsQuoted;
        if (stmt.TableName.Length == 0 || !IsSymbol(tokens, pos, "("))
            return new List<MigrationStatement> { Unsupported(raw) };
        pos++; // skip (

        // Table-level UNIQUE/FOREIGN/CHECK constraints aren't modeled (the
        // simulator populates no secondary index, check, or table-level FK
        // from migrations; only an inline column REFERENCES is captured) -- each becomes its own sibling Unsupported statement
        // so JNT9001 fires, matching ALTER TABLE ADD CONSTRAINT's identical
        // handling, instead of silently vanishing with no diagnostic at all.
        var unsupported = new List<MigrationStatement>();

        foreach (var def in SplitTopLevel(tokens, ref pos))
        {
            // Table-level constraints: PRIMARY KEY (a, b) marks columns;
            // CONSTRAINT name PRIMARY KEY (...) likewise; others ignored.
            int c = 0;
            if (Is(def, 0, "CONSTRAINT"))
                c = 2; // skip CONSTRAINT <name>
            if (Is(def, c, "PRIMARY") && Is(def, c + 1, "KEY"))
            {
                // AUD-R16-01: SQL Server's idiomatic CONSTRAINT name PRIMARY
                // KEY CLUSTERED (...) / NONCLUSTERED (...) -- the literal
                // text SSMS itself generates for every scripted table -- has
                // an optional CLUSTERED/NONCLUSTERED keyword between KEY and
                // the paren column list. ReadParenNameList requires "("
                // immediately after the position it's given, so without this
                // skip it silently returned an empty list and no column
                // ever got IsPrimaryKey set here.
                int pkPos = SkipClusteredKeyword(def, c + 2);
                var pkNames = ReadParenNameList(def, pkPos);
                if (pkNames.Count > 0)
                {
                    foreach (var pkName in pkNames)
                    {
                        var col = stmt.Columns.Find(x => string.Equals(x.Name, pkName, StringComparison.OrdinalIgnoreCase));
                        if (col != null)
                        {
                            col.IsPrimaryKey = true;
                            col.IsNullable = false;
                        }
                    }
                }
                else
                {
                    // Unparseable PRIMARY KEY clause (even after the
                    // CLUSTERED/NONCLUSTERED skip above): previously this
                    // just vanished with no diagnostic at all, unlike the
                    // sibling UNIQUE/FOREIGN/CHECK branch below. Surface it
                    // the same way so JNT9001 fires instead of silence.
                    var clauseWords = new List<string>(def.Count);
                    foreach (var t in def)
                        clauseWords.Add(t.Value);
                    unsupported.Add(Unsupported($"{raw} -- table-level constraint dropped: {string.Join(" ", clauseWords)}"));
                }
                continue;
            }
            if (Is(def, c, "UNIQUE") || Is(def, c, "FOREIGN") || Is(def, c, "CHECK"))
            {
                var clauseWords = new List<string>(def.Count);
                foreach (var t in def)
                    clauseWords.Add(t.Value);
                unsupported.Add(Unsupported($"{raw} -- table-level constraint dropped: {string.Join(" ", clauseWords)}"));
                continue;
            }

            var column = ParseColumnDef(def, stmt);
            if (column != null)
            {
                stmt.Columns.Add(column);
                for (int k = 0; k + 2 < def.Count; k++)
                {
                    if (Is(def, k, "PRIMARY") && Is(def, k + 1, "KEY") && Is(def, k + 2, "DESC"))
                        stmt.PrimaryKeyIsNotRowid = true;
                }
            }
        }

        for (int k = pos + 1; k + 1 < tokens.Count; k++)
        {
            if (Is(tokens, k, "WITHOUT") && Is(tokens, k + 1, "ROWID"))
                stmt.PrimaryKeyIsNotRowid = true;
        }

        if (stmt.Columns.Count == 0)
            return new List<MigrationStatement> { Unsupported(raw) };

        var results = new List<MigrationStatement> { stmt };
        results.AddRange(unsupported);
        return results;
    }

    // DROP TABLE [IF EXISTS] a [, b ...]: one DropTable statement per table.
    private static List<MigrationStatement> ParseDropTable(List<Token> tokens, string raw)
    {
        int pos = 2;
        bool ifExists = false;
        if (Is(tokens, pos, "IF") && Is(tokens, pos + 1, "EXISTS"))
        {
            ifExists = true;
            pos += 2;
        }
        var results = new List<MigrationStatement>();
        while (true)
        {
            string name = ReadObjectName(tokens, ref pos);
            if (name.Length == 0)
                return new List<MigrationStatement> { Unsupported(raw) };
            results.Add(new MigrationStatement
            {
                Kind = MigrationStatementKind.DropTable,
                TableName = name,
                IfExists = ifExists,
                RawText = raw
            });
            if (!IsSymbol(tokens, pos, ","))
                return results;
            pos++;
        }
    }

    // DROP INDEX [CONCURRENTLY] [IF EXISTS] name [, name ...] [ON table] [CASCADE|RESTRICT]
    // SQL Server also takes "name ON table [, name ON table ...]": one statement
    // per ON clause. Each name keeps its qualifier (SQL Server's "table.name",
    // Postgres's "schema.name"), which the simulator reads per dialect. An
    // unquoted name folds to lower case as Postgres does; other dialects match
    // it ignoring case.
    private static List<MigrationStatement> ParseDropIndex(List<Token> tokens, string raw)
    {
        var results = new List<MigrationStatement>();
        int pos = 2;
        if (Is(tokens, pos, "CONCURRENTLY"))
            pos++;
        if (Is(tokens, pos, "IF") && Is(tokens, pos + 1, "EXISTS"))
            pos += 2;
        while (true)
        {
            var stmt = new MigrationStatement { Kind = MigrationStatementKind.DropIndex, RawText = raw };
            while (true)
            {
                if (pos >= tokens.Count || tokens[pos].Type != TokenType.Identifier)
                    return new List<MigrationStatement> { Unsupported(raw) };
                string name = tokens[pos].Value;
                bool quoted = tokens[pos].IsQuoted;
                pos++;
                while (IsSymbol(tokens, pos, ".") && pos + 1 < tokens.Count && tokens[pos + 1].Type == TokenType.Identifier)
                {
                    name += "." + tokens[pos + 1].Value;
                    quoted = tokens[pos + 1].IsQuoted;
                    pos += 2;
                }
                stmt.ColumnNames.Add(quoted ? name : name.ToLowerInvariant());
                if (!IsSymbol(tokens, pos, ","))
                    break;
                pos++;
            }
            results.Add(stmt);
            if (!Is(tokens, pos, "ON"))
                return results;
            pos++;
            stmt.TableName = ReadObjectName(tokens, ref pos);
            if (stmt.TableName.Length == 0)
                return new List<MigrationStatement> { Unsupported(raw) };
            if (!IsSymbol(tokens, pos, ","))
                return results;
            pos++;
        }
    }

    /// <summary>One comma-separated action clause within an ALTER TABLE
    /// statement (ADD/DROP/ALTER/MODIFY), plus its column-def bodies. Bodies
    /// after the first are bare continuations (e.g. the "b int" in
    /// "ADD a int, b int") that belong to the same action rather than
    /// starting a new one.</summary>
    private enum AlterAction { Add, Drop, Alter, Modify }

    private sealed class AlterActionGroup
    {
        public AlterAction Action;
        public List<List<Token>> Bodies { get; } = new();
    }

    private static List<MigrationStatement> ParseAlterTable(List<Token> tokens, string raw)
    {
        int pos = 2;
        string tableName = ReadObjectName(tokens, ref pos);
        if (tableName.Length == 0)
            return new List<MigrationStatement> { Unsupported(raw) };

        var groups = GroupAlterActions(tokens, pos);
        if (groups == null || groups.Count == 0)
            return new List<MigrationStatement> { Unsupported(raw) };

        var results = new List<MigrationStatement>(groups.Count);
        foreach (var group in groups)
        {
            results.Add(group.Action switch
            {
                AlterAction.Add => ParseAddAction(group.Bodies, tableName, raw),
                AlterAction.Drop => ParseDropAction(group.Bodies, tableName, raw),
                _ => ParseAlterOrModifyAction(group.Action, group.Bodies, tableName, raw)
            });
        }
        return results;
    }

    /// <summary>
    /// Splits the tokens after the table name on top-level commas, then
    /// groups those comma-separated clauses by which one opens a new action
    /// (ADD/DROP/ALTER/MODIFY) versus which is a bare continuation of the
    /// action before it. ADD/DROP/COLUMN aren't tokenizer keywords (they
    /// tokenize as plain identifiers), so without this grouping a second
    /// action in the same statement (e.g. "ADD a int, DROP COLUMN b") used
    /// to satisfy ParseColumnDef's "identifier identifier" shape and get
    /// misparsed as a phantom column instead of its own action.
    /// </summary>
    private static List<AlterActionGroup>? GroupAlterActions(List<Token> tokens, int pos)
    {
        var segments = SplitRemaining(tokens, pos);

        var groups = new List<AlterActionGroup>();
        foreach (var segment in segments)
        {
            if (segment.Count == 0)
                continue;

            AlterAction? action = Is(segment, 0, "ADD") ? AlterAction.Add
                : Is(segment, 0, "DROP") ? AlterAction.Drop
                : Is(segment, 0, "ALTER") ? AlterAction.Alter
                : Is(segment, 0, "MODIFY") ? AlterAction.Modify
                : null;

            if (action != null)
            {
                var group = new AlterActionGroup { Action = action.Value };
                group.Bodies.Add(segment.GetRange(1, segment.Count - 1));
                groups.Add(group);
            }
            else if (groups.Count > 0)
            {
                groups[groups.Count - 1].Bodies.Add(segment);
            }
            else
            {
                // First clause has no recognizable action verb: malformed.
                return null;
            }
        }
        return groups;
    }

    // ALTER TABLE t ADD [COLUMN] <coldef> [, <coldef> ...]
    private static MigrationStatement ParseAddAction(List<List<Token>> bodies, string tableName, string raw)
    {
        var first = bodies[0];
        int p = 0;
        if (Is(first, p, "COLUMN"))
            p++;
        bool ifNotExists = false;
        if (Is(first, p, "IF") && Is(first, p + 1, "NOT") && Is(first, p + 2, "EXISTS"))
        {
            ifNotExists = true;
            p += 3;
        }

        if (Is(first, p, "CONSTRAINT") || Is(first, p, "PRIMARY") ||
            Is(first, p, "UNIQUE") || Is(first, p, "FOREIGN") || Is(first, p, "CHECK"))
        {
            int constraintPos = p;
            if (Is(first, constraintPos, "CONSTRAINT"))
                constraintPos += 2; // skip CONSTRAINT <name>

            // ADD [CONSTRAINT name] PRIMARY KEY (a, b): the common
            // create-then-constrain pattern (a table created without an
            // inline PK, keyed later). Mirrors ParseCreateTable's
            // table-level PRIMARY KEY (...) handling instead of silently
            // dropping it — a table keyed only this way used to never
            // get IsPrimaryKey set, so UpsertKeyResolver silently skipped
            // auto-CRUD Upsert synthesis for it with no diagnostic at all.
            if (Is(first, constraintPos, "PRIMARY") && Is(first, constraintPos + 1, "KEY"))
            {
                // AUD-R16-01: skip the optional CLUSTERED/NONCLUSTERED
                // keyword SQL Server allows between KEY and the column
                // list -- see the matching comment in ParseCreateTable.
                int pkPos = SkipClusteredKeyword(first, constraintPos + 2);
                var pkColumns = ReadParenNameList(first, pkPos);
                if (pkColumns.Count > 0)
                {
                    var pkStmt = new MigrationStatement { Kind = MigrationStatementKind.AddPrimaryKey, TableName = tableName, RawText = raw };
                    pkStmt.ColumnNames.AddRange(pkColumns);
                    return pkStmt;
                }
            }

            // UNIQUE/FOREIGN/CHECK constraints (and an unparseable ADD
            // PRIMARY KEY) aren't modeled — the simulator has no
            // secondary-index or FK population from migrations. Unsupported
            // means JNT9001 fires so the developer knows the effective
            // schema may be incomplete, instead of the change silently
            // vanishing, matching ALTER TABLE ... DROP CONSTRAINT below.
            return Unsupported(raw);
        }

        var stmt = new MigrationStatement { Kind = MigrationStatementKind.AddColumn, TableName = tableName, RawText = raw, IfNotExists = ifNotExists };
        var defs = new List<List<Token>> { first.GetRange(p, first.Count - p) };
        for (int i = 1; i < bodies.Count; i++)
            defs.Add(bodies[i]);

        foreach (var def in defs)
        {
            var column = ParseColumnDef(def, stmt);
            if (column == null)
                return Unsupported(raw);
            stmt.Columns.Add(column);
        }
        return stmt;
    }

    // ALTER TABLE t DROP COLUMN a [, b ...]
    private static MigrationStatement ParseDropAction(List<List<Token>> bodies, string tableName, string raw)
    {
        var first = bodies[0];
        if (!Is(first, 0, "COLUMN"))
            return Unsupported(raw); // e.g. DROP CONSTRAINT — not modeled

        var stmt = new MigrationStatement { Kind = MigrationStatementKind.DropColumn, TableName = tableName, RawText = raw };
        int start = 1;
        if (Is(first, 1, "IF") && Is(first, 2, "EXISTS"))
        {
            stmt.IfExists = true;
            start = 3;
        }
        for (int i = start; i < first.Count; i++)
        {
            if (IsColumnName(first[i]) && !(stmt.ColumnNames.Count > 0 && IsDropDependencyKeyword(first[i])))
                stmt.ColumnNames.Add(ColumnName(first[i]));
        }
        for (int i = 1; i < bodies.Count; i++)
        {
            foreach (var t in bodies[i])
            {
                if (IsColumnName(t) && !(stmt.ColumnNames.Count > 0 && IsDropDependencyKeyword(t)))
                    stmt.ColumnNames.Add(ColumnName(t));
            }
        }
        return stmt.ColumnNames.Count > 0 ? stmt : Unsupported(raw);
    }

    // Postgres/MariaDB trailing "DROP COLUMN c CASCADE|RESTRICT": an unquoted
    // keyword that is not a column name once a column has been read (a lone
    // "cascade" right after COLUMN is a column literally named cascade on Postgres).
    private static bool IsDropDependencyKeyword(Token t) =>
        !t.IsQuoted &&
        (string.Equals(t.Value, "CASCADE", StringComparison.OrdinalIgnoreCase) ||
         string.Equals(t.Value, "RESTRICT", StringComparison.OrdinalIgnoreCase));

    // ALTER TABLE t ALTER COLUMN <coldef>            (SQL Server)
    // ALTER TABLE t ALTER COLUMN c TYPE <type>       (PostgreSQL)
    // ALTER TABLE t MODIFY [COLUMN] <coldef>         (MySQL)
    private static MigrationStatement ParseAlterOrModifyAction(AlterAction action, List<List<Token>> bodies, string tableName, string raw)
    {
        // Neither form supports comma-continuation in any dialect — each
        // additional column repeats "ALTER COLUMN"/"MODIFY" (its own group).
        if (bodies.Count != 1)
            return Unsupported(raw);

        var body = bodies[0];
        bool isAlterColumn = action == AlterAction.Alter;
        int p = 0;
        if (isAlterColumn)
        {
            if (!Is(body, p, "COLUMN"))
                return Unsupported(raw); // "ALTER TABLE t ALTER x" without COLUMN isn't modeled
            p++;
        }
        else if (Is(body, p, "COLUMN"))
        {
            p++;
        }

        // PostgreSQL: ALTER COLUMN c SET/DROP NOT NULL and ALTER COLUMN c
        // SET/DROP DEFAULT [expr] have no type token at all -- unlike
        // "ALTER COLUMN c TYPE newtype" below, or SQL Server's "ALTER
        // COLUMN c type NOT NULL" -- so they don't fit ParseColumnDef's
        // "name type ..." grammar. Falling through to it anyway used to
        // either misparse the literal keyword as the column's new DbType
        // and apply the OPPOSITE nullability (DROP NOT NULL: "DROP"
        // tokenizes as a plain identifier, so it satisfied the name+type
        // shape with DbType "drop", and the trailing "NOT NULL" tokens
        // were then read as narrowing to NOT NULL -- the reverse of what
        // dropping the constraint means) or fail outright (SET NOT NULL/
        // DEFAULT: "SET" tokenizes as a keyword, never an identifier, so
        // ParseColumnDef's def[1]-is-identifier check always fails),
        // reporting a fully-modelable nullability change or no-op as
        // JNT9001 unmodeled. Recognize the four forms directly instead.
        if (isAlterColumn && p < body.Count && IsColumnName(body[p]) &&
            (Is(body, p + 1, "SET") || Is(body, p + 1, "DROP")))
        {
            bool isDrop = Is(body, p + 1, "DROP");
            if (Is(body, p + 2, "NOT") && Is(body, p + 3, "NULL"))
            {
                var nullStmt = new MigrationStatement
                {
                    Kind = MigrationStatementKind.AlterColumnNullability,
                    TableName = tableName,
                    RawText = raw,
                    NullableAfter = isDrop
                };
                nullStmt.ColumnNames.Add(ColumnName(body[p]));
                return nullStmt;
            }
            if (Is(body, p + 2, "DEFAULT"))
            {
                // No schema-shape impact: ColumnSchema tracks no default value.
                return new MigrationStatement { Kind = MigrationStatementKind.Ignored, TableName = tableName, RawText = raw };
            }
        }

        // PostgreSQL identity toggle: "ALTER COLUMN c ADD GENERATED [ALWAYS|
        // BY DEFAULT] AS IDENTITY [(...)]", "... DROP IDENTITY [IF EXISTS]",
        // "... SET GENERATED ...". Like SET/DROP NOT NULL/DEFAULT above,
        // these have no type token at all -- falling through to
        // ParseColumnDef below used to misparse the literal "ADD"/"DROP"/
        // "SET" keyword itself as the column's new DbType (corrupting its
        // real type/facets down to e.g. DbType "drop"), and for "DROP
        // IDENTITY" specifically, the literal "IDENTITY" keyword landed on
        // ParseColumnDef's IDENTITY-flag check and set IsIdentity=true --
        // the opposite of what DROP means. ApplyAlterColumn already can't
        // represent an identity toggle via AlterColumn for any non-MySQL
        // dialect (see its comment: Postgres identity stays pinned to the
        // pre-migration value regardless of what's parsed here), so there's
        // no correct way to model this; report it as unmodeled instead of
        // silently corrupting the column's type and facets.
        if (isAlterColumn && p < body.Count && IsColumnName(body[p]) &&
            (Is(body, p + 1, "ADD") || Is(body, p + 1, "DROP") || Is(body, p + 1, "SET")) &&
            (Is(body, p + 2, "GENERATED") || Is(body, p + 2, "IDENTITY")))
        {
            return Unsupported(raw);
        }

        // PostgreSQL "ALTER COLUMN c [SET DATA] TYPE t [USING expr]" changes
        // the type and nothing else. It used to be read as a full column
        // definition, so with no NULL/NOT NULL clause (Postgres allows none
        // there) the column came out nullable: a NOT NULL integer widened to
        // bigint generated as long?, and the impact report showed a
        // nullability change the migration never made. TypeOnly tells the
        // simulator to keep the existing nullability. A USING expression is
        // left to the flags loop, which skips its tokens; the NULL/NOT NULL
        // it might contain is overridden by TypeOnly.
        bool typeOnly = false;
        int typeAt = p + 1;
        if (isAlterColumn)
        {
            if (Is(body, typeAt, "SET") && Is(body, typeAt + 1, "DATA") && Is(body, typeAt + 2, "TYPE"))
                typeAt += 2;
            if (p < body.Count && IsColumnName(body[p]) && Is(body, typeAt, "TYPE"))
                typeOnly = true;
        }

        var def = new List<Token>();
        for (int i = p; i < body.Count; i++)
        {
            if (typeOnly && i > p && i <= typeAt)
                continue;
            def.Add(body[i]);
        }

        var stmt = new MigrationStatement { Kind = MigrationStatementKind.AlterColumn, TableName = tableName, RawText = raw, TypeOnly = typeOnly };
        var column = ParseColumnDef(def, stmt);
        if (column == null)
            return Unsupported(raw);
        stmt.Columns.Add(column);
        return stmt;
    }

    /// <summary>
    /// Parses "name type[(facets)] [flags]" into a ColumnSchema. Facets fill
    /// maxLength for text/binary and precision/scale for decimal/numeric.
    /// Flags: NOT NULL, NULL, PRIMARY KEY, IDENTITY[(s,i)]; DEFAULT values
    /// are skipped. Returns null when the shape is unrecognizable.
    /// </summary>
    private static ColumnSchema? ParseColumnDef(List<Token> def, MigrationStatement stmt)
    {
        var column = ParseColumnDef(def, out var enumMembers, out var reference, out var charset, out var after);
        if (column != null && enumMembers != null)
            stmt.EnumMembers[column.Name] = enumMembers;
        if (column != null && charset != null)
            stmt.CharsetIsUnicode[column.Name] = charset.StartsWith("utf", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(charset, "ucs2", StringComparison.OrdinalIgnoreCase);
        if (column != null && reference != null)
        {
            reference.FromColumn = column.Name;
            stmt.ForeignKeys.Add(reference);
        }
        if (column != null && after != null)
            stmt.ColumnPositions[column.Name] = after;
        return column;
    }

    private static ColumnSchema? ParseColumnDef(List<Token> def, out List<string>? enumMembers, out ForeignKeySchema? reference, out string? charset, out string? after)
    {
        enumMembers = null;
        reference = null;
        charset = null;
        after = null;
        if (def.Count < 2 || !IsColumnName(def[0]))
            return null;

        // SQL Server computed column shorthand has no declared type: "Total
        // AS (Qty * Price) [PERSISTED] [NOT NULL|NULL]". Must be special-cased
        // before the "def[1] must be an Identifier" type-name check below --
        // "AS" tokenizes as a Keyword, not an Identifier, so without this
        // branch ParseColumnDef returned null and ParseCreateTable silently
        // dropped the column from the effective schema with no diagnostic,
        // so a later query selecting it falsely failed JNT2002 "column does
        // not exist" even though the column is real and live.
        //
        // T-SQL does not require the parentheses ("Total AS Qty * Price"),
        // and a parenthesised group need not be the whole expression
        // ("AS (Qty) + CASE ..."). Either way the expression runs to the first
        // PERSISTED outside a paren group (the only thing that may follow it),
        // so a "CASE WHEN x IS NOT NULL ..." inside it is not read as the
        // column's nullability. NOT NULL or NULL straight after a leading
        // paren group also ends it: "AS (a + b) NOT NULL" is accepted as the
        // column's nullability though T-SQL wants PERSISTED first. A group
        // later in the expression does not, so "CASE WHEN (qty) NOT IN ..."
        // keeps scanning.
        if (def[1].Type == TokenType.Keyword && string.Equals(def[1].Value, "AS", StringComparison.OrdinalIgnoreCase) &&
            def.Count > 2)
        {
            var computed = new ColumnSchema
            {
                Name = ColumnName(def[0]),
                DbType = string.Empty, // expression type isn't declared; DialectMapper falls back to "object"
                IsComputed = true,
                IsNullable = true
            };
            int cp = 2;
            // Stryker disable once Equality : `<=` runs one extra iteration at cp == def.Count where Is() and IsSymbol() see no token, so cp ends at Count + 1 and the nullability loop below, bounded by cp < def.Count, is skipped for Count and Count + 1 alike (`>` is also hidden by this disable; the PERSISTED NOT NULL tests kill it)
            while (cp < def.Count && !Is(def, cp, "PERSISTED"))
            {
                if (!IsSymbol(def, cp, "("))
                {
                    cp++;
                    continue;
                }
                bool leading = cp == 2;
                SkipParenGroup(def, ref cp);
                if (leading && ((Is(def, cp, "NOT") && Is(def, cp + 1, "NULL")) || Is(def, cp, "NULL")))
                    break;
            }
            // Stryker disable once Equality : `<=` runs one extra iteration at cp == def.Count where Is() sees no token and the catch-all only advances cp, so it ends in the same state; `<`-to-`>` is also covered by this disable but skips the loop, which any computed-column test with NULL or NOT NULL after the expression kills (`>` is also hidden by this disable; existing tests kill it)
            while (cp < def.Count)
            {
                if (Is(def, cp, "NOT") && Is(def, cp + 1, "NULL")) { computed.IsNullable = false; cp += 2; continue; }
                if (Is(def, cp, "NULL")) { computed.IsNullable = true; cp++; continue; }
                cp++;
            }
            return computed;
        }

        if (def[1].Type != TokenType.Identifier)
            return null;

        var column = new ColumnSchema
        {
            Name = ColumnName(def[0]),
            DbType = def[1].Value.ToLowerInvariant(),
            IsNullable = true
        };

        // Postgres SERIAL/BIGSERIAL/SMALLSERIAL are sugar for an integer
        // column with a nextval() sequence default -- the type name itself
        // IS the identity signal (unlike SQL Server's "int IDENTITY", a
        // separate trailing keyword). The flag-scanning loop below also
        // checks for a literal "SERIAL" token, but that can never match
        // here: "serial" was just consumed above as the column's DbType
        // (def[1]), not seen again at pos 2+. Matches the live
        // PostgresExtractor, whose is_identity check is column_default LIKE
        // 'nextval(%'.
        // Round 21 (AUD-R21-01): "serial2"/"serial4"/"serial8" are Postgres's
        // own documented pure-numeric synonyms for
        // "smallserial"/"serial"/"bigserial" respectively (same sugar, same
        // nextval() identity signal) -- sibling-swept from round 19's
        // "smallserial" gap (AUD-R19-01) and round 19's own residual note
        // that these spellings were checked and found unrecognized by this
        // exact IsIdentity detection.
        if (column.DbType is "serial" or "bigserial" or "smallserial"
            or "serial2" or "serial4" or "serial8")
            column.IsIdentity = true;

        int pos = 2;

        // Some Postgres base types are multi-word ("double precision",
        // "character varying", "bit varying", "timestamp/time [with|without]
        // time zone"), matching DialectMapper.MapDbTypeToCSharp's own
        // multi-word case-arm strings. The facet paren for these (if any)
        // follows the LAST word, not the first, so the continuation words
        // must be absorbed into DbType before the "(facets)" check below --
        // otherwise it looks for "(" immediately after the first word and
        // silently never finds "character varying(255)"'s "(255)", losing
        // the facet entirely (a live pull of the same column would still
        // report MaxLength=255).
        if (column.DbType == "double" && Is(def, pos, "PRECISION"))
        {
            column.DbType += " precision";
            // Stryker disable once Statement,Update : a dropped or reversed `pos++` leaves pos on PRECISION (or back on "double"); the facet check below then misses any "(n)", but ApplyFacets ignores facets for "double precision", and the flags loop's catchall skips double/PRECISION/(/n/) since none is a flag keyword
            pos++;
        }
        else if ((column.DbType == "character" || column.DbType == "bit") && Is(def, pos, "VARYING"))
        {
            column.DbType += " varying";
            pos++;
        }
        // (facets): (40), (10,2), (max)
        int? first = null, second = null;
        bool isMax = false;
        // MySQL inline ENUM('a','b'): the member list is the type. Read it
        // here rather than letting the facet branch below stall on the first
        // literal, so the simulator can build the {Table}{Column} enum a live
        // pull would capture (see EnumMembers).
        if (column.DbType == "enum" && IsSymbol(def, pos, "("))
        {
            var members = new List<string>();
            int ep = pos + 1;
            while (ep < def.Count && def[ep].Type == TokenType.Literal)
            {
                members.Add(def[ep].Value.Replace("''", "'"));
                ep++;
                if (!IsSymbol(def, ep, ","))
                    break;
                ep++;
            }
            if (members.Count > 0 && IsSymbol(def, ep, ")"))
            {
                enumMembers = members;
                // Stryker disable once Arithmetic : stopping on the last member instead leaves a literal and the ")" for the flags loop, whose Is() matches no literal and whose catch-all skips both
                pos = ep + 1;
            }
        }
        if (IsSymbol(def, pos, "("))
        {
            pos++;
            if (pos < def.Count && def[pos].Type == TokenType.Number && int.TryParse(def[pos].Value, out int f))
            {
                first = f;
                pos++;
                if (IsSymbol(def, pos, ",") && pos + 1 < def.Count &&
                    def[pos + 1].Type == TokenType.Number && int.TryParse(def[pos + 1].Value, out int sec))
                {
                    second = sec;
                    pos += 2;
                }
            }
            else if (Is(def, pos, "MAX"))
            {
                isMax = true;
                pos++;
            }
            if (IsSymbol(def, pos, ")"))
                pos++;
        }

        // "time"/"timestamp" WITH/WITHOUT TIME ZONE comes after the optional
        // precision facet ("TIME(6) WITH TIME ZONE"), not before it -- must
        // run after the facet-paren above is consumed, or a faceted column
        // never matches WITH/WITHOUT here (pos still sits on "(") and DbType
        // stays bare "time"/"timestamp". For "time" that's not just a lost
        // dbType string: DialectMapper.MapDbTypeToCSharp maps bare "time" to
        // TimeSpan but "time with time zone" to DateTimeOffset, so a
        // migration-declared "TIME(6) WITH TIME ZONE" column silently
        // generated as TimeSpan instead of DateTimeOffset -- disagreeing with
        // a live pull of the same column.
        if (column.DbType is "timestamp" or "time")
        {
            if (Is(def, pos, "WITHOUT") && Is(def, pos + 1, "TIME") && Is(def, pos + 2, "ZONE"))
            {
                column.DbType += " without time zone";
                pos += 3;
            }
            else if (Is(def, pos, "WITH") && Is(def, pos + 1, "TIME") && Is(def, pos + 2, "ZONE"))
            {
                column.DbType += " with time zone";
                pos += 3;
            }
        }
        // Postgres's own abbreviations, spelled out as a live pull's
        // data_type reports them, so the mapper and the diff see one type.
        else if (column.DbType == "timestamptz")
            column.DbType = "timestamp with time zone";
        else if (column.DbType == "timetz")
            column.DbType = "time with time zone";

        ApplyFacets(column, first, second, isMax);

        // flags
        // Stryker disable once Equality : `<=` runs one extra iteration at pos == def.Count where Is()/IsSymbol() see no token and the catch-all only advances pos, so it ends in the same state (`>` is also hidden by this disable; existing tests kill it)
        while (pos < def.Count)
        {
            if (Is(def, pos, "NOT") && Is(def, pos + 1, "NULL"))
            {
                column.IsNullable = false;
                pos += 2;
                continue;
            }
            if (Is(def, pos, "NULL"))
            {
                column.IsNullable = true;
                pos++;
                continue;
            }
            if (Is(def, pos, "PRIMARY") && Is(def, pos + 1, "KEY"))
            {
                column.IsPrimaryKey = true;
                column.IsNullable = false;
                pos += 2;
                continue;
            }
            if (Is(def, pos, "IDENTITY") || Is(def, pos, "AUTO_INCREMENT") ||
                Is(def, pos, "AUTOINCREMENT") || Is(def, pos, "SERIAL"))
            {
                column.IsIdentity = true;
                pos++;
                // optional IDENTITY(seed, increment)
                if (IsSymbol(def, pos, "("))
                {
                    SkipParenGroup(def, ref pos);
                }
                continue;
            }
            // MySQL's UNSIGNED modifier ("int unsigned", "int(10) unsigned
            // zerofill"): must land in DbType, not be dropped as an unknown
            // flag, since DialectMapper.MapDbTypeToCSharp only widens to
            // uint/ulong/ushort when dbType.Contains("unsigned") -- exactly
            // the format MySqlExtractor's live-pull path already produces
            // (dataType + " unsigned"). Without this, a migration-declared
            // "int unsigned" column simulated here silently disagreed with
            // the same column live-pulled post-migration: the simulated
            // schema mapped it to plain (signed) "int", reintroducing the
            // overflow bug the unsigned mapping fix exists to prevent.
            // ZEROFILL always rides with UNSIGNED and never appears alone;
            // skipped rather than appended, to match MySqlExtractor's format
            // exactly (it never captures ZEROFILL either). The outer loop's
            // catchall skips the ZEROFILL token like any other unknown flag.
            if (Is(def, pos, "UNSIGNED"))
            {
                column.DbType += " unsigned";
                pos++;
                continue;
            }
            if ((Is(def, pos, "CHARACTER") && Is(def, pos + 1, "SET")) || Is(def, pos, "CHARSET"))
            {
                pos += Is(def, pos, "CHARSET") ? 1 : 2;
                if (pos < def.Count)
                {
                    charset = def[pos].Value;
                    pos++;
                }
                continue;
            }
            if (Is(def, pos, "DEFAULT"))
            {
                // skip the default expression (single token or parenthesized)
                pos++;
                if (IsSymbol(def, pos, "("))
                    SkipParenGroup(def, ref pos);
                else
                {
                    pos++;
                    if (IsSymbol(def, pos, "("))
                        SkipParenGroup(def, ref pos);
                }
                continue;
            }
            // Postgres identity ("GENERATED ALWAYS|BY DEFAULT AS IDENTITY
            // [(seq options)]") vs. MySQL/Postgres generated/computed columns
            // ("GENERATED ALWAYS AS (expr) STORED|VIRTUAL"). Without this,
            // the generic unknown-flag skip below consumed GENERATED/ALWAYS/
            // AS/the parenthesized expression/STORED one token at a time and
            // IsComputed was never set -- CrudColumnRules then included the
            // column in generated INSERT/UPDATE statements, which compile
            // clean and fail at runtime ("cannot insert into generated
            // column").
            if (Is(def, pos, "GENERATED"))
            {
                pos++;
                if (Is(def, pos, "ALWAYS"))
                    pos++;
                else if (Is(def, pos, "BY") && Is(def, pos + 1, "DEFAULT"))
                    pos += 2;
                if (Is(def, pos, "AS"))
                {
                    pos++;
                    // "AS IDENTITY [(seq options)]" falls through to the
                    // IDENTITY flag above on the next pass of the loop.
                    if (IsSymbol(def, pos, "("))
                    {
                        column.IsComputed = true;
                        // A trailing STORED/VIRTUAL is left to the outer
                        // loop's catchall, like any other unknown flag.
                        SkipParenGroup(def, ref pos);
                    }
                }
                continue;
            }
            // Inline "REFERENCES t [(c)] [ON DELETE|UPDATE action ...]". The
            // catch-all below used to skip it a token at a time, so the
            // foreign key vanished with no JNT9001 (unlike the table-level
            // FOREIGN KEY form), and "ON DELETE SET NULL" landed on the NULL
            // flag above and made a NOT NULL column nullable. The target is
            // recorded for the simulator, which knows the dialect (MySQL
            // ignores inline REFERENCES) and can resolve an omitted column
            // to the target's primary key.
            if (Is(def, pos, "REFERENCES"))
            {
                pos++;
                string toTable = ReadObjectName(def, ref pos);
                var toColumns = ReadParenNameList(def, pos);
                if (IsSymbol(def, pos, "("))
                    SkipParenGroup(def, ref pos);
                while (Is(def, pos, "ON") && (Is(def, pos + 1, "DELETE") || Is(def, pos + 1, "UPDATE")))
                {
                    pos += 2;
                    pos += Is(def, pos, "SET") || Is(def, pos, "NO") ? 2 : 1;
                }
                if (toTable.Length > 0)
                {
                    reference = new ForeignKeySchema
                    {
                        ToTable = toTable,
                        ToColumn = toColumns.Count == 1 ? toColumns[0] : string.Empty
                    };
                }
                continue;
            }
            // MySQL column position: FIRST, or AFTER <column>.
            if (Is(def, pos, "FIRST"))
            {
                after = string.Empty;
                pos++;
                continue;
            }
            if (Is(def, pos, "AFTER") && pos + 1 < def.Count && IsColumnName(def[pos + 1]))
            {
                after = ColumnName(def[pos + 1]);
                pos += 2;
                continue;
            }
            pos++; // unknown flag (COLLATE x, CONSTRAINT inline, ...) — skip token
        }

        return column;
    }

    // The tokenizer makes the aggregate names keywords, but every dialect
    // accepts them as unquoted column names. A keyword token is upper-cased,
    // so its written case is lost; lower case is what Postgres folds it to.
    private static bool IsColumnName(Token t) =>
        t.Type == TokenType.Identifier ||
        (t.Type == TokenType.Keyword && t.Value is "COUNT" or "SUM" or "AVG" or "MIN" or "MAX");

    private static string ColumnName(Token t) =>
        t.Type == TokenType.Keyword ? t.Value.ToLowerInvariant() : BareName(t.Value);

    /// <summary>
    /// Advances <paramref name="pos"/> past a balanced "(...)" group starting
    /// at <paramref name="pos"/>, tracking nested parens so a function call
    /// inside the expression (e.g. "(ROUND(price, 2))") doesn't terminate
    /// early on its own inner ")". Callers must have checked that
    /// <paramref name="pos"/> is on "(".
    /// </summary>
    private static void SkipParenGroup(List<Token> def, ref int pos)
    {
        int depth = 0;
        // Stryker disable once Equality : `<=` runs one extra iteration at pos == def.Count where IsSymbol() sees no token, so depth never changes and the loop only advances pos past the end, which every caller bounds with pos < def.Count, false for Count and Count + 1 alike (`>` is also hidden by this disable; existing tests kill it)
        while (pos < def.Count)
        {
            if (IsSymbol(def, pos, "(")) depth++;
            else if (IsSymbol(def, pos, ")")) depth--;
            pos++;
            if (depth == 0) break;
        }
    }

    private static void ApplyFacets(ColumnSchema column, int? first, int? second, bool isMax)
    {
        string t = column.DbType;
        bool isText = t.Contains("char") || t.Contains("text") || t.Contains("clob");
        bool isBinary = t.Contains("binary") || t == "bytea" || t.Contains("blob") || t == "image";
        bool isDecimal = t is "decimal" or "numeric" or "money" or "smallmoney";
        // Postgres "bit"/"bit varying": the (n) facet is the bit length, not
        // a byte count, but DialectMapper.MapDbTypeToCSharp's "bit" case only
        // needs a length vs. null distinction (bare/length<=1 -> bool,
        // otherwise falls through to the unmapped "object" case) -- without
        // capturing it here, a migration-declared "bit(5)" always parsed as
        // MaxLength null, which wrongly satisfies that "length is null"
        // guard and mistyped a 5-bit bitstring as bool. A live pull of the
        // same column reports MaxLength=5 and correctly leaves it unmapped.
        bool isBitString = t is "bit" or "bit varying";

        if (isText || isBinary)
        {
            column.MaxLength = isMax ? -1 : first;
            if (isText)
                column.IsUnicode = t.StartsWith("n", StringComparison.Ordinal);
        }
        else if (isDecimal)
        {
            column.Precision = first;
            column.Scale = second ?? 0;
        }
        else if (isBitString)
        {
            column.MaxLength = first;
        }
    }

    private static MigrationStatement Unsupported(string raw) =>
        new MigrationStatement { Kind = MigrationStatementKind.Unsupported, RawText = raw };

    private static bool Is(List<Token> tokens, int index, string word) =>
        index >= 0 && index < tokens.Count &&
        (tokens[index].Type == TokenType.Identifier || tokens[index].Type == TokenType.Keyword) &&
        string.Equals(tokens[index].Value, word, StringComparison.OrdinalIgnoreCase);

    private static bool IsSymbol(List<Token> tokens, int index, string symbol) =>
        index < tokens.Count &&
        tokens[index].Type == TokenType.Symbol && tokens[index].Value == symbol;

    /// <summary>dbo.Gadgets -> Gadgets; bracket quoting already stripped by the tokenizer.</summary>
    private static string BareName(string name)
    {
        return name.Substring(name.LastIndexOf('.') + 1);
    }

    private static string ReadObjectName(List<Token> tokens, ref int pos)
    {
        if (pos < tokens.Count && tokens[pos].Type == TokenType.Identifier)
        {
            string name = BareName(tokens[pos].Value);
            pos++;
            // tokenizer may split [dbo].[Gadgets] into dbo . Gadgets
            while (IsSymbol(tokens, pos, ".") && pos + 1 < tokens.Count && tokens[pos + 1].Type == TokenType.Identifier)
            {
                name = BareName(tokens[pos + 1].Value);
                pos += 2;
            }
            return name;
        }
        return string.Empty;
    }

    /// <summary>Splits the tokens of a parenthesized body (starting after the
    /// opening paren) into top-level comma-separated chunks; leaves pos on
    /// the closing paren.</summary>
    private static List<List<Token>> SplitTopLevel(List<Token> tokens, ref int pos)
    {
        var result = new List<List<Token>>();
        var current = new List<Token>();
        int depth = 0;
        while (pos < tokens.Count)
        {
            var t = tokens[pos];
            if (t.Type == TokenType.Symbol && t.Value == "(")
            {
                depth++;
                current.Add(t);
            }
            else if (t.Type == TokenType.Symbol && t.Value == ")")
            {
                if (depth == 0)
                    break;
                depth--;
                current.Add(t);
            }
            else if (t.Type == TokenType.Symbol && t.Value == "," && depth == 0)
            {
                result.Add(new List<Token>(current));
                current.Clear();
            }
            else
            {
                current.Add(t);
            }
            pos++;
        }
        result.Add(current);
        return result;
    }

    /// <summary>Splits the remaining tokens into top-level comma-separated chunks.</summary>
    private static List<List<Token>> SplitRemaining(List<Token> tokens, int pos)
    {
        var result = new List<List<Token>>();
        var current = new List<Token>();
        int depth = 0;
        for (int i = pos; i < tokens.Count; i++)
        {
            var t = tokens[i];
            if (t.Type == TokenType.Symbol && t.Value == "(") depth++;
            if (t.Type == TokenType.Symbol && t.Value == ")") depth--;
            if (t.Type == TokenType.Symbol && t.Value == "," && depth == 0)
            {
                result.Add(new List<Token>(current));
                current.Clear();
                continue;
            }
            current.Add(t);
        }
        result.Add(current);
        return result;
    }

    private static List<string> ReadParenNameList(List<Token> tokens, int pos)
    {
        var names = new List<string>();
        if (!IsSymbol(tokens, pos, "("))
            return names;
        for (int i = pos + 1; i < tokens.Count; i++)
        {
            if (tokens[i].Type == TokenType.Symbol && tokens[i].Value == ")")
                break;
            if (IsColumnName(tokens[i]))
                names.Add(ColumnName(tokens[i]));
        }
        return names;
    }

    /// <summary>
    /// Advances past a SQL Server PRIMARY KEY CLUSTERED/NONCLUSTERED
    /// keyword at <paramref name="pos"/>, if present -- returns
    /// <paramref name="pos"/> unchanged otherwise. Only SQL Server allows
    /// this keyword between "PRIMARY KEY" and the column list; MySQL,
    /// Postgres and SQLite go straight to "(".
    /// </summary>
    private static int SkipClusteredKeyword(List<Token> tokens, int pos) =>
        Is(tokens, pos, "CLUSTERED") || Is(tokens, pos, "NONCLUSTERED") ? pos + 1 : pos;
}
