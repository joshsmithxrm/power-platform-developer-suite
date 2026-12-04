using System.Text.Json;
using Moq;
using PPDS.Cli.Commands;
using PPDS.Cli.Commands.Data;
using PPDS.Cli.Infrastructure;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Infrastructure.Output;
using PPDS.Cli.Tests.TestHelpers;
using PPDS.Migration.UserMapping;
using Xunit;

namespace PPDS.Cli.Tests.Commands.Data;

/// <summary>
/// <c>data users</c> with disabled source users (#2035): they are counted and listed by name with what became of them,
/// and the summary says how many source users have no mapping and that their records go to the importing user.
/// </summary>
[Trait("Category", "Unit")]
[Collection(nameof(ConsoleCaptureCollection))]
public class UsersCommandDisabledUsersTests
{
    private static readonly UserInfo DisabledMapped = new()
    {
        SystemUserId = Guid.NewGuid(), FullName = "Ann Former", DomainName = "ann@contoso.com", IsDisabled = true
    };

    private static readonly UserInfo DisabledMappedTarget = new()
    {
        SystemUserId = Guid.NewGuid(), FullName = "Ann Former", DomainName = "ann@contoso.com"
    };

    private static readonly UserInfo DisabledUnmapped = new()
    {
        SystemUserId = Guid.NewGuid(), FullName = "Bob Former", DomainName = "bob@contoso.com", IsDisabled = true
    };

    private static readonly UserInfo DisabledAmbiguous = new()
    {
        SystemUserId = Guid.NewGuid(), FullName = "Cy Former", DomainName = "cy@contoso.com", IsDisabled = true
    };

    private static readonly UserInfo EnabledUnmapped = new()
    {
        SystemUserId = Guid.NewGuid(), FullName = "Dee Current", DomainName = "dee@contoso.com"
    };

    private static UserMappingResult Result() => new()
    {
        SourceUserCount = 4,
        TargetUserCount = 3,
        Mappings = [new UserMappingMatch { Source = DisabledMapped, Target = DisabledMappedTarget, MatchedBy = "DomainName" }],
        UnmappedUsers = [DisabledUnmapped, EnabledUnmapped],
        AmbiguousUsers =
        [
            new UserMappingAmbiguity
            {
                Source = DisabledAmbiguous, MatchedBy = "DomainName",
                Candidates =
                [
                    new UserInfo { SystemUserId = Guid.NewGuid(), FullName = "Cy Former", DomainName = "cy@contoso.com" },
                    new UserInfo { SystemUserId = Guid.NewGuid(), FullName = "Cy Former", DomainName = "cy@contoso.com" }
                ]
            }
        ],
        DisabledSourceUsers = [DisabledMapped, DisabledUnmapped, DisabledAmbiguous],
        MatchedByDomain = 1
    };

    private static async Task<(int Exit, string Stdout, string Stderr)> Run(
        UserMappingResult result, OutputFormat format, bool analyzeOnly = false)
    {
        var generator = new Mock<IUserMappingGenerator>();
        var previousOut = Console.Out;
        var previousError = Console.Error;
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        try
        {
            Console.SetOut(stdout);
            Console.SetError(stderr);
            var exit = await UsersCommand.ReportResultAsync(
                generator.Object, result, analyzeOnly, "/out/users.xml", format,
                ServiceFactory.CreateOutputWriter(format), CancellationToken.None);
            return (exit, stdout.ToString(), stderr.ToString());
        }
        finally
        {
            Console.SetOut(previousOut);
            Console.SetError(previousError);
        }
    }

    [Fact]
    public async Task Text_CountsAndListsDisabledSourceUsers_AndSaysWhereUnmappedRecordsGo()
    {
        var (_, stdout, stderr) = await Run(Result(), OutputFormat.Text);

        Assert.Equal("", stdout);
        Assert.Contains("Source users: 4 (3 disabled)", stderr);
        Assert.Contains("Target users: 3 (enabled only)", stderr);
        Assert.Contains("Ann Former (ann@contoso.com): mapped to Ann Former (ann@contoso.com)", stderr);
        Assert.Contains("Bob Former (bob@contoso.com): not mapped (no enabled target user matches)", stderr);
        Assert.Contains("Cy Former (cy@contoso.com): not mapped (matches more than one target user)", stderr);
        Assert.Contains("Bob Former (bob@contoso.com) [disabled in source]", stderr);
        Assert.Contains("Dee Current (dee@contoso.com)\n", stderr.Replace("\r\n", "\n"));
        Assert.Contains("3 source user(s) have no mapping (2 unmapped, 1 ambiguous).", stderr);
        Assert.Contains("assigns their", stderr);
        Assert.Contains("to the user who runs the import.", stderr);
        Assert.DoesNotContain(DisabledUnmapped.SystemUserId.ToString(), stderr);
    }

    [Fact]
    public async Task Text_SplitsEachCountByDisabledSourceUsers()
    {
        var (_, _, stderr) = await Run(Result(), OutputFormat.Text, analyzeOnly: true);
        var lines = stderr.Replace("\r\n", "\n").Split('\n').Select(l => l.Trim()).ToList();

        var matched = lines.IndexOf("Matched: 1");
        Assert.True(matched >= 0, stderr);
        Assert.Equal("Disabled in source: 1", lines[matched + 3]);
        var unmapped = lines.IndexOf("Unmapped: 2");
        Assert.Equal("Disabled in source: 1", lines[unmapped + 1]);
        var ambiguous = lines.IndexOf("Ambiguous (not mapped): 1");
        Assert.Equal("Disabled in source: 1", lines[ambiguous + 1]);
    }

    [Fact]
    public async Task Json_CountsDisabledSourceUsersAndNotMapped_AndListsEachWithItsStatus()
    {
        var (exit, stdout, _) = await Run(Result(), OutputFormat.Json);

        Assert.Equal(ExitCodes.PartialSuccess, exit);
        var root = JsonDocument.Parse(stdout).RootElement;
        Assert.Equal(4, root.GetProperty("sourceUserCount").GetInt32());
        Assert.Equal(3, root.GetProperty("disabledSourceUserCount").GetInt32());
        Assert.Equal(3, root.GetProperty("notMappedCount").GetInt32());

        var disabled = root.GetProperty("disabledSourceUsers").EnumerateArray().ToList();
        Assert.Equal(new[] { "Ann Former", "Bob Former", "Cy Former" }, disabled.Select(d => d.GetProperty("name").GetString()));
        Assert.Equal(new[] { "mapped", "unmapped", "ambiguous" }, disabled.Select(d => d.GetProperty("status").GetString()));
        Assert.Equal(DisabledMappedTarget.SystemUserId, disabled[0].GetProperty("targetId").GetGuid());
        Assert.Equal(JsonValueKind.Null, disabled[1].GetProperty("targetId").ValueKind);

        var unmapped = root.GetProperty("unmappedUsers").EnumerateArray().ToList();
        Assert.Equal(new[] { true, false }, unmapped.Select(u => u.GetProperty("isDisabled").GetBoolean()));
    }

    [Fact]
    public async Task NoUnmappedUsers_SaysNothingAboutTheImportingUser()
    {
        var result = new UserMappingResult
        {
            SourceUserCount = 1,
            TargetUserCount = 1,
            Mappings = [new UserMappingMatch { Source = DisabledMapped, Target = DisabledMappedTarget, MatchedBy = "DomainName" }],
            DisabledSourceUsers = [DisabledMapped],
            MatchedByDomain = 1
        };

        var (exit, _, stderr) = await Run(result, OutputFormat.Text);
        var (_, jsonOut, _) = await Run(result, OutputFormat.Json);

        Assert.Equal(ExitCodes.Success, exit);
        Assert.Contains("Source users: 1 (1 disabled)", stderr);
        Assert.DoesNotContain("have no mapping", stderr);
        Assert.DoesNotContain("who runs the import", stderr);
        Assert.Equal(0, JsonDocument.Parse(jsonOut).RootElement.GetProperty("notMappedCount").GetInt32());
    }
}
