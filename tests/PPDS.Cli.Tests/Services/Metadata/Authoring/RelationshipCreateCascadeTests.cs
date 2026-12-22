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
/// #1942: a relationship created with only some cascade settings gets the documented default for each other one (Delete
/// RemoveLink, the rest NoCascade), and the result lists all six. An undocumented value is refused before any request.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Issue", "1942")]
[Collection(nameof(ConsoleCaptureCollection))]
public sealed class RelationshipCreateCascadeTests
{
    private readonly Mock<IPooledClient> _client = new();
    private readonly DataverseMetadataAuthoringService _service;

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
        _service = new DataverseMetadataAuthoringService(pool.Object, new SchemaValidator(), new InactiveFakeShakedownGuard(),
            baseLanguage: new FixedOrganizationBaseLanguage(1033));
    }

    private static AuthoringCreateOneToManyRequest Request(CascadeConfigurationDto? cascade, bool dryRun = false) => new()
    {
        SolutionUniqueName = "Sol", ReferencedEntity = "new_parent", ReferencingEntity = "new_child", SchemaName = "new_rel",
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
        Assert.Equal(["Assign", "Delete", "Merge", "Reparent", "Share", "Unshare"], result.CascadeSettings.Keys);
        Assert.Equal(expected, result.CascadeSettings.Values);
        Assert.Equal(expected, preview.CascadeSettings.Values);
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
        Assert.Equal("Cascade", settings.EnumerateObject().Single(p => p.Name.Equals("Assign", StringComparison.OrdinalIgnoreCase)).Value.GetString());
        Assert.Equal("RemoveLink", settings.EnumerateObject().Single(p => p.Name.Equals("Delete", StringComparison.OrdinalIgnoreCase)).Value.GetString());
        Assert.Equal(6, settings.EnumerateObject().Count());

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

        Assert.Equal(ExitCodes.ValidationError, exit);
        Assert.Contains("Valid values:", error);
        Assert.False(connected);
        Assert.Empty(_client.Invocations);
    }

    private async Task<(int Exit, string Out, string Error)> RunAsync(string extra, Action? onConnect = null)
    {
        var command = MetadataCommandGroup.Create(_ =>
        {
            onConnect?.Invoke();
            return Task.FromResult(new ServiceCollection().AddSingleton<IMetadataAuthoringService>(_service)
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
