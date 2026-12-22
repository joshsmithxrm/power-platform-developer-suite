using Microsoft.Extensions.DependencyInjection;
using Moq;
using PPDS.Auth.Credentials;
using PPDS.Auth.Profiles;
using PPDS.Cli.Services.Environment;
using PPDS.Cli.Services.Metadata.Authoring;
using PPDS.Dataverse.Metadata.Authoring;
using PPDS.Mcp.Infrastructure;
using PPDS.Mcp.Tools;
using Xunit;

namespace PPDS.Mcp.Tests.Tools;

/// <summary>#1942: the create tool returns the cascade settings the service read back, and none for many-to-many.</summary>
[Trait("Category", "Unit")]
[Trait("Issue", "1942")]
public sealed class MetadataCreateRelationshipCascadeTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "ppds-cascade-1942-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task Result_ListsTheSettingsStored_OnlyForOneToMany()
    {
        var service = new Mock<IMetadataAuthoringService>(MockBehavior.Strict);
        service.Setup(s => s.CreateOneToManyAsync(It.IsAny<CreateOneToManyRequest>(), It.IsAny<IMetadataAuthoringProgressReporter?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CreateRelationshipResult { SchemaName = "new_rel", CascadeSettings = [new CascadeSettingValue("Assign", "NoCascade", false), new CascadeSettingValue("Delete", "Restrict", true)] });
        service.Setup(s => s.CreateManyToManyAsync(It.IsAny<CreateManyToManyRequest>(), It.IsAny<IMetadataAuthoringProgressReporter?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CreateRelationshipResult { SchemaName = "new_rel" });
        Directory.CreateDirectory(_directory);
        using var store = new ProfileStore(Path.Combine(_directory, "profiles.json"));
        await store.SaveAsync(new ProfileCollection
        {
            ActiveProfileIndex = 1,
            Profiles = [new AuthProfile { Index = 1, Name = "fixture", Environment = new() { Url = "https://fixture.example.test" } }]
        });
        using var context = new McpToolContext(new Mock<IMcpConnectionPoolManager>(MockBehavior.Strict).Object, store,
            new Mock<ISecureCredentialStore>(MockBehavior.Strict).Object, new McpSessionOptions { ReadOnly = false })
        {
            ServiceProviderFactory = (_, _, _, _) => new ServiceCollection()
                .AddSingleton(service.Object)
                .AddSingleton(Mock.Of<IEnvironmentConfirmationService>())
                .BuildServiceProvider()
        };
        var tool = new MetadataCreateRelationshipTool(context);

        var oneToMany = await tool.ExecuteAsync("Sol", "new_parent", "new_child", "new_rel", "oneToMany", "new_ParentId", "Parent");
        var manyToMany = await tool.ExecuteAsync("Sol", "new_parent", "new_child", "new_rel", "manyToMany");

        Assert.Equal(["Assign NoCascade False", "Delete Restrict True"], oneToMany.CascadeSettings!.Select(s => $"{s.Setting} {s.After} {s.Requested}"));
        Assert.Null(manyToMany.CascadeSettings);
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory))
            Directory.Delete(_directory, recursive: true);
    }
}
