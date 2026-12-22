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
            generator.Verify(g => g.WriteAsync(result, "/out/users.xml", It.IsAny<CancellationToken>()),
                analyzeOnly ? Times.Never() : Times.Once());
            return (exit, stdout.ToString(), stderr.ToString());
        }
        finally
        {
            Console.SetOut(previousOut);
            Console.SetError(previousError);
        }
    }

    private static UserMappingResult WithConflict(bool disabled, bool mixed = false)
    {
        var result = mixed ? Result() : new UserMappingResult();
        var source = new UserInfo
        {
            SystemUserId = Guid.NewGuid(), FullName = "Original Holder", DomainName = "shared@example.test",
            AadObjectId = Guid.NewGuid(), IsDisabled = disabled
        };
        var candidate = new UserInfo
        {
            SystemUserId = Guid.NewGuid(), FullName = "New Holder", DomainName = "SHARED@example.test",
            AadObjectId = Guid.NewGuid()
        };
        result.SourceUserCount++;
        result.TargetUserCount++;
        result.IdentityConflicts = [new UserMappingIdentityConflict { Source = source, ConflictingCandidates = [candidate] }];
        if (disabled)
        {
            result.DisabledSourceUsers = [.. result.DisabledSourceUsers, source];
        }
        return result;
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task IdentityConflict_ShowsBothUsersAndRequiresAction(bool disabled, bool analyzeOnly)
    {
        var result = WithConflict(disabled);
        var conflict = Assert.Single(result.IdentityConflicts);
        var (exit, stdout, stderr) = await Run(result, OutputFormat.Text, analyzeOnly);
        Assert.Equal(ExitCodes.PartialSuccess, exit);
        Assert.Empty(stdout);
        Assert.Contains("references to 0 source user(s) default to the importing user", stderr);
        Assert.Contains("1 source user(s) have no mapping", stderr);
        Assert.Contains("Original Holder (shared@example.test)", stderr);
        Assert.Contains("New Holder (SHARED@example.test)", stderr);
        Assert.Contains("different Entra object IDs", stderr);
        Assert.Contains("explicit mapping", stderr);
        Assert.Contains("acknowledge", stderr);
        Assert.Contains("useCurrentUser=\"true\"", stderr);
        Assert.Contains("<identityConflict>", stderr);
        Assert.Contains("importing user", stderr);
        Assert.DoesNotContain("Success:", stderr);
        Assert.DoesNotContain(conflict.Source.SystemUserId.ToString(), stderr);
        Assert.DoesNotContain(Assert.Single(conflict.ConflictingCandidates).SystemUserId.ToString(), stderr);

        var (jsonExit, json, _) = await Run(result, OutputFormat.Json, analyzeOnly);
        Assert.Equal(ExitCodes.PartialSuccess, jsonExit);
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        Assert.Equal(0, root.GetProperty("data").GetProperty("matchedCount").GetInt32());
        Assert.Equal(0, root.GetProperty("data").GetProperty("unmappedCount").GetInt32());
        Assert.Equal(0, root.GetProperty("data").GetProperty("ambiguousCount").GetInt32());
        Assert.Equal(1, root.GetProperty("data").GetProperty("notMappedCount").GetInt32());
        Assert.Equal(0, root.GetProperty("data").GetProperty("defaultToImporterCount").GetInt32());
        Assert.Equal(1, root.GetProperty("data").GetProperty("identityConflictCount").GetInt32());
        Assert.Equal(analyzeOnly, !root.GetProperty("data").TryGetProperty("outputPath", out _));
        var pair = Assert.Single(root.GetProperty("data").GetProperty("identityConflicts").EnumerateArray());
        Assert.Equal(conflict.Source.SystemUserId, pair.GetProperty("id").GetGuid());
        Assert.Equal("Original Holder", pair.GetProperty("name").GetString());
        Assert.Equal("shared@example.test", pair.GetProperty("domain").GetString());
        Assert.Equal(disabled, pair.GetProperty("isDisabled").GetBoolean());
        var candidate = pair.GetProperty("candidate");
        Assert.Equal(Assert.Single(conflict.ConflictingCandidates).SystemUserId, candidate.GetProperty("id").GetGuid());
        Assert.False(pair.GetProperty("isAmbiguous").GetBoolean());
        Assert.Single(pair.GetProperty("conflictingCandidates").EnumerateArray());
        Assert.Equal("New Holder", candidate.GetProperty("name").GetString());
        Assert.Equal("SHARED@example.test", candidate.GetProperty("domain").GetString());
        var error = root.GetProperty("error");
        Assert.Equal(ErrorCodes.Operation.PartialFailure, error.GetProperty("code").GetString());
        Assert.Contains("acknowledge", error.GetProperty("message").GetString());
        Assert.Contains("useCurrentUser=\"true\"", error.GetProperty("message").GetString());
        Assert.True(root.GetProperty("data").GetProperty("useCurrentUserAsDefault").GetBoolean());
        Assert.True(root.GetProperty("data").GetProperty("identityConflictsRequireAcknowledgementForFallback").GetBoolean());
        Assert.Contains("importing user", error.GetProperty("message").GetString());
        if (disabled)
        {
            var former = Assert.Single(root.GetProperty("data").GetProperty("disabledSourceUsers").EnumerateArray());
            Assert.Equal("identityConflict", former.GetProperty("status").GetString());
            Assert.False(former.TryGetProperty("targetId", out _));
        }
    }

    [Fact]
    public async Task AmbiguousDomainWithIdentityConflict_ReportsBothButCountsSourceOnce()
    {
        var result = WithConflict(disabled: true);
        var conflict = Assert.Single(result.IdentityConflicts);
        var unknown = new UserInfo { SystemUserId = Guid.NewGuid(), FullName = "Other Holder", DomainName = "shared@example.test" };
        result.TargetUserCount++;
        result.AmbiguousUsers =
        [
            new UserMappingAmbiguity
            {
                Source = conflict.Source, MatchedBy = "DomainName", Candidates = [unknown, Assert.Single(conflict.ConflictingCandidates)]
            }
        ];
        var (exit, _, stderr) = await Run(result, OutputFormat.Text);
        Assert.Equal(ExitCodes.PartialSuccess, exit);
        Assert.Contains("references to 0 source user(s) default to the importing user", stderr);
        Assert.Contains("1 source user(s) have no mapping", stderr);
        Assert.Contains("1 also ambiguous", stderr);
        Assert.Contains("Other Holder", stderr);
        Assert.Contains("Conflicting candidate: New Holder", stderr);
        Assert.Contains("Older importers ignore", stderr);
        Assert.Contains("Regenerate", stderr);
        Assert.DoesNotContain("assigns their", stderr);

        var (jsonExit, json, _) = await Run(result, OutputFormat.Json);
        Assert.Equal(ExitCodes.PartialSuccess, jsonExit);
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        Assert.Equal(1, root.GetProperty("data").GetProperty("notMappedCount").GetInt32());
        Assert.Equal(0, root.GetProperty("data").GetProperty("defaultToImporterCount").GetInt32());
        Assert.Equal(1, root.GetProperty("data").GetProperty("ambiguousCount").GetInt32());
        Assert.Equal(1, root.GetProperty("data").GetProperty("identityConflictCount").GetInt32());
        Assert.Equal(1, root.GetProperty("data").GetProperty("ambiguousIdentityConflictCount").GetInt32());
        Assert.Equal(ErrorCodes.Operation.Duplicate, root.GetProperty("error").GetProperty("code").GetString());
        Assert.Contains("Older importers ignore", root.GetProperty("error").GetProperty("message").GetString());
        var ambiguity = Assert.Single(root.GetProperty("data").GetProperty("ambiguousUsers").EnumerateArray());
        Assert.True(ambiguity.GetProperty("identityConflict").GetBoolean());
        Assert.Equal(2, ambiguity.GetProperty("candidates").GetArrayLength());
        var guarded = Assert.Single(root.GetProperty("data").GetProperty("identityConflicts").EnumerateArray());
        Assert.True(guarded.GetProperty("isAmbiguous").GetBoolean());
        Assert.False(guarded.TryGetProperty("candidate", out _));
        var mismatch = Assert.Single(guarded.GetProperty("conflictingCandidates").EnumerateArray());
        Assert.Equal("New Holder", mismatch.GetProperty("name").GetString());
        var disabled = Assert.Single(root.GetProperty("data").GetProperty("disabledSourceUsers").EnumerateArray());
        Assert.Equal("ambiguous", disabled.GetProperty("status").GetString());
        Assert.True(disabled.GetProperty("identityConflict").GetBoolean());
    }

    [Fact]
    public async Task MixedOutcomes_AmbiguousConflictIsExcludedFromDefaultCountOnce()
    {
        var result = WithConflict(disabled: true, mixed: true);
        var conflict = Assert.Single(result.IdentityConflicts);
        var ambiguous = Assert.Single(result.AmbiguousUsers);
        result.IdentityConflicts =
        [
            conflict,
            new UserMappingIdentityConflict { Source = ambiguous.Source, ConflictingCandidates = [ambiguous.Candidates.First()] }
        ];

        var (_, _, stderr) = await Run(result, OutputFormat.Text, analyzeOnly: true);
        Assert.Contains("4 source user(s) have no mapping", stderr);
        Assert.Contains("references to 2 source user(s) default to the importing user", stderr);

        var (_, json, _) = await Run(result, OutputFormat.Json, analyzeOnly: true);
        using var document = JsonDocument.Parse(json);
        Assert.Equal(2, document.RootElement.GetProperty("data").GetProperty("defaultToImporterCount").GetInt32());
    }

    [Fact]
    public async Task MixedOutcomes_CountOnce_KeepAmbiguityAndMarkDomainOnlyPairs()
    {
        var result = WithConflict(disabled: true, mixed: true);
        var (exit, _, stderr) = await Run(result, OutputFormat.Text);
        Assert.Equal(ExitCodes.PartialSuccess, exit);
        Assert.Contains("references to 3 source user(s) default to the importing user", stderr);
        Assert.Contains("4 source user(s) have no mapping", stderr);
        Assert.Contains("After identity conflicts are resolved", stderr);
        Assert.DoesNotContain("import with this mapping file as it is", stderr);
        Assert.Contains("Domain-only matches", stderr);
        Assert.Contains("Ann Former (ann@contoso.com) -> Ann Former (ann@contoso.com)", stderr);
        Assert.Contains("Ambiguous (not mapped): 1", stderr);
        Assert.Contains("Identity conflicts (not mapped): 1", stderr);

        var (jsonExit, json, _) = await Run(result, OutputFormat.Json);
        Assert.Equal(ExitCodes.PartialSuccess, jsonExit);
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        Assert.Equal(4, root.GetProperty("data").GetProperty("notMappedCount").GetInt32());
        Assert.Equal(3, root.GetProperty("data").GetProperty("defaultToImporterCount").GetInt32());
        Assert.Equal(0, root.GetProperty("data").GetProperty("ambiguousIdentityConflictCount").GetInt32());
        Assert.Equal(2, root.GetProperty("data").GetProperty("unmappedCount").GetInt32());
        Assert.Equal(1, root.GetProperty("data").GetProperty("ambiguousCount").GetInt32());
        Assert.Equal(1, root.GetProperty("data").GetProperty("identityConflictCount").GetInt32());
        Assert.Equal(ErrorCodes.Operation.Duplicate, root.GetProperty("error").GetProperty("code").GetString());
        Assert.Contains("acknowledge", root.GetProperty("error").GetProperty("message").GetString());
        var pair = Assert.Single(root.GetProperty("data").GetProperty("mappings").EnumerateArray());
        Assert.Equal("DomainName", pair.GetProperty("matchedBy").GetString());
        Assert.True(pair.GetProperty("domainOnly").GetBoolean());
    }

    [Fact]
    public async Task DisabledUserWithoutDomain_OnlyUnmapped_ExitsSuccessAndExplainsDefault()
    {
        var user = new UserInfo { SystemUserId = Guid.NewGuid(), FullName = "Former", DomainName = " ", IsDisabled = true };
        var result = new UserMappingResult { SourceUserCount = 1, UnmappedUsers = [user], DisabledSourceUsers = [user] };
        var (exit, _, stderr) = await Run(result, OutputFormat.Text);
        Assert.Equal(ExitCodes.Success, exit);
        Assert.Contains("Former (no domain): not mapped", stderr);
        Assert.Contains("to the user who runs the import", stderr);
        Assert.DoesNotContain("acknowledge", stderr);
        var (jsonExit, json, _) = await Run(result, OutputFormat.Json);
        Assert.Equal(ExitCodes.Success, jsonExit);
        using var document = JsonDocument.Parse(json);
        Assert.Equal(1, document.RootElement.GetProperty("data").GetProperty("notMappedCount").GetInt32());
        Assert.False(document.RootElement.GetProperty("data").GetProperty("identityConflictsRequireAcknowledgementForFallback").GetBoolean());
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
        Assert.Contains("references to 3 source user(s) default to the importing user", stderr);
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
        using var document = JsonDocument.Parse(stdout);
        var root = document.RootElement;
        Assert.Equal(4, root.GetProperty("data").GetProperty("sourceUserCount").GetInt32());
        Assert.Equal(3, root.GetProperty("data").GetProperty("disabledSourceUserCount").GetInt32());
        Assert.Equal(3, root.GetProperty("data").GetProperty("notMappedCount").GetInt32());
        Assert.Equal(3, root.GetProperty("data").GetProperty("defaultToImporterCount").GetInt32());

        var disabled = root.GetProperty("data").GetProperty("disabledSourceUsers").EnumerateArray().ToList();
        Assert.Equal(new[] { "Ann Former", "Bob Former", "Cy Former" }, disabled.Select(d => d.GetProperty("name").GetString()));
        Assert.Equal(new[] { "mapped", "unmapped", "ambiguous" }, disabled.Select(d => d.GetProperty("status").GetString()));
        Assert.Equal(DisabledMappedTarget.SystemUserId, disabled[0].GetProperty("targetId").GetGuid());
        Assert.False(disabled[1].TryGetProperty("targetId", out _));

        var unmapped = root.GetProperty("data").GetProperty("unmappedUsers").EnumerateArray().ToList();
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
        using var document = JsonDocument.Parse(jsonOut);
        Assert.Equal(0, document.RootElement.GetProperty("data").GetProperty("notMappedCount").GetInt32());
        Assert.Equal(0, document.RootElement.GetProperty("data").GetProperty("defaultToImporterCount").GetInt32());
    }
}
