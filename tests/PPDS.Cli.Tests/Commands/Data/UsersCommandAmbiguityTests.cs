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
/// <c>data users</c> with a source user that matches more than one enabled target user (#2019): the user is left
/// unmapped, reported by name with the candidates, counted apart from mapped and unmapped, the mapping file is still
/// written for the users that matched once, and the command exits 1 with <c>Operation.Duplicate</c>.
/// </summary>
[Trait("Category", "Unit")]
[Collection(nameof(ConsoleCaptureCollection))]
public class UsersCommandAmbiguityTests
{
    private static readonly UserInfo Source = new()
    {
        SystemUserId = Guid.NewGuid(), FullName = "Jane Doe", DomainName = "jdoe@contoso.com"
    };

    private static readonly UserInfo CandidateSales = new()
    {
        SystemUserId = Guid.NewGuid(), FullName = "Jane Doe", DomainName = "jdoe@contoso.com",
        BusinessUnitId = Guid.NewGuid(), BusinessUnitName = "Sales"
    };

    private static readonly UserInfo CandidateService = new()
    {
        SystemUserId = Guid.NewGuid(), FullName = "Jane Doe", DomainName = "jdoe@contoso.com",
        BusinessUnitId = Guid.NewGuid(), BusinessUnitName = "Service"
    };

    private static readonly UserMappingMatch ExactMatch = new()
    {
        Source = new UserInfo { SystemUserId = Guid.NewGuid(), FullName = "Al Smith", DomainName = "asmith@contoso.com" },
        Target = new UserInfo { SystemUserId = Guid.NewGuid(), FullName = "Al Smith", DomainName = "asmith@contoso.com" },
        MatchedBy = "DomainName"
    };

    private static UserMappingResult AmbiguousResult() => new()
    {
        SourceUserCount = 3,
        TargetUserCount = 3,
        Mappings = [ExactMatch],
        UnmappedUsers = [new UserInfo { SystemUserId = Guid.NewGuid(), FullName = "Nobody", DomainName = "nobody@contoso.com" }],
        AmbiguousUsers =
        [
            new UserMappingAmbiguity { Source = Source, MatchedBy = "DomainName", Candidates = [CandidateSales, CandidateService] }
        ],
        MatchedByDomain = 1
    };

    private static async Task<(int Exit, string Stdout, string Stderr)> Run(
        Mock<IUserMappingGenerator> generator, UserMappingResult result, OutputFormat format, bool analyzeOnly = false)
    {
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
    public async Task Text_ReportsTheAmbiguousUserWithItsCandidates_WritesTheFile_AndExits1()
    {
        var generator = new Mock<IUserMappingGenerator>();
        var result = AmbiguousResult();

        var (exit, stdout, stderr) = await Run(generator, result, OutputFormat.Text);

        Assert.Equal(ExitCodes.PartialSuccess, exit);
        Assert.Equal("", stdout);
        generator.Verify(g => g.WriteAsync(result, "/out/users.xml", It.IsAny<CancellationToken>()), Times.Once);
        Assert.Contains("Unmapped: 1", stderr);
        Assert.Contains("Ambiguous (not mapped): 1", stderr);
        Assert.Contains("Jane Doe (jdoe@contoso.com) matches 2 target users by domain name:", stderr);
        Assert.Contains("- Jane Doe (jdoe@contoso.com, business unit: Sales)", stderr);
        Assert.Contains("- Jane Doe (jdoe@contoso.com, business unit: Service)", stderr);
        Assert.Contains("Error: 1 source user(s) match more than one enabled target user and were left unmapped: Jane Doe (jdoe@contoso.com).", stderr);
        Assert.Contains("If you import with this mapping file as it is, their records are assigned to the user who runs the import.", stderr);
        Assert.Contains("Usage, once the ambiguous users are mapped in the file", stderr);
        Assert.DoesNotContain("  Usage:", stderr);
        Assert.DoesNotContain("Success:", stderr);
        Assert.DoesNotContain(CandidateSales.SystemUserId.ToString(), stderr);
        Assert.DoesNotContain(CandidateService.SystemUserId.ToString(), stderr);
    }

    [Fact]
    public async Task Json_CountsAmbiguousUsersApart_ListsCandidatesWithIds_AndExits1()
    {
        var generator = new Mock<IUserMappingGenerator>();
        var result = AmbiguousResult();

        var (exit, stdout, _) = await Run(generator, result, OutputFormat.Json);

        Assert.Equal(ExitCodes.PartialSuccess, exit);
        generator.Verify(g => g.WriteAsync(result, "/out/users.xml", It.IsAny<CancellationToken>()), Times.Once);
        var root = JsonDocument.Parse(stdout).RootElement;
        Assert.Equal(1, root.GetProperty("data").GetProperty("matchedCount").GetInt32());
        Assert.Equal(1, root.GetProperty("data").GetProperty("unmappedCount").GetInt32());
        Assert.Equal(1, root.GetProperty("data").GetProperty("ambiguousCount").GetInt32());
        var ambiguous = Assert.Single(root.GetProperty("data").GetProperty("ambiguousUsers").EnumerateArray());
        Assert.Equal(Source.SystemUserId, ambiguous.GetProperty("id").GetGuid());
        Assert.Equal("DomainName", ambiguous.GetProperty("matchedBy").GetString());
        var candidates = ambiguous.GetProperty("candidates").EnumerateArray().ToList();
        Assert.Equal(new[] { CandidateSales.SystemUserId, CandidateService.SystemUserId }, candidates.Select(c => c.GetProperty("id").GetGuid()));
        Assert.Equal(new[] { "Sales", "Service" }, candidates.Select(c => c.GetProperty("businessUnit").GetString()));
        Assert.Equal(ErrorCodes.Operation.Duplicate, root.GetProperty("error").GetProperty("code").GetString());
        Assert.DoesNotContain(
            Source.SystemUserId.ToString(), root.GetProperty("error").GetProperty("message").GetString());
    }

    [Fact]
    public async Task Analyze_WithAmbiguousUsers_WritesNoFile_AndExits1()
    {
        var generator = new Mock<IUserMappingGenerator>();

        var (exit, _, stderr) = await Run(generator, AmbiguousResult(), OutputFormat.Text, analyzeOnly: true);

        Assert.Equal(ExitCodes.PartialSuccess, exit);
        generator.Verify(g => g.WriteAsync(It.IsAny<UserMappingResult>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        Assert.Contains("Ambiguous (not mapped): 1", stderr);
    }

    [Fact]
    public async Task NoAmbiguousUsers_ExitsSuccess_WithNoError()
    {
        var generator = new Mock<IUserMappingGenerator>();
        var result = new UserMappingResult { SourceUserCount = 1, TargetUserCount = 1, Mappings = [ExactMatch], MatchedByDomain = 1 };

        var (exit, _, stderr) = await Run(generator, result, OutputFormat.Text);
        var (jsonExit, jsonOut, _) = await Run(generator, result, OutputFormat.Json);

        Assert.Equal(ExitCodes.Success, exit);
        Assert.Contains("Success: Generated 1 user mappings", stderr);
        Assert.DoesNotContain("Ambiguous", stderr);
        Assert.Equal(ExitCodes.Success, jsonExit);
        var root = JsonDocument.Parse(jsonOut).RootElement;
        Assert.Equal(0, root.GetProperty("data").GetProperty("ambiguousCount").GetInt32());
        Assert.False(root.TryGetProperty("error", out _));
    }

    [Fact]
    public void CreateAmbiguityError_UsesOperationDuplicate_KeepsIdsOutOfTheMessage_AndNamesAtMostTen()
    {
        var many = Enumerable.Range(1, 12).Select(i => new UserMappingAmbiguity
        {
            Source = new UserInfo { SystemUserId = Guid.NewGuid(), FullName = $"User {i}", DomainName = $"u{i}@contoso.com" },
            MatchedBy = "AadObjectId",
            Candidates = [CandidateSales, CandidateService]
        }).ToList();

        var error = UsersCommand.CreateAmbiguityError(new UserMappingResult { AmbiguousUsers = many });

        Assert.NotNull(error);
        Assert.Equal(ErrorCodes.Operation.Duplicate, error!.ErrorCode);
        Assert.StartsWith("12 source user(s) match more than one enabled target user", error.UserMessage);
        Assert.Contains("User 10 (u10@contoso.com) and 2 more.", error.UserMessage);
        Assert.DoesNotContain("User 11", error.UserMessage);
        foreach (var a in many)
        {
            Assert.DoesNotContain(a.Source.SystemUserId.ToString(), error.UserMessage);
        }
        Assert.DoesNotContain(CandidateSales.SystemUserId.ToString(), error.UserMessage);
        Assert.NotNull(error.Context);
    }

    [Fact]
    public void CreateAmbiguityError_IsNull_WhenEveryUserMatchedAtMostOnce()
    {
        Assert.Null(UsersCommand.CreateAmbiguityError(new UserMappingResult { Mappings = [ExactMatch] }));
    }
}
