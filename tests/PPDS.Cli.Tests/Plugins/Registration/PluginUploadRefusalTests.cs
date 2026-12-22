using System.ServiceModel;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using Moq;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Plugins.Registration;
using PPDS.Cli.Tests.Services.Shared;
using PPDS.Dataverse.Client;
using PPDS.Dataverse.Generated;
using PPDS.Dataverse.Pooling;
using PPDS.Dataverse.Resilience;
using Xunit;

namespace PPDS.Cli.Tests.Plugins.Registration;

/// <summary>
/// An upload by name sends only the named assembly (GH #2286), and a refusal by Dataverse keeps its reason (GH #2162).
/// </summary>
[Trait("Category", "Unit")]
public sealed class PluginUploadRefusalTests
{
    private const string Name = "Contoso.Plugins";
    private static readonly Guid TypeId = Guid.Parse("8d1c7f0e-3c55-4f57-9a43-0b6b2f6f2a10");
    private static readonly Guid AssemblyId = Guid.NewGuid();
    private static readonly byte[] Build = PluginPackageTestFixture.CreateAssembly(Name);

    private readonly Mock<IPooledClient> _client = new();
    private readonly PluginRegistrationService _service;

    public PluginUploadRefusalTests()
    {
        var pool = new Mock<IDataverseConnectionPool>();
        pool.Setup(p => p.GetClientAsync(It.IsAny<DataverseClientOptions?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(_client.Object);
        _service = new PluginRegistrationService(pool.Object, new InactiveFakeShakedownGuard(), NullLogger<PluginRegistrationService>.Instance);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UpsertAssemblyAsync_FileOfAnotherAssembly_WritesNothing(bool exists)
    {
        Registered(exists);

        var error = await Assert.ThrowsAsync<PpdsException>(() =>
            _service.UpsertAssemblyAsync(Name, PluginPackageTestFixture.CreateAssembly("Contoso.Other")));

        Assert.Equal(ErrorCodes.Validation.InvalidValue, error.ErrorCode);
        Assert.Contains("'Contoso.Other'", error.UserMessage);
        Assert.Contains($"'{Name}'", error.UserMessage);
        _client.Verify(c => c.CreateAsync(It.IsAny<Entity>(), It.IsAny<CancellationToken>()), Times.Never);
        _client.Verify(c => c.UpdateAsync(It.IsAny<Entity>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UpsertAssemblyAsync_RefusedByDataverse_GivesTheReasonWithoutIds(bool exists)
    {
        Registered(exists);
        Refuse(-2147204725);

        var error = await Assert.ThrowsAsync<PpdsException>(() => _service.UpsertAssemblyAsync(Name, Build));

        Assert.Equal(ErrorCodes.Plugin.UploadRefused, error.ErrorCode);
        Assert.Equal("Dataverse refused the assembly: Plug-in type Handler (<id>) is missing.", error.UserMessage);
        Assert.IsType<FaultException<OrganizationServiceFault>>(error.InnerException);
    }

    // Throttling is not a refusal of the file: it keeps its own type and handling.
    [Fact]
    public async Task UpsertAssemblyAsync_Throttled_IsNotReportedAsARefusal()
    {
        Registered(true);
        Refuse(ServiceProtectionException.ErrorCodeRequestsExceeded);

        var error = await Record.ExceptionAsync(() => _service.UpsertAssemblyAsync(Name, Build));

        Assert.NotNull(error);
        Assert.NotEqual(ErrorCodes.Plugin.UploadRefused, (error as PpdsException)?.ErrorCode);
    }

    private void Registered(bool exists) => _client
        .Setup(c => c.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()))
        .ReturnsAsync(() => new EntityCollection(exists ? [new PluginAssembly { Id = AssemblyId, Name = Name, Version = "1.0.0.0" }] : []));

    private void Refuse(int code)
    {
        var fault = new OrganizationServiceFault { ErrorCode = code, Message = $"Plug-in type Handler ({TypeId}) is missing." };
        var refusal = new FaultException<OrganizationServiceFault>(fault, new FaultReason(fault.Message));
        _client.Setup(c => c.CreateAsync(It.IsAny<Entity>(), It.IsAny<CancellationToken>())).ThrowsAsync(refusal);
        _client.Setup(c => c.UpdateAsync(It.IsAny<Entity>(), It.IsAny<CancellationToken>())).ThrowsAsync(refusal);
    }
}
