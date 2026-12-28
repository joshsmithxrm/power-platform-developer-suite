using Microsoft.Extensions.Logging;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using Moq;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Plugins.Registration;
using PPDS.Cli.Tests.Services.Shared;
using PPDS.Dataverse.Client;
using PPDS.Dataverse.Generated;
using PPDS.Dataverse.Pooling;
using Xunit;

namespace PPDS.Cli.Tests.Plugins.Registration;

/// <summary>
/// GH #2142: the extension replaces the binary of the assembly the user selected, by its id. The update must
/// reach that record, never another one with the same name, and the file must be that assembly.
/// </summary>
[Trait("Category", "Unit")]
public sealed class PluginAssemblyUpdateByIdTests
{
    // A real .NET assembly whose own name is known: this test assembly.
    private static readonly byte[] ThisAssemblyBytes = File.ReadAllBytes(typeof(PluginAssemblyUpdateByIdTests).Assembly.Location);
    private static readonly string ThisAssemblyName = typeof(PluginAssemblyUpdateByIdTests).Assembly.GetName().Name!;

    private readonly Mock<IPooledClient> _client = new(MockBehavior.Strict);
    private readonly Mock<IDataverseConnectionPool> _pool = new(MockBehavior.Strict);
    private readonly List<Entity> _assemblies = [];
    private readonly List<QueryExpression> _queries = [];
    private readonly List<Entity> _updates = [];
    private readonly List<Entity> _solutions = [];
    private Entity? _otherRecord;
    private readonly PluginRegistrationService _service;

    public PluginAssemblyUpdateByIdTests()
    {
        _client.Setup(c => c.DisposeAsync()).Returns(ValueTask.CompletedTask);
        _pool.Setup(p => p.GetClientAsync(It.IsAny<DataverseClientOptions?>(), It.IsAny<string?>(),
            It.IsAny<CancellationToken>())).ReturnsAsync(_client.Object);
        _client.Setup(c => c.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((QueryBase query, CancellationToken _) =>
            {
                var expression = (QueryExpression)query;
                _queries.Add(expression);
                if (expression.EntityName == Solution.EntityLogicalName) return new EntityCollection(_solutions);
                Assert.Equal(PluginAssembly.EntityLogicalName, expression.EntityName);
                var id = (Guid)expression.Criteria.Conditions
                    .Single(c => c.AttributeName == PluginAssembly.Fields.PluginAssemblyId).Values[0];
                if (_otherRecord is not null) return new EntityCollection([_otherRecord]);
                return new EntityCollection(_assemblies.Where(a => a.Id == id).ToList());
            });
        _client.Setup(c => c.UpdateAsync(It.IsAny<Entity>(), It.IsAny<CancellationToken>()))
            .Callback<Entity, CancellationToken>((entity, _) => _updates.Add(entity))
            .Returns(Task.CompletedTask);
        _service = new PluginRegistrationService(_pool.Object, new InactiveFakeShakedownGuard(),
            Mock.Of<ILogger<PluginRegistrationService>>());
    }

    private Guid AddAssembly(string name, Guid? packageId = null, bool managed = false)
    {
        var assembly = new PluginAssembly { Id = Guid.NewGuid(), Name = name, Version = "1.0.0.0" };
        assembly[PluginAssembly.Fields.IsManaged] = managed;
        assembly[PluginAssembly.Fields.IsHidden] = new BooleanManagedProperty(false);
        if (packageId is Guid owner)
            assembly.PackageId = new EntityReference(PluginPackage.EntityLogicalName, owner);
        _assemblies.Add(assembly);
        return assembly.Id;
    }

    [Fact]
    public async Task UpdateAssemblyContentAsync_UpdatesTheSelectedRecordEvenWhenAnotherHasTheSameName()
    {
        AddAssembly(ThisAssemblyName);
        var selected = AddAssembly(ThisAssemblyName);
        // Registered with isolation None and stored on disk (both 1): the update must not reset either.
        var record = _assemblies.Single(a => a.Id == selected);
        record[PluginAssembly.Fields.IsolationMode] = new OptionSetValue(1);
        record[PluginAssembly.Fields.SourceType] = new OptionSetValue(1);

        var result = await _service.UpdateAssemblyContentAsync(selected, ThisAssemblyBytes);

        Assert.Equal(selected, result);
        var update = Assert.Single(_updates);
        Assert.Equal(selected, update.Id);
        // The generated Id setter adds the primary key; the binary is the only other value sent.
        Assert.Equal(new[] { PluginAssembly.Fields.Content, PluginAssembly.Fields.PluginAssemblyId },
            update.Attributes.Keys.OrderBy(key => key, StringComparer.Ordinal));
        Assert.Equal(Convert.ToBase64String(ThisAssemblyBytes), update.GetAttributeValue<string>(PluginAssembly.Fields.Content));
        // One read, by id only: no name lookup that could match the other record or refuse the shared name.
        var query = Assert.Single(_queries);
        Assert.DoesNotContain(query.Criteria.Conditions, c => c.AttributeName == PluginAssembly.Fields.Name);
    }

    [Fact]
    public async Task UpdateAssemblyContentAsync_UnknownId_IsNotFoundAndWritesNothing()
    {
        AddAssembly(ThisAssemblyName);

        var error = await Assert.ThrowsAsync<PpdsException>(() =>
            _service.UpdateAssemblyContentAsync(Guid.NewGuid(), ThisAssemblyBytes));

        Assert.Equal(ErrorCodes.Plugin.NotFound, error.ErrorCode);
        Assert.Empty(_updates);
    }

    [Fact]
    public async Task UpdateAssemblyContentAsync_EmptyId_IsRefusedWithoutARead()
    {
        AddAssembly(ThisAssemblyName);

        var error = await Assert.ThrowsAsync<PpdsException>(() =>
            _service.UpdateAssemblyContentAsync(Guid.Empty, ThisAssemblyBytes));

        Assert.Equal(ErrorCodes.Validation.RequiredField, error.ErrorCode);
        Assert.Empty(_queries);
        Assert.Empty(_updates);
    }

    [Fact]
    public async Task UpdateAssemblyContentAsync_LookupReturnsAnotherRecord_IsRefusedAndWritesNothing()
    {
        var selected = AddAssembly(ThisAssemblyName);
        AddAssembly(ThisAssemblyName);
        _otherRecord = _assemblies[^1];

        var error = await Assert.ThrowsAsync<PpdsException>(() =>
            _service.UpdateAssemblyContentAsync(selected, ThisAssemblyBytes));

        Assert.Equal(ErrorCodes.Plugin.NotFound, error.ErrorCode);
        Assert.Empty(_updates);
    }

    [Fact]
    public async Task UpdateAssemblyContentAsync_FileOfAnotherAssembly_IsRefusedAndWritesNothing()
    {
        var selected = AddAssembly("Contoso.Plugins");

        var error = await Assert.ThrowsAsync<PpdsException>(() =>
            _service.UpdateAssemblyContentAsync(selected, ThisAssemblyBytes));

        Assert.Equal(ErrorCodes.Validation.InvalidValue, error.ErrorCode);
        Assert.Contains(ThisAssemblyName, error.UserMessage);
        Assert.Contains("Contoso.Plugins", error.UserMessage);
        Assert.Empty(_updates);
    }

    [Fact]
    public async Task UpdateAssemblyContentAsync_FileThatIsNotAnAssembly_IsRefusedAndWritesNothing()
    {
        var selected = AddAssembly(ThisAssemblyName);

        var error = await Assert.ThrowsAsync<PpdsException>(() =>
            _service.UpdateAssemblyContentAsync(selected, [1, 2, 3]));

        Assert.Equal(ErrorCodes.Validation.InvalidValue, error.ErrorCode);
        Assert.Empty(_updates);
    }

    // GH #2362: the content was replaced first, and only adding the assembly to the solution failed.
    [Theory]
    [InlineData(false, ErrorCodes.Solution.NotFound)]
    [InlineData(true, ErrorCodes.Validation.InvalidValue)]
    public async Task UpdateAssemblyContentAsync_MissingOrManagedSolution_IsRefusedAndWritesNothing(bool managed, string code)
    {
        var selected = AddAssembly(ThisAssemblyName);
        if (managed) _solutions.Add(new Solution { Id = Guid.NewGuid(), [Solution.Fields.IsManaged] = true });

        var error = await Assert.ThrowsAsync<PpdsException>(() =>
            _service.UpdateAssemblyContentAsync(selected, ThisAssemblyBytes, "contoso"));

        Assert.Equal(code, error.ErrorCode);
        Assert.Contains("'contoso'", error.UserMessage);
        Assert.Empty(_updates);
    }

    [Fact]
    public async Task UpdateAssemblyContentAsync_ManagedAssembly_IsRefusedAndWritesNothing()
    {
        var selected = AddAssembly(ThisAssemblyName, managed: true);

        var error = await Assert.ThrowsAsync<PpdsException>(() =>
            _service.UpdateAssemblyContentAsync(selected, ThisAssemblyBytes));

        Assert.Equal(ErrorCodes.Validation.InvalidValue, error.ErrorCode);
        Assert.Contains("Managed plugin assemblies", error.Message);
        Assert.Empty(_updates);
    }

    [Fact]
    public async Task UpdateAssemblyContentAsync_PackageOwnedAssembly_IsRefusedAndWritesNothing()
    {
        var selected = AddAssembly(ThisAssemblyName, packageId: Guid.NewGuid());

        var error = await Assert.ThrowsAsync<PpdsException>(() =>
            _service.UpdateAssemblyContentAsync(selected, ThisAssemblyBytes));

        Assert.Equal(ErrorCodes.Operation.NotSupported, error.ErrorCode);
        Assert.Empty(_updates);
    }
}
