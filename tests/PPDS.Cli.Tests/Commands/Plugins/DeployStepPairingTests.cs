using Microsoft.Extensions.Logging;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using Moq;
using PPDS.Cli.Commands;
using PPDS.Cli.Commands.Plugins;
using PPDS.Cli.Infrastructure;
using PPDS.Cli.Plugins.Models;
using PPDS.Cli.Plugins.Registration;
using PPDS.Cli.Services.Plugins;
using PPDS.Cli.Tests.Plugins;
using PPDS.Cli.Tests.Services.Shared;
using PPDS.Dataverse.Client;
using PPDS.Dataverse.Pooling;
using Xunit;

namespace PPDS.Cli.Tests.Commands.Plugins;

/// <summary>
/// One class, two steps on the same message, table, stage and mode that differ in name, filter and secure configuration.
/// Deploy must keep each named step on its own row, because the file does not state the secure configuration the row holds.
/// The real registration service writes and deletes the steps on an in-memory store.
/// </summary>
[Trait("Category", "Unit")]
public class DeployStepPairingTests
{
    private const string Step = "sdkmessageprocessingstep";
    private const string Secure = "sdkmessageprocessingstepsecureconfig";

    [Theory]
    [InlineData("Sync phone", "phone-secret", 1)] // same rank, the filters decide the sort order
    [InlineData("Sync phone", "phone-secret", 2)] // the ranks decide it
    [InlineData("Sync address", "address-secret", 1)]
    public async Task Clean_RemovingOneOfTwoSiblings_KeepsTheOtherOnItsRowWithItsSecureConfiguration(string kept, string secret, int phoneRank)
    {
        var (store, rows, result) = await DeployAsync(phoneRank, clean: true, rows => [Unchanged(rows, kept)]);

        Assert.True(result.Success, result.Error);
        var left = Assert.Single(store.Values, e => e.LogicalName == Step);
        Assert.Equal(rows.Single(r => r.Name == kept).Id, left.Id);
        Assert.Equal((kept, secret), (left.GetAttributeValue<string>("name"), SecretOf(store, left)));
        Assert.Equal(secret, Assert.Single(store.Values, e => e.LogicalName == Secure).GetAttributeValue<string>("secureconfig"));
    }

    [Fact]
    public async Task ChangingAFilterSoThatTheSortOrderChanges_KeepsBothStepsOnTheirRows()
    {
        var (store, rows, result) = await DeployAsync(phoneRank: 1, clean: false, rows =>
        {
            var phone = Unchanged(rows, "Sync phone");
            phone.FilteringAttributes = "accountnumber,telephone1";
            return [Unchanged(rows, "Sync address"), phone];
        });

        Assert.True(result.Success, result.Error);
        Assert.Equal((0, 2), (result.StepsCreated, result.StepsUpdated));
        foreach (var (name, secret, filter) in new[]
            { ("Sync address", "address-secret", "address1_city"), ("Sync phone", "phone-secret", "accountnumber,telephone1") })
        {
            var row = store[rows.Single(r => r.Name == name).Id];
            Assert.Equal((name, secret, filter),
                (row.GetAttributeValue<string>("name"), SecretOf(store, row), row.GetAttributeValue<string>("filteringattributes")));
        }
    }

    private static string? SecretOf(Dictionary<Guid, Entity> store, Entity step) =>
        store.TryGetValue(step.GetAttributeValue<EntityReference>("sdkmessageprocessingstepsecureconfigid").Id, out var s)
            ? s.GetAttributeValue<string>("secureconfig") : "(deleted)";

    private static PluginStepConfig Unchanged(List<PluginStepInfo> rows, string name)
    {
        var row = rows.Single(r => r.Name == name);
        return new()
        {
            Name = name, Message = "Update", Entity = "account", Stage = "PostOperation", Mode = "Asynchronous",
            ExecutionOrder = row.ExecutionOrder, FilteringAttributes = row.FilteringAttributes
        };
    }

    private static async Task<(Dictionary<Guid, Entity> Store, List<PluginStepInfo> Rows, DeployCommand.DeploymentResult Result)> DeployAsync(
        int phoneRank, bool clean, Func<List<PluginStepInfo>, List<PluginStepConfig>> configure)
    {
        var store = new Dictionary<Guid, Entity>();
        PluginStepInfo Seed(string name, string filter, int rank, string secret)
        {
            var secure = new Entity(Secure, Guid.NewGuid()) { ["secureconfig"] = secret };
            var row = new Entity(Step, Guid.NewGuid())
            {
                ["name"] = name, ["statecode"] = new OptionSetValue(0), ["mode"] = new OptionSetValue(1),
                ["sdkmessageprocessingstepsecureconfigid"] = new EntityReference(Secure, secure.Id)
            };
            row["sdkmessageprocessingstepid"] = row.Id;
            store[secure.Id] = secure; store[row.Id] = row;
            return new() { Id = row.Id, Name = name, Message = "Update", PrimaryEntity = "account", Stage = "PostOperation",
                Mode = "Asynchronous", ExecutionOrder = rank, FilteringAttributes = filter, IsEnabled = true };
        }
        var rows = new List<PluginStepInfo> { Seed("Sync address", "address1_city", 1, "address-secret"), Seed("Sync phone", "telephone1", phoneRank, "phone-secret") };

        var client = new Mock<IPooledClient>();
        client.Setup(c => c.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>())).ReturnsAsync((QueryBase q, CancellationToken _) =>
        {
            var query = (QueryExpression)q;
            var ids = query.Criteria.Conditions.Where(c => c.AttributeName == "sdkmessageprocessingstepid").SelectMany(c => c.Values).ToList();
            return new EntityCollection(store.Values.Where(e => e.LogicalName == query.EntityName && ids.Contains(e.Id)).ToList());
        });
        client.Setup(c => c.UpdateAsync(It.IsAny<Entity>(), It.IsAny<CancellationToken>())).Callback((Entity e, CancellationToken _) =>
        {
            foreach (var a in e.Attributes) store[e.Id][a.Key] = a.Value;
        }).Returns(Task.CompletedTask);
        client.Setup(c => c.DeleteAsync(It.IsAny<string>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .Callback((string _, Guid id, CancellationToken _) => store.Remove(id)).Returns(Task.CompletedTask);
        var pool = new Mock<IDataverseConnectionPool>();
        pool.Setup(p => p.GetClientAsync(It.IsAny<DataverseClientOptions?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync(client.Object);
        var real = new PluginRegistrationService(pool.Object, new InactiveFakeShakedownGuard(), Mock.Of<ILogger<PluginRegistrationService>>());

        var typeId = Guid.NewGuid();
        var mock = new Mock<IPluginRegistrationService>();
        mock.Setup(s => s.UpsertAssemblyAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync(Guid.NewGuid());
        mock.Setup(s => s.ListTypesForAssemblyAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ReturnsAsync([new() { Id = typeId, TypeName = "Example.Sync" }]);
        mock.Setup(s => s.ListStepsForTypeAsync(typeId, It.IsAny<PluginListOptions?>(), It.IsAny<CancellationToken>())).ReturnsAsync(rows);
        mock.Setup(s => s.ListImagesForStepAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        mock.Setup(s => s.UpsertPluginTypeAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(typeId);
        mock.Setup(s => s.GetSdkMessageIdAsync("Update", It.IsAny<CancellationToken>())).ReturnsAsync(Guid.NewGuid());
        mock.Setup(s => s.GetSdkMessageFilterIdAsync(It.IsAny<Guid>(), "account", It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync(Guid.NewGuid());
        mock.Setup(s => s.UpsertStepAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<PluginStepConfig>(), It.IsAny<Guid>(), It.IsAny<Guid?>(),
                It.IsAny<string?>(), It.IsAny<StepIdentityResolution?>(), It.IsAny<CancellationToken>()))
            .Returns((Guid a, string b, PluginStepConfig c, Guid d, Guid? e, string? f, StepIdentityResolution? g, CancellationToken h) => real.UpsertStepAsync(a, b, c, d, e, f, g, h));
        mock.Setup(s => s.DeleteStepAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())).Returns((Guid id, CancellationToken t) => real.DeleteStepAsync(id, t));

        var file = Path.Combine(Path.GetTempPath(), $"ppds-step-pairing-{Guid.NewGuid():N}.dll");
        await File.WriteAllBytesAsync(file, PluginPackageTestFixture.CreateAssembly("Example"));
        try
        {
            var result = await DeployCommand.DeployAssemblyAsync(mock.Object, new PluginAssemblyConfig
            {
                Name = "Example", Type = "Assembly", Path = file, Types = [new() { TypeName = "Example.Sync", Steps = configure(rows) }]
            }, Path.GetTempPath(), null, clean, dryRun: false, new GlobalOptionValues { OutputFormat = OutputFormat.Json }, CancellationToken.None);
            return (store, rows, result);
        }
        finally { File.Delete(file); }
    }
}
