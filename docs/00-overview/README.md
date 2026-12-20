# JauntyQ

Write `.sql` files. Get typed C#, checked when you build.

JauntyQ is a compile-time SQL-to-C# generator for .NET. You write real SQL in `.sql` files,
versioned next to the code that uses them. At build time JauntyQ checks every query against a
schema snapshot you commit and emits typed C# methods: ordinal reads, no reflection, no runtime
SQL parsing. If a column is renamed or a table is dropped, the build breaks, not production.

The generated code carries everything, so it is Native AOT and trim compatible. It runs on SQL
Server, PostgreSQL, MySQL and MariaDB, and SQLite.

![A broken query fails the build, not production](../assets/build-not-prod.svg)

## Install

The packages are on NuGet.org. Add the generator and the runtime to your project, and the CLI
as a global tool:

```bash
dotnet add package Extrode.JauntyQ.Generator
dotnet add package Extrode.JauntyQ.Runtime
dotnet tool install --global Extrode.JauntyQ.Cli
```

The core is free: the generator, the runtime, auto-CRUD and every build-time check. A paid tier
adds team-safety checks; see [Pricing](pricing.md).

## Quickstart

**1. Pull a schema snapshot.** It is a JSON file you commit, recording tables, columns, types,
nullability, keys and indexes:

```bash
jauntyq schema pull \
  --provider sqlserver \
  --connection "Server=localhost;Database=MyDb;Trusted_Connection=true" \
  --output db/schema/jaunty.schema.json
```

**2. Point the generator at your files** in the `.csproj`:

```xml
<ItemGroup>
  <AdditionalFiles Include="db\**\*.sql" />
  <AdditionalFiles Include="db\schema\*.schema.json" />
</ItemGroup>
```

**3. Write a query and build.** A file at `db/tables/Products/GetByCategory.sql`:

```sql
select ProductId, ProductName, CategoryId, UnitPrice
from Products
where CategoryId = @CategoryId
```

becomes a typed method on the `Products` entity, with an async twin:

```csharp
var db = new JauntyDb(connection);
var beverages = db.Products.GetByCategory(1);
```

Every table in the snapshot also gets `GetAll`, `GetById`, `Insert`, `Update` and `Delete` with no
SQL written by you.

## Where to go next

| You want to | Read |
|---|---|
| Decide whether JauntyQ fits | [Why JauntyQ (and why not)](why-jauntyq.md) |
| Set it up properly | [Getting started](../01-getting-started/README.md) |
| Learn it in an hour, no database server needed | [Learn by doing](../02-learn/README.md) |
| Do a specific task | [Guides](../03-guides/README.md) |
| Look up the CLI, directives or a diagnostic | [Reference](../06-reference/README.md) |
| See the plans and the price of the paid tier | [Pricing](pricing.md) |
| See where it is headed | [Roadmap](../07-roadmap/roadmap.md) |

The source is at [github.com/extrode/jauntyq](https://github.com/extrode/jauntyq).
