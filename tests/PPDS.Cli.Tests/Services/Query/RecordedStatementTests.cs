using System.Reflection;
using System.Text.RegularExpressions;
using Moq;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Services.Query;
using PPDS.Dataverse.Query;
using Xunit;

namespace PPDS.Cli.Tests.Services.Query;

/// <summary>
/// The statements of the live SELECT audit of November 2026 (#1638). PPDS answered many of them wrongly while it ran
/// SQL itself; now each one is sent to Dataverse, or refused.
/// </summary>
[Trait("Category", "Unit")]
public class RecordedStatementTests
{
    private static readonly Lazy<IReadOnlyDictionary<string, string>> Statements = new(Load);

    /// <summary>
    /// The only recorded statements PPDS refuses itself: scripts (DECLARE, IF or two SELECTs), and two whose recorded
    /// text is not SQL. Refusing any other one is a defect.
    /// </summary>
    private static readonly Dictionary<string, string> Refused = Enumerable.Range(1, 14)
        .ToDictionary(n => $"X{n:00}", _ => ErrorCodes.Query.TdsIncompatible)
        .Concat(new Dictionary<string, string> { ["PG01"] = ErrorCodes.Query.ParseError, ["PG02"] = ErrorCodes.Query.ParseError })
        .ToDictionary();

    public static TheoryData<string> Ids => new(Statements.Value.Keys);

    [Fact]
    public void EveryRecordedStatement_IsRead() => Assert.Equal(436, Statements.Value.Count);

    [Theory]
    [MemberData(nameof(Ids))]
    public async Task ARecordedStatement_IsSentAsTyped_OrRefusedByName(string id)
    {
        var sql = Statements.Value[id];
        var sent = new List<string>();
        var tds = new Mock<ITdsQueryExecutor>(MockBehavior.Strict);
        tds.Setup(x => x.ExecuteSqlAsync(Moq.Capture.In(sent), It.IsAny<int?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(QueryResult.Empty("account"));

        var refusal = await Record.ExceptionAsync(() => new SqlQueryService(tds.Object)
            .ExecuteAsync(new SqlQueryRequest { Sql = sql, TopOverride = int.MaxValue }));

        if (!Refused.TryGetValue(id, out var code))
        {
            Assert.Null(refusal);
            Assert.Equal([sql], sent);
            Assert.Matches(@"\A(?:\s|\(|--[^\n]*\n|/\*.*?\*/)*(?i:SELECT|WITH)\b", sql);
        }
        else
        {
            Assert.Empty(sent);
            Assert.Equal(code, Assert.IsType<PpdsException>(refusal).ErrorCode);
        }
    }

    private static IReadOnlyDictionary<string, string> Load()
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("AuditRecords.select-fidelity-audit-2026-11.txt")
            ?? throw new InvalidOperationException("The recorded statements are missing from the test assembly.");
        using var reader = new StreamReader(stream);
        var statements = new Dictionary<string, string>(StringComparer.Ordinal);
        while (reader.ReadLine() is { } line)
        {
            if (!line.StartsWith("| ", StringComparison.Ordinal))
            {
                continue;
            }

            var cells = line[2..^2].Split(" | ");
            var sql = Regex.Match(cells[2], @"\A`(?<sql>.*)`").Groups["sql"].Value;
            // The report prints a leading comment and its statement on one line; a line break stood between them.
            statements.Add(cells[0], Regex.Replace(sql, @"^(-- ppds:\w+(?: \S+)?) (?=SELECT|WITH|DECLARE)", "$1\n"));
        }

        return statements;
    }
}
