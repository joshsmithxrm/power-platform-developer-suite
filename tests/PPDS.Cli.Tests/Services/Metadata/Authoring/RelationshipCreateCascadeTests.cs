using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using Microsoft.Xrm.Sdk.Query;
using Moq;
using PPDS.Auth.Profiles;
using PPDS.Cli.Commands;
using PPDS.Cli.Commands.Metadata;
using PPDS.Cli.Infrastructure;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Services.Metadata.Authoring;
using PPDS.Cli.Tests.Services.Shared;
using PPDS.Cli.Tests.TestHelpers;
using PPDS.Dataverse.Metadata.Authoring;
using PPDS.Dataverse.Pooling;
using Xunit;
using AuthoringCreateOneToManyRequest = PPDS.Dataverse.Metadata.Authoring.CreateOneToManyRequest;
using SdkCreateOneToManyRequest = Microsoft.Xrm.Sdk.Messages.CreateOneToManyRequest;

namespace PPDS.Cli.Tests.Services.Metadata.Authoring;

/// <summary>
/// #1942: a relationship created with only some cascade settings gets the documented default for each other one, and the
/// result lists all six as Dataverse stored them. An undocumented value is refused before any request.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Issue", "1942")]
[Collection(nameof(ConsoleCaptureCollection))]
public sealed class RelationshipCreateCascadeTests
{
    private readonly Mock<IPooledClient> _client = new();
    private readonly DataverseMetadataAuthoringService _service;
    private Action<CascadeConfiguration> _whenStored = _ => { };

    public RelationshipCreateCascadeTests()
    {
        var pool = new Mock<IDataverseConnectionPool>();
        pool.Setup(p => p.GetClientAsync(null, null, It.IsAny<CancellationToken>())).ReturnsAsync(_client.Object);
        _client.Setup(c => c.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((QueryBase q, CancellationToken _) => new EntityCollection([
                ((QueryExpression)q).EntityName == "solution"
                    ? new Entity("solution") { ["publisherid"] = new EntityReference("publisher", Guid.NewGuid()) }
                    : new Entity("publisher") { ["customizationprefix"] = "new" }]));
        _client.Setup(c => c.ExecuteAsync(It.IsAny<SdkCreateOneToManyRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new CreateOneToManyResponse { Results = new ParameterCollection { ["RelationshipId"] = Guid.NewGuid() } });
        LabelWriteStore.Attach(_client);
        _client.Setup(c => c.ExecuteAsync(It.IsAny<RetrieveRelationshipRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((OrganizationRequest r, CancellationToken _) =>
            {
                Assert.True(((RetrieveRelationshipRequest)r).RetrieveAsIfPublished);
                var stored = Sent.Last().OneToManyRelationship;
                _whenStored(stored.CascadeConfiguration);
                return new RetrieveRelationshipResponse { Results = new ParameterCollection { ["RelationshipMetadata"] = stored } };
            });
        _service = new DataverseMetadataAuthoringService(pool.Object, new SchemaValidator(), new InactiveFakeShakedownGuard(),
            baseLanguage: new FixedOrganizationBaseLanguage(1033));
    }

    private static AuthoringCreateOneToManyRequest Request(CascadeConfigurationDto? cascade, bool dryRun = false, string parent = "new_parent") => new()
    {
        SolutionUniqueName = "Sol", ReferencedEntity = parent, ReferencingEntity = "new_child", SchemaName = "new_rel",
        LookupSchemaName = "new_ParentId", LookupDisplayName = "Parent", CascadeConfiguration = cascade, DryRun = dryRun
    };

    private List<SdkCreateOneToManyRequest> Sent
        => _client.Invocations.Select(i => i.Arguments.FirstOrDefault()).OfType<SdkCreateOneToManyRequest>().ToList();

    public static TheoryData<string, string[]> Given => new()
    {
        { "none", ["NoCascade", "RemoveLink", "NoCascade", "NoCascade", "NoCascade", "NoCascade"] },
        { "null", ["NoCascade", "RemoveLink", "NoCascade", "NoCascade", "NoCascade", "NoCascade"] },
        { "delete", ["NoCascade", "Restrict", "NoCascade", "NoCascade", "NoCascade", "NoCascade"] },
        { "assign", ["Cascade", "RemoveLink", "NoCascade", "NoCascade", "NoCascade", "NoCascade"] },
        { "six", ["Active", "Cascade", "Cascade", "UserOwned", "Cascade", "Active"] },
    };

    [Theory]
    [MemberData(nameof(Given))]
    public async Task SettingsNotGiven_AreSentAsTheirDefault_AndAllSixAreReported(string given, string[] expected)
    {
        var cascade = given switch
        {
            "null" => null,
            "delete" => new CascadeConfigurationDto { Delete = CascadeBehavior.Restrict },
            "assign" => new CascadeConfigurationDto { Assign = CascadeBehavior.Cascade },
            "six" => new CascadeConfigurationDto
            {
                Assign = CascadeBehavior.Active, Delete = CascadeBehavior.Cascade, Merge = CascadeBehavior.Cascade,
                Reparent = CascadeBehavior.UserOwned, Share = CascadeBehavior.Cascade, Unshare = CascadeBehavior.Active
            },
            _ => new CascadeConfigurationDto()
        };

        var preview = await _service.CreateOneToManyAsync(Request(cascade, dryRun: true));
        Assert.Empty(Sent);
        var result = await _service.CreateOneToManyAsync(Request(cascade));

        var c = Assert.Single(Sent).OneToManyRelationship.CascadeConfiguration;
        Assert.Equal(expected, new[] { c.Assign, c.Delete, c.Merge, c.Reparent, c.Share, c.Unshare }.Select(v => v.ToString()));
        Assert.Equal(["Assign", "Delete", "Merge", "Reparent", "Share", "Unshare"], result.CascadeSettings!.Select(s => s.Setting));
        Assert.Equal(expected, result.CascadeSettings!.Select(s => s.After));
        Assert.Equal(expected, preview.CascadeSettings!.Select(s => s.After));
        string[] requested = given switch { "delete" => ["Delete"], "assign" => ["Assign"], "six" => CascadeActionRules.Actions.ToArray(), _ => [] };
        Assert.Equal(requested, result.CascadeSettings!.Where(s => s.Requested).Select(s => s.Setting));
    }

    // Read live: Dataverse stores Merge as Cascade for account and contact, whatever is sent.
    [Theory]
    [InlineData("account", "Cascade")]
    [InlineData("Contact", "Cascade")]
    [InlineData("lead", "Cascade")]
    [InlineData("incident", "Cascade")]
    [InlineData("new_parent", "NoCascade")]
    public async Task MergeDefault_DependsOnWhetherParentRowsCanBeMerged(string parent, string merge)
    {
        var preview = await _service.CreateOneToManyAsync(Request(null, dryRun: true, parent));
        await _service.CreateOneToManyAsync(Request(null, parent: parent));

        Assert.Equal(merge, Assert.Single(Sent).OneToManyRelationship.CascadeConfiguration.Merge.ToString());
        Assert.Equal(merge, preview.CascadeSettings!.Single(s => s.Setting == "Merge").After);
    }

    [Fact]
    public async Task SettingStoredOtherwise_IsReportedAsStored()
    {
        _whenStored = c => c.Merge = CascadeType.Cascade;

        var result = await _service.CreateOneToManyAsync(Request(null));

        Assert.Equal("Cascade", result.CascadeSettings!.Single(s => s.Setting == "Merge").After);
    }

    [Fact]
    public async Task GivenSettingStoredOtherwise_IsNotConfirmed()
    {
        _whenStored = c => c.Assign = CascadeType.NoCascade;

        var ex = await Assert.ThrowsAsync<PpdsException>(() =>
            _service.CreateOneToManyAsync(Request(new CascadeConfigurationDto { Assign = CascadeBehavior.Cascade })));

        Assert.Equal(MetadataErrorCodes.WriteNotConfirmed, ex.ErrorCode);
        Assert.Equal("1:N relationship 'new_rel' was created. Dataverse did not store its cascade Assign: requested 'Cascade', stored 'NoCascade'. Check the relationship before re-running the command.", ex.Message);
    }

    [Fact]
    public async Task SettingsThatCannotBeRead_AreNotConfirmed()
    {
        _whenStored = c => c.Share = null;

        var ex = await Assert.ThrowsAsync<PpdsException>(() => _service.CreateOneToManyAsync(Request(null)));

        Assert.Equal(MetadataErrorCodes.WriteNotConfirmed, ex.ErrorCode);
        Assert.StartsWith("1:N relationship 'new_rel' was created. Its cascade settings could not be confirmed", ex.Message);
    }

    [Theory]
    [InlineData("Delete", CascadeBehavior.NoCascade, false)]
    [InlineData("Delete", CascadeBehavior.Active, true)]
    [InlineData("Assign", CascadeBehavior.RemoveLink, false)]
    [InlineData("Merge", CascadeBehavior.UserOwned, false)]
    [InlineData("Share", (CascadeBehavior)99, true)]
    public async Task UndocumentedValue_IsRefusedBeforeAnyRequest(string action, CascadeBehavior value, bool dryRun)
    {
        var cascade = new CascadeConfigurationDto();
        typeof(CascadeConfigurationDto).GetProperty(action)!.SetValue(cascade, value);

        var ex = await Assert.ThrowsAsync<MetadataValidationException>(() => _service.CreateOneToManyAsync(Request(cascade, dryRun)));

        Assert.Equal(MetadataErrorCodes.InvalidConstraint, ex.ErrorCode);
        Assert.Contains($"Cascade {action} cannot be", ex.Message);
        Assert.Empty(_client.Invocations);
    }

    [Fact]
    public async Task Command_ReportsAllSixSettings_InJsonAndText()
    {
        var (exit, json, _) = await RunAsync("--cascade-assign cascade -f Json");
        Assert.Equal(ExitCodes.Success, exit);
        var settings = JsonDocument.Parse(json).RootElement.GetProperty("data").GetProperty("cascadeSettings");
        // The same names as in the update result.
        Assert.Equal(["Assign Cascade True", "Delete RemoveLink False", "Merge NoCascade False", "Reparent NoCascade False", "Share NoCascade False", "Unshare NoCascade False"],
            settings.EnumerateArray().Select(s => $"{s.GetProperty("setting").GetString()} {s.GetProperty("after").GetString()} {s.GetProperty("requested").GetBoolean()}"));

        var (_, _, text) = await RunAsync("--dry-run");
        Assert.Contains("Cascade settings (nothing sent): Assign NoCascade, Delete RemoveLink, Merge NoCascade", text);
    }

    // The enum option accepted a number and a list: "Active,RemoveLink" became Restrict.
    [Theory]
    [InlineData("--cascade-delete NoCascade")]
    [InlineData("--cascade-delete 5")]
    [InlineData("--cascade-delete Active,RemoveLink")]
    [InlineData("--cascade-assign Restrict")]
    public async Task Command_TextThatNamesNoValidValue_IsRefusedBeforeConnecting(string option)
    {
        var connected = false;
        var (exit, _, error) = await RunAsync(option, () => connected = true);

        Assert.Equal(ExitCodes.InvalidArguments, exit);
        Assert.Contains("Valid values:", error);
        Assert.False(connected);
        Assert.Empty(_client.Invocations);
    }

    private async Task<(int Exit, string Out, string Error)> RunAsync(string extra, Action? onConnect = null)
    {
        var command = MetadataCommandGroup.Create(_ =>
        {
            onConnect?.Invoke();
            return Task.FromResult(new ServiceCollection().AddEnvironmentConfirmation().AddSingleton<IMetadataAuthoringService>(_service)
                .AddSingleton(new ResolvedConnectionInfo { Profile = new AuthProfile { Name = "synthetic-only" }, EnvironmentUrl = "https://fixture.example.test" })
                .BuildServiceProvider());
        });
        var (oldOut, oldError) = (Console.Out, Console.Error);
        using var output = new StringWriter();
        using var error = new StringWriter();
        try
        {
            Console.SetOut(output);
            Console.SetError(error);
            var exit = await command.Parse("relationship create --solution Sol --from new_parent --to new_child --type one-to-many --name new_rel " +
                "--lookup-name new_ParentId --lookup-display-name Parent " + extra).InvokeAsync();
            return (exit, output.ToString(), error.ToString());
        }
        finally
        {
            Console.SetOut(oldOut);
            Console.SetError(oldError);
        }
    }
}
