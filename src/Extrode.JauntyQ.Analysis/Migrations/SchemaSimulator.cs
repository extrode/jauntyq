using Extrode.JauntyQ.Schema;

namespace Extrode.JauntyQ.Analysis.Migrations;

/// <summary>
/// Applies parsed migration statements to a clone of the schema snapshot,
/// producing the effective (post-migration) schema the generator validates
/// and emits against. Invalid operations (create existing, drop/alter
/// missing) are JNT9002 errors; the statement is skipped and simulation
/// continues best-effort so later statements still surface their own issues.
/// </summary>
public static class SchemaSimulator
{
    public static DatabaseSchema Apply(
        DatabaseSchema snapshot,
        IEnumerable<(string FileName, List<MigrationStatement> Statements)> migrations,
        List<AnalysisDiagnostic> errors,
        ICollection<string>? createdTables = null)
    {
        var schema = Clone(snapshot);

        foreach (var (fileName, statements) in migrations)
        {
            foreach (var stmt in statements)
            {
                switch (stmt.Kind)
                {
                    case MigrationStatementKind.Ignored:
                        break;

                    case MigrationStatementKind.Unsupported:
                        errors.Add(AnalysisDiagnostic.Warning("JNT9001",
                            $"{fileName}: statement not simulated (effective schema may be incomplete): {Truncate(stmt.RawText)}"));
                        break;

                    case MigrationStatementKind.CreateTable:
                        if (ApplyCreateTable(schema, stmt, fileName, errors))
                            createdTables?.Add(stmt.TableName);
                        break;

                    case MigrationStatementKind.DropTable:
                        ApplyDropTable(schema, stmt, fileName, errors);
                        break;

                    case MigrationStatementKind.AddColumn:
                        ApplyAddColumn(schema, stmt, fileName, errors);
                        break;

                    case MigrationStatementKind.DropColumn:
                        ApplyDropColumn(schema, stmt, fileName, errors);
                        break;

                    case MigrationStatementKind.AlterColumn:
                        ApplyAlterColumn(schema, stmt, fileName, errors);
                        break;

                    case MigrationStatementKind.AlterColumnNullability:
                        ApplyAlterColumnNullability(schema, stmt, fileName, errors);
                        break;

                    case MigrationStatementKind.AddPrimaryKey:
                        ApplyAddPrimaryKey(schema, stmt, fileName, errors);
                        break;

                    case MigrationStatementKind.DropIndex:
                        ApplyDropIndex(schema, stmt);
                        break;

                    default:
                        // A MigrationStatementKind with no arm above. Reported
                        // rather than skipped: an unapplied statement leaves the
                        // effective schema silently understating the migration,
                        // and every downstream consumer then analyzes a baseline
                        // that does not match reality.
                        errors.Add(AnalysisDiagnostic.Warning("JNT9001",
                            $"{fileName}: statement not simulated (effective schema may be incomplete): {Truncate(stmt.RawText)}"));
                        break;
                }
            }
        }

        return schema;
    }

    private static bool ApplyCreateTable(DatabaseSchema schema, MigrationStatement stmt, string fileName, List<AnalysisDiagnostic> errors)
    {
        // Postgres resolves the new name as it stores it: an unquoted name
        // folded to lower case, a quoted one exactly. Matching it loosely
        // reported a false "already exists" for customers beside "Customers".
        // The statement keeps the folded name, so the inline enum and foreign
        // keys below name the same table; folding again is a no-op.
        bool postgres = string.Equals(schema.Dialect, "postgres", StringComparison.OrdinalIgnoreCase);
        if (postgres && !stmt.TableNameQuoted)
            stmt.TableName = stmt.TableName.ToLowerInvariant();
        if (postgres ? schema.Tables.ContainsKey(stmt.TableName) : TryFindTable(schema, stmt.TableName, out _))
        {
            if (!stmt.IfNotExists)
                errors.Add(AnalysisDiagnostic.Error("JNT9002",
                    $"{fileName}: table '{stmt.TableName}' already exists. If this migration was already deployed, archive it and re-run 'jaunty schema pull'."));
            return false;
        }

        var table = new TableSchema { Name = stmt.TableName, Columns = new Dictionary<string, ColumnSchema>() };
        foreach (var col in stmt.Columns)
        {
            if (TryFindColumnKey(table, col.Name, out _))
            {
                errors.Add(AnalysisDiagnostic.Error("JNT9002",
                    $"{fileName}: duplicate column '{col.Name}' in create table '{stmt.TableName}'."));
                continue;
            }
            table.Columns[col.Name] = Finalize(col, schema, stmt);
            ApplyInlineEnum(schema, stmt, stmt.TableName, col);
        }
        ApplySqliteRowidAliasing(table, schema.Dialect, stmt.PrimaryKeyIsNotRowid);
        schema.Tables[stmt.TableName] = table;
        ApplyInlineForeignKeys(schema, stmt, fileName, errors);
        return true;
    }

    private static void ApplyDropTable(DatabaseSchema schema, MigrationStatement stmt, string fileName, List<AnalysisDiagnostic> errors)
    {
        var enumNames = new List<string>();
        if (TryFindTable(schema, stmt.TableName, out var dropped))
        {
            foreach (var col in dropped.Columns.Values)
                if (col.EnumName != null)
                    enumNames.Add(col.EnumName);
        }
        if (!RemoveTable(schema, stmt.TableName) && !stmt.IfExists)
        {
            errors.Add(AnalysisDiagnostic.Error("JNT9002",
                $"{fileName}: cannot drop table '{stmt.TableName}': it does not exist in the effective schema."));
        }
        schema.ForeignKeys.RemoveAll(fk =>
            string.Equals(fk.FromTable, stmt.TableName, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(fk.ToTable, stmt.TableName, StringComparison.OrdinalIgnoreCase));
        foreach (string enumName in enumNames)
            RemoveUnusedMySqlEnum(schema, enumName);
    }

    private static void ApplyAddColumn(DatabaseSchema schema, MigrationStatement stmt, string fileName, List<AnalysisDiagnostic> errors)
    {
        if (!TryFindTable(schema, stmt.TableName, out var table))
        {
            errors.Add(AnalysisDiagnostic.Error("JNT9002",
                $"{fileName}: cannot add column to '{stmt.TableName}': table does not exist in the effective schema."));
            return;
        }
        foreach (var col in stmt.Columns)
        {
            if (TryFindColumnKey(table, col.Name, out _))
            {
                if (!stmt.IfNotExists)
                    errors.Add(AnalysisDiagnostic.Error("JNT9002",
                        $"{fileName}: column '{stmt.TableName}.{col.Name}' already exists. If this migration was already deployed, archive it and re-run 'jaunty schema pull'."));
                continue;
            }
            table.Columns[col.Name] = Finalize(col, schema, stmt);
            ApplyInlineEnum(schema, stmt, table.Name, col);
            if (stmt.ColumnPositions.TryGetValue(col.Name, out var after))
                MoveColumn(table, col.Name, after);
        }
        ApplyInlineForeignKeys(schema, stmt, fileName, errors);
    }

    /// <summary>
    /// Places a column FIRST (empty <paramref name="after"/>) or right after
    /// another, rebuilding the dictionary since its order is the column
    /// ordinal order. An unknown <paramref name="after"/> leaves it last.
    /// </summary>
    private static void MoveColumn(TableSchema table, string name, string after)
    {
        string? afterKey = null;
        if (after.Length > 0 && !TryFindColumnKey(table, after, out afterKey))
            return;
        var moved = table.Columns[name];
        var rebuilt = new Dictionary<string, ColumnSchema>();
        if (afterKey == null)
            rebuilt[name] = moved;
        foreach (var kvp in table.Columns)
        {
            if (string.Equals(kvp.Key, name, StringComparison.Ordinal))
                continue;
            rebuilt[kvp.Key] = kvp.Value;
            if (string.Equals(kvp.Key, afterKey, StringComparison.Ordinal))
                rebuilt[name] = moved;
        }
        table.Columns = rebuilt;
    }

    /// <summary>
    /// Inline column-level REFERENCES from CREATE TABLE / ADD COLUMN become
    /// foreign keys, as a live re-pull reports them. MySQL is skipped: it
    /// parses the inline form and creates no constraint. A clause naming no
    /// column targets the referenced table's primary key; when that is not a
    /// single known column the key is reported (JNT9001) rather than guessed.
    /// </summary>
    private static void ApplyInlineForeignKeys(DatabaseSchema schema, MigrationStatement stmt, string fileName, List<AnalysisDiagnostic> errors)
    {
        if (string.Equals(schema.Dialect, "mysql", StringComparison.OrdinalIgnoreCase))
            return;

        foreach (var reference in stmt.ForeignKeys)
        {
            string toColumn = reference.ToColumn;
            if (toColumn.Length == 0)
            {
                string? pk = null;
                int pkCount = 0;
                if (TryFindTable(schema, reference.ToTable, out var target))
                {
                    foreach (var col in target.Columns.Values)
                    {
                        if (!col.IsPrimaryKey)
                            continue;
                        pkCount++;
                        pk = col.Name;
                    }
                }
                if (pkCount != 1)
                {
                    errors.Add(AnalysisDiagnostic.Warning("JNT9001",
                        $"{fileName}: foreign key not simulated: '{stmt.TableName}.{reference.FromColumn}' REFERENCES '{reference.ToTable}' names no column, and that table has no single known primary-key column."));
                    continue;
                }
                toColumn = pk!;
            }

            schema.ForeignKeys.Add(new ForeignKeySchema
            {
                FromTable = stmt.TableName,
                FromColumn = reference.FromColumn,
                ToTable = reference.ToTable,
                ToColumn = toColumn
            });
        }
    }

    private static void ApplyDropColumn(DatabaseSchema schema, MigrationStatement stmt, string fileName, List<AnalysisDiagnostic> errors)
    {
        if (!TryFindTable(schema, stmt.TableName, out var table))
        {
            errors.Add(AnalysisDiagnostic.Error("JNT9002",
                $"{fileName}: cannot drop column from '{stmt.TableName}': table does not exist in the effective schema."));
            return;
        }

        foreach (var name in stmt.ColumnNames)
        {
            if (!TryFindColumnKey(table, name, out var actualKey))
            {
                if (!stmt.IfExists)
                    errors.Add(AnalysisDiagnostic.Error("JNT9002",
                        $"{fileName}: cannot drop column '{stmt.TableName}.{name}': it does not exist in the effective schema."));
                continue;
            }

            // Rebuild the dictionary: generated ordinals depend on column
            // order, and Dictionary reuses freed slots after Remove, which
            // would corrupt the order of any column added later. Exclude by
            // the resolved actual key (not the migration's possibly
            // differently-cased spelling), since that is the real key
            // present in the dictionary.
            string? enumName = table.Columns[actualKey].EnumName;
            bool droppedKey = table.Columns[actualKey].IsPrimaryKey;
            var rebuilt = new Dictionary<string, ColumnSchema>();
            foreach (var kvp in table.Columns)
            {
                if (!string.Equals(kvp.Key, actualKey, StringComparison.Ordinal))
                    rebuilt[kvp.Key] = kvp.Value;
            }
            table.Columns = rebuilt;

            RemoveColumnFromIndexes(table, actualKey, schema.Dialect);
            // Postgres drops the primary-key constraint with any of its columns.
            if (droppedKey && string.Equals(schema.Dialect, "postgres", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var column in table.Columns.Values)
                    column.IsPrimaryKey = false;
            }
            if (enumName != null)
                RemoveUnusedMySqlEnum(schema, enumName);
        }

        schema.ForeignKeys.RemoveAll(fk =>
            string.Equals(fk.FromTable, stmt.TableName, StringComparison.OrdinalIgnoreCase) &&
            stmt.ColumnNames.Exists(n => string.Equals(fk.FromColumn, n, StringComparison.OrdinalIgnoreCase)));
    }

    private static void ApplyAlterColumn(DatabaseSchema schema, MigrationStatement stmt, string fileName, List<AnalysisDiagnostic> errors)
    {
        if (!TryFindTable(schema, stmt.TableName, out var table))
        {
            errors.Add(AnalysisDiagnostic.Error("JNT9002",
                $"{fileName}: cannot alter column on '{stmt.TableName}': table does not exist in the effective schema."));
            return;
        }

        foreach (var col in stmt.Columns)
        {
            if (!TryFindColumnKey(table, col.Name, out var actualKey))
            {
                errors.Add(AnalysisDiagnostic.Error("JNT9002",
                    $"{fileName}: cannot alter column '{stmt.TableName}.{col.Name}': it does not exist in the effective schema."));
                continue;
            }

            // ALTER COLUMN changes type/nullability/facets; key status stays
            // with the existing column always. Identity status also stays
            // put for SQL Server/Postgres/SQLite, whose ALTER COLUMN cannot
            // touch identity at all (Postgres needs a separate ADD/DROP
            // GENERATED ... AS IDENTITY clause). MySQL's MODIFY is different:
            // it fully REDEFINES the column, so a MODIFY that omits
            // AUTO_INCREMENT really does drop it, and one that adds it really
            // does add it -- ParseColumnDef already captured whichever the
            // statement declared in col.IsIdentity, so honor that verbatim
            // for MySQL instead of forcing back the pre-migration value
            // (which previously made a MODIFY ... AUTO_INCREMENT silently
            // no-op: the simulated schema kept reporting non-identity while
            // a live re-pull after the same migration would report identity).
            var existing = table.Columns[actualKey];
            var updated = Finalize(col, schema, stmt);
            updated.IsPrimaryKey = existing.IsPrimaryKey;
            if (!string.Equals(schema.Dialect, "mysql", StringComparison.OrdinalIgnoreCase))
                updated.IsIdentity = existing.IsIdentity;
            if (stmt.TypeOnly)
                updated.IsNullable = existing.IsNullable;
            // MySQL MODIFY redefines the column, enum members included: the
            // old {Table}{Column} enum goes, and an ENUM(...) in the
            // statement builds its replacement. Without this the column lost
            // its EnumName, generated as string, and the enum type vanished
            // from the generated code while the impact report saw no change.
            if (existing.EnumName != null && string.Equals(schema.Dialect, "mysql", StringComparison.OrdinalIgnoreCase))
                schema.Enums.Remove(existing.EnumName);
            ApplyInlineEnum(schema, stmt, table.Name, updated);
            // Reassign under the RESOLVED key, not col.Name: if the migration
            // spells the column differently-cased than the stored key,
            // indexing by col.Name would silently ADD a second, duplicate
            // column entry instead of replacing the existing one (Dictionary
            // key equality is case-sensitive), corrupting column order and
            // leaving a phantom entry with a stale type behind.
            table.Columns[actualKey] = updated; // in-place value swap keeps order
        }
    }

    /// <summary>
    /// PostgreSQL ALTER COLUMN c SET/DROP NOT NULL: a nullability-only
    /// change. Unlike ApplyAlterColumn, this mutates the existing column in
    /// place rather than replacing it, so DbType/facets/identity/etc. are
    /// completely untouched -- there is no freshly-(mis)parsed replacement
    /// column to merge fields from or forget to preserve.
    /// </summary>
    private static void ApplyAlterColumnNullability(DatabaseSchema schema, MigrationStatement stmt, string fileName, List<AnalysisDiagnostic> errors)
    {
        if (!TryFindTable(schema, stmt.TableName, out var table))
        {
            errors.Add(AnalysisDiagnostic.Error("JNT9002",
                $"{fileName}: cannot alter column on '{stmt.TableName}': table does not exist in the effective schema."));
            return;
        }

        string colName = stmt.ColumnNames.Count > 0 ? stmt.ColumnNames[0] : string.Empty;
        if (!TryFindColumn(table, colName, out var existing))
        {
            errors.Add(AnalysisDiagnostic.Error("JNT9002",
                $"{fileName}: cannot alter column '{stmt.TableName}.{colName}': it does not exist in the effective schema."));
            return;
        }

        existing.IsNullable = stmt.NullableAfter;
    }

    private static void ApplyAddPrimaryKey(DatabaseSchema schema, MigrationStatement stmt, string fileName, List<AnalysisDiagnostic> errors)
    {
        if (!TryFindTable(schema, stmt.TableName, out var table))
        {
            errors.Add(AnalysisDiagnostic.Error("JNT9002",
                $"{fileName}: cannot add a primary key to '{stmt.TableName}': table does not exist in the effective schema."));
            return;
        }

        foreach (var name in stmt.ColumnNames)
        {
            if (!TryFindColumn(table, name, out var existing))
            {
                errors.Add(AnalysisDiagnostic.Error("JNT9002",
                    $"{fileName}: cannot add a primary key on '{stmt.TableName}.{name}': it does not exist in the effective schema."));
                continue;
            }

            existing.IsPrimaryKey = true;
            existing.IsNullable = false;
        }
    }

    /// <summary>
    /// Removes each named index from its table (the ON table, or the
    /// "table.name" qualifier, when given; otherwise any table). Postgres and
    /// SQLite qualify an index by schema, not table, and Postgres matches the
    /// (already folded or quoted) name exactly. A name the schema does not
    /// hold is not an error: CREATE INDEX is not simulated, so an index a
    /// prior migration created is legitimately absent here. The tokenizer
    /// joins a qualified name with dots, so a quoted name holding a dot
    /// ("ix.a") looks qualified: a name some index carries whole is that
    /// index, not a qualifier plus a shorter name.
    /// </summary>
    private static void ApplyDropIndex(DatabaseSchema schema, MigrationStatement stmt)
    {
        bool postgres = string.Equals(schema.Dialect, "postgres", StringComparison.OrdinalIgnoreCase);
        bool schemaQualified = postgres || string.Equals(schema.Dialect, "sqlite", StringComparison.OrdinalIgnoreCase);
        var nameComparison = postgres ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        var tables = new List<TableSchema>();
        foreach (var table in schema.Tables.Values)
        {
            if (stmt.TableName.Length == 0 || string.Equals(table.Name, stmt.TableName, StringComparison.OrdinalIgnoreCase))
                tables.Add(table);
        }
        foreach (string n in stmt.ColumnNames)
        {
            bool whole = tables.Exists(t => t.Indexes.Exists(ix => string.Equals(ix.Name, n, nameComparison)));
            int dot = whole ? -1 : n.LastIndexOf('.');
            foreach (var table in tables)
            {
                if (dot >= 0 && !schemaQualified)
                {
                    string qualifier = n.Substring(0, dot);
                    if (!string.Equals(table.Name, qualifier.Substring(qualifier.LastIndexOf('.') + 1), StringComparison.OrdinalIgnoreCase))
                        continue;
                }
                table.Indexes.RemoveAll(ix => string.Equals(ix.Name, n.Substring(dot + 1), nameComparison));
            }
        }
        // MySQL names the primary key's index PRIMARY: dropping it drops the key.
        if (string.Equals(schema.Dialect, "mysql", StringComparison.OrdinalIgnoreCase) && stmt.TableName.Length > 0 &&
            stmt.ColumnNames.Exists(n => string.Equals(n, "PRIMARY", StringComparison.OrdinalIgnoreCase)))
        {
            foreach (var table in tables)
            {
                foreach (var column in table.Columns.Values)
                    column.IsPrimaryKey = false;
            }
        }
    }

    /// <summary>
    /// A dropped column can't linger in the table's index metadata: a real
    /// database requires an indexed column's index to be dropped or altered
    /// before/when the column itself goes (or auto-drops it via CASCADE),
    /// and JNT8004/8006/8007 plus the N+1 analyzer's unique-key checks all
    /// read TableSchema.Indexes directly. An index that references the
    /// dropped column is removed entirely if the column was its only key
    /// column; otherwise the column is stripped from its Columns list and
    /// the index survives on its remaining columns. Postgres instead drops
    /// every index that involves the column, so there it goes entirely.
    /// </summary>
    private static void RemoveColumnFromIndexes(TableSchema table, string droppedColumnKey, string dialect)
    {
        bool postgres = string.Equals(dialect, "postgres", StringComparison.OrdinalIgnoreCase);
        var updated = new List<IndexSchema>();
        foreach (var ix in table.Indexes)
        {
            var remaining = new List<string>();
            foreach (var c in ix.Columns)
            {
                if (!string.Equals(c, droppedColumnKey, StringComparison.OrdinalIgnoreCase))
                    remaining.Add(c);
            }
            // Only an index that HAD key columns and lost them all is removed.
            // An all-expression index (HasExpressionKeyPart, Columns empty)
            // survives: whether its expression references the dropped column
            // is invisible to the model, and keeping a possibly-stale
            // competing constraint is safer than silently losing a real one.
            if ((remaining.Count == 0 || postgres) && remaining.Count != ix.Columns.Count)
                continue;
            if (remaining.Count != ix.Columns.Count)
                updated.Add(new IndexSchema
                {
                    Name = ix.Name,
                    Columns = remaining,
                    IsUnique = ix.IsUnique,
                    // The rebuilt copy must not shed the key-shape flags --
                    // dropping them here would silently re-promote a prefix/
                    // expression index to a full-column one mid-simulation.
                    HasPrefixKeyPart = ix.HasPrefixKeyPart,
                    HasExpressionKeyPart = ix.HasExpressionKeyPart
                });
            else
                updated.Add(ix);
        }
        table.Indexes = updated;
    }

    /// <summary>
    /// Case-insensitive table lookup, falling back from the fast-path exact
    /// match. <see cref="DatabaseSchema.Tables"/> is a plain (ordinal,
    /// case-sensitive) dictionary keyed by whatever casing the snapshot was
    /// pulled with, but SQL Server/MySQL identifiers are effectively
    /// case-insensitive under their default collations and a hand-written
    /// migration commonly spells a table differently-cased than the live
    /// database returned it -- a direct TryGetValue silently produced a
    /// false JNT9002 "does not exist" for a perfectly valid migration.
    /// Mirrors Extrode.JauntyQ.Generator.SchemaLookup's identical pattern for query
    /// validation; duplicated here rather than shared because
    /// Extrode.JauntyQ.Generator embeds Extrode.JauntyQ.Analysis's source wholesale (Roslyn
    /// analyzers can't take ordinary assembly dependencies), so a shared
    /// helper would need to live in Extrode.JauntyQ.Schema instead -- out of scope
    /// for this fix.
    /// </summary>
    private static bool TryFindTable(DatabaseSchema schema, string name, out TableSchema table)
    {
        if (schema.Tables.TryGetValue(name, out var exact))
        {
            table = exact;
            return true;
        }
        foreach (var kvp in schema.Tables)
        {
            if (string.Equals(kvp.Key, name, StringComparison.OrdinalIgnoreCase))
            {
                table = kvp.Value;
                return true;
            }
        }
        table = null!;
        return false;
    }

    /// <summary>Case-insensitive table removal; returns the actual stored
    /// key to <c>Dictionary.Remove</c>, not <paramref name="name"/>'s casing.</summary>
    private static bool RemoveTable(DatabaseSchema schema, string name)
    {
        if (schema.Tables.Remove(name))
            return true;
        foreach (var key in schema.Tables.Keys)
        {
            if (string.Equals(key, name, StringComparison.OrdinalIgnoreCase))
            {
                schema.Tables.Remove(key);
                return true;
            }
        }
        return false;
    }

    /// <summary>Case-insensitive column lookup; returns the actual stored key
    /// (not <paramref name="name"/>'s casing) so a caller that needs to
    /// reassign or remove by key does so under the real one.</summary>
    private static bool TryFindColumnKey(TableSchema table, string name, out string actualKey)
    {
        if (table.Columns.ContainsKey(name))
        {
            actualKey = name;
            return true;
        }
        foreach (var key in table.Columns.Keys)
        {
            if (string.Equals(key, name, StringComparison.OrdinalIgnoreCase))
            {
                actualKey = key;
                return true;
            }
        }
        actualKey = null!;
        return false;
    }

    private static bool TryFindColumn(TableSchema table, string name, out ColumnSchema column)
    {
        if (TryFindColumnKey(table, name, out var key))
        {
            column = table.Columns[key];
            return true;
        }
        column = null!;
        return false;
    }

    /// <summary>
    /// A column declared with a captured alias, DOMAIN or Postgres enum type
    /// gets what a live pull gives it: an alias or domain resolves to its
    /// underlying type with the declaration's facets where the column has
    /// none (UserTypeResolution.Apply's rule, which lives in the extraction
    /// assembly this one does not reference), and a Postgres enum column is
    /// tagged with its enum. Without this a migration-added 'ssn' or 'mood'
    /// column generated as object with a JNT2007 warning, and re-declaring an
    /// already resolved column reported a phantom type change.
    /// </summary>
    private static void ResolveDeclaredType(ColumnSchema col, DatabaseSchema schema)
    {
        if (col.ResolvedFromUserType == null &&
            TryGetByName(schema.UserTypes, col.DbType, out var userType) &&
            userType.Kind is UserTypeKind.Alias or UserTypeKind.Domain &&
            !string.IsNullOrEmpty(userType.UnderlyingDbType))
        {
            col.ResolvedFromUserType = userType.Name;
            col.DbType = userType.UnderlyingDbType!;
            col.MaxLength ??= userType.MaxLength;
            col.Precision ??= userType.Precision;
            col.Scale ??= userType.Scale;
            string t = col.DbType;
            if (col.IsUnicode == null && (t.Contains("char") || t.Contains("text") || t.Contains("clob")))
                col.IsUnicode = t.StartsWith("n", StringComparison.OrdinalIgnoreCase);
        }

        if (col.EnumName == null &&
            string.Equals(schema.Dialect, "postgres", StringComparison.OrdinalIgnoreCase) &&
            TryGetByName(schema.Enums, col.DbType, out var enumSchema))
        {
            col.EnumName = enumSchema.Name;
        }
    }

    private static bool TryGetByName<T>(Dictionary<string, T> map, string name, out T value)
    {
        if (map.TryGetValue(name, out value!))
            return true;
        foreach (var kvp in map)
        {
            if (string.Equals(kvp.Key, name, StringComparison.OrdinalIgnoreCase))
            {
                value = kvp.Value;
                return true;
            }
        }
        value = default!;
        return false;
    }

    /// <summary>
    /// A MySQL enum is the inline type of one column, so a live pull stops
    /// reporting it once that column or its table is gone. A Postgres enum is
    /// a type of its own and outlives its columns, so it is left alone. Kept
    /// while any column still names it.
    /// </summary>
    private static void RemoveUnusedMySqlEnum(DatabaseSchema schema, string enumName)
    {
        if (!string.Equals(schema.Dialect, "mysql", StringComparison.OrdinalIgnoreCase))
            return;
        foreach (var table in schema.Tables.Values)
            foreach (var col in table.Columns.Values)
                if (string.Equals(col.EnumName, enumName, StringComparison.Ordinal))
                    return;
        schema.Enums.Remove(enumName);
    }

    /// <summary>
    /// MySQL inline ENUM('a','b'): builds the {Table}{Column} enum and the
    /// column facets exactly as MySqlExtractor.CaptureInlineEnum and its
    /// column query do (MaxLength is the longest member, the default
    /// utf8mb4 charset makes it Unicode), so a simulated column matches a
    /// live re-pull. Other dialects have no inline enum.
    /// </summary>
    private static void ApplyInlineEnum(DatabaseSchema schema, MigrationStatement stmt, string tableName, ColumnSchema col)
    {
        if (!string.Equals(schema.Dialect, "mysql", StringComparison.OrdinalIgnoreCase) ||
            !stmt.EnumMembers.TryGetValue(col.Name, out var members))
            return;

        string name = EnumMemberNaming.Fold(tableName) + EnumMemberNaming.Fold(col.Name);
        var enumSchema = new EnumSchema { Name = name };
        int longest = 0;
        foreach (string value in members)
        {
            enumSchema.Members.Add(new EnumMember { Value = value, CSharpName = EnumMemberNaming.Fold(value) });
            longest = Math.Max(longest, value.Length);
        }
        schema.Enums[name] = enumSchema;
        col.EnumName = name;
        col.MaxLength = longest;
        col.IsUnicode = stmt.CharsetIsUnicode.TryGetValue(col.Name, out bool charsetIsUnicode) ? charsetIsUnicode : true;
    }

    /// <summary>
    /// Post-processing the parser cannot do without dialect knowledge:
    /// SQL Server reports rowversion as 'timestamp', which is a datetime on
    /// PostgreSQL, so the concurrency-token flag is dialect-gated.
    /// </summary>
    private static ColumnSchema Finalize(ColumnSchema col, DatabaseSchema schema, MigrationStatement stmt)
    {
        string dialect = schema.Dialect;
        ResolveDeclaredType(col, schema);

        if (col.DbType == "rowversion" ||
            (col.DbType == "timestamp" && string.Equals(dialect, "sqlserver", StringComparison.OrdinalIgnoreCase)))
        {
            col.IsRowVersion = true;
            col.IsNullable = false;
        }

        // MySQL parses REAL as a pure synonym for DOUBLE (unless the rare,
        // non-default REAL_AS_FLOAT sql_mode is active, which nothing else
        // in this codebase accounts for either) -- a migration-declared
        // "id amount REAL" column comes back from a live re-pull with
        // DbType "double", not "real". Left as "real" here, the simulated
        // post-migration schema would disagree: DialectMapper maps
        // "real"/"float4" to C# float (4-byte) but "double"/"float8" to
        // double (8-byte), so the column would generate as float and
        // silently lose precision reading back an 8-byte value.
        if (string.Equals(dialect, "mysql", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(col.DbType, "real", StringComparison.OrdinalIgnoreCase))
        {
            col.DbType = "double";
        }

        // MySQL's SERIAL column type is a pure alias, desugared by the
        // server at DDL-parse time to "BIGINT UNSIGNED NOT NULL
        // AUTO_INCREMENT UNIQUE" -- a live re-pull of a migration-declared
        // "id SERIAL" column reports DbType "bigint unsigned" (matching
        // MySqlExtractor's COLUMN_TYPE LIKE '%unsigned%' check), never the
        // literal "serial". Left unnormalized, DialectMapper.MapDbTypeToCSharp
        // never reaches its unsigned-widening branch (that branch keys off
        // the DbType string literally containing "unsigned"), so the bare
        // "serial" fallback arm maps the column to plain C# int: silently
        // both too narrow (4 bytes vs. the 8 a real BIGINT needs) and
        // wrong-signed (signed vs. unsigned) versus the ulong a live pull
        // produces. Postgres's own SERIAL/BIGSERIAL/SMALLSERIAL are left
        // unnormalized on purpose (DialectMapper's switch treats all three
        // literal spellings as synonyms for int/bigint/short respectively,
        // which is exactly what Postgres's information_schema itself reports
        // for a serial column there) -- MySQL has no such synonym arm for the
        // unsigned-widened case, so it must be normalized here instead, the
        // same way "real" is above. (AUD-R19-01: "smallserial" was missing
        // from DialectMapper's switch until round 19 -- this comment's claim
        // is accurate as of that fix, not before it; see DialectMapper.cs's
        // smallint case arm.)
        if (string.Equals(dialect, "mysql", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(col.DbType, "serial", StringComparison.OrdinalIgnoreCase))
        {
            col.DbType = "bigint unsigned";
            col.IsNullable = false;
        }

        // The parser marks a text column Unicode only for an n-prefixed type,
        // which is SQL Server's rule. The other extractors report every text
        // column Unicode: Postgres text under its UTF-8 encoding, MySQL under
        // a utf8* charset (the utf8mb4 default), SQLite for every text
        // affinity. Left as false, any ALTER/MODIFY of a text column there
        // showed a "unicode changed" the migration never made. A MySQL column
        // with an explicit CHARACTER SET takes it from that charset instead; a
        // table-level DEFAULT CHARSET is still not modelled.
        if (col.IsUnicode.HasValue && stmt.CharsetIsUnicode.TryGetValue(col.Name, out bool charsetIsUnicode))
        {
            col.IsUnicode = charsetIsUnicode;
        }
        else if (col.IsUnicode.HasValue &&
            (string.Equals(dialect, "postgres", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(dialect, "mysql", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(dialect, "sqlite", StringComparison.OrdinalIgnoreCase)))
        {
            col.IsUnicode = true;
        }

        return col;
    }

    /// <summary>
    /// AUD-R17-01: SQLite aliases a single-column PRIMARY KEY declared with
    /// the EXACT literal type "INTEGER" (no facet, no other keywords) to the
    /// table's rowid, which then auto-assigns 1, 2, 3, ... on insert --
    /// confirmed live via SqliteExtractor (Extrode.JauntyQ.Schema.Extraction/
    /// SqliteExtractor.cs's rowidAliasCandidates/pkCols check).
    /// Neither ParseColumnDef nor ParseCreateTable can apply this rule
    /// themselves: it needs the finalized DbType string AND a table-wide
    /// count of primary-key columns (composite keys never alias, even if one
    /// member is INTEGER), both of which are only available here, after
    /// every column in the CREATE TABLE has already been finalized. Without
    /// this, a migration-only "create table widgets (id INTEGER primary key,
    /// ...)" simulated the pending schema with IsIdentity=false, silently
    /// disagreeing with a live re-pull of the exact same DDL (IsIdentity=
    /// true) -- the same class of simulator/live-extractor divergence as the
    /// MySQL "real"-vs-"double" and SQL Server "timestamp" rowversion cases
    /// already handled in <see cref="Finalize"/>, just column-count-scoped
    /// instead of single-column-scoped, hence its own pass rather than living
    /// inside Finalize.
    /// </summary>
    private static void ApplySqliteRowidAliasing(TableSchema table, string dialect, bool primaryKeyIsNotRowid)
    {
        if (!string.Equals(dialect, "sqlite", StringComparison.OrdinalIgnoreCase) || primaryKeyIsNotRowid)
            return;

        ColumnSchema? solePk = null;
        int pkCount = 0;
        foreach (var col in table.Columns.Values)
        {
            if (!col.IsPrimaryKey)
                continue;
            pkCount++;
            solePk = col;
        }

        if (pkCount == 1 && solePk != null &&
            string.Equals(solePk.DbType, "integer", StringComparison.OrdinalIgnoreCase))
        {
            solePk.IsIdentity = true;
        }
    }

    // The clone must carry EVERY part of the snapshot, not just what the
    // simulator mutates. It once copied only Tables (minus Indexes) and
    // ForeignKeys, so the moment a project had a single pending migration the
    // effective schema lost its procedures (every -- @call broke with a false
    // JNT2005), sequences (the db.Sequences accessor vanished), and indexes
    // (JNT8004/8006/8007 and unique-index upsert keys silently disappeared).
    private static DatabaseSchema Clone(DatabaseSchema source)
    {
        var clone = new DatabaseSchema { Dialect = source.Dialect };
        foreach (var table in source.Tables.Values)
        {
            var columns = new Dictionary<string, ColumnSchema>();
            foreach (var col in table.Columns.Values)
                columns[col.Name] = CloneColumn(col);

            var indexes = new List<IndexSchema>();
            foreach (var ix in table.Indexes)
            {
                indexes.Add(new IndexSchema
                {
                    Name = ix.Name,
                    Columns = new List<string>(ix.Columns),
                    IsUnique = ix.IsUnique,
                    // Key-shape flags travel with the clone: losing them here
                    // would re-promote a prefix/expression index to a
                    // full-column one for every simulated migration.
                    HasPrefixKeyPart = ix.HasPrefixKeyPart,
                    HasExpressionKeyPart = ix.HasExpressionKeyPart
                });
            }

            // IsView carries through the clone. Without it every view came out
            // of a simulation as an ordinary base table, so IsInsertable (which
            // is derived as !IsView) flipped to true and the JNT2021 write
            // refusal that spec 015 added would not fire against a simulated
            // schema. Spec 015 widened all four extractors and missed this one
            // hand-written copy, which is the only place a TableSchema is
            // rebuilt field by field.
            clone.Tables[table.Name] = new TableSchema
            {
                Name = table.Name,
                Columns = columns,
                Indexes = indexes,
                IsView = table.IsView
            };
        }
        foreach (var fk in source.ForeignKeys)
        {
            clone.ForeignKeys.Add(new ForeignKeySchema
            {
                FromTable = fk.FromTable,
                FromColumn = fk.FromColumn,
                ToTable = fk.ToTable,
                ToColumn = fk.ToColumn
            });
        }
        foreach (var proc in source.Procedures.Values)
        {
            var cloneProc = new ProcedureSchema { Name = proc.Name };
            foreach (var p in proc.Params)
            {
                cloneProc.Params.Add(new ProcedureParam
                {
                    Name = p.Name,
                    DbType = p.DbType,
                    Direction = p.Direction,
                    IsNullable = p.IsNullable,
                    MaxLength = p.MaxLength,
                    Precision = p.Precision,
                    Scale = p.Scale
                });
            }
            foreach (var rc in proc.Results)
                cloneProc.Results.Add(CloneColumn(rc));
            clone.Procedures[proc.Name] = cloneProc;
        }
        foreach (var seq in source.Sequences.Values)
        {
            clone.Sequences[seq.Name] = new SequenceSchema
            {
                Name = seq.Name,
                StartValue = seq.StartValue,
                Increment = seq.Increment,
                MinValue = seq.MinValue,
                MaxValue = seq.MaxValue,
                CurrentValue = seq.CurrentValue
            };
        }
        foreach (var en in source.Enums.Values)
        {
            var cloneEnum = new EnumSchema { Name = en.Name };
            foreach (var m in en.Members)
                cloneEnum.Members.Add(new EnumMember { Value = m.Value, CSharpName = m.CSharpName });
            clone.Enums[en.Name] = cloneEnum;
        }
        // Keyed by the source key, not fn.Name: an overload's key carries its
        // argument types (UserTypeResolution.FunctionKey), so re-keying by name
        // would collapse overloads into one entry.
        foreach (var pair in source.Functions)
        {
            var fn = pair.Value;
            var cloneFn = new FunctionSchema
            {
                Name = fn.Name,
                Schema = fn.Schema,
                Return = new FunctionReturn
                {
                    DbType = fn.Return.DbType,
                    IsNullable = fn.Return.IsNullable,
                    MaxLength = fn.Return.MaxLength,
                    Precision = fn.Return.Precision,
                    Scale = fn.Return.Scale,
                    ResolvedFromUserType = fn.Return.ResolvedFromUserType
                }
            };
            foreach (var p in fn.Params)
            {
                cloneFn.Params.Add(new FunctionParam
                {
                    Name = p.Name,
                    DbType = p.DbType,
                    IsNullable = p.IsNullable,
                    MaxLength = p.MaxLength,
                    Precision = p.Precision,
                    Scale = p.Scale,
                    ResolvedFromUserType = p.ResolvedFromUserType
                });
            }
            clone.Functions[pair.Key] = cloneFn;
        }
        foreach (var pair in source.UserTypes)
        {
            var ut = pair.Value;
            var cloneType = new UserTypeSchema
            {
                Name = ut.Name,
                Schema = ut.Schema,
                Kind = ut.Kind,
                UnderlyingDbType = ut.UnderlyingDbType,
                IsNullable = ut.IsNullable,
                MaxLength = ut.MaxLength,
                Precision = ut.Precision,
                Scale = ut.Scale
            };
            foreach (var m in ut.Members)
                cloneType.Members.Add(CloneColumn(m));
            clone.UserTypes[pair.Key] = cloneType;
        }
        return clone;
    }

    private static ColumnSchema CloneColumn(ColumnSchema col) => new()
    {
        Name = col.Name,
        DbType = col.DbType,
        IsNullable = col.IsNullable,
        IsPrimaryKey = col.IsPrimaryKey,
        IsIdentity = col.IsIdentity,
        MaxLength = col.MaxLength,
        Precision = col.Precision,
        Scale = col.Scale,
        IsUnicode = col.IsUnicode,
        IsRowVersion = col.IsRowVersion,
        IsComputed = col.IsComputed,
        EnumName = col.EnumName,
        ResolvedFromUserType = col.ResolvedFromUserType
    };

    private static string Truncate(string text) =>
        text.Length <= 80 ? text : text.Substring(0, 77) + "...";
}
