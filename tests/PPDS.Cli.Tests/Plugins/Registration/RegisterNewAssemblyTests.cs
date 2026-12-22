using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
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

        var (id, unclassified) = await Service().RegisterNewAssemblyAsync(content);

        Assert.Empty(unclassified);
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

    // GH #2365 review: reading the registration attributes needs PPDS.Plugins.dll, which is not in the upload.
    [Fact]
    public async Task RegistersAPluginThatDeclaresItsStepsWithPpdsAttributes()
    {
        var content = PluginPackageTestFixture.CreateAssembly("Contoso.New", """
            using System;
            using Microsoft.Xrm.Sdk;
            using PPDS.Plugins;
            [PluginStep(Message = "Create", EntityLogicalName = "account", Stage = PluginStage.PreOperation)]
            public class Annotated : IPlugin { public void Execute(IServiceProvider services) { } }
            [CustomApi(UniqueName = "new_Api", DisplayName = "Api")]
            public class Api : IPlugin { public void Execute(IServiceProvider services) { } }
            """, referencesPpdsPlugins: true);

        await Service().RegisterNewAssemblyAsync(content);

        var types = Assert.IsType<ExecuteTransactionRequest>(Assert.Single(_sent)).Requests.Skip(1)
            .Select(request => ((CreateRequest)request).Target.ToEntity<PluginType>().TypeName);
        Assert.Equal(["Annotated", "Api"], types.Order());
    }

    [Fact]
    public async Task NamesTheClassesItLeavesOut_BecauseTheirBaseClassIsInAnotherAssembly()
    {
        var content = PluginPackageTestFixture.CreateAssemblyMissingItsDependency("Contoso.New", """
            using System;
            using Microsoft.Xrm.Sdk;
            public class Known : IPlugin { public void Execute(IServiceProvider services) { } }
            public class MaybePlugin : Missing.Base { }
            public class MaybeTracingPlugin : Missing.Base, ITracingService { public void Trace(string format, params object[] args) { } }
            public class Derived : MaybePlugin { }
            public class Tracer : ITracingService { public void Trace(string format, params object[] args) { } }
            public class Helper : Missing.IHelper { }
            public class DerivedHelper : Helper { }
            internal class NotPublic : Missing.Base { }
            """);

        var registered = await Service().RegisterNewAssemblyAsync(content);

        Assert.Equal(["Derived", "MaybePlugin", "MaybeTracingPlugin"], registered.UnclassifiedTypeNames.Order());
        var creates = Assert.IsType<ExecuteTransactionRequest>(Assert.Single(_sent)).Requests.Cast<CreateRequest>().ToList();
        Assert.Equal("Known", Assert.Single(creates.Skip(1)).Target.ToEntity<PluginType>().TypeName);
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
    public async Task SaysThatAFileIsDamaged_WhenOnlyItsNameCanBeRead()
    {
        var content = PluginPackageTestFixture.CreateAssembly("Contoso.New", TwoPluginsAndOthers);
        using (var pe = new PEReader(new MemoryStream(content.ToArray())))
        {
            var reader = pe.GetMetadataReader();
            // The first class (the row after <Module>) gets a name outside the heap. Four bytes of flags precede it.
            var row = pe.PEHeaders.MetadataStartOffset + reader.GetTableMetadataOffset(TableIndex.TypeDef) + reader.GetTableRowSize(TableIndex.TypeDef);
            content[row + 4] = content[row + 5] = 0xFF;
        }
        Assert.Equal("Contoso.New", PluginRegistrationService.ReadAssemblyName(content));

        var ex = await Refused(content);

        Assert.Equal(ErrorCodes.Validation.InvalidValue, ex.ErrorCode);
        Assert.Contains("The file is damaged", ex.Message);
    }

    [Fact]
    public async Task PassesOnWhyDataverseRefusedIt()
    {
        _client.Setup(c => c.ExecuteAsync(It.IsAny<OrganizationRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new FaultException<OrganizationServiceFault>(new OrganizationServiceFault
            {
                ErrorCode = unchecked((int)0x8004416C),
                Message = "Public assembly must have public key token."
            }, new FaultReason("Public assembly must have public key token.")));

        var ex = await Assert.ThrowsAsync<PpdsException>(() => Service().RegisterNewAssemblyAsync(
            PluginPackageTestFixture.CreateAssembly("Contoso.New", TwoPluginsAndOthers)));

        Assert.Equal(ErrorCodes.Plugin.UploadRefused, ex.ErrorCode);
        Assert.Contains("must have public key token", ex.Message);
        Assert.Contains("The assembly is not signed. Only a plug-in package", ex.Message);
    }

    [Fact]
    public async Task SaysNothingAboutSigning_WhenASignedFileIsRefused()
    {
        _client.Setup(c => c.ExecuteAsync(It.IsAny<OrganizationRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new FaultException<OrganizationServiceFault>(new OrganizationServiceFault { ErrorCode = 1, Message = "No." }, new FaultReason("No.")));

        var ex = await Assert.ThrowsAsync<PpdsException>(() => Service().RegisterNewAssemblyAsync(
            PluginPackageTestFixture.CreateAssembly("Contoso.New", TwoPluginsAndOthers, signed: true)));

        Assert.Equal("Dataverse refused the assembly: No.", ex.UserMessage);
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
    public async Task Rpc_NewPackage_ResolvesThenRegisters_AndPassesARefusalOnWithItsCode()
    {
        var id = Guid.NewGuid();
        var registration = new Mock<IPluginRegistrationService>(MockBehavior.Strict);
        registration.SetupSequence(s => s.ResolveNewPackageAsync(It.Is<byte[]>(b => b.SequenceEqual(UploadBytes)), "Core", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new NewPackagePlan("dev_C", ["other_C"]))
            .ThrowsAsync(new PpdsException(ErrorCodes.Operation.Duplicate, "Package 'C' is already registered as 'dev_C'."));
        registration.Setup(s => s.RegisterNewPackageAsync(It.Is<byte[]>(b => b.SequenceEqual(UploadBytes)), "Core", "dev_C", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new NewPackageRegistration(id, 2, null));
        using var fixture = await RpcFixture.CreateAsync(registration.Object);
        var content = Convert.ToBase64String(UploadBytes);

        var plan = await fixture.Handler.PluginsResolveNewPackageAsync(content, "Core");
        Assert.Equal("dev_C", plan.RegisteredName);
        Assert.Equal(["other_C"], plan.UnderOtherPublishers);
        var registered = await fixture.Handler.PluginsRegisterNewPackageAsync(content, "Core", "dev_C");
        Assert.Equal((id.ToString(), 2, null), (registered.Id, registered.PluginTypeCount, registered.ReadBackProblem));
        var ex = await Assert.ThrowsAsync<RpcException>(() => fixture.Handler.PluginsResolveNewPackageAsync(content, "Core"));

        Assert.Equal(ErrorCodes.Operation.Duplicate, ex.StructuredErrorCode);
        Assert.Contains("already registered", ex.Message);
    }

    [Fact]
    public async Task Rpc_RegisterNewAssembly_ReturnsTheNewId_AndPassesARefusalOnWithItsCode()
    {
        var id = Guid.NewGuid();
        var registration = new Mock<IPluginRegistrationService>(MockBehavior.Strict);
        registration.SetupSequence(s => s.RegisterNewAssemblyAsync(It.Is<byte[]>(b => b.SequenceEqual(UploadBytes)), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new NewAssemblyRegistration(id, ["Contoso.Maybe"]))
            .ThrowsAsync(new PpdsException(ErrorCodes.Operation.Duplicate, "An assembly named 'Contoso' is already registered."));
        using var fixture = await RpcFixture.CreateAsync(registration.Object);
        var content = Convert.ToBase64String(UploadBytes);

        var registered = await fixture.Handler.PluginsRegisterNewAssemblyAsync(content);
        Assert.Equal(id.ToString(), registered.Id);
        Assert.Equal(["Contoso.Maybe"], registered.UnclassifiedTypeNames);
        var ex = await Assert.ThrowsAsync<RpcException>(() => fixture.Handler.PluginsRegisterNewAssemblyAsync(content));

        Assert.Equal(ErrorCodes.Operation.Duplicate, ex.StructuredErrorCode);
        Assert.Contains("already registered", ex.Message);
    }
}
