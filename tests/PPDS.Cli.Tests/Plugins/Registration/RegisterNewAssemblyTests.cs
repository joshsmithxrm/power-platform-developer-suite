using System.ServiceModel;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Query;
using Moq;
using PPDS.Cli.Commands.Serve.Handlers;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Plugins.Registration;
using PPDS.Cli.Tests.Services.Shared;
using PPDS.Dataverse.Client;
using PPDS.Dataverse.Generated;
using PPDS.Dataverse.Pooling;
using Xunit;

namespace PPDS.Cli.Tests.Plugins.Registration;

/// <summary>Registering an assembly for the first time: it and its plug-in classes, or nothing.</summary>
[Trait("Category", "Unit")]
public class RegisterNewAssemblyTests
{
    private const string TwoPluginsAndOthers = """
        using System;
        using Microsoft.Xrm.Sdk;
        namespace Contoso
        {
            public class First : IPlugin { public void Execute(IServiceProvider services) { } }
            public abstract class PluginBase : IPlugin { public void Execute(IServiceProvider services) { } }
            public sealed class Second : PluginBase { }
            internal sealed class NotPublic : PluginBase { }
            public class Helper { }
        }
        """;

    private readonly Mock<IPooledClient> _client = new(MockBehavior.Strict);
    private readonly EntityCollection _registered = new();
    private readonly List<OrganizationRequest> _sent = [];
    private QueryExpression? _lookup;

    public RegisterNewAssemblyTests()
    {
        _client.Setup(c => c.DisposeAsync()).Returns(ValueTask.CompletedTask);
        _client.Setup(c => c.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()))
            .Callback((QueryBase query, CancellationToken _) => _lookup = (QueryExpression)query)
            .ReturnsAsync(_registered);
        _client.Setup(c => c.ExecuteAsync(It.IsAny<OrganizationRequest>(), It.IsAny<CancellationToken>()))
            .Callback((OrganizationRequest request, CancellationToken _) => _sent.Add(request))
            .ReturnsAsync(new ExecuteTransactionResponse());
    }

    [Fact]
    public async Task CreatesTheAssemblyAndItsPluginClasses_InOneTransaction()
    {
        var content = PluginPackageTestFixture.CreateAssembly("Contoso.New", TwoPluginsAndOthers);

        var id = await Service().RegisterNewAssemblyAsync(content);

        var creates = Assert.IsType<ExecuteTransactionRequest>(Assert.Single(_sent)).Requests
            .Select(request => Assert.IsType<CreateRequest>(request).Target).ToList();
        var assembly = creates[0].ToEntity<PluginAssembly>();
        Assert.Equal(id, assembly.Id);
        Assert.Equal("Contoso.New", assembly.Name);
        Assert.Equal(Convert.ToBase64String(content), assembly.Content);
        Assert.Equal(pluginassembly_isolationmode.Sandbox, assembly.IsolationMode);
        Assert.Equal(pluginassembly_sourcetype.Database, assembly.SourceType);
        var types = creates.Skip(1).Select(target => target.ToEntity<PluginType>()).ToList();
        Assert.Equal(["Contoso.First", "Contoso.Second"], types.Select(type => type.TypeName).Order());
        Assert.All(types, type => Assert.Equal(id, type.PluginAssemblyId.Id));
    }

    [Fact]
    public async Task RefusesANameThatIsTaken_EvenByAHiddenAssembly()
    {
        var existing = new PluginAssembly { Id = Guid.NewGuid(), Name = "Contoso.New" };
        _registered.Entities.Add(existing);

        var ex = await Refused(PluginPackageTestFixture.CreateAssembly("Contoso.New", TwoPluginsAndOthers));

        Assert.Equal(ErrorCodes.Operation.Duplicate, ex.ErrorCode);
        Assert.Contains(existing.Id.ToString(), ex.Message);
        var condition = Assert.Single(_lookup!.Criteria.Conditions); // Nothing filters hidden assemblies out.
        Assert.Equal(PluginAssembly.Fields.Name, condition.AttributeName);
        Assert.Equal("Contoso.New", condition.Values.Single());
        Assert.Empty(_lookup.Criteria.Filters);
    }

    [Theory]
    [InlineData("public class Helper { }", "has no plug-in class")]
    [InlineData("public class Early : Missing.Base { }", "depends on an assembly that is not in it")]
    public async Task RefusesAFileWithoutAKnownPluginClass(string source, string message)
    {
        var content = source.Contains("Missing")
            ? PluginPackageTestFixture.CreateAssemblyMissingItsDependency("Contoso.New", source)
            : PluginPackageTestFixture.CreateAssembly("Contoso.New", source);

        var ex = await Refused(content);

        Assert.Equal(ErrorCodes.Validation.InvalidValue, ex.ErrorCode);
        Assert.Contains(message, ex.Message);
    }

    [Fact]
    public async Task RefusesAFileThatIsNotAnAssembly()
    {
        var ex = await Refused([0x4D, 0x5A, 0x90]);
        Assert.Contains("not a .NET assembly", ex.Message);
    }

    [Fact]
    public async Task PassesOnWhyDataverseRefusedIt()
    {
        _client.Setup(c => c.ExecuteAsync(It.IsAny<OrganizationRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new FaultException<OrganizationServiceFault>(new OrganizationServiceFault
            {
                ErrorCode = unchecked((int)0x8004416C),
                Message = "Public assembly must have public key token."
            }));

        var ex = await Assert.ThrowsAsync<PpdsException>(() => Service().RegisterNewAssemblyAsync(
            PluginPackageTestFixture.CreateAssembly("Contoso.New", TwoPluginsAndOthers)));

        Assert.Equal(ErrorCodes.Plugin.UploadRefused, ex.ErrorCode);
        Assert.Contains("must have public key token", ex.Message);
    }

    private async Task<PpdsException> Refused(byte[] content)
    {
        var ex = await Assert.ThrowsAsync<PpdsException>(() => Service().RegisterNewAssemblyAsync(content));
        Assert.Empty(_sent);
        return ex;
    }

    private PluginRegistrationService Service()
    {
        var pool = new Mock<IDataverseConnectionPool>();
        pool.Setup(p => p.GetClientAsync(It.IsAny<DataverseClientOptions?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(_client.Object);
        return new PluginRegistrationService(pool.Object, new InactiveFakeShakedownGuard(), NullLogger<PluginRegistrationService>.Instance);
    }
}

public partial class PluginReconciliationWriteTests
{
    [Fact]
    public async Task Rpc_EntityAttributes_PassesOnThatTheTableDoesNotExist()
    {
        var registration = new Mock<IPluginRegistrationService>(MockBehavior.Strict);
        registration.Setup(s => s.ListEntityAttributesAsync("acount", It.IsAny<CancellationToken>()))
            .ThrowsAsync(new PpdsException(ErrorCodes.Operation.NotFound, "There is no table named 'acount'."));
        using var fixture = await RpcFixture.CreateAsync(registration.Object);

        var ex = await Assert.ThrowsAsync<RpcException>(() => fixture.Handler.PluginsEntityAttributesAsync("acount"));

        Assert.Equal(ErrorCodes.Operation.NotFound, ex.StructuredErrorCode);
        Assert.Contains("no table named 'acount'", ex.Message);
    }

    [Fact]
    public async Task Rpc_RegisterNewAssembly_ReturnsTheNewId_AndPassesARefusalOnWithItsCode()
    {
        var id = Guid.NewGuid();
        var registration = new Mock<IPluginRegistrationService>(MockBehavior.Strict);
        registration.SetupSequence(s => s.RegisterNewAssemblyAsync(It.Is<byte[]>(b => b.SequenceEqual(UploadBytes)), It.IsAny<CancellationToken>()))
            .ReturnsAsync(id)
            .ThrowsAsync(new PpdsException(ErrorCodes.Operation.Duplicate, "An assembly named 'Contoso' is already registered."));
        using var fixture = await RpcFixture.CreateAsync(registration.Object);
        var content = Convert.ToBase64String(UploadBytes);

        Assert.Equal(id.ToString(), (await fixture.Handler.PluginsRegisterNewAssemblyAsync(content)).Id);
        var ex = await Assert.ThrowsAsync<RpcException>(() => fixture.Handler.PluginsRegisterNewAssemblyAsync(content));

        Assert.Equal(ErrorCodes.Operation.Duplicate, ex.StructuredErrorCode);
        Assert.Contains("already registered", ex.Message);
    }
}
