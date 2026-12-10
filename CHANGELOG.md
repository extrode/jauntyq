# Changelog

All notable changes to JauntyQ's core packages: `Extrode.JauntyQ.Generator`, `Extrode.JauntyQ.Runtime`,
`Extrode.JauntyQ.SqlParser`, `Extrode.JauntyQ.Schema`, `Extrode.JauntyQ.Analysis`, `Extrode.JauntyQ.Schema.Extraction`,
`Extrode.JauntyQ.Cli.Core` and the `Extrode.JauntyQ.Cli` tool. The paid tooling in `Extrode.JauntyQ.Cli.Premium`
keeps its own changelog.

The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/). Versions
before 0.5.0 were released from the original repository; their entries below are
condensed.

## [Unreleased]

### Fixed
- `-- @each` list elements are now bound as `@__ids_0`, `@__ids_1`, ... instead of `@ids0`, `@ids1`, .... The old names could equal another parameter of the same query: a scalar `@ids0`, or element 0 of a second `-- @each ids1` once `ids` had 11 or more elements. The command then carried the same parameter name twice, which a driver can reject or resolve to the wrong value. User parameters cannot start with `__` (JNT2012), so the new names cannot clash.
- `schema pull` and `migrate status` now use an explicit `--connection` over `JAUNTYQ_CONNECTION`. Before, an exported `JAUNTYQ_CONNECTION` silently won, so the verb read a different database from the one named on the command line. The order is now `--connection-env`, then `--connection`, then `JAUNTYQ_CONNECTION`, as the usage text already said.
- `schema pull` writes the snapshot to a temporary file and moves it over the target, so a failed write leaves the previous snapshot intact instead of truncated.
- `jauntyq --help`, `jauntyq -h` and `<verb> --help` print usage to stdout and exit 0, instead of exiting 1 (and, after a verb, reporting "Unknown argument: --help").
- The migration schema diff now records a unique index that a migration drops with `DROP INDEX`, so an INSERT or UPDATE on that table, such as an upsert whose `ON CONFLICT` target was the dropped index, is RISKY with a reason naming the index instead of SAFE. SELECT and DELETE queries are not affected. A plain index affects speed only and is not recorded, and a table the migration drops and recreates reports no index changes.
- The migration schema diff falls back to a case-insensitive table or column match only when it is unambiguous: dropping `"Orders"` beside a surviving `orders` now reports `Orders` removed instead of matching it to `orders`, and a query on the surviving `orders` stays SAFE instead of being matched to the dropped sibling.

## [0.8.1] - 2026-12-10

### Fixed
- `USING (...)` pairs its column only with tables of the same FROM item: in `from a, c join b using (cid)` a `cid` only in `a` is now JNT2002 for `c`, as Postgres rejects it, instead of validating clean.
- JNT8008 no longer misses an N+1 when the parent joins `USING` past a CTE: the N+1 analyzer picks the USING left side itself instead of overwriting the validator's CTE-aware resolution with a CTE-blind one that pinned the wrong table.
- `-- @result (T1 Name1, ...)` accepts `global::` and `System.*` spellings (`global::System.DateTime`, `System.Int64`) as their keyword forms instead of reporting JNT3012, and reads them the same way.
- On SQL Server, the JNT3003 for `-- @result` or `-- @first` on an INSERT/UPDATE/DELETE with an OUTPUT clause now says the generated method does not read OUTPUT rows, instead of suggesting RETURNING, which SQL Server lacks.
- An unqualified parameter whose column two CTEs expose (`where stamp = @at`) no longer takes the first CTE's facets (size, `DbType.DateTime` vs `DateTime2`, nullability); its C# type still comes from the first match.
- Postgres `BulkInsert` (binary `COPY`) now writes `date`, `time` and `time with time zone`
  columns as `NpgsqlDbType.Date`/`Time`/`TimeTz`. Before, Npgsql picked the wire type from the
  CLR type (`DateTime` as timestamp, `TimeSpan` as interval, `DateTimeOffset` as timestamptz), and
  the server rejected every row with "incorrect binary data format".
- A parameter qualified with an UPDATE/DELETE target alias (`update users u set u.nickname = @nick`)
  now resolves to the target table's column. Before, it lost the column's facets: no write-length
  guard or parameter size, no `NpgsqlDbType.Jsonb` on a `jsonb` column, and wrong nullability.
- SQL Server: a `DateTime` parameter compared with a legacy `datetime` column reached through a CTE
  (`with r as (select legacy_at from orders) select ... from r where legacy_at = @at`) now binds
  as `DbType.DateTime`, as the direct form does, instead of `DateTime2`, which made equality
  matches drop rows. The parameter's other column facets now also resolve through CTEs.
- `-- @result TypeName` and `-- @result (T1 Name1, ...)` on a plain INSERT, UPDATE or DELETE (no
  RETURNING) are now JNT3003. Before, the directive was dropped without a word and the method
  returned rows affected.
- `-- @result (T1 Name1, ...)` now checks each declared type against the column (JNT3012). The
  column was read with the declared type, so `long` over a SQL Server `int` column built clean and
  threw InvalidCastException on the first row, and a non-nullable type over a nullable column threw
  on the first NULL. Declare the column's own type, or that type with `?`.
- With `ProjectDir` set (every real build), a single entity folder directly under the project folder
  (`Products/GetAll.sql`) generated `Queries.GetAll` instead of `Products.GetAll`, and adding a
  second folder beside it renamed those methods. A folder directly under the project folder is now
  always an entity folder, as in 0.7. A project whose only query files sit in one folder directly
  under the project (`db/A.sql`, nothing deeper) gets that folder's name as the entity again, not
  `Queries`.
- Migrations are now tokenized with the schema dialect, like query files. A MySQL `'it\'s'` or
  Postgres `E'it\'s'` in a migration no longer ends the literal early and silently drops the rest
  of the file's DDL. `MigrationParser.Parse(string, string? dialect)` is added; `Parse(string)`
  keeps its old behaviour.
- `-- @each` expansion follows the dialect's backslash escapes. A MySQL `'it\'s'` or Postgres
  `E'it\'s'` before the list placeholder no longer leaves `@Ids` unexpanded in CommandText (a
  runtime "parameter not defined" error).
- The CommandText indent formatter now knows Postgres `E'...'` strings. A newline inside a later
  string literal is no longer padded with spaces, which had changed the value sent to the database.
- With dialect `mysql`, `#` now starts a comment to end of line in the tokenizer, the `-- @each`
  splitter and the CommandText indent formatter. Before, `name # display name` became an
  expression (false JNT3004), `@t # scoped` broke the tenant-scope proof, and `# don't` gave a
  false JNT1002. On other dialects `#` is still an operator.
- Parser: a top-level Postgres `IS [NOT] DOCUMENT`, `IS [NOT] [form] NORMALIZED` or `IS JSON`
  predicate now infers a nullable boolean (`bool?`). Only `IS [NOT] NULL`, `IS [NOT] TRUE/FALSE/UNKNOWN`
  and `IS [NOT] DISTINCT FROM` still infer NOT NULL; a NULL argument no longer throws at read time.
- SQL Server: a `COUNT` projected through a CTE (`with c as (select count(*) as n ...) select c.n from c`)
  is now typed `int`, like a direct `COUNT`, instead of `long`, which threw `InvalidCastException`.
- SQL Server: a `bit` column compared with `<>`, `<`, `>`, `<=` or `>=` against a literal other than 0/1
  no longer raises a false JNT5002; only equality and writes are checked, as for the other literal arms.
- Migrations: `ALTER COLUMN` on a column named `count`, `sum`, `avg`, `min` or `max` (postgres
  `SET`/`DROP NOT NULL`, `SET`/`DROP DEFAULT`, `[SET DATA] TYPE`) now applies the change. Since
  0.8.0 the action keyword was read as the column's new type (`drop not null` gave type `drop`,
  NOT NULL).
- Migrations: a column named `count`, `sum`, `avg`, `min` or `max` is now accepted in `DROP COLUMN`,
  in a `PRIMARY KEY (...)` or `REFERENCES t (...)` column list, and after MySQL's `AFTER`. Before,
  `DROP COLUMN count` raised a false JNT9001 and kept the column, `PRIMARY KEY (count)` set no key,
  and `AFTER count` placed the new column last.
- Migrations: SQL Server `DROP INDEX a ON t1, b ON t2` now drops every listed index. Before, only
  the first was dropped and the rest were ignored without a diagnostic. `DROP INDEX a ON` with no
  table now raises JNT9001.
- Migrations: MySQL ``DROP INDEX `PRIMARY` ON t`` now drops the table's primary key. Before, the
  index entry went but the columns kept `IsPrimaryKey`, so upsert and by-key methods were still
  generated against a key that no longer exists.
- Migration impact: a `*` inside a subquery no longer counts as reading the outer query's tables,
  and a `*` in an `EXISTS (...)` select list reads no column at all. Before, dropping any column of
  the outer table (or of the EXISTS table) marked the query BREAKING (JNT9004).
- `JOIN ... USING (col)` now pairs `col` with the nearest earlier table that has it, not always the
  table just before the join. `from orders o join customers c on ... join shipments s using (order_id)`
  no longer reports a false JNT2002 against `customers`, and the FK/index hints and impact analysis
  see `o.order_id = s.order_id`. New `JoinRef.UsingLeftCandidates` lists the earlier tables.
- An unqualified column shared by both sides of a `NATURAL JOIN` is no longer reported ambiguous
  (JNT2003); it is merged as a `USING` column is. A `NATURAL JOIN` also counts as a join condition
  for JNT8001. New `TableRef.Natural` marks the joined table.
- Postgres: a materialized-view column declared through a DOMAIN gets the domain's base type,
  length, precision and `ResolvedFromUserType`, as the same column in a table does. Before, a
  domain outside the search path, in another schema or with a quoted name came through as its
  catalog spelling (`app.ssn`), generated as `object` and raised a false JNT2007.
- Postgres and MySQL: a foreign key into another schema (database on MySQL) is no longer captured
  under the bare parent-table name; SQL Server already dropped it. Before, a join to a same-named
  table in the extracted schema matched the foreign key, so JNT8006 stayed silent and the N+1
  analysis paired the child with the wrong parent.
- SQL Server: alias types and table-type members over a non-string type (`int`, `datetime2`,
  `decimal`, ...) no longer record their storage bytes as MaxLength, and `text`/`ntext`/`image`
  aliases report the INFORMATION_SCHEMA length instead of 16. Before, a migration adding a column
  of such an alias raised a false JNT5001, and re-declaring one reported a max-length change.
- Postgres: a foreign key that reuses another table's primary-key constraint name no longer marks
  its column as part of the primary key (which gave generated CRUD a composite key).

## [0.8.0] - 2026-12-10

### Added
- `SqlTokenizer.Tokenize(string, string? dialect)`. With `"mysql"`, a backslash inside `'...'` or
  `"..."` escapes the next character, so `'it\'s'` is one literal. `Tokenize(string)` is kept as
  its own overload and behaves as before (backslash is literal).
- `-- @result` now does what the directives reference documents. Before, it was parsed and
  ignored. `@result void` returns rows affected and is JNT3003 on a statement that returns rows.
  `@result TypeName` reads rows into your type instead of a generated one. `@result (T1 Name1, ...)`
  generates a DTO with the declared names and types, in declared order, and the new JNT3012 error
  reports a missing or extra column.
- JNT9005 (error): two migration files with the same name in different subfolders. The generator
  now rejects the layout `migrate status` already rejects, and names both paths.
- `MigrationStatementKind.DropIndex`, plus `MigrationStatement.IfNotExists`,
  `PrimaryKeyIsNotRowid` and column-position members used by the schema simulator.
- `TableRef.UsingColumns`: the columns of a `JOIN ... USING (...)`.

### Changed
- **Breaking (generated code):** a comparison in a select list (`price > 100 AS expensive`,
  `o.id = s.order_id AS shipped`) is now typed `bool?`, not `bool`. SQL returns NULL when an operand
  is NULL or comes from an unmatched outer join, and the old non-nullable read threw at runtime.
  `IS [NOT] NULL`, `[NOT] EXISTS (...)`, comparisons of literals only, and `count(...)` comparisons
  stay `bool`. Code that assigns these properties to `bool` needs `?? false` or a nullable type.
- SQL Server `DateTime` parameters bind as `DbType.DateTime2`, so `datetime2` values keep full
  precision. Columns typed legacy `datetime` still bind as `DateTime`.
- The runtime length guard counts characters (code points) on postgres, mysql and sqlite,
  matching how those databases measure length. SQL Server still counts UTF-16 units.
- `--connection-env`, and `JAUNTYQ_CONNECTION` when no variable name is given, now take
  precedence over `--connection` when both are set. Before, `--connection` won and the
  environment variable was read only when it was empty.
- `migrate status` reports two migration files with the same bare name in different
  subdirectories as an error and exits 1. Before, the duplicate was listed twice and its applied
  state was ambiguous.

### Fixed
- Parser: `FOR`, `FETCH`, `OPTION` and `WINDOW` after an unaliased table are no longer taken as
  its alias, and end a JOIN's ON clause and the ORDER BY list. A `WINDOW w AS (ORDER BY ...)`
  definition no longer adds an ORDER BY item. A FROM inside a parenthesised select-list
  expression no longer adds a table. A SELECT with no FROM that ends in `;` keeps its aliases.
  Postgres `E'...\'...'` strings are one literal. `WITH x AS [NOT] MATERIALIZED (...)` is a CTE.
- Performance hints no longer read an upsert's `SET col = excluded.col` as a WHERE filter (false
  JNT8004).
- Literal range and inequality comparisons no longer raise a false JNT5001/JNT5002 overflow
  error. An unqualified `JOIN ... USING` column is no longer reported ambiguous (JNT2003). A
  RETURNING column qualified with the UPDATE/DELETE target's alias gets its real type instead of
  `object`.
- Migration simulation: on postgres, dropping a column drops every index that used it, instead of
  leaving a unique index on the remaining columns. `DROP INDEX` removes the index. `CREATE TABLE`
  / `ADD COLUMN IF NOT EXISTS` on an existing object is a no-op, not JNT9002. MySQL `ADD COLUMN ...
  FIRST/AFTER` places the column. `timestamptz`/`timetz` map like a live pull. Columns named
  `count`, `min`, `max`, `sum` or `avg` are kept. `DROP TABLE a, b` drops both. `SELECT *` queries
  are checked by JNT9004 when a migration changes a column they return.
- SQLite: a foreign key that names only the parent table resolves to the parent's primary key,
  and an `INTEGER PRIMARY KEY` that is not the rowid (`WITHOUT ROWID`, column-level
  `PRIMARY KEY DESC`) is not an identity column, in both extraction and migration simulation.
- Extraction: MySQL 8 columns with an expression default are no longer marked computed (they were
  left out of INSERT/UPDATE). Postgres index capture ignores `INCLUDE` columns. Postgres
  materialized-view enum columns keep their enum type when the type needs quoting or sits off
  `search_path`. SQL Server captures result shapes for procedures outside the default schema.
- Postgres json/jsonb parameters and bulk-insert (COPY) values bind as `Json`/`Jsonb`, not text,
  which the server rejected (42804).
- `-- @identity` quotes an identity column that cannot be written bare, and on SQL Server is
  rejected (JNT7001) on `INSERT ... SELECT`, which wrote the rows and then always threw.
- `-- @proc` scripts with an INSERT/UPDATE/DELETE body return rows affected instead of -1.
- A root-level query file no longer takes the SQL folder's name as its entity name when paths are
  absolute. Query files named `Core.sql` or `Row.sql` no longer abort the generator (CS8785).
- A project checked out under a folder named `migrations` or `ddl` (for example
  `/home/ann/migrations/shop/`) no longer has every query file treated as a migration or DDL file:
  only folders below the project folder count. A file under both names (`db/migrations/ddl/x.sql`)
  now goes to one pipeline, the folder nearest the file, instead of both.
- A MySQL query containing a backslash-escaped quote (`'p\'q'`) no longer ends the string literal
  early in the parser or in the emitted `CommandText` indentation, which could misparse the rest of
  the file or re-indent text inside the literal.
- `a.x = fn(...)` in a `WHERE` clause is no longer read as an implicit join between `a.x` and a
  column named `fn`.
- A stray `)` in a file no longer hides the statements after it from the parser.
- A multi-row `INSERT ... VALUES (...), (...)` binds the columns of every row, not only the first.
- `INSERT ... RETURNING *` expands to the target table only (it could include tables read by an
  `INSERT ... SELECT`), and `alias.*` expands to that alias's table only.
- A column read through a `LEFT`/`FULL`/`RIGHT` join inside a CTE body is nullable in the outer
  query, including through a nested CTE, and a nested CTE reference honors its alias.
- A query whose projection contains an expression column, or a column whose type differs from the
  table's, no longer reuses the table's canonical row type.
- `-- @call` combined with `-- @allow-unindexed`, `@allow-sort`, `@unscoped`, `@mirrors` or
  `@allow-n-plus-one` reports JNT3003. These directives were silently ignored.
- The N+1 check treats a query as a single row only when every table it reads is pinned to one
  row, by its own unique key or by a many-to-one join from a pinned table. A unique lookup on one
  joined table no longer hides a collection read from another.
- The predicate-drift check resolves columns inside plain grouping parentheses such as
  `(u.id = @id)`, so aliased and unaliased spellings compare equal. Only parentheses that open a
  subquery are compared as written.
- JNT4004 (duplicate parameter name) is case-insensitive: `@Id` and `@id` collide.
- A filter on a non-leading column of a composite primary key no longer counts as indexed for the
  unindexed-filter check (JNT8004) unless the earlier key columns are equality-filtered. The
  `ORDER BY` and filter index checks count only equality-filtered columns as an index prefix.
- A fractional numeric literal compared to an integer column (`where qty = 1.5`) reports JNT5002.
  It would be rounded on write and never match on read.
- Stored-procedure parameters with a `Precision` or `Scale` outside 0 to 255 no longer emit an
  out-of-range byte assignment (CS0031).
- A `@CommandType` parameter no longer collides with `System.Data.CommandType` in generated
  procedure calls; the emitted code uses the qualified name.
- A snapshot that has functions but no tables or sequences now emits `JauntyDb`, so `db.Functions`
  exists.
- An enum whose generated name collides with a SQL-folder entity accessor or a reserved JauntyQ
  type name is reported instead of emitting duplicate types. MySQL extraction suffixes colliding
  inline enum names (`2`, `3`, ...).
- `Transaction.End` releases the connection transaction even when disposing the inner transaction
  throws.
- Auto-CRUD no longer emits a `GetBy<Fk>` method for a foreign key column named `Id` on a table
  with a primary key (it clashed with `GetById`). With a scope column that is also part of the
  primary key, `Update` and `Delete` take it once, not twice.
- When a snapshot has tables or columns whose names differ only in case (a quoted `"Orders"` beside
  `orders` in Postgres), a reference that matches neither exactly binds to the all-lowercase one,
  as Postgres folds unquoted names. It bound to whichever was loaded first.
- Migration simulation: `CREATE TABLE IF NOT EXISTS` and `ALTER TABLE ... ADD COLUMN IF NOT EXISTS`
  are recognized, a function-call column default such as `DEFAULT now()` or `DEFAULT f(1)` no longer
  breaks the rest of the column definition, and a quoted `"go"` is a name, not a batch separator.
- Migration file ordering compares only ASCII digits as numbers, so Unicode digits no longer sort
  as numeric runs.
- The structural schema diff no longer collapses two columns of one table whose names differ only
  in case (`id` and `ID`), so a change to one of them is reported once, for that column.
- A dialect type such as `numeric(10,2) unsigned` keeps its suffix when the length or precision
  is stripped.
- An empty common prefix no longer matches every file path when deriving entity names, and a scope
  column whose name converts to an empty string gets the parameter name `scope` instead of
  throwing.
- The check that a path stays inside the current directory is case-sensitive on Linux; it stays
  case-insensitive on Windows and macOS.
- An acceptance file with `"allowUnindexed": null` or a `null` entry in it fails to load with a
  clear error instead of a `NullReferenceException`.
- Postgres extraction pairs foreign key columns through `pg_catalog` keyed on the constraint, so
  two tables with same-named constraints no longer cross-multiply their columns. A `DOMAIN` over
  another `DOMAIN` is resolved to the base type.
- MariaDB sequences whose unsigned `BIGINT` bounds exceed `long.MaxValue` are clamped instead of
  overflowing during extraction.
- SQL Server extraction: a timeout while probing a procedure's result shape now propagates
  instead of being swallowed, and table-type columns declared with an alias type resolve to the
  underlying type and keep the alias name, with length and precision facets.

## [0.7.2] - 2026-12-05

### Fixed
- The release workflow pushes to NuGet.org with `--timeout 900`. At the default 300 seconds the
  0.7.1 upload of `Extrode.JauntyQ.Cli` timed out and the release stopped half published; a
  re-run finished it.
- `ORDER BY a.id NULLS LAST` (and `NULLS FIRST`, with or without `ASC`/`DESC`) parses as a plain
  column item. `NULLS` and `LAST` were read as an expression item referencing columns of those
  names.
- `ALTER TABLE t DROP COLUMN IF EXISTS c` no longer reports JNT9002 for a column named `IF`, and a
  missing column under `IF EXISTS` is silent. A trailing `CASCADE` or `RESTRICT` is no longer read
  as a column name.

## [0.7.1] - 2026-12-05

### Fixed
- A trailing nullable-column parameter whose emitted type is a non-nullable reference type (for
  example `string` from `-- @params label:string`) no longer gets `= default` (CS8625 under
  nullable enable). It becomes a required parameter, a signature change for callers that omitted
  it; callers passing every argument are unaffected. Chosen over emitting `string?` and binding
  DBNull because that would change every existing public parameter type and the null-handling
  behavior of generated bodies, while the narrower fix leaves full-argument call sites and
  runtime behavior untouched. Parameters typed `T?` or a value type keep
  `= default`. The other `= default` emissions are all `CancellationToken`, which is a struct.

## [0.7.0] - 2026-10-03

### Breaking
- Generated names: a row type whose column maps to `Read` exposes its materializer as `__Read`;
  code that called `Read` must call `__Read`.
- Postgres migration simulation folds an unquoted `CREATE TABLE` name to lower case, as Postgres
  stores it. A pending `CREATE TABLE OrderItems` now generates `db.Orderitems` and row type
  `Orderitems` (was `OrderItems`), matching what a live pull produces. Quote the name to keep its
  case.
- Parameters compared inside an `IN`/`EXISTS` subquery or CTE body are typed from that body's
  column, so a generated parameter type can change (`@id` in
  `... in (select id from customers where id = @id)` is `customers.id`, no longer `orders.id`).
- Migration simulation changes can change generated members: a Postgres `ALTER COLUMN ... TYPE`
  keeps `NOT NULL` (property no longer nullable), a MySQL `MODIFY ... ENUM(...)` column is an enum
  property, an inline `REFERENCES` adds `GetBy<Fk>`, and text columns on Postgres/MySQL/SQLite
  now carry the Unicode flag.
- New warnings `JNT2027`, `JNT4006` and `JNT6004` fail builds that treat warnings as errors;
  `JNT2027` fires on existing projects where an auto-CRUD method was silently skipped. A scope
  file that cannot be read, or declares no entries, is the new error `JNT6005`.
- `-- @allow-unindexed` and `-- @allow-sort` directives that suppressed the JNT8004/JNT8007 false
  positives fixed below now report `JNT8012`.
- A snapshot with two entries sharing a `name`, or a `null` entry in a collection, no longer loads.
- `-- @unscoped <reason>` is a directive; a comment line of that shape is consumed.
- `CliHost.Verbs` removed from `Extrode.JauntyQ.Cli.Core`. Nothing read it.

### Added
- Tenant scoping (spec 021): `jaunty.scope.json` declares tables scoped by a column. A
  hand-written query that reaches one without `<ref>.<column> = @param` in the right place is
  refused with `JNT4005` (Error), one per unproven reach, an `EXISTS (...)` expression included;
  a proof written directly before `LIMIT`, `OFFSET`, `FETCH`, `RETURNING`, `FOR UPDATE`,
  `OPTION`, `WINDOW` or a closing `;` counts. A hand-written `ON CONFLICT ... DO UPDATE` must
  also prove the scope in its `DO UPDATE`'s `WHERE`, since the update branch can reach another
  scope's row; `ON DUPLICATE KEY UPDATE` has no `WHERE` and is always refused.
  `-- @unscoped <reason>` accepts a query that must cross tenants, and `JNT4006` reports one that accepts nothing. Auto-CRUD on a scoped
  table takes the scope value first in every method, never moves a row between scopes, and its
  Upsert cannot overwrite another scope's row; MySQL gets no scoped Upsert (`JNT4007`, Info).
  Problems in the file are `JNT6004` (Warning), including an unknown top-level property and a
  null entry. A file that does not parse, or declares no entries, is `JNT6005` (Error): it would
  leave every table unscoped. Views and procedures are not checked. With no scope file
  the generated code is unchanged. See the [tenant scoping guide](docs/03-guides/tenant-scoping.md).
- `JNT2027` (Warning): an auto-CRUD method whose generated SQL fails JauntyQ's own validation is
  now reported, naming the method, the table and each error. The method was always skipped; the
  skip used to be silent, which is how the `lateral` table bug below went unnoticed.
- `jauntyq migrate status`, free in both tools: reads `schema_migrations` and compares it with
  `db/migrations/*.sql` under the [migration tracking contract](docs/06-reference/migration-tracking-contract.md).
  Lists pending files in apply order; exits `2` when a recorded migration is still in the folder
  or a pending one sorts before the latest applied, and on any pending file with
  `--fail-on pending`. Read-only on all four dialects; a missing table means nothing applied.
- `MigrationOrder.Compare` in `Extrode.JauntyQ.Analysis`: the migration file order the generator
  simulates in, now public so a runner or tool can sort the same way.

### Changed
- Generated names give way instead of colliding. A row type whose column maps to the property
  `Read` gets its materializer as `__Read`, and a framework type the generated code uses
  (`ArgumentException`, `ArgumentNullException` and the rest routed through one helper) is written
  `global::`-qualified when a table generates a type of the same name. Code that called a row
  type's `Read` directly on such a table must call `__Read`.
- Migration simulation on Postgres resolves an unquoted `CREATE TABLE` name as Postgres stores it,
  in lower case, and matches existing tables exactly. `create table customers` beside an existing
  `"Customers"` is a new table, not `JNT9002` "already exists"; `create table Customers` beside
  `customers` still is. A quoted name, schema-qualified or not (`public."OrderItems"`), keeps its
  case. Other dialects keep case-insensitive matching.
- Framework types the generated code uses are also `global::`-qualified inside a method body when
  a query parameter is named like one (`@NpgsqlDbType`, `@DbType`, `@DBNull`).
- `JNT8008` now names its fix: for a single-column foreign key the message suggests
  `WHERE fk IN (@ParentIds)` under `-- @each ParentIds`, one query for all parents, and points
  at the new [loading parents with their children](docs/03-guides/loading-related-rows.md)
  guide. Composite keys keep the generic `IN (...)` wording. Eager loading is not planned.

### Documentation
- The folder-to-entity and file-to-method naming rules (`db/Widgets/GetAll.sql` becomes
  `db.Widgets.GetAll()`), the row-type naming rules and `JNT2004`'s identifier rule are stated
  as a stable contract in [configuration](docs/06-reference/configuration.md#entity-and-method-naming)
  and pinned by `NamingContractTests`.

### Fixed
- `JNT8004` no longer fires on a residual filter or a later composite-index column when the
  table is aliased and one reference is qualified while the other is not
  (`from t x join s y on ... where x.u = @u and d = @d`, or `where x.a = @a and b = @b` on an
  index over `(a, b)`). The unqualified column was keyed by table name, the qualified one by alias.
- `JNT8007` no longer fires on an unqualified ORDER BY column of an aliased table whose leading
  index column is filtered (`from products p where p.launched_at = @d order by product_name` on an
  index over `(launched_at, product_name)`). Same alias-versus-table-name keying as the JNT8004
  fix above.
- A pending file under `db/migrations/` no longer erases the snapshot's functions and user types.
  Migration simulation copied tables, procedures, sequences and enums but not functions or user
  types, so `db.Functions` disappeared from the generated code with no diagnostic as soon as one
  migration existed. Present since 0.5.0.
- A SQL Server or SQLite table named `lateral` gets its auto-CRUD `GetAll` and `GetById` again,
  and a hand-written `select ... from lateral` no longer fails with JNT1009. The parser read any
  `lateral` in a table position as the LATERAL keyword; it now does so only before `(` or a
  function call. The two read methods were dropped with no diagnostic.
- A SQL Server bracketed identifier containing the `]]` escape (`[a]]b]`) is now read as one
  identifier by the `@each` expander and the `@identity` `OUTPUT INSERTED` splicer. Before, the
  first `]` ended it, so an `@each` name or the word `values` later inside the identifier was
  treated as live SQL.
- A schema snapshot whose table, column, procedure, sequence or enum key differs from the entry's
  `name` (`"Customers": { "name": "customers" }`, typically after a hand edit) no longer crashes
  auto-CRUD emission with JNT0001. The loader now keys each entry by its `name`; an entry with no
  `name` takes its key, and two entries with the same `name` fail the load like any malformed
  snapshot.
- A schema snapshot with an explicit JSON `null` (`"indexes": null`, `"foreignKeys": null`,
  `"dbType": null`) no longer crashes every generator stage with JNT0001. A `null` property now
  loads like an omitted one; a `null` entry inside a collection (`"tables": { "t": null }`,
  `"foreignKeys": [ null ]`) fails the load like any malformed snapshot.
- A SQL Server computed column written without parentheses (`Total AS Qty * Price [PERSISTED]`)
  in a DDL or migration file now enters the schema. It used to be dropped silently, so a later
  query selecting it failed with a false JNT2002.
- A computed column whose expression contains a parenthesised group followed by more expression
  (`Flag AS (Qty) + CASE WHEN Note IS NOT NULL THEN 1 ELSE 0 END`,
  `Flag AS CASE WHEN (Qty) NOT IN (1, 2) AND Note IS NOT NULL THEN 1 ELSE 0 END`) is no longer
  marked NOT NULL by the `IS NOT NULL` inside its expression. Only `PERSISTED NOT NULL`, or
  `NOT NULL` straight after a fully parenthesised expression, sets the column's nullability.
- A parameter compared inside an `IN`/`EXISTS` subquery or a CTE body now takes its type, length
  and nullability from the column SQL binds it to, the subquery's own table. Before,
  `delete from orders where customer_id in (select id from customers where id = @id)` typed `@id`
  from `orders.id`. An INSERT...SELECT's `WHERE` parameters likewise no longer resolve against
  the insert target, which is not in scope there.
  A column only the outer table has (a correlated filter such as `status = @s` inside the
  subquery) still resolves against the outer table, as SQL does, unless the subquery reads a CTE
  or another relation the schema does not list; then it stays in the subquery and is typed
  through the CTE.
- The same subquery parameters no longer count as filters on the outer statement's same-named
  column. They had suppressed JNT8004 and JNT8009/JNT8010 on the outer table, raised JNT8004
  against it, made JNT8008 report an N+1 child lookup, and added the outer column to migration
  impact analysis.
- Migration impact analysis now attributes a correlated subquery's reference to an outer alias
  (`o.total` inside `exists (select 1 from items i where ...)`) to the outer table. It used to
  record a table named after the alias, so a migration touching `orders.total` reported SAFE.
  An `EXISTS (...)` in the select list or a `JOIN ... ON` is now walked too.
- A column or parameter named `await` is now emitted as `@await`; the generated async overloads
  used to read it as the operator and fail to compile.
- Generated code that used to fail with raw C# errors (CS0102, CS0542, CS0260) on a name
  collision is now refused with a JauntyQ diagnostic naming the fix:
  - `JNT2006`: a `db/` folder named like a framework type the generated code uses, an entity
    accessor named like a `JauntyDb` member or its backing field, an entity that would declare a
    method of its own name (`Foo/Foo.sql`, or `FooAsync/Foo.sql`), and an entity or method named
    `Result` or `Proc` beside the nested type of that name.
  - `JNT3009`: a result column that maps to the name of its own `Result.X` type, in a SELECT or a
    RETURNING clause.
  - `JNT2011`: the same for a stored procedure's result column.
  - `JNT2015`: a table with a column whose name starts with `__`, the prefix reserved for the
    generator's own locals, now gets no auto-CRUD and says so instead of failing to compile.
- Parameters assigned in an upsert's update branch (`ON CONFLICT ... DO UPDATE SET col = @p`,
  `ON DUPLICATE KEY UPDATE col = @p`) are now typed from the target column and length-checked
  like any write. They failed with `JNT4003`. Such an assignment does not prove a tenant scope
  value for the INSERT itself.
- Migration simulation:
  - A Postgres `ALTER COLUMN ... TYPE` (or `SET DATA TYPE`) keeps the column's nullability; it
    changes the type only.
  - MySQL inline `ENUM(...)` columns keep their enum through `MODIFY`, `CREATE TABLE` and `ADD`,
    enum member changes show in the schema diff, and dropping the last column that uses an enum
    drops the enum, as a live pull would.
  - Text columns get the Unicode flag each dialect's extractor gives them, and a MySQL column's
    explicit `CHARACTER SET` / `CHARSET` decides it (`latin1` is not Unicode, `utf8mb4` is),
    inline `ENUM(...)` columns included.
  - Columns typed by an alias, a domain or a Postgres enum resolve like a live pull.
  - An inline column `REFERENCES` is captured as a foreign key instead of being dropped.
  - The schema diff matches tables case-insensitively as documented, so dropping and recreating a
    table under another casing is a modification, not a remove and an add.

## [0.6.1] - 2026-10-01

### Fixed
- `JNT8008` (N+1) no longer misses a parent table whose lowercase form is not case-insensitively
  equal to its written form (for example a name containing U+212A, the Kelvin sign). Found by the
  post-0.6.0 audit of `// Stryker disable` comments.
- SQL Server extraction no longer resolves a function's CLR user-defined-type return through a
  same-named alias type in the extracted schema (it reported `int` for a CLR type that shares a
  name with an `int` alias). Columns and function parameters typed with a user type from another
  schema are likewise no longer resolved against a same-named type in the extracted schema.
- `FROM t NATURAL JOIN u` no longer records `NATURAL` as the alias of `t` (or of a joined table).
- `JNT8010` no longer fires on a primary-key-filtered `LIMIT` query when the table is aliased and the filter column is unqualified (`from t x where id = @id limit 1`).
- SQL Server extraction keeps the alias name of a scalar function's return type (`Return.ResolvedFromUserType`); the ROUTINES view reports only the base type.

### Changed
- Audit of the `// Stryker disable` comments after 0.6.0: 146 of the 165 were removed over two passes (19 remain). Each
  was either a mutant a test can kill (new tests added) or dead code (deleted). Schema.Extraction
  now reads never-NULL catalog columns directly instead of null-checking them.

## [0.6.0] - 2026-09-30

### Added
- **100% mutation score on the six assemblies under mutation testing** (SqlParser, Schema,
  Schema.Extraction, Cli.Core, Generator, Analysis). At 0.5.1 only Analysis and SqlParser had
  Stryker configs. Generator's scope is limited to `QueryValidator*`, `*Analyzer.cs`,
  `JauntyDiagnostics.cs` and `IdentifierGuard.cs`. Every surviving mutant was killed by a test,
  removed by simplifying redundant code, or marked `// Stryker disable` with the reason only
  where the mutant is provably equivalent. Per-assembly scores, what the 100% excludes and
  the commands to reproduce them are in `docs/06-reference/mutation-coverage-tally.md`.
- **Shared database engines for the Generator test suite** (`EngineContainers` reads
  `JAUNTYQ_TEST_ENGINE_POSTGRES/_MYSQL/_MARIADB/_SQLSERVER`), the same mechanism Schema.Extraction
  uses, so a mutation run no longer starts containers per mutant. `scripts/mutation-engines.sh`
  starts and stops them.

### Changed
- **`MULTI_STATEMENT` now also fires when a parenthesis follows a `;`** (for example
  `SELECT 1; (SELECT 2)`), which previously passed as a single statement.

- Dependency floors for the packable providers rose: Npgsql 8.0.6 to 8.0.9, MySqlConnector
  2.4.0 to 2.6.2, Microsoft.Data.SqlClient 5.2.2 to 5.2.3, Microsoft.Data.Sqlite 8.0.11 to
  8.0.31, SQLitePCLRaw.bundle_e_sqlite3 3.0.3 to 3.0.5.

### Fixed
- The nightly mutation job restores the solution before running Stryker.

## [0.5.1] - 2026-09-18

### Added
- **net10.0 joins netstandard2.0 and net8.0 as a real build target** across every core `src/`
  and `tests/` project, not just an advertised claim. CI, nightly and release workflows now
  install both the 8.0.x and 10.0.x SDKs so the new TFM actually builds in CI.
- **A JauntyQ-specific mark**: the flame glyph shared with jaunty's logo, with a Q-tail added
  to the inner ring and recolored red to distinguish it from jaunty's gold.

### Fixed
- **`PackageDependencyTests` no longer races itself** when net8.0 and net10.0 run the fixture
  as concurrent xunit hosts: each `dotnet pack` invocation is now serialized with a cross-process
  named mutex instead of the two hosts writing the same `obj/` output at once.
- **Every documented `dotnet run --project src/Extrode.JauntyQ.Cli` command works again.** The
  CLI's new net10.0 target made it multi-targeted, which `dotnet run` refuses to build without
  `-f <tfm>`; added `-f net8.0` to all seven occurrences across `docs/`.
- **The README logo renders on GitHub again** after briefly trying an absolute
  `raw.githubusercontent.com` URL that 404s against unreleased content; reverted to the
  relative-path embed jaunty itself uses.
- **`git status` no longer reports `dist/docs-site/*.html` and `search-index.js` as
  perpetually modified** after a clean rebuild; `.gitattributes` now pins `eol=lf` for the
  site's text output instead of relying on `text=auto` alone.

## [0.5.0] - 2026-09-17

### Added
- **`THIRD-PARTY-NOTICES.md` covers the CLI tool as well as the generator.** The tool package
  bundles 32 third-party assemblies alongside the six JauntyQ ones, and the notices now name
  each with its package, version and licence, reproducing the MIT, PostgreSQL, Apache-2.0 and
  Microsoft SNI terms. The notices and the README are packed into every package, so nuget.org
  renders a package page and the attribution travels in the box.
- **This repository.** The core is public from 0.5.0, under the Islamic Software License -
  Restricted (ISL-R) 1.2 with the Output Exception (ISL-OE) 1.2. `LICENSE.md`, `EXCEPTION.md`
  and `NOTICE.md` ship inside every package. The history behind this release is the core's real
  history, filtered before publication; see
  `docs/decisions/2026-09-02-001-history-filtered-before-first-public-release.md`.
- **The CLI is two tools behind one command, `jauntyq`.** `Extrode.JauntyQ.Cli` on NuGet.org carries
  `schema pull`; `Extrode.JauntyQ.Cli.Premium` carries everything else and replaces it. Both are
  .NET global tools.
- **New packages `Extrode.JauntyQ.Schema.Extraction` and `Extrode.JauntyQ.Cli.Core`.** The database extractors
  moved into their own package so that `schema pull` needs nothing paid, and `Schema`,
  `SqlParser` and `Analysis` are published as packages in their own right.
- **Scalar database functions are captured and callable**: `db.Functions.CalcTax(100m, 0.25m)`,
  typed from the snapshot, on PostgreSQL, SQL Server and MySQL.
- **Alias and DOMAIN types are recorded**, and columns declared through them say so.
- **Three diagnostics for the functions the generator will not emit**: JNT2023, JNT2024 and
  JNT2025 name the function and the reason instead of emitting nothing.
- **A differential query suite across all five engines**, and a divergence-stressing corpus
  that runs the same SQL through every dialect the generator supports.
- **Trusted publishing.** Releases go to NuGet.org through NuGet's OIDC login from a reviewed
  GitHub environment; no publishing key exists to leak.
- **Free/core packages also publish to GitHub Packages**, using the workflow's own `GITHUB_TOKEN`
  (scoped to the run, not a stored secret), so they list under this repo's own Packages sidebar.
  NuGet.org stays the primary feed the README's install line depends on.
- **`-- @allow-n-plus-one <reason>`**, a per-query opt-out for `JNT8008` (possible N+1 access
  pattern), with **`JNT8013`** for a dead suppression that never matched an N+1 child lookup.

### Changed
- **The command is `jauntyq`, not `jaunty`.** The old name collided with a sibling product.
- **`schema pull` accepts only its own four flags**; a stray flag is an error, not silence.
- **Packages carry `LICENSE.md` (ISL-R 1.2)** as their license file, with `EXCEPTION.md` and
  `NOTICE.md` beside it, and no longer require license acceptance on install.

### Fixed
- **A SQL Server table-valued parameter no longer collapses onto a shared pseudo-type.**
- **A live server with no sample schema now skips rather than fails**, and a live-server skip
  is for "nothing was asked for", never for a server that is down.

## [0.4.0] - 2026-08-26

### Changed
- **The project's identity moves to extrode.com.** Package metadata, license texts and the
  README name Extrode LLC.
- `schema verify --format json` no longer prints prose ahead of its JSON document.

### Added
- **`*.accept.json`**, a per-column opt-out for `JNT8004` on auto-CRUD queries, with `JNT6003`
  for a sidecar the build cannot act on and `JNT8012` for a dead sidecar entry.
- **`JNT3011`**, a non-repeatable directive written twice in one `.sql` file.
- **`-- @allow-sort <reason>`**, a per-query opt-out for `JNT8007` (unindexed `ORDER BY`).
- **`JNT2022` "Lossy Identifier Rename"** (Warning) and **`JNT5003` "Literal Type Mismatch"**
  (Error).

### Fixed
- **`JAUNTYQ_CONNECTION` is named once**, and both verbs that read it share the same
  resolution. `JAUNTYQ_VERBOSE` is read in one place instead of three.
- **`--provider mariadb`** works on every verb that takes a provider, not only some.
- **T-SQL's `TOP n PERCENT`** modeled `percent` as a projected column, stealing the real first
  column's name and type; `TOP n PERCENT` and `WITH TIES` are now skipped.
- **PostgreSQL materialized-view columns** carried no type facets and spelled array types
  differently from table columns.
- **PostgreSQL's `DISTINCT ON (...)`** silently mis-modeled the first selected column; it is now
  modeled.
- **JNT1002 blamed a missing quote** when the real cause was a MySQL backslash escape.
- **`bit` outside MySQL was validated by nothing at all.**
- CI's vulnerable-package gate had been failing on every push and was repaired.

## [0.3.0] - 2026-08-17

### Added
- **Views and materialized views are captured in the schema snapshot**, with `JNT2021` for a
  write to a view.
- **`-- @allow-unindexed <reason>`** directive.
- **`JNT1009`, unsupported syntax**, replacing the silence for grammar the parser does not model.
- **[Supported SQL surface reference](docs/06-reference/supported-sql.md).**

### Changed
- **Breaking: `JNT2001` no longer covers missing grammar.** That is `JNT1009`.
- Directive names may contain `-` after the first letter.
- `INTERSECT` and `EXCEPT` are tokenizer keywords and are refused as `JNT1006`.
- `JNT8004`, `JNT8006` and `JNT8007` stay silent on views, which declare no indexes.

### Fixed
- `LATERAL` was only guarded in the join position.
- `JNT8012` fired when no index analysis had run.
- `SchemaSimulator.Apply` dropped `IsView`.
- `MySqlExtractor` had no live view test, and now has one.

## [0.2.0] - 2026-08-17

### Added
- **JNT8009, unstable pagination**, and **JNT8010, unordered pagination.**
- **`-- @mirrors <Query>` and JNT8011, predicate drift**, with JNT3010 for a mirrored query
  that is not comparable. Predicate atoms joined the IR to make it possible.
- **JNT1008**, more than one SQL statement in a file is an error.
- **PostgreSQL and MySQL enum capture.** Database enums are emitted as real C# enums, a value
  the snapshot does not contain throws `JauntyQEnumValueException`, and a MySQL `ENUM(...)`
  column now maps to a generated enum (breaking, pre-1.0). MySQL `SET` columns still map to
  `string`.
- **Unique expression indexes are represented** and count as competing keys; **MySQL prefix
  key parts are captured**, and a prefix-only upsert key is refused with `JNT2019` instead of
  emitted wrong.
- **68-case hostile-SQL battery**, plus the Chinook (SQLite), Pagila (PostgreSQL) and
  AdventureWorks (SQL Server) sample suites.

### Changed
- `count(...) OVER (...)` is typed like the plain aggregate call: `bigint`, NOT NULL.
- JNT3006 no longer blames a spelling mistake for a CTE-projected alias.
- Test fixtures share one container per assembly, and a green full-solution run now means
  everything ran.

### Fixed
- **MySQL upserts target the resolved conflict key.** A table with more than one UNIQUE
  constraint emits a key-targeted `UPDATE ...; INSERT ... SELECT ... FROM DUAL`, with `JNT2018`
  when no key can be resolved.
- **A MySQL `BIT(n)` column is range-checked on its true 0..2^n-1**, and a `TINYINT(1)` column
  no longer draws a false `JNT5002`.
- **A decimal literal with more fractional digits than its column's scale is an error**, and
  JNT5001 no longer rejects valid SQL on PostgreSQL, MySQL and SQLite.
- A trailing space no longer silently disables `-- @first`, `-- @identity` or `-- @stream`;
  a tab between a directive's name and its value is honored; a bare `-- @call` reports
  JNT3008; `-- @type <alias>` with no db type is no longer ignored; `-- @first` on a plain
  INSERT/UPDATE/DELETE is JNT3003.
- JNT2019/JNT2020 no longer fire when you have written the Upsert yourself; JNT2015 and
  JNT2014 no longer claim generated API surface is absent when it is present.
- A pending migration no longer erases your database enums, and JNT8004 no longer goes quiet
  on a range scan.
- JNT2007 no longer fires on enum-linked columns in auto-CRUD, and generated row POCOs no
  longer leak CS8618 into consumer builds.
- `-- @proc` scaffolds declare a decimal parameter at the bound column's real precision.
- Ten diagnostic codes had no severity assertion; the diagnostic and directive registries are
  now checked for membership drift on every test run.
- A schema snapshot containing the JSON literal `null` is a parse failure, not a silent empty
  schema.

## [0.1.0] - 2026-07-07

The first release: the generator, the runtime, the parser and the CLI.

### Added
- Static variants can enlist in a caller-managed transaction.
- Quoted-identifier tokenization.
- `JNT6002` (warning): multiple schema snapshots.
- `-- @each` oversize-list guard, and argument null guards on the generated surface.
- CLI accepts `mariadb`.
- Diagnostics and API reference docs.
- Sequence objects (SQL Server and PostgreSQL).
- DDL as schema source.
- Bulk insert, with provider-native fast paths (Npgsql binary `COPY`, `SqlBulkCopy`,
  `MySqlBulkCopy`).
- Stored-procedure consumption (`-- @call`).
- Native AOT and trim compatibility, with a published smoke app in CI.
- `-- @stream` directive.
- NuGet package metadata and versioning, deterministic builds with SourceLink, a release
  SBOM, and CI with build (warnings as errors), test and a vulnerable-package scan.
- `SECURITY.md` and this changelog.

### Security
- Build-time code-injection defenses: identifiers derived from SQL aliases, file paths,
  schema names and parameter names are validated or neutralized before they reach emitted C#
  (`JNT2004`), and embedded string literals are encoded.
- CLI secret hygiene: connection strings via `--connection-env` or `JAUNTYQ_CONNECTION`,
  redacted error output by default.
- CLI path containment for every path the tool writes.

### Fixed
- Columns named after C# keywords no longer generate uncompilable code.
- `JNT3008` (warning): directive-lookalike comments that parse as nothing.
- `-- @proc` / `-- @call` no longer prefix-match ordinary comments.
- `-- @each` on INSERT/UPDATE/DELETE or with `-- @proc` fails with a diagnostic, and `-- @each`
  expansion no longer rewrites matches inside string literals.
- Unterminated string literals stop tokenization with `JNT1002`, unterminated `/* comment` or
  `[bracket identifier]` fails the build, and the tokenizer caps input size.
- An unknown `--provider` prints a clean one-line error and exits 1.
- `JNT8005`/`JNT8008` diagnostics carry a file location.
- MSBuild knobs reach the generator in real consumer projects.
- Auto-CRUD `Upsert` synthesis no longer skips tables with an alternate key, synthesized
  queries surface `JNT8xxx` performance warnings, and `-- @each` parameters get
  `DbParameter.Size` set per element.
- Unrecognized dialect strings fail the build (`JNT7003`) instead of falling back.
- `JNT8004` composite-index coverage no longer false-positives on a covered prefix.
- CRUD parameter resolution no longer ignores explicit alias qualification.
- The shape guard runs once per query.

### Performance
- `UsageManifest` construction is O(n).
- Tokenizer allocations reduced.
