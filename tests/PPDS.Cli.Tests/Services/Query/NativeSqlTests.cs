using Moq;
using PPDS.Auth.Credentials;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Services.Query;
using PPDS.Cli.Services.Query.Parsing;
using PPDS.Dataverse.Query;
using PPDS.Dataverse.Query.Execution;
using Xunit;

namespace PPDS.Cli.Tests.Services.Query;

/// <summary>
/// One SELECT, sent to the Dataverse SQL (TDS) endpoint as typed, with the result as returned.
/// The endpoint is a mock here; what it accepts and returns is recorded on #1799.
/// </summary>
[Trait("Category", "Unit")]
public class NativeSqlTests
{
    private readonly Mock<ITdsQueryExecutor> _tds = new(MockBehavior.Strict);

    private SqlQueryService CreateService() => new(_tds.Object);

    private static SqlQueryRequest Request(string sql) => new() { Sql = sql };

    private static QueryResult Result(int rows = 1, bool more = false) => new()
    {
        EntityLogicalName = "account",
        Columns = [new QueryColumn { LogicalName = "donotemail", DataType = QueryColumnType.Boolean }],
        Records = Enumerable.Range(0, rows)
            .Select(_ => (IReadOnlyDictionary<string, QueryValue>)new Dictionary<string, QueryValue>
            {
                ["donotemail"] = QueryValue.WithFormatting(true, "Yes")
            })
            .ToList(),
        Count = rows,
        MoreRecords = more
    };

    private void Returns(QueryResult result) => _tds
        .Setup(x => x.ExecuteSqlAsync(It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<CancellationToken>()))
        .ReturnsAsync(result);

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task ALimitBelowOne_IsRefused_AndNothingIsSent(int top)
    {
        var ex = await Assert.ThrowsAsync<PpdsException>(() => CreateService()
            .ExecuteAsync(new SqlQueryRequest { Sql = "SELECT name FROM account", TopOverride = top }));

        Assert.Equal(ErrorCodes.Validation.InvalidValue, ex.ErrorCode);
        _tds.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData("SELECT name FROM account WHERE NOT (name = 'x' OR telephone1 LIKE '5%')")]
    [InlineData("SELECT a.name, c.name FROM account a FULL JOIN contact c ON c.parentcustomerid = a.accountid")]
    [InlineData("SELECT * FROM activityparty")]
    [InlineData("WITH a AS (SELECT name FROM account) SELECT name FROM a")]
    [InlineData("/* note */ SELECT 'UPDATE; DELETE' AS words;")]
    public async Task ASelect_IsSentAsTyped(string sql)
    {
        Returns(Result());

        var result = await CreateService().ExecuteAsync(Request(sql) with { TopOverride = int.MaxValue });

        _tds.Verify(x => x.ExecuteSqlAsync(sql, int.MaxValue, It.IsAny<CancellationToken>()), Times.Once);
        Assert.Equal(sql, result.OriginalSql);
    }

    [Fact]
    public async Task TheResult_HasOnlyTheColumnsDataverseReturned()
    {
        Returns(Result());

        var result = await CreateService().ExecuteAsync(Request("SELECT donotemail FROM account"));

        Assert.Equal(["donotemail"], result.Result.Columns.Select(c => c.LogicalName));
        Assert.Equal(["donotemail"], result.Result.Records[0].Keys);
    }

    [Theory]
    [InlineData("UPDATE account SET name = 'x'", "UPDATE")]
    [InlineData("DELETE FROM account", "DELETE")]
    [InlineData("INSERT INTO account (name) VALUES ('x')", "INSERT")]
    [InlineData("MERGE account AS t USING contact AS s ON 1 = 0 WHEN NOT MATCHED THEN INSERT (name) VALUES ('x');", "MERGE")]
    [InlineData("WITH a AS (SELECT name FROM account) DELETE FROM a", "read-only")]
    [InlineData("SELECT name FROM account; DELETE FROM account", "DELETE")]
    [InlineData("SELECT name FROM account\nGO\nDELETE FROM account", "DELETE")]
    [InlineData("-- a comment first\nDELETE FROM account", "DELETE")]
    [InlineData("EXEC sp_who", "EXEC")]
    [InlineData("DECLARE @x int = 5; SELECT @x", "DECLARE")]
    [InlineData("SELECT name INTO #t FROM account", "SELECT INTO")]
    [InlineData("SELECT 1; SELECT 2", "contains 2")]
    public async Task AnythingButOneSelect_IsRefusedAndNeverSent(string sql, string named)
    {
        var ex = await Assert.ThrowsAsync<PpdsException>(() => CreateService().ExecuteAsync(Request(sql)));

        Assert.Equal(ErrorCodes.Query.TdsIncompatible, ex.ErrorCode);
        Assert.Contains(named, ex.UserMessage);
        Assert.Contains("Nothing was run", ex.UserMessage);
        _tds.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData("SELECT name FROM account", "SELECT TOP 101  name FROM account", 100)]
    [InlineData("SELECT DISTINCT name FROM account ORDER BY name", "SELECT DISTINCT TOP 101  name FROM account ORDER BY name", 100)]
    [InlineData("select /* all */ all name from account", "select /* all */ all TOP 101  name from account", 100)]
    [InlineData("SELECT x.name FROM (SELECT TOP 5 name FROM account) x", "SELECT TOP 101  x.name FROM (SELECT TOP 5 name FROM account) x", 100)]
    [InlineData("WITH a AS (SELECT name FROM account) SELECT name FROM a", "WITH a AS (SELECT name FROM account) SELECT TOP 101  name FROM a", 100)]
    [InlineData("SELECT name FROM account ORDER BY name OFFSET 5 ROWS", "SELECT name FROM account ORDER BY name OFFSET 5 ROWS FETCH NEXT 101 ROWS ONLY", 100)]
    [InlineData("SELECT TOP 5 name FROM account UNION ALL SELECT fullname FROM contact;", "SELECT TOP 5 name FROM account UNION ALL SELECT fullname FROM contact ORDER BY 1 OFFSET 0 ROWS FETCH NEXT 101 ROWS ONLY;", 100)]
    [InlineData("SELECT name FROM account EXCEPT SELECT fullname FROM contact ORDER BY name DESC -- end", "SELECT name FROM account EXCEPT SELECT fullname FROM contact ORDER BY name DESC OFFSET 0 ROWS FETCH NEXT 101 ROWS ONLY -- end", 100)]
    [InlineData("(SELECT name FROM account) ORDER BY name", "(SELECT name FROM account) ORDER BY name OFFSET 0 ROWS FETCH NEXT 101 ROWS ONLY", 100)]
    public async Task ARowLimit_IsAppliedByTheServer(string sql, string sent, int limit)
    {
        Returns(Result());

        var result = await CreateService().ExecuteAsync(Request(sql) with { TopOverride = 100, TopIsDefault = true });

        // One row more than the limit, which is how a cut result is told from a complete one.
        _tds.Verify(x => x.ExecuteSqlAsync(sent, limit, It.IsAny<CancellationToken>()), Times.Once);
        Assert.Equal(sql, result.OriginalSql);
    }

    [Theory]
    [InlineData("SELECT TOP 500 name FROM account")]
    [InlineData("(SELECT TOP 500 name FROM account)")]
    [InlineData("SELECT name FROM account ORDER BY name OFFSET 5 ROWS FETCH NEXT 500 ROWS ONLY")]
    public async Task ADefaultLimit_GivesWayToTheStatementsOwn(string sql)
    {
        Returns(Result());

        await CreateService().ExecuteAsync(Request(sql) with { TopOverride = 100, TopIsDefault = true });

        _tds.Verify(x => x.ExecuteSqlAsync(sql, null, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData("SELECT name FROM account \uFFFF DELETE FROM account")]
    [InlineData("SELECT name FROM account\uFFFF")]
    [InlineData("SELECT name FROM account -- note \uFFFF\nDELETE FROM account")]
    public async Task TextTheParserDidNotRead_IsRefused(string sql)
    {
        var ex = await Assert.ThrowsAsync<PpdsException>(() => CreateService().ExecuteAsync(Request(sql)));

        Assert.Equal(ErrorCodes.Query.ParseError, ex.ErrorCode);
        Assert.Contains("cannot be read past the character U+FFFF", ex.UserMessage);
        _tds.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData("SELECT\r\n\tname,\u00A0'\u00E9\u4E2D\U0001F600' AS [a \"b\"], N'it''s'\r\nFROM account -- caf\u00E9\r\n/* \u2028 */;\r\n")]
    [InlineData("SELECT \"name\", 0x1F, 1.5e3, $5 FROM dbo.account AS a WHERE a.name <> '' /* one /* two */ */")]
    public async Task OrdinaryText_IsReadToTheEnd(string sql)
    {
        Returns(Result());

        await CreateService().ExecuteAsync(Request(sql) with { TopOverride = int.MaxValue });

        _tds.Verify(x => x.ExecuteSqlAsync(sql, int.MaxValue, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(false, 2)]
    [InlineData(true, null)]
    public async Task TheTotalCount_IsGivenOnlyWhenEveryRowWasRead(bool more, int? expected)
    {
        Returns(Result(rows: 2, more: more));

        var result = await CreateService().ExecuteAsync(Request("SELECT donotemail FROM account") with { IncludeCount = true });

        Assert.Equal(expected, result.Result.TotalCount);
        Assert.Equal(more, result.Result.MoreRecords);
    }

    [Fact]
    public async Task AQueryDataverseRefuses_IsNotReportedAsAConnectionFailure()
    {
        _tds.Setup(x => x.ExecuteSqlAsync(It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new QueryExecutionException(QueryErrorCode.ExecutionFailed, "Invalid column name 'x'."));

        var ex = await Assert.ThrowsAsync<PpdsException>(() => CreateService().ExecuteAsync(Request("SELECT x FROM account")));

        Assert.Equal(ErrorCodes.Query.ExecutionFailed, ex.ErrorCode);
        Assert.Contains("Invalid column name 'x'.", ex.UserMessage);
    }

    [Fact]
    public async Task ASignInFailure_IsNotReportedAsAConnectionFailure()
    {
        _tds.Setup(x => x.ExecuteSqlAsync(It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new AuthenticationException("sign in again"));

        await Assert.ThrowsAsync<AuthenticationException>(() => CreateService().ExecuteAsync(Request("SELECT name FROM account")));
    }

    [Fact]
    public async Task ASyntaxError_IsAParseError()
    {
        var ex = await Assert.ThrowsAsync<PpdsException>(() => CreateService().ExecuteAsync(Request("SELECT FROM WHERE")));

        Assert.Equal(ErrorCodes.Query.ParseError, ex.ErrorCode);
    }

    [Theory]
    [InlineData("(", 5_000)]
    [InlineData("(SELECT ", 5_000)]
    [InlineData("/*", 90_000)]
    [InlineData("CASE WHEN 1=1 THEN ", 9_000)]
    public async Task DeeplyNestedText_IsRefusedAndDoesNotEndTheProcess(string piece, int times)
    {
        var sql = "SELECT " + string.Concat(Enumerable.Repeat(piece, times));

        var ex = await Assert.ThrowsAsync<PpdsException>(() => CreateService().ExecuteAsync(Request(sql)));

        Assert.Equal(ErrorCodes.Query.ParseError, ex.ErrorCode);
    }

    [Fact]
    public async Task TextOverTheLimit_IsRefusedBeforeItIsParsed()
    {
        var sql = "SELECT 1 " + new string(' ', SqlTextThread.MaxLength);

        var ex = await Assert.ThrowsAsync<PpdsException>(() => CreateService().ExecuteAsync(Request(sql)));

        Assert.Equal(ErrorCodes.Query.TdsIncompatible, ex.ErrorCode);
        Assert.Contains("too long", ex.UserMessage);
    }

    [Theory]
    [InlineData("SELECT * FROM OPENQUERY(other, 'DELETE FROM t')", "OPENQUERY")]
    [InlineData("SELECT * FROM OPENROWSET('SQLNCLI', 'Server=x;', 'SELECT 1') AS a", "OPENROWSET")]
    [InlineData("SELECT * FROM opendatasource('SQLNCLI', 'Data Source=x').db.dbo.t", "OPENDATASOURCE")]
    [InlineData("SELECT next /* x */ value\nfor dbo.numbers", "NEXT VALUE FOR")]
    public async Task ASelectThatCanDoMoreThanRead_IsRefused(string sql, string named)
    {
        var ex = await Assert.ThrowsAsync<PpdsException>(() => CreateService().ExecuteAsync(Request(sql)));

        Assert.Equal(ErrorCodes.Query.TdsIncompatible, ex.ErrorCode);
        Assert.Contains(named, ex.UserMessage);
        _tds.VerifyNoOtherCalls();
    }


    [Theory]
    [InlineData("SELECT TOP 500 name FROM account", "SELECT TOP 6 name FROM account")]
    [InlineData("SELECT TOP (500) name FROM account", "SELECT TOP (6) name FROM account")]
    [InlineData("SELECT TOP 99999999999999999999 name FROM account", "SELECT TOP 6 name FROM account")]
    [InlineData("(SELECT TOP 500 name FROM account)", "(SELECT TOP 6 name FROM account)")]
    [InlineData("SELECT name FROM account ORDER BY name OFFSET 5 ROWS FETCH NEXT 500 ROWS ONLY", "SELECT name FROM account ORDER BY name OFFSET 5 ROWS FETCH NEXT 6 ROWS ONLY")]
    [InlineData("SELECT TOP 6 name FROM account", "SELECT TOP 6 name FROM account")]
    [InlineData("SELECT TOP 3 name FROM account", "SELECT TOP 3 name FROM account")]
    [InlineData("SELECT TOP 50 PERCENT name FROM account", "SELECT TOP 50 PERCENT name FROM account")]
    [InlineData("SELECT TOP 500 WITH TIES name FROM account ORDER BY name", "SELECT TOP 500 WITH TIES name FROM account ORDER BY name")]
    [InlineData("(SELECT TOP 500 name FROM account) ORDER BY name", "(SELECT TOP 500 name FROM account) ORDER BY name")]
    public async Task ALimitTheUserAskedFor_LowersTheStatementsOwn(string sql, string sent)
    {
        Returns(Result());

        await CreateService().ExecuteAsync(Request(sql) with { TopOverride = 5 });

        _tds.Verify(x => x.ExecuteSqlAsync(sent, 5, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task WithNoLimitAnywhere_TheDefaultApplies()
    {
        Returns(Result());

        await CreateService().ExecuteAsync(Request("SELECT name FROM account"));

        _tds.Verify(x => x.ExecuteSqlAsync("SELECT TOP 5001  name FROM account", 5_000, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ACancelledQuery_IsReportedAsCancelled()
    {
        _tds.Setup(x => x.ExecuteSqlAsync(It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<CancellationToken>()))
            .Returns((string _, int? _, CancellationToken token) => Task.Delay(Timeout.Infinite, token)
                .ContinueWith<QueryResult>(_ => throw new OperationCanceledException(token), TaskScheduler.Default));
        using var cancel = new CancellationTokenSource();

        var running = CreateService().ExecuteAsync(Request("SELECT name FROM account"), cancel.Token);
        await cancel.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
    }
}
