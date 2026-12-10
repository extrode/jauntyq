using Extrode.JauntyQ.Analysis.Diff;
using Extrode.JauntyQ.Analysis.Impact;
using Extrode.JauntyQ.Analysis.Migrations;
using Extrode.JauntyQ.Schema;
using Extrode.JauntyQ.SqlParser.IR;
using Xunit;

namespace Extrode.JauntyQ.Analysis.Tests;

[Trait("Category", "AuditRegression")]
public class ImpactClassifierTests
{
    // ── schema builders ───────────────────────────────────
    private static DatabaseSchema Schema(params TableSchema[] tables)
    {
        var s = new DatabaseSchema { Dialect = "sqlserver" };
        foreach (var t in tables)
            s.Tables[t.Name] = t;
        return s;
    }

    private static TableSchema Table(string name, params ColumnSchema[] cols)
    {
        var t = new TableSchema { Name = name };
        foreach (var c in cols)
            t.Columns[c.Name] = c;
        return t;
    }

    private static ColumnSchema Col(string name, string dbType = "int", int? maxLen = null, bool isComputed = false) =>
        new() { Name = name, DbType = dbType, MaxLength = maxLen, IsComputed = isComputed };

    // ── query builders ────────────────────────────────────
    private static QueryModel Select(string table, params string[] columns)
    {
        var m = new QueryModel { Name = "q", StatementType = StatementType.Select };
        m.Tables.Add(new TableRef { TableName = table });
        foreach (var c in columns)
            m.Columns.Add(new ColumnRef { ColumnName = c });
        return m;
    }

    private static QueryImpactInput Input(string method, QueryModel m, bool pre = false, bool unmodeled = false) =>
        new($"{method}.sql", method, ReferencedObjects.Resolve(m), pre, unmodeled);

    private static SchemaDelta Delta(DatabaseSchema baseline, DatabaseSchema effective) =>
        StructuralSchemaDiff.Compute(baseline, effective);

    private static MigrationImpactReport Run(SchemaDelta delta, params QueryImpactInput[] inputs) =>
        ImpactClassifier.Classify(delta, inputs, "schema/jaunty.schema.json", new[] { "0001.sql" });

    // ── tests ─────────────────────────────────────────────

    [Fact]
    public void Safe_WhenNoReferencedObjectChanged()
    {
        var baseline = Schema(Table("users", Col("id"), Col("name", "varchar")));
        var effective = Schema(Table("users", Col("id"), Col("name", "varchar"), Col("added", "int")));

        var report = Run(Delta(baseline, effective), Input("User.Get", Select("users", "id", "name")));

        Assert.Equal(Classification.Safe, Assert.Single(report.Entries).Classification);
    }

    [Fact]
    public void Breaking_WhenReferencedColumnRemoved()
    {
        var baseline = Schema(Table("users", Col("id"), Col("legacy_flag", "bit")));
        var effective = Schema(Table("users", Col("id")));

        var report = Run(Delta(baseline, effective), Input("User.Get", Select("users", "id", "legacy_flag")));

        var entry = Assert.Single(report.Entries);
        Assert.Equal(Classification.Breaking, entry.Classification);
        var reason = Assert.Single(entry.Reasons, r => r.SchemaObject == "users.legacy_flag" && r.ChangeKind == "removed");
        Assert.Equal("column referenced by the query no longer exists", reason.Effect);
    }

    [Fact]
    public void SelectStar_IsRisky_WhenAColumnOfItsTableChangesType()
    {
        var baseline = Schema(Table("orders", Col("id"), Col("total", "int")));
        var effective = Schema(Table("orders", Col("id"), Col("total", "bigint")));

        var report = Run(Delta(baseline, effective), Input("Order.Get", Select("orders", "*")));

        var entry = Assert.Single(report.Entries);
        Assert.Equal(Classification.Risky, entry.Classification);
        Assert.Single(entry.Reasons, r => r.SchemaObject == "orders.total" && r.ChangeKind == "type");
    }

    [Fact]
    public void SelectStar_IsBreaking_WhenAColumnOfItsTableIsDropped()
    {
        var baseline = Schema(Table("orders", Col("id"), Col("total", "int")));
        var effective = Schema(Table("orders", Col("id")));

        var report = Run(Delta(baseline, effective), Input("Order.Get", Select("orders", "*")));

        var entry = Assert.Single(report.Entries);
        Assert.Equal(Classification.Breaking, entry.Classification);
        Assert.Single(entry.Reasons, r => r.SchemaObject == "orders.total" && r.ChangeKind == "removed");
    }

    [Theory]
    [InlineData(SubqueryKind.In)]
    [InlineData(SubqueryKind.Exists)]
    public void SubquerySelectStar_IsSafe_WhenOnlyAnOuterTableColumnIsDropped(SubqueryKind kind)
    {
        var baseline = Schema(Table("orders", Col("id"), Col("notes", "varchar")), Table("items", Col("order_id")));
        var effective = Schema(Table("orders", Col("id")), Table("items", Col("order_id")));

        var m = Select("orders", "id");
        m.Tables[0].Alias = "o";
        m.Columns[0].TableAlias = "o";
        var subquery = Select("items", "*");
        subquery.Tables[0].Alias = "i";
        m.Subqueries.Add(new SubqueryRef { Kind = kind, Body = subquery });

        var report = Run(Delta(baseline, effective), Input("Order.Get", m));

        var entry = Assert.Single(report.Entries);
        Assert.Equal(Classification.Safe, entry.Classification);
        Assert.Empty(entry.Reasons);
    }

    [Fact]
    public void ExistsSelectStar_IsSafe_WhenAColumnOfItsTableIsDropped()
    {
        var baseline = Schema(Table("orders", Col("id"), Col("notes", "varchar")));
        var effective = Schema(Table("orders", Col("id")));

        var m = Select("orders", "id");
        m.Subqueries.Add(new SubqueryRef { Kind = SubqueryKind.Exists, Body = Select("orders", "*") });
        m.ExistsExpressions.Add(Select("orders", "*"));

        var report = Run(Delta(baseline, effective), Input("Order.Get", m));

        Assert.Equal(Classification.Safe, Assert.Single(report.Entries).Classification);
    }

    [Fact]
    public void InSubquerySelectStar_IsBreaking_WhenAColumnOfItsTableIsDropped()
    {
        var baseline = Schema(Table("orders", Col("id")), Table("items", Col("order_id"), Col("sku", "varchar")));
        var effective = Schema(Table("orders", Col("id")), Table("items", Col("order_id")));

        var m = Select("orders", "id");
        m.Subqueries.Add(new SubqueryRef { Kind = SubqueryKind.In, Body = Select("items", "*") });

        var report = Run(Delta(baseline, effective), Input("Order.Get", m));

        var entry = Assert.Single(report.Entries);
        Assert.Equal(Classification.Breaking, entry.Classification);
        Assert.Single(entry.Reasons, r => r.SchemaObject == "items.sku" && r.ChangeKind == "removed");
    }

    [Fact]
    public void Breaking_WhenReferencedTableRemoved()
    {
        var baseline = Schema(Table("users", Col("id")), Table("legacy", Col("id")));
        var effective = Schema(Table("users", Col("id")));

        var report = Run(Delta(baseline, effective), Input("Legacy.Get", Select("legacy", "id")));

        var entry = Assert.Single(report.Entries);
        Assert.Equal(Classification.Breaking, entry.Classification);
        var reason = Assert.Single(entry.Reasons, r => r.SchemaObject == "legacy" && r.ChangeKind == "removed");
        Assert.Equal("table referenced by the query no longer exists", reason.Effect);
    }

    [Fact]
    public void Risky_WhenReferencedColumnModified()
    {
        var baseline = Schema(Table("users", Col("id"), Col("name", "varchar", 100)));
        var effective = Schema(Table("users", Col("id"), Col("name", "varchar", 50)));

        var report = Run(Delta(baseline, effective), Input("User.Get", Select("users", "id", "name")));

        var entry = Assert.Single(report.Entries);
        Assert.Equal(Classification.Risky, entry.Classification);
        Assert.Contains(entry.Reasons, r => r.SchemaObject == "users.name" && r.ChangeKind == "maxLength");
    }

    [Fact]
    public void Risky_WhenReferencedColumnBecomesComputed()
    {
        // Before this fix, IsComputed was never compared by StructuralSchemaDiff
        // at all, so a migration turning "total" into a GENERATED column
        // produced zero delta for it and any query referencing it was
        // classified Safe -- even though a write to that column would now be
        // rejected by the database at runtime.
        var baseline = Schema(Table("orders", Col("id"), Col("total", "decimal")));
        var effective = Schema(Table("orders", Col("id"), Col("total", "decimal", isComputed: true)));

        var report = Run(Delta(baseline, effective), Input("Order.Get", Select("orders", "id", "total")));

        var entry = Assert.Single(report.Entries);
        Assert.Equal(Classification.Risky, entry.Classification);
        Assert.Contains(entry.Reasons, r => r.SchemaObject == "orders.total" && r.ChangeKind == "computed");
    }

    [Fact]
    public void Risky_WhenReferencedEnumColumnLosesAMember()
    {
        var baseline = Schema(Table("orders", Col("id"), new ColumnSchema { Name = "status", DbType = "enum", EnumName = "OrdersStatus" }));
        var effective = Schema(Table("orders", Col("id"), new ColumnSchema { Name = "status", DbType = "enum", EnumName = "OrdersStatus" }));
        baseline.Enums["OrdersStatus"] = new EnumSchema { Name = "OrdersStatus", Members = { new EnumMember { Value = "a" }, new EnumMember { Value = "b" } } };
        effective.Enums["OrdersStatus"] = new EnumSchema { Name = "OrdersStatus", Members = { new EnumMember { Value = "a" } } };

        var report = Run(Delta(baseline, effective), Input("Order.Get", Select("orders", "id", "status")));

        var entry = Assert.Single(report.Entries);
        Assert.Equal(Classification.Risky, entry.Classification);
        var reason = Assert.Single(entry.Reasons);
        Assert.Equal("orders.status", reason.SchemaObject);
        Assert.Equal("enum", reason.ChangeKind);
        Assert.Equal("enum OrdersStatus members changed", reason.Effect);
    }

    [Fact]
    public void Risky_WhenReferencedColumnStopsBeingAnEnum()
    {
        var baseline = Schema(Table("orders", Col("id"), new ColumnSchema { Name = "status", DbType = "varchar", EnumName = "OrdersStatus" }));
        var effective = Schema(Table("orders", Col("id"), new ColumnSchema { Name = "status", DbType = "varchar" }));

        var report = Run(Delta(baseline, effective), Input("Order.Get", Select("orders", "status")));

        var reason = Assert.Single(Assert.Single(report.Entries).Reasons);
        Assert.Equal("enum", reason.ChangeKind);
        Assert.Equal("enum OrdersStatus → (none)", reason.Effect);
    }

    [Fact]
    public void ReferencedColumnBecomingAnEnum_NamesTheMissingSideAsNone()
    {
        var baseline = Schema(Table("orders", Col("id"), new ColumnSchema { Name = "status", DbType = "varchar" }));
        var effective = Schema(Table("orders", Col("id"), new ColumnSchema { Name = "status", DbType = "varchar", EnumName = "OrdersStatus" }));

        var report = Run(Delta(baseline, effective), Input("Order.Get", Select("orders", "status")));

        var reason = Assert.Single(Assert.Single(report.Entries).Reasons);
        Assert.Equal("enum (none) → OrdersStatus", reason.Effect);
    }

    [Fact]
    public void Risky_WhenUnmodeledStatementTouchesReferencedTable()
    {
        var baseline = Schema(Table("users", Col("id")));
        var effective = Schema(Table("users", Col("id")));

        var report = Run(Delta(baseline, effective),
            Input("User.Get", Select("users", "id"), unmodeled: true));

        var entry = Assert.Single(report.Entries);
        Assert.Equal(Classification.Risky, entry.Classification);
        var reason = Assert.Single(entry.Reasons, r => r.ChangeKind == "unmodeled");
        Assert.Equal(
            "referenced table was changed by a statement the simulator could not model; effective schema may be incomplete",
            reason.Effect);
    }

    [Fact]
    public void ExactK_DroppedColumnReferencedByTwoQueries() // SC-001
    {
        var baseline = Schema(Table("users", Col("id"), Col("email", "varchar")));
        var effective = Schema(Table("users", Col("id")));
        var delta = Delta(baseline, effective);

        var report = Run(delta,
            Input("User.GetEmail", Select("users", "id", "email")),
            Input("User.SearchEmail", Select("users", "email")),
            Input("User.GetId", Select("users", "id")));

        Assert.Equal(2, report.Count(Classification.Breaking));
        Assert.Equal(1, report.Count(Classification.Safe));
        Assert.Equal(0, report.Count(Classification.Risky));
    }

    [Fact]
    public void NoFalseSafe_AnyQueryTouchingChangedObjectIsNotSafe() // SC-004
    {
        var baseline = Schema(Table("t", Col("a"), Col("b", "varchar", 100), Col("c")));
        var effective = Schema(Table("t", Col("a"), Col("b", "varchar", 40))); // b modified, c removed
        var delta = Delta(baseline, effective);

        // every query references at least one changed object (b or c)
        var inputs = new[]
        {
            Input("Q.b", Select("t", "b")),
            Input("Q.c", Select("t", "c")),
            Input("Q.bc", Select("t", "b", "c")),
            Input("Q.abc", Select("t", "a", "b", "c")),
        };
        var report = Run(delta, inputs);

        Assert.All(report.Entries, e => Assert.NotEqual(Classification.Safe, e.Classification));
    }

    [Fact]
    public void PreexistingError_NotAttributedToMigration() // SC-006
    {
        var baseline = Schema(Table("users", Col("id")));
        var effective = Schema(Table("users"));  // id dropped

        var report = Run(Delta(baseline, effective),
            Input("User.Get", Select("users", "id"), pre: true));

        var entry = Assert.Single(report.Entries);
        Assert.Equal(Classification.Safe, entry.Classification);
        Assert.Empty(entry.Reasons);
    }

    [Fact]
    public void Highest_ReflectsMostSevereEntry()
    {
        var baseline = Schema(Table("users", Col("id"), Col("email", "varchar", 100)));
        var effective = Schema(Table("users", Col("id"), Col("email", "varchar", 50)));

        var report = Run(Delta(baseline, effective), Input("User.Get", Select("users", "email")));

        Assert.Equal(Classification.Risky, report.Highest);
    }

    // ── ReferencedObjects.Resolve: WHERE/ORDER BY/subquery/CTE coverage ────
    // A query that only compares/sorts/joins-inside-a-nested-scope a column
    // (never projects or returns it) used to be resolved with NO dependency
    // on that column at all, so a migration that changed it produced a false
    // SAFE verdict instead of BREAKING/RISKY.

    [Fact]
    public void NotSafe_WhenOnlyWhereClauseReferencesRemovedColumn()
    {
        var baseline = Schema(Table("users", Col("id"), Col("status", "varchar")));
        var effective = Schema(Table("users", Col("id")));

        var m = Select("users", "id");
        m.Parameters.Add(new ParameterRef { BoundTableAlias = "users", BoundColumnName = "status", ComparisonOp = "=" });

        var report = Run(Delta(baseline, effective), Input("User.Get", m));

        var entry = Assert.Single(report.Entries);
        Assert.Equal(Classification.Breaking, entry.Classification);
        Assert.Contains(entry.Reasons, r => r.SchemaObject == "users.status" && r.ChangeKind == "removed");
    }

    [Fact]
    public void NotSafe_WhenOnlyLiteralBindingReferencesModifiedColumn()
    {
        var baseline = Schema(Table("users", Col("id"), Col("name", "varchar", 100)));
        var effective = Schema(Table("users", Col("id"), Col("name", "varchar", 50)));

        var m = Select("users", "id");
        m.Literals.Add(new LiteralBinding { Kind = LiteralKind.String, Value = "'x'", BoundTableAlias = "users", BoundColumnName = "name" });

        var report = Run(Delta(baseline, effective), Input("User.Get", m));

        var entry = Assert.Single(report.Entries);
        Assert.Equal(Classification.Risky, entry.Classification);
        Assert.Contains(entry.Reasons, r => r.SchemaObject == "users.name" && r.ChangeKind == "maxLength");
    }

    [Fact]
    public void NotSafe_WhenOnlyOrderByReferencesModifiedColumn()
    {
        var baseline = Schema(Table("users", Col("id"), Col("name", "varchar", 100)));
        var effective = Schema(Table("users", Col("id"), Col("name", "varchar", 50)));

        var m = Select("users", "id");
        m.OrderBy.Add(new OrderByRef { BoundTableAlias = "users", BoundColumnName = "name", Kind = OrderByItemKind.PlainColumn });

        var report = Run(Delta(baseline, effective), Input("User.Get", m));

        var entry = Assert.Single(report.Entries);
        Assert.Equal(Classification.Risky, entry.Classification);
        Assert.Contains(entry.Reasons, r => r.SchemaObject == "users.name" && r.ChangeKind == "maxLength");
    }

    [Fact]
    public void OrderBy_NonPlainColumnKinds_LeaveNoDanglingDependency()
    {
        // Expression/Ordinal/ProjectedAlias items carry an empty bound
        // alias/column; AddColumn must no-op on them rather than attributing
        // the sort to every in-scope table.
        var baseline = Schema(Table("users", Col("id"), Col("name", "varchar")));
        var effective = Schema(Table("users", Col("id"), Col("name", "varchar", 999)));

        var m = Select("users", "id");
        m.OrderBy.Add(new OrderByRef { Kind = OrderByItemKind.Ordinal });
        m.OrderBy.Add(new OrderByRef { Kind = OrderByItemKind.Expression });
        m.OrderBy.Add(new OrderByRef { Kind = OrderByItemKind.ProjectedAlias });

        var report = Run(Delta(baseline, effective), Input("User.Get", m));

        Assert.Equal(Classification.Safe, Assert.Single(report.Entries).Classification);
    }

    [Fact]
    public void NotSafe_WhenOnlyOrderByExpressionReferencesRemovedColumn()
    {
        // Same defect class as the SELECT-list expression gap below, extended
        // to ORDER BY: an Expression-kind item's ReferencedColumns must be
        // resolved too, not just its (always-empty-for-Expression) bound
        // alias/column -- otherwise a migration that removed a column
        // referenced only inside an ORDER BY expression (e.g.
        // "order by count(email)") produced a false SAFE verdict.
        var baseline = Schema(Table("users", Col("id"), Col("email", "varchar")));
        var effective = Schema(Table("users", Col("id")));

        var m = Select("users", "id");
        var orderByExpr = new OrderByRef { Kind = OrderByItemKind.Expression };
        orderByExpr.ReferencedColumns.Add(("", "email"));
        m.OrderBy.Add(orderByExpr);

        var report = Run(Delta(baseline, effective), Input("User.Get", m));

        var entry = Assert.Single(report.Entries);
        Assert.Equal(Classification.Breaking, entry.Classification);
        Assert.Contains(entry.Reasons, r => r.SchemaObject == "users.email" && r.ChangeKind == "removed");
    }

    [Fact]
    public void NotSafe_WhenOnlyWhereInSubqueryReferencesRemovedColumn()
    {
        var baseline = Schema(Table("users", Col("id")), Table("orders", Col("id"), Col("user_id"), Col("discontinued", "bit")));
        var effective = Schema(Table("users", Col("id")), Table("orders", Col("id"), Col("user_id")));

        var m = Select("users", "id");
        var subquery = Select("orders", "user_id");
        subquery.Parameters.Add(new ParameterRef { BoundTableAlias = "orders", BoundColumnName = "discontinued", ComparisonOp = "=" });
        m.Subqueries.Add(new SubqueryRef { Kind = SubqueryKind.In, Body = subquery });

        var report = Run(Delta(baseline, effective), Input("User.Get", m));

        var entry = Assert.Single(report.Entries);
        Assert.Equal(Classification.Breaking, entry.Classification);
        Assert.Contains(entry.Reasons, r => r.SchemaObject == "orders.discontinued" && r.ChangeKind == "removed");
    }

    // ── ReferencedObjects.Resolve: expression-projection column coverage ──
    // A projection expression that isn't the narrow "SUM/AVG over a single
    // bare column" shape used to record ZERO column dependency at all, so a
    // migration that removed/changed a column referenced only inside such an
    // expression produced a false SAFE verdict.

    [Fact]
    public void NotSafe_WhenOnlyCountExpressionReferencesRemovedColumn()
    {
        var baseline = Schema(Table("users", Col("id"), Col("email", "varchar")));
        var effective = Schema(Table("users", Col("id")));

        var m = Select("users", "id");
        m.Columns.Add(new ColumnRef
        {
            IsExpression = true,
            ExpressionSql = "count ( email )",
            OutputAlias = "cnt",
            ReferencedColumns = { ("", "email") }
        });

        var report = Run(Delta(baseline, effective), Input("User.CountEmail", m));

        var entry = Assert.Single(report.Entries);
        Assert.Equal(Classification.Breaking, entry.Classification);
        Assert.Contains(entry.Reasons, r => r.SchemaObject == "users.email" && r.ChangeKind == "removed");
    }

    [Fact]
    public void NotSafe_WhenOnlyArithmeticExpressionReferencesModifiedColumn()
    {
        var baseline = Schema(Table("orders", Col("id"), Col("price", "decimal"), Col("qty")));
        var effective = Schema(Table("orders", Col("id"), Col("price", "decimal"), Col("qty")));
        baseline.Tables["orders"].Columns["price"].Precision = 10;
        baseline.Tables["orders"].Columns["price"].Scale = 2;
        effective.Tables["orders"].Columns["price"].Precision = 8;
        effective.Tables["orders"].Columns["price"].Scale = 2;

        var m = Select("orders", "id");
        m.Columns.Add(new ColumnRef
        {
            IsExpression = true,
            ExpressionSql = "orders . price * orders . qty",
            OutputAlias = "total",
            ReferencedColumns = { ("orders", "price"), ("orders", "qty") }
        });

        var report = Run(Delta(baseline, effective), Input("Order.Total", m));

        var entry = Assert.Single(report.Entries);
        Assert.Equal(Classification.Risky, entry.Classification);
        Assert.Contains(entry.Reasons, r => r.SchemaObject == "orders.price" && r.ChangeKind == "precisionScale");
    }

    [Fact]
    public void NotSafe_WhenOnlyExpressionInReturningReferencesRemovedColumn()
    {
        var baseline = Schema(Table("users", Col("id"), Col("email", "varchar")));
        var effective = Schema(Table("users", Col("id")));

        var m = Select("users", "id");
        m.Returning.Add(new ColumnRef
        {
            IsExpression = true,
            ExpressionSql = "count ( email )",
            OutputAlias = "cnt",
            ReferencedColumns = { ("", "email") }
        });

        var report = Run(Delta(baseline, effective), Input("User.Insert", m));

        var entry = Assert.Single(report.Entries);
        Assert.Equal(Classification.Breaking, entry.Classification);
        Assert.Contains(entry.Reasons, r => r.SchemaObject == "users.email" && r.ChangeKind == "removed");
    }

    // ── ReferencedObjects.Resolve: PerfHint-only column coverage ──────────
    // WHERE-clause shapes where the referenced column isn't directly
    // adjacent to the comparison operator (fn(column) = ..., or a bare
    // column = column implicit-join/correlated-subquery back-reference) are
    // captured by the parser only as PerfHint entries (for the JNT8xxx
    // performance analyzer) -- never as a ParameterRef or LiteralBinding.
    // Before this fix, ReferencedObjects.ResolveInto never read
    // model.PerfHints at all, so a migration that only touched a column
    // referenced solely via one of these shapes produced a false SAFE
    // verdict.

    [Fact]
    public void NotSafe_WhenOnlyFunctionOnColumnPerfHintReferencesRemovedColumn()
    {
        // WHERE UPPER(email) = 'X' : the column is wrapped in a function
        // call, so neither ExtractParameterBindings nor ExtractLiteralBindings
        // binds it (the token before '=' is ')', not the identifier) -- only
        // ExtractPerfHints captures it, as PerfHintKind.FunctionOnColumn.
        var baseline = Schema(Table("users", Col("id"), Col("email", "varchar")));
        var effective = Schema(Table("users", Col("id")));

        var m = Select("users", "id");
        m.PerfHints.Add(new PerfHint
        {
            Kind = PerfHintKind.FunctionOnColumn,
            FunctionName = "UPPER",
            BoundTableAlias = "users",
            BoundColumnName = "email"
        });

        var report = Run(Delta(baseline, effective), Input("User.Get", m));

        var entry = Assert.Single(report.Entries);
        Assert.Equal(Classification.Breaking, entry.Classification);
        Assert.Contains(entry.Reasons, r => r.SchemaObject == "users.email" && r.ChangeKind == "removed");
    }

    [Fact]
    public void NotSafe_WhenOnlyColumnComparedToColumnPerfHintReferencesRemovedColumn()
    {
        // A correlated subquery back-reference (e.g. inside EXISTS/IN),
        // `oi.order_id = o.id`: both sides are bare identifiers, so neither
        // side is a parameter or a literal -- only ExtractPerfHints captures
        // either column, as two PerfHintKind.ColumnComparedToColumn entries
        // (one per side).
        var baseline = Schema(Table("orders", Col("id"), Col("user_id")),
                              Table("order_items", Col("id"), Col("order_id")));
        var effective = Schema(Table("orders", Col("id"), Col("user_id")),
                               Table("order_items", Col("id")));

        var subquery = Select("order_items", "id");
        subquery.PerfHints.Add(new PerfHint
        {
            Kind = PerfHintKind.ColumnComparedToColumn,
            BoundTableAlias = "order_items",
            BoundColumnName = "order_id"
        });
        subquery.PerfHints.Add(new PerfHint
        {
            Kind = PerfHintKind.ColumnComparedToColumn,
            BoundTableAlias = "orders",
            BoundColumnName = "id"
        });

        var m = Select("orders", "id");
        m.Subqueries.Add(new SubqueryRef { Kind = SubqueryKind.Exists, Body = subquery });

        var report = Run(Delta(baseline, effective), Input("Order.Get", m));

        var entry = Assert.Single(report.Entries);
        Assert.Equal(Classification.Breaking, entry.Classification);
        Assert.Contains(entry.Reasons, r => r.SchemaObject == "order_items.order_id" && r.ChangeKind == "removed");
    }

    [Fact]
    public void NotSafe_WhenOnlyCteBodyReferencesModifiedColumn()
    {
        var baseline = Schema(Table("orders", Col("id"), Col("total", "decimal", null)));
        var effective = Schema(Table("orders", Col("id"), Col("total", "decimal", null)));
        baseline.Tables["orders"].Columns["total"].Precision = 10;
        baseline.Tables["orders"].Columns["total"].Scale = 2;
        effective.Tables["orders"].Columns["total"].Precision = 8;
        effective.Tables["orders"].Columns["total"].Scale = 2;

        var cteBody = Select("orders", "id", "total");
        var outer = new QueryModel { Name = "q", StatementType = StatementType.Select };
        outer.Ctes.Add(new CteRef { Name = "recent", Body = cteBody });
        outer.Tables.Add(new TableRef { TableName = "recent" });
        outer.Columns.Add(new ColumnRef { ColumnName = "id" }); // outer only projects id, never total

        var report = Run(Delta(baseline, effective), Input("Recent.Get", outer));

        var entry = Assert.Single(report.Entries);
        Assert.Equal(Classification.Risky, entry.Classification);
        Assert.Contains(entry.Reasons, r => r.SchemaObject == "orders.total" && r.ChangeKind == "precisionScale");
    }

    // ── WireKind / DescribeChange exhaustive coverage ──────────────────────
    // Existing tests above exercise MaxLength, PrecisionScale and Computed as
    // the FIRST (and only) Kinds entry, since that's what PrimaryKind reads
    // (Kinds[0]) for the reported ChangeKind. Type, Nullability, Unicode,
    // PrimaryKey, Identity and RowVersion were never exercised as a first
    // kind at all, so WireKind's switch never saw those arms and
    // DescribeChange's Type/Nullability/Unicode/PrimaryKey/Identity/
    // RowVersion cases never ran either. Direct ColumnChange/SchemaDelta
    // construction (as DescribeChange_UnrecognizedColumnChangeKind already
    // does above) exercises ImpactClassifier's real code without needing
    // StructuralSchemaDiff to actually produce each of these kinds.

    private static ColumnSchema Named(string name, string dbType = "int", bool isNullable = false, int? maxLen = null,
        int? precision = null, int? scale = null, bool isComputed = false) =>
        new()
        {
            Name = name, DbType = dbType, IsNullable = isNullable, MaxLength = maxLen,
            Precision = precision, Scale = scale, IsComputed = isComputed
        };

    private static ImpactEntry ClassifyChange(ColumnChange change, string table = "users", string column = "name")
    {
        var delta = new SchemaDelta(
            new string[0], new string[0],
            new[] { new TableDelta(table, new string[0], new string[0], new[] { change }) });
        var report = Run(delta, Input($"{table}.Get", Select(table, column)));
        return Assert.Single(report.Entries);
    }

    [Theory]
    [InlineData(ColumnChangeKind.Type, "type")]
    [InlineData(ColumnChangeKind.Nullability, "nullability")]
    [InlineData(ColumnChangeKind.MaxLength, "maxLength")]
    [InlineData(ColumnChangeKind.PrecisionScale, "precisionScale")]
    [InlineData(ColumnChangeKind.Unicode, "unicode")]
    [InlineData(ColumnChangeKind.PrimaryKey, "primaryKey")]
    [InlineData(ColumnChangeKind.Identity, "identity")]
    [InlineData(ColumnChangeKind.RowVersion, "rowVersion")]
    [InlineData(ColumnChangeKind.Computed, "computed")]
    public void WireKind_MapsEveryColumnChangeKindToItsWireName(ColumnChangeKind kind, string expectedWireKind)
    {
        var change = new ColumnChange("name", Named("name"), Named("name"), new[] { kind });

        var entry = ClassifyChange(change);

        var reason = Assert.Single(entry.Reasons);
        Assert.Equal(expectedWireKind, reason.ChangeKind);
    }

    [Fact]
    public void DescribeChange_Type_ShowsBaselineAndEffectiveDbType()
    {
        var change = new ColumnChange("name", Named("name", "int"), Named("name", "bigint"), new[] { ColumnChangeKind.Type });

        var entry = ClassifyChange(change);

        Assert.Equal("type int → bigint", Assert.Single(entry.Reasons).Effect);
    }

    [Fact]
    public void DescribeChange_Nullability_BecameNullable()
    {
        var change = new ColumnChange("name", Named("name", isNullable: false), Named("name", isNullable: true), new[] { ColumnChangeKind.Nullability });

        var entry = ClassifyChange(change);

        Assert.Equal("became nullable", Assert.Single(entry.Reasons).Effect);
    }

    [Fact]
    public void DescribeChange_Nullability_BecameNonNullable()
    {
        var change = new ColumnChange("name", Named("name", isNullable: true), Named("name", isNullable: false), new[] { ColumnChangeKind.Nullability });

        var entry = ClassifyChange(change);

        Assert.Equal("became non-nullable", Assert.Single(entry.Reasons).Effect);
    }

    [Fact]
    public void DescribeChange_MaxLength_ShowsExactArrowFormat()
    {
        var change = new ColumnChange("name", Named("name", maxLen: 100), Named("name", maxLen: 50), new[] { ColumnChangeKind.MaxLength });

        var entry = ClassifyChange(change);

        Assert.Equal("max length 100 → 50", Assert.Single(entry.Reasons).Effect);
    }

    [Fact]
    public void DescribeChange_MaxLength_NullValueFormatsAsDash()
    {
        var change = new ColumnChange("name", Named("name", maxLen: null), Named("name", maxLen: 100), new[] { ColumnChangeKind.MaxLength });

        var entry = ClassifyChange(change);

        Assert.Equal("max length - → 100", Assert.Single(entry.Reasons).Effect);
    }

    [Fact]
    public void DescribeChange_PrecisionScale_ShowsExactArrowFormat()
    {
        var change = new ColumnChange("name",
            Named("name", precision: 10, scale: 2), Named("name", precision: 8, scale: 4),
            new[] { ColumnChangeKind.PrecisionScale });

        var entry = ClassifyChange(change);

        Assert.Equal("precision/scale 10,2 → 8,4", Assert.Single(entry.Reasons).Effect);
    }

    [Fact]
    public void DescribeChange_PrecisionScale_NullValuesFormatAsDash()
    {
        var change = new ColumnChange("name",
            Named("name", precision: null, scale: null), Named("name", precision: 8, scale: 2),
            new[] { ColumnChangeKind.PrecisionScale });

        var entry = ClassifyChange(change);

        Assert.Equal("precision/scale -,- → 8,2", Assert.Single(entry.Reasons).Effect);
    }

    [Fact]
    public void DescribeChange_Unicode_ExactEffectText()
    {
        var change = new ColumnChange("name", Named("name"), Named("name"), new[] { ColumnChangeKind.Unicode });

        var entry = ClassifyChange(change);

        Assert.Equal("unicode changed", Assert.Single(entry.Reasons).Effect);
    }

    [Fact]
    public void DescribeChange_PrimaryKey_ExactEffectText()
    {
        var change = new ColumnChange("name", Named("name"), Named("name"), new[] { ColumnChangeKind.PrimaryKey });

        var entry = ClassifyChange(change);

        Assert.Equal("primary-key membership changed", Assert.Single(entry.Reasons).Effect);
    }

    [Fact]
    public void DescribeChange_Identity_ExactEffectText()
    {
        var change = new ColumnChange("name", Named("name"), Named("name"), new[] { ColumnChangeKind.Identity });

        var entry = ClassifyChange(change);

        Assert.Equal("identity changed", Assert.Single(entry.Reasons).Effect);
    }

    [Fact]
    public void DescribeChange_RowVersion_ExactEffectText()
    {
        var change = new ColumnChange("name", Named("name"), Named("name"), new[] { ColumnChangeKind.RowVersion });

        var entry = ClassifyChange(change);

        Assert.Equal("rowversion changed", Assert.Single(entry.Reasons).Effect);
    }

    [Fact]
    public void DescribeChange_Computed_BecameComputed_ExactEffectText()
    {
        var change = new ColumnChange("name", Named("name", isComputed: false), Named("name", isComputed: true), new[] { ColumnChangeKind.Computed });

        var entry = ClassifyChange(change);

        Assert.Equal("became a computed/generated column (writes will be rejected)", Assert.Single(entry.Reasons).Effect);
    }

    [Fact]
    public void DescribeChange_Computed_NoLongerComputed_ExactEffectText()
    {
        var change = new ColumnChange("name", Named("name", isComputed: true), Named("name", isComputed: false), new[] { ColumnChangeKind.Computed });

        var entry = ClassifyChange(change);

        Assert.Equal("no longer computed/generated", Assert.Single(entry.Reasons).Effect);
    }

    [Fact]
    public void DescribeChange_MultipleKinds_JoinedWithSemicolonSpace()
    {
        var change = new ColumnChange("name", Named("name", isNullable: false, maxLen: 100), Named("name", isNullable: true, maxLen: 50),
            new[] { ColumnChangeKind.Nullability, ColumnChangeKind.MaxLength });

        var entry = ClassifyChange(change);

        Assert.Equal("became nullable; max length 100 → 50", Assert.Single(entry.Reasons).Effect);
    }

    // ── ClassifyOne redundancy guards ───────────────────────────────────────
    // These construct a deliberately inconsistent SchemaDelta -- a column
    // whose table is in RemovedTables while ALSO carrying a ModifiedColumns
    // entry for that exact column, something StructuralSchemaDiff itself
    // never produces (a removed table's columns are never separately
    // diffed) -- specifically to prove ClassifyOne's early `continue`s
    // really do skip the redundant column-level check, not just that the
    // final Classification happens to come out Breaking either way.

    [Fact]
    public void RemovedTableColumn_DoesNotAlsoReportARedundantColumnChange()
    {
        var change = new ColumnChange("id", Named("id"), Named("id"), new[] { ColumnChangeKind.Type });
        var delta = new SchemaDelta(
            new string[0], new[] { "legacy" },
            new[] { new TableDelta("legacy", new string[0], new string[0], new[] { change }) });

        var report = Run(delta, Input("Legacy.Get", Select("legacy", "id")));

        var entry = Assert.Single(report.Entries);
        Assert.Equal(Classification.Breaking, entry.Classification);
        var reason = Assert.Single(entry.Reasons);
        Assert.Equal("legacy", reason.SchemaObject);
        Assert.Equal("removed", reason.ChangeKind);
    }

    [Fact]
    public void RemovedColumn_DoesNotAlsoReportARedundantModifiedChange()
    {
        var change = new ColumnChange("total", Named("total"), Named("total"), new[] { ColumnChangeKind.Type });
        var delta = new SchemaDelta(
            new string[0], new string[0],
            new[] { new TableDelta("orders", new string[0], new[] { "total" }, new[] { change }) });

        var report = Run(delta, Input("Order.Get", Select("orders", "total")));

        var entry = Assert.Single(report.Entries);
        Assert.Equal(Classification.Breaking, entry.Classification);
        var reason = Assert.Single(entry.Reasons);
        Assert.Equal("orders.total", reason.SchemaObject);
        Assert.Equal("removed", reason.ChangeKind);
    }

    [Fact]
    public void Breaking_IncludesRiskyReasonsToo_BreakingFirst()
    {
        var baseline = Schema(
            Table("legacy", Col("id")),
            Table("users", Col("id"), Col("name", "varchar", 100)));
        var effective = Schema(
            Table("users", Col("id"), Col("name", "varchar", 50)));
        var delta = Delta(baseline, effective);

        var m = new QueryModel { Name = "q", StatementType = StatementType.Select };
        m.Tables.Add(new TableRef { TableName = "legacy" });
        m.Tables.Add(new TableRef { TableName = "users" });
        m.Columns.Add(new ColumnRef { ColumnName = "id" });
        m.Columns.Add(new ColumnRef { ColumnName = "name" });

        var report = Run(delta, Input("Q.Get", m));

        var entry = Assert.Single(report.Entries);
        Assert.Equal(Classification.Breaking, entry.Classification);
        Assert.Equal(2, entry.Reasons.Count);
        Assert.Equal("removed", entry.Reasons[0].ChangeKind);
        Assert.Equal("maxLength", entry.Reasons[1].ChangeKind);
    }

    [Fact]
    public void DescribeChange_UnrecognizedColumnChangeKind_StillProducesANonEmptyEffect()
    {
        var baseline = Col("name", "varchar", 100);
        var effective = Col("name", "varchar", 100);
        var change = new ColumnChange("name", baseline, effective,
            new[] { (ColumnChangeKind)999 });
        var delta = new SchemaDelta(
            new string[0], new string[0],
            new[] { new TableDelta("users", new string[0], new string[0], new[] { change }) });

        var report = Run(delta, Input("User.Get", Select("users", "name")));

        var reason = Assert.Single(Assert.Single(report.Entries).Reasons);
        Assert.Equal("changed", reason.ChangeKind);
        Assert.False(string.IsNullOrWhiteSpace(reason.Effect),
            "DescribeChange contributed nothing for a ColumnChangeKind it does not recognize, so the "
            + "reason's Effect is empty: the CLI prints 'users.name: ' with nothing after the colon and "
            + "the JNT9004 build message emits a trailing space. WireKind already degrades an unknown "
            + "kind to the token \"changed\"; DescribeChange must not be the one site that says nothing.");
    }

    [Fact]
    public void ClassifySingle_GivesTheSameEntryAsTheReport()
    {
        var baseline = Schema(Table("users", Col("id"), Col("name", "varchar")));
        var effective = Schema(Table("users", Col("id")));
        var delta = Delta(baseline, effective);
        var input = Input("User.Get", Select("users", "id", "name"));

        ImpactEntry single = ImpactClassifier.ClassifySingle(delta, input);
        ImpactEntry fromReport = Assert.Single(Run(delta, input).Entries);

        Assert.Equal(Classification.Breaking, single.Classification);
        Assert.Equal(fromReport.QueryFile, single.QueryFile);
        Assert.Equal(fromReport.EntityMethod, single.EntityMethod);
        Assert.Equal(fromReport.Classification, single.Classification);
        Assert.Equal(
            fromReport.Reasons.Select(r => (r.SchemaObject, r.ChangeKind, r.Effect)),
            single.Reasons.Select(r => (r.SchemaObject, r.ChangeKind, r.Effect)));
    }

    [Fact]
    public void Risky_WhenUniqueIndexOfReferencedTableDropped()
    {
        var before = Table("users", Col("id"), Col("email", "text"), Col("name", "text"));
        before.Indexes.Add(new IndexSchema { Name = "ux_users_email", IsUnique = true, Columns = new List<string> { "email" } });
        var baseline = Schema(before);
        var effective = Schema(Table("users", Col("id"), Col("email", "text"), Col("name", "text")));
        var upsert = Select("users", "email", "name");
        upsert.StatementType = StatementType.Insert;
        upsert.TargetTable = "users";

        var report = Run(Delta(baseline, effective), Input("User.Upsert", upsert));

        var entry = Assert.Single(report.Entries);
        Assert.Equal(Classification.Risky, entry.Classification);
        Assert.Single(entry.Reasons, r => r.SchemaObject == "users.ux_users_email" && r.ChangeKind == "index");
    }

    [Fact]
    public void Safe_WhenUpdateOnlyReadsTableWhoseUniqueIndexDropped()
    {
        var before = Table("customers", Col("id"), Col("email", "text"));
        before.Indexes.Add(new IndexSchema { Name = "ux_customers_email", IsUnique = true, Columns = new List<string> { "email" } });
        var baseline = Schema(Table("orders", Col("id"), Col("status", "text")), before);
        var effective = Schema(Table("orders", Col("id"), Col("status", "text")), Table("customers", Col("id"), Col("email", "text")));
        var update = Select("orders", "status");
        update.Tables.Add(new TableRef { TableName = "customers" });
        update.StatementType = StatementType.Update;
        update.TargetTable = "orders";

        var report = Run(Delta(baseline, effective), Input("Order.SetStatus", update));

        Assert.Equal(Classification.Safe, Assert.Single(report.Entries).Classification);
    }

    [Fact]
    public void Safe_WhenSelectReadsTableWhoseUniqueIndexDropped()
    {
        var before = Table("users", Col("id"), Col("email", "text"));
        before.Indexes.Add(new IndexSchema { Name = "ux_users_email", IsUnique = true, Columns = new List<string> { "email" } });
        var baseline = Schema(before);
        var effective = Schema(Table("users", Col("id"), Col("email", "text")));

        var report = Run(Delta(baseline, effective), Input("User.Get", Select("users", "id", "email")));

        Assert.Equal(Classification.Safe, Assert.Single(report.Entries).Classification);
    }

    [Fact]
    public void Safe_WhenTableWithUniqueIndexDroppedAndRecreated()
    {
        var before = Table("users", Col("id"), Col("email", "text"));
        before.Columns["id"].IsPrimaryKey = true;
        before.Columns["email"].IsNullable = true;
        before.Columns["email"].IsUnicode = false;
        before.Indexes.Add(new IndexSchema { Name = "ux_users_email", IsUnique = true, Columns = new List<string> { "email" } });
        var baseline = Schema(before);
        var errors = new List<AnalysisDiagnostic>();
        var created = new HashSet<string>();
        var effective = SchemaSimulator.Apply(baseline,
            new[] { ("0001.sql", MigrationParser.Parse("DROP TABLE users; CREATE TABLE users (id int primary key, email text UNIQUE);", "sqlserver")) },
            errors, created);
        var delta = StructuralSchemaDiff.Compute(baseline, effective, created);
        var insert = Select("users", "id", "email");
        insert.StatementType = StatementType.Insert;
        insert.TargetTable = "users";

        var report = Run(delta, Input("User.Insert", insert));

        Assert.Empty(errors);
        Assert.Empty(delta.FindIndexChanges("users"));
        Assert.Equal(Classification.Safe, Assert.Single(report.Entries).Classification);
    }

    [Fact]
    public void SelectStar_IsSafe_WhenOnlyACaseOnlySiblingLosesAColumn()
    {
        var baseline = Schema(Table("Orders", Col("id"), Col("x")), Table("orders", Col("id")));
        var effective = Schema(Table("Orders", Col("id")), Table("orders", Col("id")));

        var report = Run(Delta(baseline, effective), Input("Order.All", Select("orders", "*")));

        Assert.Equal(Classification.Safe, Assert.Single(report.Entries).Classification);
    }

    [Fact]
    public void Safe_WhenOnlyACaseOnlySiblingOfTheReferencedTableDropped()
    {
        var baseline = Schema(Table("Orders", Col("id")), Table("orders", Col("id")));
        var effective = Schema(Table("orders", Col("id")));

        var report = Run(Delta(baseline, effective), Input("Order.Get", Select("orders", "id")));

        Assert.Equal(Classification.Safe, Assert.Single(report.Entries).Classification);
    }
}
