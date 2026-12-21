# PPDS.Query

Production-grade SQL query engine for Dataverse with FetchXML transpilation.

## Installation

```bash
dotnet add package PPDS.Query
```

## Migrating from the 1.x ADO.NET provider

The 2.0 release removes the entire `PPDS.Query.Provider` namespace. This breaks source and binary compatibility. Rebuild every dependent application and plugin after migration. Tools that require a `DbConnection` have no drop-in PPDS replacement. Keep those consumers on a compatible 1.x dependency set until you can migrate them.

- Remove `PpdsDbProviderFactory` registrations and connection strings built with `PpdsConnectionStringBuilder`. Replace `PpdsDbConnection` and `PpdsDbCommand` calls for interactive SQL reads with the CLI examples below. The CLI is installed separately.
- For C# FetchXML reads, use `IQueryExecutor.ExecuteFetchXmlAsync` from `PPDS.Dataverse`. Map result records explicitly in place of `PpdsDataReader` and verify paging, null handling and type conversions. Replace `PpdsDbParameter` and `PpdsDbParameterCollection` with structured query construction. Never interpolate untrusted values into SQL or XML.
- For writes, review permissions, confirmation and progress handling before switching APIs. The provider events using `DmlConfirmationEventArgs` and `ProgressEventArgs` are gone. Direct execution through the query planner does not replace those checks.

While migrating, lock the **tested combination** of 1.x packages, including transitive dependencies. PPDS.Query 1.0.2 accepts PPDS.Dataverse 1.3.2 or later without an upper bound. A successful restore with a newer major does not establish runtime compatibility. Keeping 1.x also retains existing provider limitations.

For example, inject a configured `IQueryExecutor` and build a filter with `XElement` so the supplied name is escaped. This reads each page and maps absent or null values explicitly.

```csharp
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Xml.Linq;
using PPDS.Dataverse.Query;

public static class AccountReads
{
    public static async IAsyncEnumerable<string?> FindNamesAsync(
        IQueryExecutor executor, string name,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var fetch = XElement.Parse("""
            <fetch>
              <entity name="account">
                <attribute name="name" />
                <order attribute="accountid" />
                <filter><condition attribute="name" operator="eq" /></filter>
              </entity>
            </fetch>
            """);
        fetch.Element("entity")!.Element("filter")!.Element("condition")!
            .SetAttributeValue("value", name);

        string? cookie = null;
        for (int page = 1; ; page++)
        {
            var result = await executor.ExecuteFetchXmlAsync(
                fetch.ToString(), pageNumber: page, pagingCookie: cookie,
                cancellationToken: cancellationToken);
            foreach (var row in result.Records)
                yield return row.TryGetValue("name", out var cell) ? (string?)cell.Value : null;

            if (!result.MoreRecords) yield break;
            cookie = result.PagingCookie;
        }
    }
}
```

## Quick Start - CLI

```bash
# Simple query
ppds query sql "SELECT name, revenue FROM account WHERE statecode = 0 ORDER BY revenue DESC"

# Join across entities
ppds query sql "SELECT a.name, c.fullname FROM account a JOIN contact c ON c.parentcustomerid = a.accountid"

# Aggregate query
ppds query sql "SELECT ownerid, COUNT(*) as total FROM account GROUP BY ownerid HAVING COUNT(*) > 10"

# Output as CSV
ppds query sql "SELECT name, emailaddress1 FROM contact" -f csv

# View the execution plan
ppds query explain "SELECT name FROM account WHERE revenue > 1000000"
```

## Features

### SQL Language Support

Full T-SQL syntax parsed via Microsoft.SqlServer.TransactSql.ScriptDom:

- **SELECT** with columns, aliases, TOP, DISTINCT, computed expressions
- **WHERE** with all comparison operators, LIKE, IN, BETWEEN, IS NULL, IS NOT DISTINCT FROM
- **JOIN** — INNER, LEFT, RIGHT, FULL OUTER, CROSS, OUTER APPLY
- **GROUP BY** with aggregates: COUNT, SUM, AVG, MIN, MAX, STDEV, STDEVP, VAR, VARP
- **HAVING** clause with aggregate predicates
- **ORDER BY** with ASC/DESC
- **UNION / UNION ALL**
- **Subqueries** — IN, NOT IN, EXISTS, NOT EXISTS, derived tables, scalar subqueries
- **Window functions** — ROW_NUMBER, RANK, DENSE_RANK, CUME_DIST, PERCENT_RANK
- **CTEs** — Common Table Expressions including recursive CTEs
- **CASE/WHEN/THEN/ELSE** and **IIF** expressions
- **Built-in functions** — ISNULL, COALESCE, NULLIF, CAST, string functions, date functions (DATEADD, DATEDIFF, DATEPART, YEAR, MONTH, DAY, GETDATE, GETUTCDATE, TIMEFROMPARTS)
- **JSON** — OPENJSON table-valued function, JSON_MODIFY with array paths
- **Scripting** — DECLARE/SET variables, IF/ELSE, WHILE/BREAK/CONTINUE, SELECT INTO #temp

### Execution Engine

The query engine uses a Volcano iterator model for streaming results:

```
SQL Text
  -> ScriptDom Parser -> SQL AST
  -> Query Planner -> Execution Plan
  -> FetchXML Transpiler -> FetchXML (pushed down to Dataverse)
  -> Volcano Iterators -> Streaming rows
```

- **FetchXML pushdown** — Filters, joins, and aggregates are pushed to Dataverse when possible
- **Client-side fallback** — Hash, merge, and nested-loop joins for queries that exceed FetchXML capabilities
- **Prefetch buffering** — Page-ahead scan node for improved streaming throughput
- **TDS Endpoint routing** — Automatically routes compatible queries to the SQL endpoint
- **Parallel partitioned aggregates** — Accurate COUNT(*) beyond the Dataverse 50K limit via date-range partitioning
- **Adaptive retry** — Binary date-range splitting when partitions exceed limits
- **EXPLAIN** — Inspect query execution plans with pool and parallelism metadata

### Cross-Environment Queries

Query across Dataverse environments using bracket syntax:

```sql
-- Compare account counts across environments
SELECT 'Dev' as env, COUNT(*) as total FROM [dev-org].[account]
UNION ALL
SELECT 'Prod' as env, COUNT(*) as total FROM [prod-org].[account]
```

- **Bracket syntax** — `[environment].[entity]` for cross-environment references
- **Smart label detection** — Resolves 2-part names against configured environment labels
- **Remote execution** — RemoteScanNode executes FetchXML on remote environments

### DML Support

Data modification with safety guards:

```sql
-- Insert with values
INSERT INTO account (name, revenue) VALUES ('Contoso', 1000000)

-- Insert from query
INSERT INTO account (name, revenue)
SELECT name, revenue FROM #staged_accounts

-- Update with filter
UPDATE contact SET jobtitle = 'Senior Developer' WHERE jobtitle = 'Developer'

-- Delete with filter
DELETE FROM account WHERE statecode = 1 AND modifiedon < '2024-01-01'
```

### Safety Features

All DML operations are protected by configurable safety guards:

- **Environment protection levels** — Prevent accidental writes to production environments
- **Row caps** — Configurable maximum rows affected per DML statement
- **Structured error codes** — QueryExecutionException with error codes for programmatic handling
- **@@ERROR / ERROR_MESSAGE()** — Error state tracking within script sessions

## Target Frameworks

- `net8.0`
- `net9.0`
- `net10.0`

## License

MIT License
