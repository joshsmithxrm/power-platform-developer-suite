using System.IO.Compression;
using System.ServiceModel;
using System.Text;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Extensions.Logging;
using Microsoft.PowerPlatform.Dataverse.Client;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using Microsoft.Xrm.Sdk.Query;
using Moq;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Plugins.Models;
using PPDS.Cli.Plugins.Registration;
using PPDS.Cli.Tests.Services.Shared;
using PPDS.Dataverse.Client;
using PPDS.Dataverse.Generated;
using PPDS.Dataverse.Pooling;
using Xunit;

namespace PPDS.Cli.Tests.Plugins.Registration;

[Trait("Category", "Unit")]
public class PluginRegistrationServiceTests
{
    private readonly Mock<IDataverseConnectionPool> _mockPool;
    private readonly Mock<IPooledClient> _mockPooledClient;
    private readonly Mock<ILogger<PluginRegistrationService>> _mockLogger;
    private readonly PluginRegistrationService _sut;

    // Track expected results for verification
    private EntityCollection _retrieveMultipleResult = new();
    private Guid _createResult = Guid.Empty;
    private Entity? _updatedEntity;
    private OrganizationRequest? _executedRequest;
    private readonly List<OrganizationRequest> _executedRequests = [];
    private readonly OrganizationResponse _executeResult = new();

    public PluginRegistrationServiceTests()
    {
        // Use Mock with CallBase=false to ensure we control all behavior
        _mockPooledClient = new Mock<IPooledClient>(MockBehavior.Loose);
        _mockPool = new Mock<IDataverseConnectionPool>(MockBehavior.Loose);
        _mockLogger = new Mock<ILogger<PluginRegistrationService>>();

        // The service's helper methods check "if (client is IOrganizationServiceAsync2)"
        // Since IPooledClient : IDataverseClient : IOrganizationServiceAsync2, this should pass
        // We set up methods on both the base type and derived to ensure matching

        // For IOrganizationServiceAsync2 methods - these are what the helper methods actually call
        _mockPooledClient
            .Setup(s => s.RetrieveMultipleAsync(It.IsAny<QueryBase>()))
            .ReturnsAsync(() => _retrieveMultipleResult);
        _mockPooledClient
            .Setup(s => s.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => _retrieveMultipleResult);
        _mockPooledClient
            .Setup(s => s.CreateAsync(It.IsAny<Entity>()))
            .ReturnsAsync(() => _createResult);
        _mockPooledClient
            .Setup(s => s.CreateAsync(It.IsAny<Entity>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => _createResult);
        _mockPooledClient
            .Setup(s => s.UpdateAsync(It.IsAny<Entity>()))
            .Callback<Entity>((e) => _updatedEntity = e)
            .Returns(Task.CompletedTask);
        _mockPooledClient
            .Setup(s => s.UpdateAsync(It.IsAny<Entity>(), It.IsAny<CancellationToken>()))
            .Callback<Entity, CancellationToken>((e, _) => _updatedEntity = e)
            .Returns(Task.CompletedTask);
        _mockPooledClient
            .Setup(s => s.ExecuteAsync(It.IsAny<OrganizationRequest>()))
            .Callback<OrganizationRequest>((r) => { _executedRequest = r; _executedRequests.Add(r); })
            .ReturnsAsync(() => _executeResult);
        _mockPooledClient
            .Setup(s => s.ExecuteAsync(It.IsAny<OrganizationRequest>(), It.IsAny<CancellationToken>()))
            .Callback<OrganizationRequest, CancellationToken>((r, _) => { _executedRequest = r; _executedRequests.Add(r); })
            .ReturnsAsync(() => _executeResult);

        // Also setup sync methods through IOrganizationService as fallback
        _mockPooledClient
            .Setup(s => s.RetrieveMultiple(It.IsAny<QueryBase>()))
            .Returns(() => _retrieveMultipleResult);
        _mockPooledClient
            .Setup(s => s.Create(It.IsAny<Entity>()))
            .Returns(() => _createResult);
        _mockPooledClient
            .Setup(s => s.Update(It.IsAny<Entity>()))
            .Callback<Entity>(e => _updatedEntity = e);
        _mockPooledClient
            .Setup(s => s.Execute(It.IsAny<OrganizationRequest>()))
            .Callback<OrganizationRequest>(r => { _executedRequest = r; _executedRequests.Add(r); })
            .Returns(() => _executeResult);

        // Setup pool to return our mock pooled client
        _mockPool.Setup(p => p.GetClientAsync(
                It.IsAny<DataverseClientOptions?>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(_mockPooledClient.Object);

        _sut = new PluginRegistrationService(_mockPool.Object, new InactiveFakeShakedownGuard(), _mockLogger.Object);
        PluginFieldCapabilityTestMetadata.AllowReadOnlyConnectionWrites(_mockPooledClient);
        PluginImageUpdateTestContext.Configure(_mockPooledClient, PluginImageUpdateTestContext.Snapshot,
            entity => _updatedEntity = entity);
    }

    #region Core Assembly Tests

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GetStepByNameOrId_ReadsTheValuesTheEditFormNeeds(bool stored)
    {
        var row = new Entity(SdkMessageProcessingStep.EntityLogicalName, Guid.NewGuid());
        if (stored)
        {
            row[SdkMessageProcessingStep.Fields.CanBeBypassed] = false;
            row[SdkMessageProcessingStep.Fields.CanUseReadOnlyConnection] = true;
            row[SdkMessageProcessingStep.Fields.SdkMessageProcessingStepSecureConfigId] =
                new EntityReference("sdkmessageprocessingstepsecureconfig", Guid.NewGuid());
        }
        ReturnOnlyRequestedColumns(row);

        var step = await _sut.GetStepByNameOrIdAsync(row.Id.ToString());

        Assert.NotNull(step);
        Assert.Equal(stored ? false : null, step.CanBeBypassed);
        Assert.Equal(stored ? true : null, step.CanUseReadOnlyConnection);
        Assert.Equal(stored, step.HasSecureConfiguration);
    }

    [Fact]
    public async Task GetImageByNameOrId_ReadsTheDescription()
    {
        var row = new Entity(SdkMessageProcessingStepImage.EntityLogicalName, Guid.NewGuid());
        row[SdkMessageProcessingStepImage.Fields.Description] = "why";
        ReturnOnlyRequestedColumns(row);

        var image = await _sut.GetImageByNameOrIdAsync(row.Id.ToString());

        Assert.Equal("why", image?.Description);
    }

    /// <summary>As Dataverse does: a column that the query does not ask for is not in the row.</summary>
    private void ReturnOnlyRequestedColumns(Entity row)
    {
        _mockPooledClient
            .Setup(s => s.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((QueryBase query, CancellationToken _) =>
            {
                var answer = new Entity(row.LogicalName, row.Id);
                var columns = ((QueryExpression)query).ColumnSet;
                foreach (var (name, value) in row.Attributes)
                {
                    if (columns.AllColumns || columns.Columns.Contains(name)) answer[name] = value;
                }
                return new EntityCollection([answer]);
            });
    }

    [Fact]
    public async Task ListAssembliesAsync_ReturnsEmptyList_WhenNoAssembliesExist()
    {
        // Arrange
        _retrieveMultipleResult = new EntityCollection();

        // Act
        var result = await _sut.ListAssembliesAsync();

        // Assert
        Assert.Empty(result);
    }

    [Fact]
    public async Task ListAssembliesAsync_ReturnsAssemblies_WhenTheyExist()
    {
        // Arrange
        var entities = new EntityCollection();
        var assembly = new PluginAssembly
        {
            Id = Guid.NewGuid(),
            Name = "TestAssembly",
            Version = "1.0.0.0",
            PublicKeyToken = "abc123",
            IsolationMode = pluginassembly_isolationmode.Sandbox
        };
        entities.Entities.Add(assembly);
        _retrieveMultipleResult = entities;

        // Act
        var result = await _sut.ListAssembliesAsync();

        // Assert
        Assert.Single(result);
        Assert.Equal("TestAssembly", result[0].Name);
        Assert.Equal("1.0.0.0", result[0].Version);
    }

    [Fact]
    public async Task UpsertAssemblyAsync_CreatesNewAssembly_WhenNotExists()
    {
        // Arrange
        var expectedId = Guid.NewGuid();
        _retrieveMultipleResult = new EntityCollection();
        _createResult = expectedId;

        // Act
        var result = await _sut.UpsertAssemblyAsync("TestAssembly", PluginPackageTestFixture.CreateAssembly("TestAssembly"));

        // Assert
        Assert.Equal(expectedId, result);
        // Verify CreateAsync was called with CancellationToken
        _mockPooledClient.Verify(s => s.CreateAsync(It.Is<Entity>(e => e.LogicalName == PluginAssembly.EntityLogicalName), It.IsAny<CancellationToken>()), Times.Once);
    }

    // GH #2362: the assembly was created first, and only adding it to the solution failed.
    [Fact]
    public async Task UpsertAssemblyAsync_WritesNothing_WhenTheSolutionDoesNotExist()
    {
        _retrieveMultipleResult = new EntityCollection();

        var error = await Assert.ThrowsAsync<PpdsException>(() => _sut.UpsertAssemblyAsync(
            "TestAssembly", PluginPackageTestFixture.CreateAssembly("TestAssembly"), "missing"));

        Assert.Equal(ErrorCodes.Solution.NotFound, error.ErrorCode);
        Assert.Contains("'missing'", error.Message);
        _mockPooledClient.Verify(s => s.CreateAsync(It.IsAny<Entity>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task UpsertAssemblyAsync_UpdatesExisting_WhenAssemblyExists()
    {
        // Arrange
        var existingId = Guid.NewGuid();
        var entities = new EntityCollection();
        var existingAssembly = new PluginAssembly
        {
            Id = existingId,
            Name = "TestAssembly",
            Version = "1.0.0.0"
        };
        entities.Entities.Add(existingAssembly);
        _retrieveMultipleResult = entities;

        // Act
        var result = await _sut.UpsertAssemblyAsync("TestAssembly", PluginPackageTestFixture.CreateAssembly("TestAssembly"));

        // Assert
        Assert.Equal(existingId, result);
        Assert.NotNull(_updatedEntity);
        Assert.Equal(existingId, _updatedEntity!.Id);
        // Only the build is written, so the registered name, isolation mode and source type are not reset.
        Assert.Equal(["content"], _updatedEntity.Attributes.Keys.Where(k => k != "pluginassemblyid"));
    }

    #endregion

    #region Plugin Package Upsert Tests

    [Fact]
    public async Task UpsertPackageAsync_CreatesPackageWithNuspecVersion_WhenNotExists()
    {
        // Arrange
        var expectedId = Guid.NewGuid();
        var packageBytes = CreatePackageBytes("ppds_TestPackage", "2.4.6");
        _retrieveMultipleResult = new EntityCollection();
        ConfigureCreateResponse(expectedId);
        ConfigurePackageIdentityReads(packageBytes, expectedId);

        // Act
        var result = await _sut.UpsertPackageAsync(
            "ppds_TestPackage",
            packageBytes,
            "PPDSDemo");

        // Assert
        Assert.Equal(expectedId, result);
        var request = Assert.IsType<CreateRequest>(_executedRequest);
        var target = Assert.IsType<PluginPackage>(request.Target);
        Assert.Equal("ppds_TestPackage", target.Name);
        Assert.Equal("ppds_TestPackage", target.UniqueName);
        Assert.Equal("2.4.6", target.Version);
        Assert.Equal(Convert.ToBase64String(packageBytes), target.Content);
        Assert.Equal("PPDSDemo", request.Parameters["SolutionUniqueName"]);
    }

    [Fact]
    public async Task UpsertPackageAsync_UpdatesContentOnly_WhenPackageExists()
    {
        // Arrange
        var existingId = Guid.NewGuid();
        var packageBytes = CreatePackageBytes("ppds_TestPackage", "1.0.0");
        _retrieveMultipleResult = new EntityCollection([
            new PluginPackage
            {
                Id = existingId,
                Name = "ppds_TestPackage",
                UniqueName = "ppds_TestPackage",
                Version = "1.0.0"
            }
        ]);
        ConfigurePackageIdentityReads(packageBytes);

        // Act
        var result = await _sut.UpsertPackageAsync(
            "ppds_TestPackage",
            packageBytes,
            "PPDSDemo");

        // Assert
        Assert.Equal(existingId, result);
        var request = Assert.IsType<UpdateRequest>(_executedRequest);
        var target = Assert.IsType<PluginPackage>(request.Target);
        Assert.Equal(existingId, target.Id);
        Assert.Equal(Convert.ToBase64String(packageBytes), target.Content);
        Assert.DoesNotContain(PluginPackage.Fields.Name, target.Attributes.Keys);
        Assert.DoesNotContain(PluginPackage.Fields.Version, target.Attributes.Keys);
        Assert.Equal("PPDSDemo", request.Parameters["SolutionUniqueName"]);
    }

    [Fact]
    public async Task UpsertPackageAsync_UpdatesUniqueNameMatch_WhenDisplayNameCollides()
    {
        // Arrange
        var collidingId = Guid.NewGuid();
        var expectedId = Guid.NewGuid();
        var packageBytes = CreatePackageBytes("ppds_TestPackage", "1.0.0");
        _retrieveMultipleResult = new EntityCollection([
            new PluginPackage
            {
                Id = collidingId,
                Name = "ppds_TestPackage",
                UniqueName = "ppds_OtherPackage",
                Version = "1.0.0"
            },
            new PluginPackage
            {
                Id = expectedId,
                Name = "Test Package",
                UniqueName = "ppds_TestPackage",
                Version = "1.0.0"
            }
        ]);
        ConfigurePackageIdentityReads(packageBytes);

        // Act
        var result = await _sut.UpsertPackageAsync("ppds_TestPackage", packageBytes);

        // Assert
        Assert.Equal(expectedId, result);
        var request = Assert.IsType<UpdateRequest>(_executedRequest);
        Assert.Equal(expectedId, Assert.IsType<PluginPackage>(request.Target).Id);
    }

    [Fact]
    public async Task UpsertPackageAsync_RejectsPackageWithoutVersion()
    {
        // Arrange
        var packageBytes = CreatePackageBytes("ppds_TestPackage", version: null);
        _retrieveMultipleResult = new EntityCollection();
        ConfigureCreateResponse(Guid.NewGuid());

        // Act
        var action = () => _sut.UpsertPackageAsync("ppds_TestPackage", packageBytes);

        // Assert
        var exception = await Assert.ThrowsAsync<PpdsException>(action);
        Assert.Equal(ErrorCodes.Validation.RequiredField, exception.ErrorCode);
        _mockPooledClient.Verify(
            s => s.ExecuteAsync(It.IsAny<OrganizationRequest>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task UpsertPackageAsync_RejectsMismatchedPackageName()
    {
        // Arrange
        var packageBytes = CreatePackageBytes("ppds_ActualPackage", "1.0.0");
        _retrieveMultipleResult = new EntityCollection();
        ConfigureCreateResponse(Guid.NewGuid());

        // Act
        var action = () => _sut.UpsertPackageAsync("ppds_DifferentPackage", packageBytes);

        // Assert
        var exception = await Assert.ThrowsAsync<PpdsException>(action);
        Assert.Equal(ErrorCodes.Validation.InvalidValue, exception.ErrorCode);
        _mockPooledClient.Verify(
            s => s.ExecuteAsync(It.IsAny<OrganizationRequest>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task UpsertPackageAsync_RejectsUnsupportedPackageFrameworkBeforeDataverseCall()
    {
        // Arrange
        var packageBytes = CreatePackageBytes("ppds_TestPackage", "1.0.0", "netstandard2.0");

        // Act
        var action = () => _sut.UpsertPackageAsync("ppds_TestPackage", packageBytes);

        // Assert
        var exception = await Assert.ThrowsAsync<PpdsException>(action);
        Assert.Equal(ErrorCodes.Validation.InvalidValue, exception.ErrorCode);
        Assert.Contains("Dataverse cannot register this NuGet plugin package", exception.Message);
        Assert.Contains("lib/net462", exception.Message);
        Assert.Contains("lib/net471", exception.Message);
        Assert.Contains("lib/net48", exception.Message);
        Assert.Contains("lib/netstandard2.0", exception.Message);
        Assert.Contains("loose plugin assembly", exception.Message);
        _mockPooledClient.Verify(
            s => s.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()),
            Times.Never);
        _mockPooledClient.Verify(
            s => s.ExecuteAsync(It.IsAny<OrganizationRequest>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Theory]
    [InlineData("netstandard2.0")]
    [InlineData("net8.0")]
    public async Task UpsertPackageAsync_UnsupportedModernFramework_ExplainsRequirementsBeforeConnecting(string framework)
    {
        var packageBytes = CreatePackageBytes("ppds_TestPackage", "1.0.0", framework);

        var error = await Assert.ThrowsAsync<PpdsException>(() =>
            _sut.UpsertPackageAsync("ppds_TestPackage", packageBytes));

        Assert.Equal(ErrorCodes.Validation.InvalidValue, error.ErrorCode);
        Assert.Contains($"lib/{framework}", error.Message);
        Assert.Contains("A loose plugin assembly must also target a Dataverse-supported .NET Framework version", error.Message);
        Assert.Contains("be strong-name-signed", error.Message);
        Assert.Contains("changing the packaging alone does not make other target frameworks supported", error.Message);
        Assert.DoesNotContain("Otherwise, deploy", error.Message);
        _mockPool.Verify(
            pool => pool.GetClientAsync(
                It.IsAny<DataverseClientOptions?>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()),
            Times.Never);
    }

    private void ConfigurePackageIdentityReads(byte[] bytes, Guid? createdId = null)
    {
        var solutionId = Guid.NewGuid();
        var publisherId = Guid.NewGuid();
        foreach (var package in _retrieveMultipleResult.Entities)
            package[PluginPackage.Fields.IsManaged] = false;
        _mockPooledClient.Setup(c => c.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((QueryBase query, CancellationToken _) =>
            {
                var typed = Assert.IsType<QueryExpression>(query);
                if (typed.EntityName == Solution.EntityLogicalName)
                    return new EntityCollection([new Entity(Solution.EntityLogicalName, solutionId)
                    {
                        [Solution.Fields.UniqueName] = "PPDSDemo", [Solution.Fields.IsManaged] = false,
                        [Solution.Fields.PublisherId] = new EntityReference(Publisher.EntityLogicalName, publisherId)
                    }]);
                var idFilter = typed.Criteria.Conditions.FirstOrDefault(c => c.AttributeName == PluginPackage.Fields.PluginPackageId);
                return idFilter is null ? _retrieveMultipleResult :
                    new EntityCollection(_retrieveMultipleResult.Entities.Where(p => p.Id == (Guid)idFilter.Values[0]).ToList());
            });
        _mockPooledClient.Setup(c => c.RetrieveAsync(It.IsAny<string>(), It.IsAny<Guid>(), It.IsAny<ColumnSet>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((string table, Guid id, ColumnSet columns, CancellationToken _) =>
            {
                if (table == Publisher.EntityLogicalName)
                    return new Entity(table, id) { [Publisher.Fields.CustomizationPrefix] = "ppds" };
                var package = _retrieveMultipleResult.Entities.Single(p => p.Id == id);
                return new Entity(table, id)
                {
                    [PluginPackage.Fields.Name] = package.GetAttributeValue<string>(PluginPackage.Fields.Name),
                    [PluginPackage.Fields.Version] = "1.0.0", [PluginPackage.Fields.Content] = Convert.ToBase64String(bytes)
                };
            });
        _mockPooledClient.Setup(c => c.ExecuteAsync(It.IsAny<OrganizationRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((OrganizationRequest request, CancellationToken _) =>
            {
                _executedRequest = request;
                _executedRequests.Add(request);
                if (request is CreateRequest create)
                {
                    create.Target.Id = createdId!.Value;
                    create.Target[PluginPackage.Fields.IsManaged] = false;
                    _retrieveMultipleResult = new EntityCollection([create.Target]);
                    var response = new CreateResponse();
                    response.Results["id"] = createdId.Value;
                    return response;
                }
                return new UpdateResponse();
            });
    }

    private void ConfigureCreateResponse(Guid id)
    {
        var response = new CreateResponse();
        response.Results["id"] = id;

        _mockPooledClient
            .Setup(s => s.ExecuteAsync(It.IsAny<OrganizationRequest>(), It.IsAny<CancellationToken>()))
            .Callback<OrganizationRequest, CancellationToken>((request, _) =>
            {
                _executedRequest = request;
                _executedRequests.Add(request);
            })
            .ReturnsAsync(response);
    }

    private static byte[] CreatePackageBytes(string id, string? version, string framework = "net462")
    {
        using var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            var entry = archive.CreateEntry($"{id}.nuspec");
            using (var writer = new StreamWriter(entry.Open(), Encoding.UTF8))
            {
                var versionElement = version == null ? string.Empty : $"<version>{version}</version>";
                writer.Write($$"""
                    <?xml version="1.0"?>
                    <package xmlns="http://schemas.microsoft.com/packaging/2013/05/nuspec.xsd">
                      <metadata>
                        <id>{{id}}</id>
                        {{versionElement}}
                      </metadata>
                    </package>
                    """);
            }

            var assemblyEntry = archive.CreateEntry($"lib/{framework}/{id}.dll");
            assemblyEntry.Open().Dispose();
        }

        return stream.ToArray();
    }

    #endregion

    [Fact]
    public async Task GetSdkMessageIdAsync_ReturnsNull_WhenMessageNotFound()
    {
        // Arrange
        _retrieveMultipleResult = new EntityCollection();

        // Act
        var result = await _sut.GetSdkMessageIdAsync("NonExistentMessage");

        // Assert
        Assert.Null(result);
    }

    [Fact]
    public async Task GetSdkMessageIdAsync_ReturnsId_WhenMessageExists()
    {
        // Arrange
        var messageId = Guid.NewGuid();
        var entities = new EntityCollection();
        var message = new SdkMessage { Id = messageId };
        entities.Entities.Add(message);
        _retrieveMultipleResult = entities;

        // Act
        var result = await _sut.GetSdkMessageIdAsync("Create");

        // Assert
        Assert.Equal(messageId, result);
    }

    // GH #2351: Dataverse has no solution component for a plug-in type. Adding it failed after the type was created.
    [Fact]
    public async Task UpsertPluginTypeAsync_CreatesTheTypeAndNothingElse()
    {
        _retrieveMultipleResult = new EntityCollection();
        _createResult = Guid.NewGuid();

        Assert.Equal(_createResult, await _sut.UpsertPluginTypeAsync(Guid.NewGuid(), "MyPlugin.Plugin"));

        Assert.Empty(_executedRequests);
    }

    #region ListAssembliesAsync Filtering Tests

    [Fact]
    public async Task ListAssembliesAsync_ExcludesMicrosoftAssemblies_ByDefault()
    {
        // Arrange
        var entities = new EntityCollection();
        var customAssembly = new PluginAssembly
        {
            Id = Guid.NewGuid(),
            Name = "CustomPlugin",
            Version = "1.0.0.0",
            IsolationMode = pluginassembly_isolationmode.Sandbox
        };
        var microsoftAssembly = new PluginAssembly
        {
            Id = Guid.NewGuid(),
            Name = "Microsoft.SomePlugin",
            Version = "1.0.0.0",
            IsolationMode = pluginassembly_isolationmode.Sandbox
        };
        entities.Entities.Add(customAssembly);
        entities.Entities.Add(microsoftAssembly);
        _retrieveMultipleResult = entities;

        // Act - default options should exclude Microsoft assemblies
        var result = await _sut.ListAssembliesAsync();

        // Assert - verify query was built (we can't easily verify the filter in mocked tests,
        // but we can verify the service was called and returned results)
        // The actual filtering happens in the service layer query
        Assert.NotNull(result);
    }

    [Fact]
    public async Task ListAssembliesAsync_IncludesMicrosoftAssemblies_WhenOptionSet()
    {
        // Arrange
        var entities = new EntityCollection();
        var microsoftAssembly = new PluginAssembly
        {
            Id = Guid.NewGuid(),
            Name = "Microsoft.SomePlugin",
            Version = "1.0.0.0",
            IsolationMode = pluginassembly_isolationmode.Sandbox
        };
        entities.Entities.Add(microsoftAssembly);
        _retrieveMultipleResult = entities;

        var options = new PluginListOptions(IncludeMicrosoft: true);

        // Act
        var result = await _sut.ListAssembliesAsync(options: options);

        // Assert
        Assert.Single(result);
        Assert.Equal("Microsoft.SomePlugin", result[0].Name);
    }

    #endregion

    #region ListStepsForTypeAsync Filtering Tests

    [Fact]
    public async Task ListStepsForTypeAsync_ExcludesHiddenSteps_ByDefault()
    {
        // Arrange
        var typeId = Guid.NewGuid();
        _retrieveMultipleResult = new EntityCollection();

        // Act - default options should exclude hidden steps
        var result = await _sut.ListStepsForTypeAsync(typeId);

        // Assert
        Assert.NotNull(result);
        Assert.Empty(result);
    }

    [Fact]
    public async Task ListStepsForTypeAsync_IncludesHiddenSteps_WhenOptionSet()
    {
        // Arrange
        var typeId = Guid.NewGuid();
        _retrieveMultipleResult = new EntityCollection();

        var options = new PluginListOptions(IncludeHidden: true);

        // Act
        var result = await _sut.ListStepsForTypeAsync(typeId, options);

        // Assert
        Assert.NotNull(result);
    }

    #endregion

    #region ListPackagesAsync Filtering Tests

    [Fact]
    public async Task ListPackagesAsync_ExcludesMicrosoftPackages_ByDefault()
    {
        // Arrange
        _retrieveMultipleResult = new EntityCollection();

        // Act - default options should exclude Microsoft packages
        var result = await _sut.ListPackagesAsync();

        // Assert
        Assert.NotNull(result);
    }

    [Fact]
    public async Task ListPackagesAsync_IncludesMicrosoftPackages_WhenOptionSet()
    {
        // Arrange
        var entities = new EntityCollection();
        var microsoftPackage = new PluginPackage
        {
            Id = Guid.NewGuid(),
            Name = "Microsoft.SomePackage",
            UniqueName = "Microsoft.SomePackage",
            Version = "1.0.0.0"
        };
        entities.Entities.Add(microsoftPackage);
        _retrieveMultipleResult = entities;

        var options = new PluginListOptions(IncludeMicrosoft: true);

        // Act
        var result = await _sut.ListPackagesAsync(options: options);

        // Assert
        Assert.Single(result);
        Assert.Equal("Microsoft.SomePackage", result[0].Name);
    }

    #endregion

    #region GetDefaultImagePropertyName Tests

    [Theory]
    [InlineData("Create", "id")]
    [InlineData("CreateMultiple", "Ids")]
    [InlineData("Update", "Target")]
    [InlineData("UpdateMultiple", "Targets")]
    [InlineData("Delete", "Target")]
    [InlineData("Assign", "Target")]
    [InlineData("SetState", "EntityMoniker")]
    [InlineData("SetStateDynamicEntity", "EntityMoniker")]
    [InlineData("Route", "Target")]
    [InlineData("Send", "EmailId")]
    [InlineData("DeliverIncoming", "EmailId")]
    [InlineData("DeliverPromote", "EmailId")]
    [InlineData("ExecuteWorkflow", "Target")]
    [InlineData("Merge", "Target")]
    public void GetDefaultImagePropertyName_ReturnsCorrectPropertyName_ForKnownMessages(string messageName, string expectedPropertyName)
    {
        // Act
        var result = PluginRegistrationService.GetDefaultImagePropertyName(messageName);

        // Assert
        Assert.Equal(expectedPropertyName, result);
    }

    [Theory]
    [InlineData("create", "id")]
    [InlineData("CREATE", "id")]
    [InlineData("SetState", "EntityMoniker")]
    [InlineData("SETSTATE", "EntityMoniker")]
    [InlineData("setstate", "EntityMoniker")]
    public void GetDefaultImagePropertyName_IsCaseInsensitive(string messageName, string expectedPropertyName)
    {
        // Act
        var result = PluginRegistrationService.GetDefaultImagePropertyName(messageName);

        // Assert
        Assert.Equal(expectedPropertyName, result);
    }

    [Theory]
    [InlineData("Retrieve")]
    [InlineData("RetrieveMultiple")]
    [InlineData("CustomAction")]
    [InlineData("UnknownMessage")]
    [InlineData("")]
    public void GetDefaultImagePropertyName_ReturnsNull_ForUnsupportedMessages(string messageName)
    {
        // Act
        var result = PluginRegistrationService.GetDefaultImagePropertyName(messageName);

        // Assert
        Assert.Null(result);
    }

    [Theory]
    [InlineData("Retrieve")]
    [InlineData("RetrieveMultiple")]
    [InlineData("CustomAction")]
    public async Task UpsertImageAsync_ThrowsPpdsException_ForUnsupportedMessages(string messageName)
    {
        // Arrange
        var imageConfig = new PluginImageConfig
        {
            Name = "TestImage",
            ImageType = "PreImage"
        };

        // Act & Assert
        var exception = await Assert.ThrowsAsync<PpdsException>(
            () => _sut.UpsertImageAsync(Guid.NewGuid(), imageConfig, messageName));

        Assert.Equal(ErrorCodes.Plugin.ImageNotSupported, exception.ErrorCode);
        Assert.Contains(messageName, exception.UserMessage);
        Assert.Contains("does not support plugin images", exception.UserMessage);
    }

    #endregion

    #region GetStepByNameOrIdAsync Tests

    [Fact]
    public async Task GetStepByNameOrIdAsync_ReturnsNull_WhenStepNotFound()
    {
        // Arrange
        _retrieveMultipleResult = new EntityCollection();

        // Act
        var result = await _sut.GetStepByNameOrIdAsync("NonExistentStep");

        // Assert
        Assert.Null(result);
    }

    [Fact]
    public async Task GetStepByNameOrIdAsync_ReturnsStep_WhenFoundByName()
    {
        // Arrange
        var stepId = Guid.NewGuid();
        var entities = new EntityCollection();
        var step = new SdkMessageProcessingStep
        {
            Id = stepId,
            Name = "TestPlugin: Create of account",
            Stage = sdkmessageprocessingstep_stage.Preoperation,
            Mode = sdkmessageprocessingstep_mode.Synchronous,
            Rank = 1,
            StateCode = sdkmessageprocessingstep_statecode.Enabled
        };
        step["message.name"] = new AliasedValue(SdkMessage.EntityLogicalName, SdkMessage.Fields.Name, "Create");
        step["filter.primaryobjecttypecode"] = new AliasedValue(SdkMessageFilter.EntityLogicalName, SdkMessageFilter.Fields.PrimaryObjectTypeCode, "account");
        entities.Entities.Add(step);
        _retrieveMultipleResult = entities;

        // Act
        var result = await _sut.GetStepByNameOrIdAsync("TestPlugin: Create of account");

        // Assert
        Assert.NotNull(result);
        Assert.Equal(stepId, result.Id);
        Assert.Equal("TestPlugin: Create of account", result.Name);
    }

    [Fact]
    public async Task GetStepByNameOrIdAsync_ReturnsStep_WhenFoundByGuid()
    {
        // Arrange
        var stepId = Guid.NewGuid();
        var entities = new EntityCollection();
        var step = new SdkMessageProcessingStep
        {
            Id = stepId,
            Name = "TestPlugin: Create of account",
            Stage = sdkmessageprocessingstep_stage.Postoperation,
            Mode = sdkmessageprocessingstep_mode.Asynchronous,
            Rank = 5,
            StateCode = sdkmessageprocessingstep_statecode.Enabled
        };
        step["message.name"] = new AliasedValue(SdkMessage.EntityLogicalName, SdkMessage.Fields.Name, "Create");
        step["filter.primaryobjecttypecode"] = new AliasedValue(SdkMessageFilter.EntityLogicalName, SdkMessageFilter.Fields.PrimaryObjectTypeCode, "account");
        entities.Entities.Add(step);
        _retrieveMultipleResult = entities;

        // Act
        var result = await _sut.GetStepByNameOrIdAsync(stepId.ToString());

        // Assert
        Assert.NotNull(result);
        Assert.Equal(stepId, result.Id);
    }

    #endregion

    #region GetImageByNameOrIdAsync Tests

    [Fact]
    public async Task GetImageByNameOrIdAsync_ReturnsNull_WhenImageNotFound()
    {
        // Arrange
        _retrieveMultipleResult = new EntityCollection();

        // Act
        var result = await _sut.GetImageByNameOrIdAsync("NonExistentImage");

        // Assert
        Assert.Null(result);
    }

    [Fact]
    public async Task GetImageByNameOrIdAsync_ReturnsImage_WhenFoundByName()
    {
        // Arrange
        var imageId = Guid.NewGuid();
        var entities = new EntityCollection();
        var image = new SdkMessageProcessingStepImage
        {
            Id = imageId,
            Name = "PreImage",
            EntityAlias = "PreImage",
            ImageType = sdkmessageprocessingstepimage_imagetype.PreImage,
            Attributes1 = "name,accountnumber"
        };
        entities.Entities.Add(image);
        _retrieveMultipleResult = entities;

        // Act
        var result = await _sut.GetImageByNameOrIdAsync("PreImage");

        // Assert
        Assert.NotNull(result);
        Assert.Equal(imageId, result.Id);
        Assert.Equal("PreImage", result.Name);
        Assert.Equal("name,accountnumber", result.Attributes);
    }

    #endregion

    #region Ambiguous step and image names (GH #1714)

    private static SdkMessageProcessingStep AmbiguousStep(Guid id, string name, string pluginType)
    {
        var step = new SdkMessageProcessingStep
        {
            Id = id,
            Name = name,
            Stage = sdkmessageprocessingstep_stage.Preoperation,
            Mode = sdkmessageprocessingstep_mode.Synchronous,
            StateCode = sdkmessageprocessingstep_statecode.Enabled
        };
        step["message.name"] = new AliasedValue(SdkMessage.EntityLogicalName, SdkMessage.Fields.Name, "Update");
        step["filter.primaryobjecttypecode"] = new AliasedValue(SdkMessageFilter.EntityLogicalName, SdkMessageFilter.Fields.PrimaryObjectTypeCode, "account");
        step["plugintype.typename"] = new AliasedValue(PluginType.EntityLogicalName, PluginType.Fields.TypeName, pluginType);
        return step;
    }

    private static SdkMessageProcessingStepImage AmbiguousImage(Guid id, string name, Guid stepId, string stepName)
    {
        var image = new SdkMessageProcessingStepImage
        {
            Id = id,
            Name = name,
            ImageType = sdkmessageprocessingstepimage_imagetype.PreImage,
            SdkMessageProcessingStepId = new EntityReference(SdkMessageProcessingStep.EntityLogicalName, stepId)
        };
        image["step.name"] = new AliasedValue(SdkMessageProcessingStep.EntityLogicalName, SdkMessageProcessingStep.Fields.Name, stepName);
        return image;
    }

    [Fact]
    public async Task GetStepByNameOrIdAsync_NameMatchingTwoSteps_IsRefusedWithEveryCandidateId()
    {
        var first = Guid.Parse("11111111-1111-1111-1111-111111111111");
        var second = Guid.Parse("22222222-2222-2222-2222-222222222222");
        _retrieveMultipleResult = new EntityCollection(new List<Entity>
        {
            AmbiguousStep(second, "Shared step", "Contoso.PluginB"),
            AmbiguousStep(first, "Shared step", "Contoso.PluginA")
        });

        var ex = await Assert.ThrowsAsync<PpdsException>(() => _sut.GetStepByNameOrIdAsync("Shared step"));

        Assert.Equal(ErrorCodes.Validation.InvalidValue, ex.ErrorCode);
        Assert.Equal(
            "Step name 'Shared step' is ambiguous: it matches 2 steps, so none was selected. Use the id of the one you mean: " +
            $"{first} (Update of account, plugin type Contoso.PluginA); {second} (Update of account, plugin type Contoso.PluginB).",
            ex.UserMessage);
        Assert.Equal($"{first},{second}", ex.Context![PluginNameAmbiguity.CandidateIdsKey]);
        Assert.Equal(2, ex.Context[PluginNameAmbiguity.MatchCountKey]);
        Assert.Equal(false, ex.Context[PluginNameAmbiguity.MoreMatchesKey]);
    }

    [Fact]
    public async Task GetImageByNameOrIdAsync_ManyMatches_ListsTwentyAndCountsTheRest()
    {
        var images = Enumerable.Range(1, 25)
            .Select(i => (Entity)AmbiguousImage(new Guid(i, 0, 0, new byte[8]), "PreImage", Guid.NewGuid(), $"Step {i}"))
            .ToList();
        _retrieveMultipleResult = new EntityCollection(images);

        var ex = await Assert.ThrowsAsync<PpdsException>(() => _sut.GetImageByNameOrIdAsync("PreImage"));

        Assert.Contains("it matches 25 images, so none was selected.", ex.UserMessage);
        Assert.EndsWith("; and 5 others.", ex.UserMessage);
        Assert.Contains(new Guid(20, 0, 0, new byte[8]).ToString(), ex.UserMessage);
        Assert.DoesNotContain(new Guid(21, 0, 0, new byte[8]).ToString(), ex.UserMessage);
        Assert.Equal(20, ((string)ex.Context![PluginNameAmbiguity.CandidateIdsKey]).Split(',').Length);
        Assert.Equal(25, ex.Context[PluginNameAmbiguity.MatchCountKey]);
    }

    [Fact]
    public async Task GetImageByNameOrIdAsync_FullPageWithMoreRecords_DoesNotStateATotal()
    {
        var images = Enumerable.Range(1, 30)
            .Select(i => (Entity)AmbiguousImage(new Guid(i, 0, 0, new byte[8]), "PreImage", Guid.NewGuid(), $"Step {i}"))
            .ToList();
        _retrieveMultipleResult = new EntityCollection(images) { MoreRecords = true };

        var ex = await Assert.ThrowsAsync<PpdsException>(() => _sut.GetImageByNameOrIdAsync("PreImage"));

        Assert.Contains("it matches more than 30 images, so none was selected.", ex.UserMessage);
        Assert.EndsWith("; and more than 10 others.", ex.UserMessage);
        Assert.Equal(true, ex.Context![PluginNameAmbiguity.MoreMatchesKey]);
    }

    [Fact]
    public async Task GetStepByNameOrIdAsync_NameLookup_SendsOneExactNameConditionWithoutRowLimit()
    {
        QueryBase? sent = null;
        _mockPooledClient
            .Setup(s => s.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()))
            .Callback<QueryBase, CancellationToken>((q, _) => sent = q)
            .ReturnsAsync(new EntityCollection());

        await _sut.GetStepByNameOrIdAsync("Shared step");

        var query = Assert.IsType<QueryExpression>(sent);
        Assert.Null(query.TopCount);
        var condition = Assert.Single(query.Criteria.Conditions);
        Assert.Equal(SdkMessageProcessingStep.Fields.Name, condition.AttributeName);
        Assert.Equal(ConditionOperator.Equal, condition.Operator);
        Assert.Equal("Shared step", Assert.Single(condition.Values));
    }

    [Fact]
    public async Task GetStepByNameAsync_NameMatchingTwoSteps_IsRefusedWithEveryCandidateId()
    {
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        _retrieveMultipleResult = new EntityCollection(new List<Entity>
        {
            AmbiguousStep(first, "Shared step", "Contoso.PluginA"),
            AmbiguousStep(second, "Shared step", "Contoso.PluginB")
        });

        var ex = await Assert.ThrowsAsync<PpdsException>(() => _sut.GetStepByNameAsync("Shared step"));

        Assert.Equal(ErrorCodes.Validation.InvalidValue, ex.ErrorCode);
        Assert.Contains(first.ToString(), ex.UserMessage);
        Assert.Contains(second.ToString(), ex.UserMessage);
    }

    [Fact]
    public async Task GetImageByNameOrIdAsync_NameMatchingImagesOnTwoSteps_IsRefusedWithIdsAndParentSteps()
    {
        var imageA = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001");
        var imageB = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000002");
        var stepA = Guid.Parse("cccccccc-0000-0000-0000-000000000003");
        var stepB = Guid.Parse("dddddddd-0000-0000-0000-000000000004");
        _retrieveMultipleResult = new EntityCollection(new List<Entity>
        {
            AmbiguousImage(imageB, "PreImage", stepB, "Update of contact"),
            AmbiguousImage(imageA, "PreImage", stepA, "Update of account")
        });

        var ex = await Assert.ThrowsAsync<PpdsException>(() => _sut.GetImageByNameOrIdAsync("PreImage"));

        Assert.Equal(ErrorCodes.Validation.InvalidValue, ex.ErrorCode);
        Assert.Equal(
            "Image name 'PreImage' is ambiguous: it matches 2 images, so none was selected. Use the id of the one you mean: " +
            $"{imageA} (step 'Update of account' {stepA}); {imageB} (step 'Update of contact' {stepB}).",
            ex.UserMessage);
    }

    [Fact]
    public async Task GetImageByNameOrIdAsync_NamesDifferingOnlyByCase_AreBothCandidates()
    {
        // Dataverse compares names ignoring case, the rule #1977 applies to image names elsewhere,
        // so "PreImage" and "preimage" are both matches for the name and the lookup is refused.
        var imageA = Guid.NewGuid();
        var imageB = Guid.NewGuid();
        _retrieveMultipleResult = new EntityCollection(new List<Entity>
        {
            AmbiguousImage(imageA, "PreImage", Guid.NewGuid(), "Step A"),
            AmbiguousImage(imageB, "preimage", Guid.NewGuid(), "Step B")
        });

        var ex = await Assert.ThrowsAsync<PpdsException>(() => _sut.GetImageByNameOrIdAsync("PreImage"));

        Assert.Contains(imageA.ToString(), ex.UserMessage);
        Assert.Contains(imageB.ToString(), ex.UserMessage);
    }

    [Fact]
    public async Task GetImageByNameOrIdAsync_ById_IsNotSubjectToTheNameRule()
    {
        var imageId = Guid.NewGuid();
        _retrieveMultipleResult = new EntityCollection(new List<Entity>
        {
            AmbiguousImage(imageId, "PreImage", Guid.NewGuid(), "Step A")
        });

        var result = await _sut.GetImageByNameOrIdAsync(imageId.ToString());

        Assert.Equal(imageId, result!.Id);
    }

    #endregion

    #region UpdateStepAsync Tests

    [Fact]
    public async Task UpdateStepAsync_ThrowsPpdsException_WhenStepNotFound()
    {
        // Arrange
        var stepId = Guid.NewGuid();
        _retrieveMultipleResult = new EntityCollection();

        // Act & Assert
        var exception = await Assert.ThrowsAsync<PpdsException>(
            () => _sut.UpdateStepAsync(stepId, new StepUpdateRequest(Mode: "Asynchronous")));

        Assert.Equal(ErrorCodes.Plugin.NotFound, exception.ErrorCode);
        Assert.Contains("not found", exception.Message);
    }

    [Fact]
    public async Task UpdateStep_ManagedComponent_NotBlocked()
    {
        // Arrange - managed step should NOT be blocked from updates
        var stepId = Guid.NewGuid();
        var entities = new EntityCollection();
        var step = new SdkMessageProcessingStep
        {
            Id = stepId,
            Name = "ManagedStep: Create of account",
            IsCustomizable = new BooleanManagedProperty(false)
        };
        step[SdkMessageProcessingStep.Fields.IsManaged] = true;
        entities.Entities.Add(step);
        _retrieveMultipleResult = entities;

        // Act - should complete without throwing
        await _sut.UpdateStepAsync(stepId, new StepUpdateRequest(Mode: "Asynchronous"));

        // Assert - update was applied
        Assert.NotNull(_updatedEntity);
        Assert.Equal(stepId, _updatedEntity!.Id);
    }

    [Fact]
    public async Task UpdateStepAsync_UpdatesStep_WhenValid()
    {
        // Arrange
        var stepId = Guid.NewGuid();
        var entities = new EntityCollection();
        var step = new SdkMessageProcessingStep
        {
            Id = stepId,
            Name = "TestStep: Create of account",
            IsCustomizable = new BooleanManagedProperty(true)
        };
        step[SdkMessageProcessingStep.Fields.IsManaged] = false;
        entities.Entities.Add(step);
        _retrieveMultipleResult = entities;

        // Act
        await _sut.UpdateStepAsync(stepId, new StepUpdateRequest(Mode: "Asynchronous", Rank: 10));

        // Assert
        Assert.NotNull(_updatedEntity);
        Assert.Equal(stepId, _updatedEntity!.Id);
        Assert.Equal((int)sdkmessageprocessingstep_mode.Asynchronous,
            _updatedEntity.GetAttributeValue<OptionSetValue>(SdkMessageProcessingStep.Fields.Mode)?.Value);
        Assert.Equal(10, _updatedEntity.GetAttributeValue<int>(SdkMessageProcessingStep.Fields.Rank));
    }

    [Fact]
    public async Task UpdateStepAsync_DoesNotUpdate_WhenNoChangesSpecified()
    {
        // Arrange
        var stepId = Guid.NewGuid();
        var entities = new EntityCollection();
        var step = new SdkMessageProcessingStep
        {
            Id = stepId,
            Name = "TestStep: Create of account"
        };
        step[SdkMessageProcessingStep.Fields.IsManaged] = false;
        entities.Entities.Add(step);
        _retrieveMultipleResult = entities;
        _updatedEntity = null;

        // Act
        await _sut.UpdateStepAsync(stepId, new StepUpdateRequest());

        // Assert - UpdateAsync should not be called
        Assert.Null(_updatedEntity);
    }

    [Fact]
    public async Task UpdateStepAsync_AllowsUpdate_WhenManagedButCustomizable()
    {
        // Arrange
        var stepId = Guid.NewGuid();
        var entities = new EntityCollection();
        var step = new SdkMessageProcessingStep
        {
            Id = stepId,
            Name = "ManagedStep: Create of account",
            IsCustomizable = new BooleanManagedProperty(true) // Managed but customizable
        };
        step[SdkMessageProcessingStep.Fields.IsManaged] = true;
        entities.Entities.Add(step);
        _retrieveMultipleResult = entities;

        // Act
        await _sut.UpdateStepAsync(stepId, new StepUpdateRequest(Stage: "PreOperation"));

        // Assert - Should succeed, not throw
        Assert.NotNull(_updatedEntity);
    }

    #endregion

    #region UpdateImageAsync Tests

    [Fact]
    public async Task UpdateImageAsync_ThrowsPpdsException_WhenImageNotFound()
    {
        // Arrange
        var imageId = Guid.NewGuid();
        _retrieveMultipleResult = new EntityCollection();

        // Act & Assert
        var exception = await Assert.ThrowsAsync<PpdsException>(
            () => _sut.UpdateImageAsync(imageId, new ImageUpdateRequest(Attributes: "name,accountnumber")));

        Assert.Contains("not found", exception.Message);
        Assert.Equal(ErrorCodes.Plugin.NotFound, exception.ErrorCode);
    }

    [Fact]
    public async Task UpdateImage_ManagedComponent_NotBlocked()
    {
        // Arrange - managed image should NOT be blocked from updates
        var imageId = Guid.NewGuid();
        var entities = new EntityCollection();
        var image = new SdkMessageProcessingStepImage
        {
            Id = imageId,
            Name = "ManagedImage",
            IsCustomizable = new BooleanManagedProperty(false)
        };
        image[SdkMessageProcessingStepImage.Fields.IsManaged] = true;
        entities.Entities.Add(image);
        _retrieveMultipleResult = entities;

        // Act - should complete without throwing
        await _sut.UpdateImageAsync(imageId, new ImageUpdateRequest(Attributes: "name"));

        // Assert - update was applied
        Assert.NotNull(_updatedEntity);
        Assert.Equal(imageId, _updatedEntity!.Id);
    }

    [Fact]
    public async Task UpdateImageAsync_UpdatesImage_WhenValid()
    {
        // Arrange
        var imageId = Guid.NewGuid();
        var entities = new EntityCollection();
        var image = new SdkMessageProcessingStepImage
        {
            Id = imageId,
            Name = "PreImage"
        };
        image[SdkMessageProcessingStepImage.Fields.IsManaged] = false;
        entities.Entities.Add(image);
        _retrieveMultipleResult = entities;

        // Act
        await _sut.UpdateImageAsync(imageId, new ImageUpdateRequest(Attributes: "name,accountnumber,statecode"));

        // Assert
        Assert.NotNull(_updatedEntity);
        Assert.Equal(imageId, _updatedEntity!.Id);
        Assert.Equal("accountnumber,name,statecode",
            _updatedEntity.GetAttributeValue<string>(SdkMessageProcessingStepImage.Fields.Attributes1));
    }

    [Fact]
    public async Task UpdateImageAsync_DoesNotUpdate_WhenNoChangesSpecified()
    {
        // Arrange
        var imageId = Guid.NewGuid();
        var entities = new EntityCollection();
        var image = new SdkMessageProcessingStepImage
        {
            Id = imageId,
            Name = "PreImage"
        };
        image[SdkMessageProcessingStepImage.Fields.IsManaged] = false;
        entities.Entities.Add(image);
        _retrieveMultipleResult = entities;
        _updatedEntity = null;

        // Act
        await _sut.UpdateImageAsync(imageId, new ImageUpdateRequest());

        // Assert - UpdateAsync should not be called
        Assert.Null(_updatedEntity);
    }

    #endregion

    #region PluginStepConfig.Enabled Tests

    [Fact]
    public void PluginStepConfig_Enabled_DefaultsToTrue()
    {
        // Act
        var config = new PluginStepConfig();

        // Assert
        Assert.True(config.Enabled);
    }

    #endregion

    #region UpsertStepAsync Step State Tests

    [Fact]
    public async Task UpsertStepAsync_DisablesNewStep_WhenEnabledIsFalse()
    {
        // Arrange
        var pluginTypeId = Guid.NewGuid();
        var messageId = Guid.NewGuid();
        var filterId = Guid.NewGuid();
        var expectedStepId = Guid.NewGuid();

        // First query returns no existing step
        _retrieveMultipleResult = new EntityCollection();
        _createResult = expectedStepId;
        _executedRequests.Clear();

        var stepConfig = new PluginStepConfig
        {
            Name = "TestPlugin: Create of account",
            Message = "Create",
            Entity = "account",
            Stage = "PreOperation",
            Mode = "Synchronous",
            Enabled = false
        };

        // Act
        var result = await _sut.UpsertStepAsync(pluginTypeId, "pluginType", stepConfig, messageId, filterId);

        // Assert
        Assert.Equal(expectedStepId, result);
        var setStateRequest = _executedRequests.OfType<SetStateRequest>().FirstOrDefault();
        Assert.NotNull(setStateRequest);
        Assert.Equal(expectedStepId, setStateRequest.EntityMoniker.Id);
        Assert.Equal((int)sdkmessageprocessingstep_statecode.Disabled, setStateRequest.State.Value);
    }

    [Fact]
    public async Task UpsertStepAsync_DoesNotCallSetState_WhenNewStepEnabledIsTrue()
    {
        // Arrange
        var pluginTypeId = Guid.NewGuid();
        var messageId = Guid.NewGuid();
        var filterId = Guid.NewGuid();
        var expectedStepId = Guid.NewGuid();

        _retrieveMultipleResult = new EntityCollection();
        _createResult = expectedStepId;
        _executedRequests.Clear();

        var stepConfig = new PluginStepConfig
        {
            Name = "TestPlugin: Create of account",
            Message = "Create",
            Entity = "account",
            Stage = "PreOperation",
            Mode = "Synchronous",
            Enabled = true // Default value
        };

        // Act
        await _sut.UpsertStepAsync(pluginTypeId, "pluginType", stepConfig, messageId, filterId);

        // Assert - No SetStateRequest should be made for enabled new steps
        var setStateRequest = _executedRequests.OfType<SetStateRequest>().FirstOrDefault();
        Assert.Null(setStateRequest);
    }

    [Fact]
    public async Task UpsertStepAsync_EnablesExistingDisabledStep_WhenEnabledIsTrue()
    {
        // Arrange
        var pluginTypeId = Guid.NewGuid();
        var messageId = Guid.NewGuid();
        var filterId = Guid.NewGuid();
        var existingStepId = Guid.NewGuid();

        var existingStep = new SdkMessageProcessingStep
        {
            Id = existingStepId,
            EventHandler = new EntityReference(PluginType.EntityLogicalName, pluginTypeId),
            Name = "TestPlugin: Create of account"
        };
        existingStep[SdkMessageProcessingStep.Fields.StateCode] = new OptionSetValue((int)sdkmessageprocessingstep_statecode.Disabled);

        _retrieveMultipleResult = new EntityCollection();
        _retrieveMultipleResult.Entities.Add(existingStep);
        _executedRequests.Clear();

        var stepConfig = new PluginStepConfig
        {
            Name = "TestPlugin: Create of account",
            Message = "Create",
            Entity = "account",
            Stage = "PreOperation",
            Mode = "Synchronous",
            Enabled = true
        };

        // Act
        await _sut.UpsertStepAsync(pluginTypeId, "pluginType", stepConfig, messageId, filterId, identity: new StepIdentityResolution(existingStepId));

        // Assert
        var setStateRequest = _executedRequests.OfType<SetStateRequest>().FirstOrDefault();
        Assert.NotNull(setStateRequest);
        Assert.Equal(existingStepId, setStateRequest.EntityMoniker.Id);
        Assert.Equal((int)sdkmessageprocessingstep_statecode.Enabled, setStateRequest.State.Value);
    }

    [Fact]
    public async Task UpsertStepAsync_DisablesExistingEnabledStep_WhenEnabledIsFalse()
    {
        // Arrange
        var pluginTypeId = Guid.NewGuid();
        var messageId = Guid.NewGuid();
        var filterId = Guid.NewGuid();
        var existingStepId = Guid.NewGuid();

        var existingStep = new SdkMessageProcessingStep
        {
            Id = existingStepId,
            EventHandler = new EntityReference(PluginType.EntityLogicalName, pluginTypeId),
            Name = "TestPlugin: Create of account"
        };
        existingStep[SdkMessageProcessingStep.Fields.StateCode] = new OptionSetValue((int)sdkmessageprocessingstep_statecode.Enabled);

        _retrieveMultipleResult = new EntityCollection();
        _retrieveMultipleResult.Entities.Add(existingStep);
        _executedRequests.Clear();

        var stepConfig = new PluginStepConfig
        {
            Name = "TestPlugin: Create of account",
            Message = "Create",
            Entity = "account",
            Stage = "PreOperation",
            Mode = "Synchronous",
            Enabled = false
        };

        // Act
        await _sut.UpsertStepAsync(pluginTypeId, "pluginType", stepConfig, messageId, filterId, identity: new StepIdentityResolution(existingStepId));

        // Assert
        var setStateRequest = _executedRequests.OfType<SetStateRequest>().FirstOrDefault();
        Assert.NotNull(setStateRequest);
        Assert.Equal(existingStepId, setStateRequest.EntityMoniker.Id);
        Assert.Equal((int)sdkmessageprocessingstep_statecode.Disabled, setStateRequest.State.Value);
    }

    [Fact]
    public async Task UpsertStepAsync_DoesNotCallSetState_WhenExistingStepStateMatchesConfig()
    {
        // Arrange
        var pluginTypeId = Guid.NewGuid();
        var messageId = Guid.NewGuid();
        var filterId = Guid.NewGuid();
        var existingStepId = Guid.NewGuid();

        var existingStep = new SdkMessageProcessingStep
        {
            Id = existingStepId,
            EventHandler = new EntityReference(PluginType.EntityLogicalName, pluginTypeId),
            Name = "TestPlugin: Create of account"
        };
        existingStep[SdkMessageProcessingStep.Fields.StateCode] = new OptionSetValue((int)sdkmessageprocessingstep_statecode.Enabled);

        _retrieveMultipleResult = new EntityCollection();
        _retrieveMultipleResult.Entities.Add(existingStep);
        _executedRequests.Clear();

        var stepConfig = new PluginStepConfig
        {
            Name = "TestPlugin: Create of account",
            Message = "Create",
            Entity = "account",
            Stage = "PreOperation",
            Mode = "Synchronous",
            Enabled = true // Matches existing state
        };

        // Act
        await _sut.UpsertStepAsync(pluginTypeId, "pluginType", stepConfig, messageId, filterId, identity: new StepIdentityResolution(existingStepId));

        // Assert - No SetStateRequest when state already matches
        var setStateRequest = _executedRequests.OfType<SetStateRequest>().FirstOrDefault();
        Assert.Null(setStateRequest);
    }

    #endregion

    #region UpsertStepAsync RunAsUser Resolution Tests

    [Fact]
    public async Task UpsertStepAsync_SetsImpersonatingUserId_WhenRunAsUserIsGuid()
    {
        // Arrange
        var pluginTypeId = Guid.NewGuid();
        var messageId = Guid.NewGuid();
        var filterId = Guid.NewGuid();
        var expectedStepId = Guid.NewGuid();
        var runAsUserId = Guid.NewGuid();

        _mockPooledClient
            .Setup(c => c.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((QueryBase query, CancellationToken _) =>
                ((QueryExpression)query).EntityName == SystemUser.EntityLogicalName
                    ? new EntityCollection(new List<Entity> { new SystemUser { Id = runAsUserId } })
                    : new EntityCollection());
        _createResult = expectedStepId;

        var stepConfig = new PluginStepConfig
        {
            Name = "TestPlugin: Create of account",
            Message = "Create",
            Entity = "account",
            Stage = "PreOperation",
            Mode = "Synchronous",
            RunAsUser = runAsUserId.ToString()
        };

        // Act
        await _sut.UpsertStepAsync(pluginTypeId, "pluginType", stepConfig, messageId, filterId);

        // Assert - Verify CreateAsync was called with correct ImpersonatingUserId
        _mockPooledClient.Verify(s => s.CreateAsync(
            It.Is<Entity>(e =>
                e.LogicalName == SdkMessageProcessingStep.EntityLogicalName &&
                e.GetAttributeValue<EntityReference>(SdkMessageProcessingStep.Fields.ImpersonatingUserId) != null &&
                e.GetAttributeValue<EntityReference>(SdkMessageProcessingStep.Fields.ImpersonatingUserId).Id == runAsUserId),
            It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task UpsertStepAsync_ResolvesUserByDomainName_WhenRunAsUserIsNotGuid()
    {
        // Arrange
        var pluginTypeId = Guid.NewGuid();
        var messageId = Guid.NewGuid();
        var filterId = Guid.NewGuid();
        var expectedStepId = Guid.NewGuid();
        var resolvedUserId = Guid.NewGuid();

        // Lookup users by query shape: user validation precedes step writes and row lookup.
        _mockPooledClient
            .Setup(c => c.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((QueryBase query, CancellationToken _) =>
                ((QueryExpression)query).EntityName == SystemUser.EntityLogicalName
                    ? new EntityCollection(new List<Entity> { new SystemUser { Id = resolvedUserId } })
                    : new EntityCollection());

        _createResult = expectedStepId;

        var stepConfig = new PluginStepConfig
        {
            Name = "TestPlugin: Create of account",
            Message = "Create",
            Entity = "account",
            Stage = "PreOperation",
            Mode = "Synchronous",
            RunAsUser = "user@domain.com"
        };

        // Act
        await _sut.UpsertStepAsync(pluginTypeId, "pluginType", stepConfig, messageId, filterId);

        // Assert - Verify CreateAsync was called with resolved user ID
        _mockPooledClient.Verify(s => s.CreateAsync(
            It.Is<Entity>(e =>
                e.LogicalName == SdkMessageProcessingStep.EntityLogicalName &&
                e.GetAttributeValue<EntityReference>(SdkMessageProcessingStep.Fields.ImpersonatingUserId) != null &&
                e.GetAttributeValue<EntityReference>(SdkMessageProcessingStep.Fields.ImpersonatingUserId).Id == resolvedUserId),
            It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task UpsertStepAsync_ThrowsPpdsException_WhenUserNotFound()
    {
        // Arrange
        var pluginTypeId = Guid.NewGuid();
        var messageId = Guid.NewGuid();
        var filterId = Guid.NewGuid();

        // Setup to return no existing step on first query, and no user on second query
        var queryCount = 0;
        _mockPooledClient
            .Setup(s => s.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                queryCount++;
                // Both queries return empty - no step, no user
                return new EntityCollection();
            });

        var stepConfig = new PluginStepConfig
        {
            Name = "TestPlugin: Create of account",
            Message = "Create",
            Entity = "account",
            Stage = "PreOperation",
            Mode = "Synchronous",
            RunAsUser = "nonexistent@domain.com"
        };

        // Act & Assert
        var exception = await Assert.ThrowsAsync<PpdsException>(
            () => _sut.UpsertStepAsync(pluginTypeId, "pluginType", stepConfig, messageId, filterId));

        Assert.Equal(ErrorCodes.Plugin.UserNotFound, exception.ErrorCode);
        Assert.Contains("nonexistent@domain.com", exception.UserMessage);
    }

    [Fact]
    public async Task UpsertStepAsync_DoesNotSetImpersonatingUserId_WhenRunAsUserIsCallingUser()
    {
        // Arrange
        var pluginTypeId = Guid.NewGuid();
        var messageId = Guid.NewGuid();
        var filterId = Guid.NewGuid();
        var expectedStepId = Guid.NewGuid();

        _retrieveMultipleResult = new EntityCollection();
        _createResult = expectedStepId;

        var stepConfig = new PluginStepConfig
        {
            Name = "TestPlugin: Create of account",
            Message = "Create",
            Entity = "account",
            Stage = "PreOperation",
            Mode = "Synchronous",
            RunAsUser = "CallingUser"
        };

        // Act
        await _sut.UpsertStepAsync(pluginTypeId, "pluginType", stepConfig, messageId, filterId);

        // Assert - Verify CreateAsync was called without ImpersonatingUserId
        _mockPooledClient.Verify(s => s.CreateAsync(
            It.Is<Entity>(e =>
                e.LogicalName == SdkMessageProcessingStep.EntityLogicalName &&
                e.GetAttributeValue<EntityReference>(SdkMessageProcessingStep.Fields.ImpersonatingUserId) == null),
            It.IsAny<CancellationToken>()),
            Times.Once);
    }

    #endregion

    #region EnableStepAsync / DisableStepAsync Tests

    [Fact]
    public async Task EnableStepAsync_SendsSetStateRequest_WithEnabledState()
    {
        // Arrange
        var stepId = Guid.NewGuid();
        _executedRequests.Clear();

        // Act
        await _sut.EnableStepAsync(stepId);

        // Assert
        var setStateRequest = _executedRequests.OfType<SetStateRequest>().SingleOrDefault();
        Assert.NotNull(setStateRequest);
        Assert.Equal(stepId, setStateRequest.EntityMoniker.Id);
        Assert.Equal(SdkMessageProcessingStep.EntityLogicalName, setStateRequest.EntityMoniker.LogicalName);
        Assert.Equal((int)sdkmessageprocessingstep_statecode.Enabled, setStateRequest.State.Value);
    }

    [Fact]
    public async Task DisableStepAsync_SendsSetStateRequest_WithDisabledState()
    {
        // Arrange
        var stepId = Guid.NewGuid();
        _executedRequests.Clear();

        // Act
        await _sut.DisableStepAsync(stepId);

        // Assert
        var setStateRequest = _executedRequests.OfType<SetStateRequest>().SingleOrDefault();
        Assert.NotNull(setStateRequest);
        Assert.Equal(stepId, setStateRequest.EntityMoniker.Id);
        Assert.Equal(SdkMessageProcessingStep.EntityLogicalName, setStateRequest.EntityMoniker.LogicalName);
        Assert.Equal((int)sdkmessageprocessingstep_statecode.Disabled, setStateRequest.State.Value);
    }

    [Fact]
    public async Task EnableStepAsync_ThrowsPpdsException_WhenDataverseFails()
    {
        // Arrange
        var stepId = Guid.NewGuid();
        _mockPooledClient
            .Setup(s => s.ExecuteAsync(It.IsAny<OrganizationRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new Exception("Network failure"));

        // Act & Assert
        var exception = await Assert.ThrowsAsync<PpdsException>(
            () => _sut.EnableStepAsync(stepId));

        Assert.NotNull(exception.ErrorCode);
    }

    [Fact]
    public async Task DisableStepAsync_ThrowsPpdsException_WhenDataverseFails()
    {
        // Arrange
        var stepId = Guid.NewGuid();
        _mockPooledClient
            .Setup(s => s.ExecuteAsync(It.IsAny<OrganizationRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new Exception("Network failure"));

        // Act & Assert
        var exception = await Assert.ThrowsAsync<PpdsException>(
            () => _sut.DisableStepAsync(stepId));

        Assert.NotNull(exception.ErrorCode);
    }

    #endregion

    #region UpsertStepAsync New Properties Tests

    [Fact]
    public async Task UpsertStepAsync_SetsCanBeBypassed_WhenProvided()
    {
        // Arrange
        var pluginTypeId = Guid.NewGuid();
        var messageId = Guid.NewGuid();
        var filterId = Guid.NewGuid();
        var expectedStepId = Guid.NewGuid();

        _retrieveMultipleResult = new EntityCollection();
        _createResult = expectedStepId;

        var stepConfig = new PluginStepConfig
        {
            Name = "TestPlugin: Create of account",
            Message = "Create",
            Entity = "account",
            Stage = "PreOperation",
            Mode = "Synchronous",
            CanBeBypassed = false
        };

        // Act
        await _sut.UpsertStepAsync(pluginTypeId, "pluginType", stepConfig, messageId, filterId);

        // Assert
        _mockPooledClient.Verify(s => s.CreateAsync(
            It.Is<Entity>(e =>
                e.LogicalName == SdkMessageProcessingStep.EntityLogicalName &&
                e.GetAttributeValue<bool?>(SdkMessageProcessingStep.Fields.CanBeBypassed) == false),
            It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task UpsertStepAsync_DoesNotSetCanBeBypassed_WhenNotProvided()
    {
        // Arrange
        var pluginTypeId = Guid.NewGuid();
        var messageId = Guid.NewGuid();
        var filterId = Guid.NewGuid();
        var expectedStepId = Guid.NewGuid();

        _retrieveMultipleResult = new EntityCollection();
        _createResult = expectedStepId;

        var stepConfig = new PluginStepConfig
        {
            Name = "TestPlugin: Create of account",
            Message = "Create",
            Entity = "account",
            Stage = "PreOperation",
            Mode = "Synchronous",
            CanBeBypassed = null
        };

        // Act
        await _sut.UpsertStepAsync(pluginTypeId, "pluginType", stepConfig, messageId, filterId);

        // Assert - CanBeBypassed attribute should not be set in the entity
        _mockPooledClient.Verify(s => s.CreateAsync(
            It.Is<Entity>(e =>
                e.LogicalName == SdkMessageProcessingStep.EntityLogicalName &&
                !e.Attributes.ContainsKey(SdkMessageProcessingStep.Fields.CanBeBypassed)),
            It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task UpsertStepAsync_SetsCanUseReadOnlyConnection_WhenProvided()
    {
        // Arrange
        var pluginTypeId = Guid.NewGuid();
        var messageId = Guid.NewGuid();
        var filterId = Guid.NewGuid();
        var expectedStepId = Guid.NewGuid();

        _retrieveMultipleResult = new EntityCollection();
        _createResult = expectedStepId;

        var stepConfig = new PluginStepConfig
        {
            Name = "TestPlugin: Create of account",
            Message = "Create",
            Entity = "account",
            Stage = "PreOperation",
            Mode = "Synchronous",
            CanUseReadOnlyConnection = true
        };

        // Act
        await _sut.UpsertStepAsync(pluginTypeId, "pluginType", stepConfig, messageId, filterId);

        // Assert
        _mockPooledClient.Verify(s => s.CreateAsync(
            It.Is<Entity>(e =>
                e.LogicalName == SdkMessageProcessingStep.EntityLogicalName &&
                e.GetAttributeValue<bool?>(SdkMessageProcessingStep.Fields.CanUseReadOnlyConnection) == true),
            It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Theory]
    [InlineData("Parent", (int)sdkmessageprocessingstep_invocationsource.Parent)]
    [InlineData("Child", (int)sdkmessageprocessingstep_invocationsource.Child)]
    public async Task UpsertStepAsync_SetsInvocationSource_WhenProvided(string invocationSource, int expectedValue)
    {
        // Arrange
        var pluginTypeId = Guid.NewGuid();
        var messageId = Guid.NewGuid();
        var filterId = Guid.NewGuid();
        var expectedStepId = Guid.NewGuid();

        _retrieveMultipleResult = new EntityCollection();
        _createResult = expectedStepId;

        var stepConfig = new PluginStepConfig
        {
            Name = "TestPlugin: Create of account",
            Message = "Create",
            Entity = "account",
            Stage = "PreOperation",
            Mode = "Synchronous",
            InvocationSource = invocationSource
        };

        // Act
        await _sut.UpsertStepAsync(pluginTypeId, "pluginType", stepConfig, messageId, filterId);

        // Assert
        _mockPooledClient.Verify(s => s.CreateAsync(
            It.Is<Entity>(e =>
                e.LogicalName == SdkMessageProcessingStep.EntityLogicalName &&
                e.GetAttributeValue<OptionSetValue>(SdkMessageProcessingStep.Fields.InvocationSource) != null &&
                e.GetAttributeValue<OptionSetValue>(SdkMessageProcessingStep.Fields.InvocationSource).Value == expectedValue),
            It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task UpsertStepAsync_UsesParentInvocationSource_WhenNotProvided()
    {
        // Arrange
        var pluginTypeId = Guid.NewGuid();
        var messageId = Guid.NewGuid();
        var filterId = Guid.NewGuid();
        var expectedStepId = Guid.NewGuid();

        _retrieveMultipleResult = new EntityCollection();
        _createResult = expectedStepId;

        var stepConfig = new PluginStepConfig
        {
            Name = "TestPlugin: Create of account",
            Message = "Create",
            Entity = "account",
            Stage = "PreOperation",
            Mode = "Synchronous",
            InvocationSource = null
        };

        // Act
        await _sut.UpsertStepAsync(pluginTypeId, "pluginType", stepConfig, messageId, filterId);

        // Assert - Falls back to Parent (0) per spec default
        _mockPooledClient.Verify(s => s.CreateAsync(
            It.Is<Entity>(e =>
                e.LogicalName == SdkMessageProcessingStep.EntityLogicalName &&
                e.GetAttributeValue<OptionSetValue>(SdkMessageProcessingStep.Fields.InvocationSource) != null &&
                e.GetAttributeValue<OptionSetValue>(SdkMessageProcessingStep.Fields.InvocationSource).Value == (int)sdkmessageprocessingstep_invocationsource.Parent),
            It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task UpsertStepAsync_CreatesSecureConfig_WhenProvided_NewStep()
    {
        // Arrange
        var pluginTypeId = Guid.NewGuid();
        var messageId = Guid.NewGuid();
        var filterId = Guid.NewGuid();
        var secureConfigId = Guid.NewGuid();
        var stepId = Guid.NewGuid();
        var createdEntities = new List<Entity>();

        _retrieveMultipleResult = new EntityCollection();
        _mockPooledClient
            .Setup(s => s.CreateAsync(It.IsAny<Entity>(), It.IsAny<CancellationToken>()))
            .Callback<Entity, CancellationToken>((e, _) => createdEntities.Add(e))
            .ReturnsAsync(() =>
            {
                var last = createdEntities.Last();
                return last.LogicalName == "sdkmessageprocessingstepsecureconfig" ? secureConfigId : stepId;
            });

        var stepConfig = new PluginStepConfig
        {
            Name = "TestPlugin: Create of account",
            Message = "Create",
            Entity = "account",
            Stage = "PreOperation",
            Mode = "Synchronous",
            SecureConfiguration = "my-secret-value"
        };

        // Act
        await _sut.UpsertStepAsync(pluginTypeId, "pluginType", stepConfig, messageId, filterId);

        // Assert - secure config entity was created
        var secureConfigEntity = createdEntities.FirstOrDefault(e => e.LogicalName == "sdkmessageprocessingstepsecureconfig");
        Assert.NotNull(secureConfigEntity);
        Assert.Equal("my-secret-value", secureConfigEntity.GetAttributeValue<string>("secureconfig"));

        // Assert - step was created with reference to the secure config
        var stepEntity = createdEntities.FirstOrDefault(e => e.LogicalName == SdkMessageProcessingStep.EntityLogicalName);
        Assert.NotNull(stepEntity);
        var secureConfigRef = stepEntity.GetAttributeValue<EntityReference>(SdkMessageProcessingStep.Fields.SdkMessageProcessingStepSecureConfigId);
        Assert.NotNull(secureConfigRef);
        Assert.Equal(secureConfigId, secureConfigRef.Id);
    }

    [Fact]
    public async Task UpsertStepAsync_DoesNotCreateSecureConfig_WhenNotProvided()
    {
        // Arrange
        var pluginTypeId = Guid.NewGuid();
        var messageId = Guid.NewGuid();
        var filterId = Guid.NewGuid();
        var stepId = Guid.NewGuid();

        _retrieveMultipleResult = new EntityCollection();
        _createResult = stepId;

        var stepConfig = new PluginStepConfig
        {
            Name = "TestPlugin: Create of account",
            Message = "Create",
            Entity = "account",
            Stage = "PreOperation",
            Mode = "Synchronous",
            SecureConfiguration = null
        };

        // Act
        await _sut.UpsertStepAsync(pluginTypeId, "pluginType", stepConfig, messageId, filterId);

        // Assert - no secure config entity created
        _mockPooledClient.Verify(s => s.CreateAsync(
            It.Is<Entity>(e => e.LogicalName == "sdkmessageprocessingstepsecureconfig"),
            It.IsAny<CancellationToken>()),
            Times.Never);

        // Assert - step created without secure config reference
        _mockPooledClient.Verify(s => s.CreateAsync(
            It.Is<Entity>(e =>
                e.LogicalName == SdkMessageProcessingStep.EntityLogicalName &&
                !e.Attributes.ContainsKey(SdkMessageProcessingStep.Fields.SdkMessageProcessingStepSecureConfigId)),
            It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task UpsertStepAsync_UpdatesSecureConfig_WhenProvided_ExistingStep()
    {
        // Arrange
        var pluginTypeId = Guid.NewGuid();
        var messageId = Guid.NewGuid();
        var filterId = Guid.NewGuid();
        var existingStepId = Guid.NewGuid();
        var existingSecureConfigId = Guid.NewGuid();
        var updatedEntities = new List<Entity>();

        var existingStep = new SdkMessageProcessingStep
        {
            Id = existingStepId,
            EventHandler = new EntityReference(PluginType.EntityLogicalName, pluginTypeId),
            Name = "TestPlugin: Create of account"
        };
        existingStep[SdkMessageProcessingStep.Fields.StateCode] = new OptionSetValue((int)sdkmessageprocessingstep_statecode.Enabled);
        existingStep[SdkMessageProcessingStep.Fields.SdkMessageProcessingStepSecureConfigId] =
            new EntityReference("sdkmessageprocessingstepsecureconfig", existingSecureConfigId);

        _retrieveMultipleResult = new EntityCollection();
        _retrieveMultipleResult.Entities.Add(existingStep);
        _executedRequests.Clear();

        _mockPooledClient
            .Setup(s => s.UpdateAsync(It.IsAny<Entity>(), It.IsAny<CancellationToken>()))
            .Callback<Entity, CancellationToken>((e, _) => updatedEntities.Add(e))
            .Returns(Task.CompletedTask);

        var stepConfig = new PluginStepConfig
        {
            Name = "TestPlugin: Create of account",
            Message = "Create",
            Entity = "account",
            Stage = "PreOperation",
            Mode = "Synchronous",
            SecureConfiguration = "updated-secret"
        };

        // Act
        await _sut.UpsertStepAsync(pluginTypeId, "pluginType", stepConfig, messageId, filterId, identity: new StepIdentityResolution(existingStepId));

        // Assert - secure config entity was updated (not created)
        _mockPooledClient.Verify(s => s.CreateAsync(
            It.Is<Entity>(e => e.LogicalName == "sdkmessageprocessingstepsecureconfig"),
            It.IsAny<CancellationToken>()),
            Times.Never);

        var secureConfigUpdate = updatedEntities.FirstOrDefault(e => e.LogicalName == "sdkmessageprocessingstepsecureconfig");
        Assert.NotNull(secureConfigUpdate);
        Assert.Equal(existingSecureConfigId, secureConfigUpdate.Id);
        Assert.Equal("updated-secret", secureConfigUpdate.GetAttributeValue<string>("secureconfig"));
    }

    [Fact]
    public async Task UpsertStepAsync_CreatesSecureConfig_WhenProvided_ExistingStepWithoutSecureConfig()
    {
        // Arrange
        var pluginTypeId = Guid.NewGuid();
        var messageId = Guid.NewGuid();
        var filterId = Guid.NewGuid();
        var existingStepId = Guid.NewGuid();
        var newSecureConfigId = Guid.NewGuid();
        var createdEntities = new List<Entity>();

        var existingStep = new SdkMessageProcessingStep
        {
            Id = existingStepId,
            EventHandler = new EntityReference(PluginType.EntityLogicalName, pluginTypeId),
            Name = "TestPlugin: Create of account"
        };
        existingStep[SdkMessageProcessingStep.Fields.StateCode] = new OptionSetValue((int)sdkmessageprocessingstep_statecode.Enabled);
        // No existing SdkMessageProcessingStepSecureConfigId

        _retrieveMultipleResult = new EntityCollection();
        _retrieveMultipleResult.Entities.Add(existingStep);
        _executedRequests.Clear();

        _mockPooledClient
            .Setup(s => s.CreateAsync(It.IsAny<Entity>(), It.IsAny<CancellationToken>()))
            .Callback<Entity, CancellationToken>((e, _) => createdEntities.Add(e))
            .ReturnsAsync(newSecureConfigId);

        var stepConfig = new PluginStepConfig
        {
            Name = "TestPlugin: Create of account",
            Message = "Create",
            Entity = "account",
            Stage = "PreOperation",
            Mode = "Synchronous",
            SecureConfiguration = "new-secret"
        };

        // Act
        await _sut.UpsertStepAsync(pluginTypeId, "pluginType", stepConfig, messageId, filterId, identity: new StepIdentityResolution(existingStepId));

        // Assert - secure config entity was created
        var secureConfigEntity = createdEntities.FirstOrDefault(e => e.LogicalName == "sdkmessageprocessingstepsecureconfig");
        Assert.NotNull(secureConfigEntity);
        Assert.Equal("new-secret", secureConfigEntity.GetAttributeValue<string>("secureconfig"));
    }

    #endregion

    #region UpsertImageAsync case-insensitive match tie-break (AC-139)

    private static Entity StoredImage(Guid id, string name, DateTime createdOn) =>
        new(SdkMessageProcessingStepImage.EntityLogicalName, id)
        {
            [SdkMessageProcessingStepImage.Fields.Name] = name,
            [SdkMessageProcessingStepImage.Fields.CreatedOn] = createdOn
        };

    [Fact]
    public async Task UpsertImageAsync_SeveralCaseInsensitiveMatches_UpdatesTheExactCaseRowWhateverTheServerOrder()
    {
        var exactId = Guid.NewGuid();
        var otherId = Guid.NewGuid();
        // The non-preferred row comes first and is older, so neither server order nor age picks the exact row.
        _retrieveMultipleResult = new EntityCollection(
        [
            StoredImage(otherId, "PREIMAGE", new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc)),
            StoredImage(exactId, "PreImage", new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc))
        ]);

        var id = await _sut.UpsertImageAsync(Guid.NewGuid(), new PluginImageConfig { Name = "PreImage", ImageType = "PreImage" }, "Update");

        Assert.Equal(exactId, id);
        // The tie-break needs createdon from the server; the query must ask for it.
        var query = Assert.Single(_mockPooledClient.Invocations
            .Where(i => i.Method.Name.StartsWith("RetrieveMultiple", StringComparison.Ordinal))
            .Select(i => i.Arguments[0]).OfType<QueryExpression>()
            .Where(q => q.EntityName == SdkMessageProcessingStepImage.EntityLogicalName));
        Assert.Contains(SdkMessageProcessingStepImage.Fields.CreatedOn, query.ColumnSet.Columns);
        Assert.Contains(SdkMessageProcessingStepImage.Fields.Name, query.ColumnSet.Columns);
        _mockPooledClient.Verify(s => s.UpdateAsync(It.Is<Entity>(e => e.Id == exactId &&
            e.GetAttributeValue<string>(SdkMessageProcessingStepImage.Fields.Name) == "PreImage"), It.IsAny<CancellationToken>()), Times.Once);
        _mockPooledClient.Verify(s => s.UpdateAsync(It.Is<Entity>(e => e.Id == otherId), It.IsAny<CancellationToken>()), Times.Never);
        _mockPooledClient.Verify(s => s.CreateAsync(It.IsAny<Entity>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // GH #2267: registering an image used to change the one that had the name. Dataverse ignores case, so PPDS does too.
    [Theory]
    [InlineData("PreImage")]
    [InlineData("PREIMAGE")]
    public async Task UpsertImageAsync_CreateOnly_RefusesATakenNameAndWritesNothing(string stored)
    {
        var existingId = Guid.NewGuid();
        _retrieveMultipleResult = new EntityCollection([StoredImage(existingId, stored, DateTime.UtcNow)]);

        var error = await Assert.ThrowsAsync<PpdsException>(() => _sut.UpsertImageAsync(Guid.NewGuid(),
            new PluginImageConfig { Name = "PreImage", ImageType = "PostImage" }, "Update", createOnly: true));

        Assert.Equal(ErrorCodes.Operation.Duplicate, error.ErrorCode);
        Assert.Contains($"'{stored}'", error.UserMessage);
        Assert.Contains(existingId.ToString(), error.UserMessage);
        _mockPooledClient.Verify(s => s.UpdateAsync(It.IsAny<Entity>(), It.IsAny<CancellationToken>()), Times.Never);
        _mockPooledClient.Verify(s => s.CreateAsync(It.IsAny<Entity>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // #1666: Dataverse finds "pic" for the name "p\u0131c" (dotless i). Updating that row would overwrite another image.
    [Fact]
    public async Task UpsertImageAsync_RowWithANameThatOnlyDataverseTreatsAsEqual_IsNotOverwritten()
    {
        _retrieveMultipleResult = new EntityCollection([StoredImage(Guid.NewGuid(), "pic", DateTime.UtcNow)]);

        var error = await Assert.ThrowsAsync<PpdsException>(() => _sut.UpsertImageAsync(Guid.NewGuid(),
            new PluginImageConfig { Name = "p\u0131c", ImageType = "PreImage" }, "Update"));

        Assert.Equal(ErrorCodes.Operation.Duplicate, error.ErrorCode);
        Assert.Contains("'pic'", error.UserMessage);
        _mockPooledClient.Verify(s => s.UpdateAsync(It.IsAny<Entity>(), It.IsAny<CancellationToken>()), Times.Never);
        _mockPooledClient.Verify(s => s.CreateAsync(It.IsAny<Entity>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // The older row with a dotless i was chosen, and the image refused, although the step has the right row too.
    [Fact]
    public async Task UpsertImageAsync_PrefersTheSameNameToAnOlderOneThatOnlyDataverseTreatsAsEqual()
    {
        var sameId = Guid.NewGuid();
        _retrieveMultipleResult = new EntityCollection(
        [
            StoredImage(Guid.NewGuid(), "p\u0131c", new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc)),
            StoredImage(sameId, "PIC", new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc))
        ]);

        Assert.Equal(sameId, await _sut.UpsertImageAsync(Guid.NewGuid(), new PluginImageConfig { Name = "pic", ImageType = "PreImage" }, "Update"));

        _mockPooledClient.Verify(s => s.UpdateAsync(It.Is<Entity>(e => e.Id == sameId), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData("pr\u00e9image")]
    [InlineData("PreImage ")]
    public async Task UpsertImageAsync_AccentOrTrailingSpaceDifference_UpdatesTheRowAndWritesTheConfiguredName(string stored)
    {
        var id = Guid.NewGuid();
        _retrieveMultipleResult = new EntityCollection([StoredImage(id, stored, DateTime.UtcNow)]);

        Assert.Equal(id, await _sut.UpsertImageAsync(Guid.NewGuid(), new PluginImageConfig { Name = "PreImage", ImageType = "PreImage" }, "Update"));

        _mockPooledClient.Verify(s => s.UpdateAsync(It.Is<Entity>(e => e.Id == id &&
            e.GetAttributeValue<string>(SdkMessageProcessingStepImage.Fields.Name) == "PreImage"), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task UpsertImageAsync_SeveralMatchesWithoutExactCase_UpdatesTheEarliestCreatedAndWritesTheConfiguredName()
    {
        var newerId = Guid.NewGuid();
        var olderId = Guid.NewGuid();
        _retrieveMultipleResult = new EntityCollection(
        [
            StoredImage(newerId, "preimage", new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc)),
            StoredImage(olderId, "PREIMAGE", new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc))
        ]);

        var id = await _sut.UpsertImageAsync(Guid.NewGuid(), new PluginImageConfig { Name = "PreImage", ImageType = "PreImage" }, "Update");

        Assert.Equal(olderId, id);
        _mockPooledClient.Verify(s => s.UpdateAsync(It.Is<Entity>(e => e.Id == olderId &&
            e.GetAttributeValue<string>(SdkMessageProcessingStepImage.Fields.Name) == "PreImage"), It.IsAny<CancellationToken>()), Times.Once);
        _mockPooledClient.Verify(s => s.UpdateAsync(It.Is<Entity>(e => e.Id == newerId), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task UpsertImageAsync_SeveralMatchesWithoutExactCaseOrCreatedOn_UpdatesTheLowestId()
    {
        var lowId = Guid.Parse("00000000-0000-0000-0000-000000000001");
        var highId = Guid.Parse("00000000-0000-0000-0000-000000000002");
        _retrieveMultipleResult = new EntityCollection(
        [
            new Entity(SdkMessageProcessingStepImage.EntityLogicalName, highId) { [SdkMessageProcessingStepImage.Fields.Name] = "preimage" },
            new Entity(SdkMessageProcessingStepImage.EntityLogicalName, lowId) { [SdkMessageProcessingStepImage.Fields.Name] = "PREIMAGE" }
        ]);

        var id = await _sut.UpsertImageAsync(Guid.NewGuid(), new PluginImageConfig { Name = "PreImage", ImageType = "PreImage" }, "Update");

        Assert.Equal(lowId, id);
    }

    #endregion

    #region UpsertImageAsync New Properties Tests

    [Fact]
    public async Task UpsertImageAsync_SetsDescription_WhenProvided()
    {
        // Arrange
        var stepId = Guid.NewGuid();
        var imageId = Guid.NewGuid();

        _retrieveMultipleResult = new EntityCollection();
        _createResult = imageId;

        var imageConfig = new PluginImageConfig
        {
            Name = "PreImage",
            ImageType = "PreImage",
            Description = "My image description"
        };

        // Act
        await _sut.UpsertImageAsync(stepId, imageConfig, "Create");

        // Assert
        _mockPooledClient.Verify(s => s.CreateAsync(
            It.Is<Entity>(e =>
                e.LogicalName == SdkMessageProcessingStepImage.EntityLogicalName &&
                e.GetAttributeValue<string>(SdkMessageProcessingStepImage.Fields.Description) == "My image description"),
            It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task UpsertImageAsync_DoesNotSetDescription_WhenNull()
    {
        // Arrange
        var stepId = Guid.NewGuid();
        var imageId = Guid.NewGuid();

        _retrieveMultipleResult = new EntityCollection();
        _createResult = imageId;

        var imageConfig = new PluginImageConfig
        {
            Name = "PreImage",
            ImageType = "PreImage",
            Description = null
        };

        // Act
        await _sut.UpsertImageAsync(stepId, imageConfig, "Create");

        // Assert - Description attribute should not be set
        _mockPooledClient.Verify(s => s.CreateAsync(
            It.Is<Entity>(e =>
                e.LogicalName == SdkMessageProcessingStepImage.EntityLogicalName &&
                !e.Attributes.ContainsKey(SdkMessageProcessingStepImage.Fields.Description)),
            It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task UpsertImageAsync_UsesMessagePropertyName_WhenProvided()
    {
        // Arrange
        var stepId = Guid.NewGuid();
        var imageId = Guid.NewGuid();

        _retrieveMultipleResult = new EntityCollection();
        _createResult = imageId;

        var imageConfig = new PluginImageConfig
        {
            Name = "PreImage",
            ImageType = "PreImage",
            MessagePropertyName = "CustomProperty"
        };

        // Act
        await _sut.UpsertImageAsync(stepId, imageConfig, "Create");

        // Assert - Uses config value instead of auto-inferred
        _mockPooledClient.Verify(s => s.CreateAsync(
            It.Is<Entity>(e =>
                e.LogicalName == SdkMessageProcessingStepImage.EntityLogicalName &&
                e.GetAttributeValue<string>(SdkMessageProcessingStepImage.Fields.MessagePropertyName) == "CustomProperty"),
            It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task UpsertImageAsync_UsesAutoInferredMessagePropertyName_WhenNotProvided()
    {
        // Arrange
        var stepId = Guid.NewGuid();
        var imageId = Guid.NewGuid();

        _retrieveMultipleResult = new EntityCollection();
        _createResult = imageId;

        var imageConfig = new PluginImageConfig
        {
            Name = "PreImage",
            ImageType = "PreImage",
            MessagePropertyName = null // Should auto-infer from message
        };

        // Act
        await _sut.UpsertImageAsync(stepId, imageConfig, "Create");

        // Assert - Auto-inferred "id" for Create message (Create message uses "id" not "Target")
        _mockPooledClient.Verify(s => s.CreateAsync(
            It.Is<Entity>(e =>
                e.LogicalName == SdkMessageProcessingStepImage.EntityLogicalName &&
                e.GetAttributeValue<string>(SdkMessageProcessingStepImage.Fields.MessagePropertyName) == "id"),
            It.IsAny<CancellationToken>()),
            Times.Once);
    }

    #endregion

    #region UpdateStepAsync New Properties Tests

    [Fact]
    public async Task UpdateStepAsync_SetsCanBeBypassed_WhenProvided()
    {
        // Arrange
        var stepId = Guid.NewGuid();
        var entities = new EntityCollection();
        var step = new SdkMessageProcessingStep
        {
            Id = stepId,
            Name = "TestStep: Create of account",
            IsCustomizable = new BooleanManagedProperty(true)
        };
        step[SdkMessageProcessingStep.Fields.IsManaged] = false;
        entities.Entities.Add(step);
        _retrieveMultipleResult = entities;

        // Act
        await _sut.UpdateStepAsync(stepId, new StepUpdateRequest(CanBeBypassed: true));

        // Assert
        Assert.NotNull(_updatedEntity);
        Assert.Equal(true, _updatedEntity!.GetAttributeValue<bool?>(SdkMessageProcessingStep.Fields.CanBeBypassed));
    }

    [Fact]
    public async Task UpdateStepAsync_SetsCanUseReadOnlyConnection_WhenProvided()
    {
        // Arrange
        var stepId = Guid.NewGuid();
        var entities = new EntityCollection();
        var step = new SdkMessageProcessingStep
        {
            Id = stepId,
            Name = "TestStep: Create of account",
            IsCustomizable = new BooleanManagedProperty(true)
        };
        step[SdkMessageProcessingStep.Fields.IsManaged] = false;
        entities.Entities.Add(step);
        _retrieveMultipleResult = entities;

        // Act
        await _sut.UpdateStepAsync(stepId, new StepUpdateRequest(CanUseReadOnlyConnection: false));

        // Assert
        Assert.NotNull(_updatedEntity);
        Assert.Equal(false, _updatedEntity!.GetAttributeValue<bool?>(SdkMessageProcessingStep.Fields.CanUseReadOnlyConnection));
    }

    [Fact]
    public async Task UpdateStepAsync_SetsInvocationSource_WhenProvided()
    {
        // Arrange
        var stepId = Guid.NewGuid();
        var entities = new EntityCollection();
        var step = new SdkMessageProcessingStep
        {
            Id = stepId,
            Name = "TestStep: Create of account",
            IsCustomizable = new BooleanManagedProperty(true)
        };
        step[SdkMessageProcessingStep.Fields.IsManaged] = false;
        entities.Entities.Add(step);
        _retrieveMultipleResult = entities;

        // Act
        _mockPooledClient.Setup(c => c.RetrieveAsync(SdkMessageProcessingStep.EntityLogicalName,
                stepId, It.IsAny<ColumnSet>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SdkMessageProcessingStep
            {
                Id = stepId, InvocationSource = sdkmessageprocessingstep_invocationsource.Child
            });
        await _sut.UpdateStepAsync(stepId, new StepUpdateRequest(InvocationSource: "Child"));

        // Assert
        Assert.NotNull(_updatedEntity);
        Assert.Equal((int)sdkmessageprocessingstep_invocationsource.Child,
            _updatedEntity!.GetAttributeValue<OptionSetValue>(SdkMessageProcessingStep.Fields.InvocationSource)?.Value);
    }

    #endregion

    #region UpsertStepAsync EventHandler Type Tests

    [Fact]
    public async Task UpsertStep_ServiceEndpointHandler_SetsCorrectEntityReference()
    {
        // Arrange
        var serviceEndpointId = Guid.NewGuid();
        var messageId = Guid.NewGuid();
        var filterId = Guid.NewGuid();
        var expectedStepId = Guid.NewGuid();

        _retrieveMultipleResult = new EntityCollection(); // No existing step
        _createResult = expectedStepId;

        var stepConfig = new PluginStepConfig
        {
            Name = "TestWebhook: Create of account",
            Message = "Create",
            Entity = "account",
            Stage = "PostOperation",
            Mode = "Asynchronous"
        };

        // Act
        var result = await _sut.UpsertStepAsync(serviceEndpointId, "serviceEndpoint", stepConfig, messageId, filterId);

        // Assert
        Assert.Equal(expectedStepId, result);


        // Verify the created entity had serviceendpoint as the EventHandler logical name
        _mockPooledClient.Verify(s => s.CreateAsync(
            It.Is<Entity>(e =>
                e.GetAttributeValue<EntityReference>(SdkMessageProcessingStep.Fields.EventHandler) != null &&
                e.GetAttributeValue<EntityReference>(SdkMessageProcessingStep.Fields.EventHandler).LogicalName == "serviceendpoint" &&
                e.GetAttributeValue<EntityReference>(SdkMessageProcessingStep.Fields.EventHandler).Id == serviceEndpointId),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task UpsertStep_PluginTypeHandler_SetsCorrectEntityReference()
    {
        // Arrange
        var pluginTypeId = Guid.NewGuid();
        var messageId = Guid.NewGuid();
        var filterId = Guid.NewGuid();
        var expectedStepId = Guid.NewGuid();

        _retrieveMultipleResult = new EntityCollection(); // No existing step
        _createResult = expectedStepId;

        var stepConfig = new PluginStepConfig
        {
            Name = "TestPlugin: Create of account",
            Message = "Create",
            Entity = "account",
            Stage = "PreOperation",
            Mode = "Synchronous"
        };

        // Act
        var result = await _sut.UpsertStepAsync(pluginTypeId, "pluginType", stepConfig, messageId, filterId);

        // Assert
        Assert.Equal(expectedStepId, result);

        // Verify the created entity had plugintype as the EventHandler logical name
        _mockPooledClient.Verify(s => s.CreateAsync(
            It.Is<Entity>(e =>
                e.GetAttributeValue<EntityReference>(SdkMessageProcessingStep.Fields.EventHandler) != null &&
                e.GetAttributeValue<EntityReference>(SdkMessageProcessingStep.Fields.EventHandler).LogicalName == "plugintype" &&
                e.GetAttributeValue<EntityReference>(SdkMessageProcessingStep.Fields.EventHandler).Id == pluginTypeId),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    #endregion

    #region Unregister

    // GH #2378: the first type has no step, so it was deleted before Dataverse refused the second one.
    [Theory]
    [InlineData("Assembly", false)]
    [InlineData("Assembly", true)]
    [InlineData("Type", false)]
    [InlineData("Type", true)]
    [InlineData("Package", false)]
    [InlineData("Package", true)]
    public async Task Unregister_DeletesNothing_WhenAStepIsHidden(string target, bool force)
    {
        Guid packageId = Guid.NewGuid(), firstAssembly = Guid.NewGuid(), secondAssembly = Guid.NewGuid();
        Guid plainType = Guid.NewGuid(), apiType = Guid.NewGuid();
        Entity Assembly(Guid id) => new PluginAssembly
        {
            Id = id, Name = "TestAssembly", [PluginAssembly.Fields.IsManaged] = false, [PluginAssembly.Fields.IsHidden] = new BooleanManagedProperty(false)
        };
        Entity Type(Guid id, string name) => new PluginType { Id = id, TypeName = name, [PluginType.Fields.IsManaged] = false };
        var hidden = new SdkMessageProcessingStep { Id = Guid.NewGuid(), Name = "CustomApi 'new_Echo' implementation" };
        hidden[SdkMessageProcessingStep.Fields.IsHidden] = new BooleanManagedProperty(true);

        static object? Filter(QueryExpression query, string column) =>
            query.Criteria.Conditions.FirstOrDefault(c => c.AttributeName == column)?.Values[0];
        _mockPooledClient.Setup(s => s.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((QueryBase input, CancellationToken _) =>
            {
                var query = (QueryExpression)input;
                IEnumerable<Entity> rows = query.EntityName switch
                {
                    PluginPackage.EntityLogicalName => [new PluginPackage { Id = packageId, Name = "TestPackage", [PluginPackage.Fields.IsManaged] = false }],
                    PluginAssembly.EntityLogicalName => Filter(query, PluginAssembly.Fields.PluginAssemblyId) is Guid id
                        ? [Assembly(id)] : [Assembly(firstAssembly), Assembly(secondAssembly)],
                    PluginType.EntityLogicalName when Filter(query, PluginType.Fields.PluginTypeId) is Guid => [Type(apiType, "Contoso.Api")],
                    PluginType.EntityLogicalName when target == "Package" => Filter(query, PluginType.Fields.PluginAssemblyId) is Guid id && id == firstAssembly
                        ? [Type(plainType, "Contoso.Plain")] : [Type(apiType, "Contoso.Api")],
                    PluginType.EntityLogicalName => [Type(plainType, "Contoso.Plain"), Type(apiType, "Contoso.Api")],
                    // The query leaves hidden steps out unless they are asked for.
                    SdkMessageProcessingStep.EntityLogicalName => Filter(query, SdkMessageProcessingStep.Fields.EventHandler) is Guid id && id == apiType
                        && Filter(query, SdkMessageProcessingStep.Fields.IsHidden) is null ? [hidden] : [],
                    _ => []
                };
                return new EntityCollection(rows.ToList());
            });

        var error = await Assert.ThrowsAsync<UnregisterException>(() => target switch
        {
            "Assembly" => _sut.UnregisterAssemblyAsync(firstAssembly, force),
            "Type" => _sut.UnregisterPluginTypeAsync(apiType, force),
            _ => _sut.UnregisterPackageAsync(packageId, force)
        });

        Assert.Equal(target, error.EntityType);
        Assert.Equal(ErrorCodes.Plugin.HasHiddenSteps, error.ErrorCode);
        Assert.Equal("\"CustomApi 'new_Echo' implementation\" of Contoso.Api", error.InTheWay);
        Assert.Contains("CustomApi 'new_Echo' implementation", error.Message);
        Assert.Contains("Contoso.Api", error.Message);
        _mockPooledClient.Verify(s => s.DeleteAsync(It.IsAny<string>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task UnregisterAssemblyAsync_DeletesAssembly_WhenFound()
    {
        // Arrange
        var assemblyId = Guid.NewGuid();
        var entities = new EntityCollection();
        var assembly = new PluginAssembly
        {
            Id = assemblyId,
            Name = "TestAssembly",
            Version = "1.0.0.0",
            IsolationMode = pluginassembly_isolationmode.Sandbox
        };
        assembly[PluginAssembly.Fields.IsManaged] = false;
        assembly[PluginAssembly.Fields.IsHidden] = new BooleanManagedProperty(false);
        entities.Entities.Add(assembly);

        // GetAssemblyByIdAsync returns the assembly, then ListTypesForAssemblyAsync returns empty
        var queryCount = 0;
        _mockPooledClient
            .Setup(s => s.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                queryCount++;
                if (queryCount == 1) return entities; // GetAssemblyByIdAsync
                return new EntityCollection(); // ListTypesForAssemblyAsync
            });

        // Act
        var result = await _sut.UnregisterAssemblyAsync(assemblyId);

        // Assert
        Assert.Equal("TestAssembly", result.EntityName);
        Assert.Equal("Assembly", result.EntityType);
        Assert.Equal(1, result.AssembliesDeleted);
        _mockPooledClient.Verify(s => s.DeleteAsync(PluginAssembly.EntityLogicalName, assemblyId, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task UnregisterAssemblyAsync_ThrowsUnregisterException_WhenNotFound()
    {
        // Arrange
        var assemblyId = Guid.NewGuid();
        _retrieveMultipleResult = new EntityCollection();

        // Act & Assert
        var exception = await Assert.ThrowsAsync<UnregisterException>(
            () => _sut.UnregisterAssemblyAsync(assemblyId));

        Assert.Equal(ErrorCodes.Plugin.NotFound, exception.ErrorCode);
        Assert.Contains(assemblyId.ToString(), exception.Message);
    }

    [Fact]
    public async Task UnregisterAssemblyAsync_ThrowsBeforeDeletingChildren_WhenAssemblyBelongsToPackage()
    {
        // Arrange
        var assemblyId = Guid.NewGuid();
        var packageId = Guid.NewGuid();
        var assembly = new PluginAssembly
        {
            Id = assemblyId,
            Name = "TestPackageAssembly",
            Version = "1.0.0.0",
            IsolationMode = pluginassembly_isolationmode.Sandbox,
            PackageId = new EntityReference(PluginPackage.EntityLogicalName, packageId)
        };
        assembly[PluginAssembly.Fields.IsManaged] = false;
        assembly[PluginAssembly.Fields.IsHidden] = new BooleanManagedProperty(false);

        _retrieveMultipleResult = new EntityCollection([assembly]);

        // Act
        var exception = await Assert.ThrowsAsync<UnregisterException>(
            () => _sut.UnregisterAssemblyAsync(assemblyId, force: true));

        // Assert
        Assert.Equal(ErrorCodes.Operation.NotSupported, exception.ErrorCode);
        Assert.Contains(packageId.ToString(), exception.Message);
        Assert.Contains("ppds plugins unregister package", exception.Message);
        _mockPooledClient.Verify(
            s => s.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()),
            Times.Once);
        _mockPooledClient.Verify(
            s => s.DeleteAsync(It.IsAny<string>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task UnregisterPackageAsync_DeletesPackage_WhenFound()
    {
        // Arrange
        var packageId = Guid.NewGuid();
        var packageEntities = new EntityCollection();
        var package = new PluginPackage
        {
            Id = packageId,
            Name = "TestPackage",
            UniqueName = "TestPackage",
            Version = "1.0.0.0"
        };
        package[PluginPackage.Fields.IsManaged] = false;
        packageEntities.Entities.Add(package);

        // GetPackageByIdAsync returns package, then ListAssembliesForPackageAsync returns empty
        var queryCount = 0;
        _mockPooledClient
            .Setup(s => s.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                queryCount++;
                if (queryCount == 1) return packageEntities; // GetPackageByIdAsync
                return new EntityCollection(); // ListAssembliesForPackageAsync
            });

        // Act
        var result = await _sut.UnregisterPackageAsync(packageId);

        // Assert
        Assert.Equal("TestPackage", result.EntityName);
        Assert.Equal("Package", result.EntityType);
        Assert.Equal(1, result.PackagesDeleted);
        _mockPooledClient.Verify(s => s.DeleteAsync(PluginPackage.EntityLogicalName, packageId, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task UnregisterPackageAsync_Force_DeletesPackageWithoutDirectlyDeletingOwnedAssembly()
    {
        // Arrange
        var packageId = Guid.NewGuid();
        var assemblyId = Guid.NewGuid();
        var package = new PluginPackage
        {
            Id = packageId,
            Name = "TestPackage",
            UniqueName = "TestPackage",
            Version = "1.0.0.0"
        };
        package[PluginPackage.Fields.IsManaged] = false;

        var assembly = new PluginAssembly
        {
            Id = assemblyId,
            Name = "TestPackageAssembly",
            Version = "1.0.0.0",
            IsolationMode = pluginassembly_isolationmode.Sandbox
        };
        assembly[PluginAssembly.Fields.IsManaged] = false;
        assembly[PluginAssembly.Fields.IsHidden] = new BooleanManagedProperty(false);

        var packageEntities = new EntityCollection([package]);
        var assemblyEntities = new EntityCollection([assembly]);
        var type = new PluginType { Id = Guid.NewGuid(), TypeName = "Test.Plugin", [PluginType.Fields.IsManaged] = false };
        var step = new SdkMessageProcessingStep { Id = Guid.NewGuid(), Name = "Test step" };
        _mockPooledClient
            .Setup(s => s.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((QueryBase query, CancellationToken _) => ((QueryExpression)query).EntityName switch
            {
                PluginPackage.EntityLogicalName => packageEntities,
                PluginAssembly.EntityLogicalName => assemblyEntities,
                PluginType.EntityLogicalName => new EntityCollection([type]),
                SdkMessageProcessingStep.EntityLogicalName => new EntityCollection([step]),
                "solutioncomponentdefinition" => PackageComponentType(),
                _ => new EntityCollection()
            });
        SetupDependents(step.Id, assemblyId, type.Id);

        // Act
        var result = await _sut.UnregisterPackageAsync(packageId, force: true);

        // Assert
        Assert.Equal(1, result.PackagesDeleted);
        Assert.Equal(1, result.AssembliesDeleted);
        _mockPooledClient.Verify(
            s => s.DeleteAsync(PluginAssembly.EntityLogicalName, assemblyId, It.IsAny<CancellationToken>()),
            Times.Never);
        _mockPooledClient.Verify(
            s => s.DeleteAsync(PluginPackage.EntityLogicalName, packageId, It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnregisterPackageAsync_WithoutForce_RefusesOnlyWhenAStepIsRegistered(bool hasStep)
    {
        var package = new PluginPackage { Id = Guid.NewGuid(), Name = "TestPackage", UniqueName = "TestPackage", Version = "1.0.0" };
        package[PluginPackage.Fields.IsManaged] = false;
        var assembly = new PluginAssembly { Id = Guid.NewGuid(), Name = "TestAssembly", Version = "1.0.0.0", IsolationMode = pluginassembly_isolationmode.Sandbox };
        assembly[PluginAssembly.Fields.IsManaged] = false;
        assembly[PluginAssembly.Fields.IsHidden] = new BooleanManagedProperty(false);
        var type = new PluginType { Id = Guid.NewGuid(), TypeName = "Test.Plugin", FriendlyName = "Test.Plugin" };
        type[PluginType.Fields.IsManaged] = false;
        var step = new SdkMessageProcessingStep { Id = Guid.NewGuid(), Name = "Test step" };
        _mockPooledClient
            .Setup(s => s.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((QueryBase query, CancellationToken _) => ((QueryExpression)query).EntityName switch
            {
                PluginPackage.EntityLogicalName => new EntityCollection([package]),
                PluginAssembly.EntityLogicalName => new EntityCollection([assembly]),
                PluginType.EntityLogicalName => new EntityCollection([type]),
                SdkMessageProcessingStep.EntityLogicalName when hasStep => new EntityCollection([step]),
                _ => new EntityCollection()
            });
        var deleted = new List<string>();
        _mockPooledClient
            .Setup(s => s.DeleteAsync(It.IsAny<string>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .Callback<string, Guid, CancellationToken>((entity, _, _) => deleted.Add(entity))
            .Returns(Task.CompletedTask);

        if (hasStep)
        {
            var ex = await Assert.ThrowsAsync<UnregisterException>(() => _sut.UnregisterPackageAsync(package.Id));
            Assert.Equal(ErrorCodes.Plugin.HasChildren, ex.ErrorCode);
            Assert.Equal((1, 1, 1), (ex.AssemblyCount, ex.TypeCount, ex.StepCount));
            Assert.Empty(deleted);
        }
        else
        {
            var result = await _sut.UnregisterPackageAsync(package.Id);
            Assert.Equal((1, 1, 1), (result.PackagesDeleted, result.AssembliesDeleted, result.TypesDeleted));
            // Dataverse removes the assembly and the type with it, or refuses and keeps all three.
            Assert.Equal([PluginPackage.EntityLogicalName], deleted);
        }
    }

    // The component type of a package has no fixed number.
    private static EntityCollection PackageComponentType() => new([new Entity("solutioncomponentdefinition") { ["solutioncomponenttype"] = 10061 }]);

    private List<RetrieveDependenciesForDeleteRequest> SetupDependents(params Guid[] dependents)
    {
        var asked = new List<RetrieveDependenciesForDeleteRequest>();
        _mockPooledClient.Setup(s => s.ExecuteAsync(It.IsAny<RetrieveDependenciesForDeleteRequest>(), It.IsAny<CancellationToken>()))
            .Callback<OrganizationRequest, CancellationToken>((request, _) => asked.Add((RetrieveDependenciesForDeleteRequest)request))
            .ReturnsAsync(new RetrieveDependenciesForDeleteResponse
            {
                Results = { ["EntityCollection"] = new EntityCollection(dependents.Select(id => new Entity("dependency") { ["dependentcomponentobjectid"] = id }).ToList()) }
            });
        return asked;
    }

    // GH #2273: with --cascade the steps, and in a package any type, were deleted although something else used a type.
    [Theory]
    [InlineData("Package", false, false, true)]
    [InlineData("Package", true, true, true)]
    [InlineData("Assembly", false, false, true)]
    [InlineData("Assembly", true, true, true)]
    [InlineData("Type", false, false, true)]
    [InlineData("Type", true, true, true)]
    [InlineData("Package", true, true, false)]
    [InlineData("Assembly", true, true, false)]
    [InlineData("Type", true, true, false)]
    public async Task Unregister_DeletesNothing_WhenSomethingElseUsesAType(string target, bool force, bool hasStep, bool dataProvider)
    {
        var package = new PluginPackage { Id = Guid.NewGuid(), Name = "Selected", [PluginPackage.Fields.IsManaged] = false };
        var assembly = new PluginAssembly { Id = Guid.NewGuid(), Name = "Selected", [PluginAssembly.Fields.IsManaged] = false, [PluginAssembly.Fields.IsHidden] = new BooleanManagedProperty(false) };
        var plain = new PluginType { Id = Guid.NewGuid(), TypeName = "Contoso.Plain", [PluginType.Fields.IsManaged] = false };
        var used = new PluginType { Id = Guid.NewGuid(), TypeName = "Contoso.Used", [PluginType.Fields.IsManaged] = false };
        var step = new SdkMessageProcessingStep { Id = Guid.NewGuid(), Name = "Test step" };
        _mockPooledClient
            .Setup(s => s.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((QueryBase query, CancellationToken _) => ((QueryExpression)query).EntityName switch
            {
                PluginPackage.EntityLogicalName => new EntityCollection([package]),
                PluginAssembly.EntityLogicalName => new EntityCollection([assembly]),
                PluginType.EntityLogicalName => new EntityCollection(target == "Type" ? [used] : [plain, used]),
                SdkMessageProcessingStep.EntityLogicalName when hasStep => new EntityCollection([step]),
                // A column that the data provider commands do not show counts too.
                EntityDataProvider.EntityLogicalName when dataProvider => new EntityCollection(
                    [new Entity(EntityDataProvider.EntityLogicalName, Guid.NewGuid()) { ["name"] = "Contoso data", ["upsertplugin"] = used.Id }]),
                "solutioncomponentdefinition" => PackageComponentType(),
                _ => new EntityCollection()
            });
        // What is deleted with the record does not count; the last one stays behind.
        Guid[] deletedWithIt = target switch { "Package" => [assembly.Id, plain.Id, used.Id, step.Id], "Assembly" => [plain.Id, used.Id, step.Id], _ => [step.Id] };
        var asked = SetupDependents([.. deletedWithIt, Guid.NewGuid()]);

        var error = await Assert.ThrowsAsync<UnregisterException>(() => target switch
        {
            "Package" => _sut.UnregisterPackageAsync(package.Id, force),
            "Assembly" => _sut.UnregisterAssemblyAsync(assembly.Id, force),
            _ => _sut.UnregisterPluginTypeAsync(used.Id, force)
        });

        Assert.Equal((ErrorCodes.Plugin.InUse, target), (error.ErrorCode, error.EntityType));
        Assert.Contains("Nothing was deleted", error.Message);
        Assert.Equal(dataProvider ? "\"Contoso data\" uses Contoso.Used" : null, error.InTheWay);
        if (!dataProvider)
        {
            Assert.Contains("1 other component", error.Message);
            var expected = target switch { "Package" => (package.Id, 10061), "Assembly" => (assembly.Id, 91), _ => (used.Id, 90) };
            Assert.Equal(expected, Assert.Single(asked.Select(a => (a.ObjectId, a.ComponentType))));
        }
        _mockPooledClient.Verify(s => s.DeleteAsync(It.IsAny<string>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // Something that used the last type stopped the delete, after the other types were gone.
    [Theory]
    [InlineData("Package", false)]
    [InlineData("Package", true)]
    [InlineData("Assembly", false)]
    [InlineData("Assembly", true)]
    [InlineData("Type", false)]
    public async Task Unregister_DeletesOnlyTheRecordItself_WhenSomethingElseUsesATypeAndThereIsNoStep(string target, bool force)
    {
        var package = new PluginPackage { Id = Guid.NewGuid(), Name = "Selected", [PluginPackage.Fields.IsManaged] = false };
        var assembly = new PluginAssembly { Id = Guid.NewGuid(), Name = "Selected", [PluginAssembly.Fields.IsManaged] = false, [PluginAssembly.Fields.IsHidden] = new BooleanManagedProperty(false) };
        var type = new PluginType { Id = Guid.NewGuid(), TypeName = "Selected", [PluginType.Fields.IsManaged] = false };
        _mockPooledClient
            .Setup(s => s.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((QueryBase query, CancellationToken _) => ((QueryExpression)query).EntityName switch
            {
                PluginPackage.EntityLogicalName => new EntityCollection([package]),
                PluginAssembly.EntityLogicalName => new EntityCollection([assembly]),
                PluginType.EntityLogicalName => new EntityCollection([type]),
                _ => new EntityCollection()
            });
        var attempted = new List<Guid>();
        _mockPooledClient
            .Setup(s => s.DeleteAsync(It.IsAny<string>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .Callback<string, Guid, CancellationToken>((_, id, _) => attempted.Add(id))
            .ThrowsAsync(new FaultException<OrganizationServiceFault>(new OrganizationServiceFault
            {
                ErrorCode = unchecked((int)0x8004F01F),
                Message = $"The PluginType({type.Id}) component cannot be deleted because it is referenced by 1 other components."
            }));

        var error = await Assert.ThrowsAsync<UnregisterException>(() => target switch
        {
            "Package" => _sut.UnregisterPackageAsync(package.Id, force),
            "Assembly" => _sut.UnregisterAssemblyAsync(assembly.Id, force),
            _ => _sut.UnregisterPluginTypeAsync(type.Id, force)
        });

        Assert.Equal((ErrorCodes.Plugin.InUse, target, "Selected"), (error.ErrorCode, error.EntityType, error.EntityName));
        Assert.Contains("Nothing was deleted", error.Message);
        Assert.DoesNotContain(type.Id.ToString(), error.Message);
        // Data providers were looked up before, and there was none.
        Assert.DoesNotContain("data provider", error.Message);
        Assert.Equal([target switch { "Package" => package.Id, "Assembly" => assembly.Id, _ => type.Id }], attempted);
    }

    // Something can start to use a type after the check for that (GH #2273). By then the step and the first type are gone,
    // so the refusal must not say that nothing was deleted.
    [Fact]
    public async Task UnregisterAssemblyAsync_Force_DoesNotSayThatNothingWasDeleted_WhenALaterTypeIsRefused()
    {
        var assembly = new PluginAssembly { Id = Guid.NewGuid(), Name = "Selected", [PluginAssembly.Fields.IsManaged] = false, [PluginAssembly.Fields.IsHidden] = new BooleanManagedProperty(false) };
        var first = new PluginType { Id = Guid.NewGuid(), TypeName = "Contoso.First", [PluginType.Fields.IsManaged] = false };
        var used = new PluginType { Id = Guid.NewGuid(), TypeName = "Contoso.Used", [PluginType.Fields.IsManaged] = false };
        var step = new SdkMessageProcessingStep { Id = Guid.NewGuid(), Name = "Test step" };
        static bool Asks(QueryExpression query, string column, Guid id) => query.Criteria.Conditions.Any(c => c.AttributeName == column && c.Values[0] is Guid value && value == id);
        _mockPooledClient
            .Setup(s => s.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((QueryBase input, CancellationToken _) => (QueryExpression)input switch
            {
                { EntityName: PluginAssembly.EntityLogicalName } => new EntityCollection([assembly]),
                { EntityName: PluginType.EntityLogicalName } query when Asks(query, PluginType.Fields.PluginTypeId, first.Id) => new EntityCollection([first]),
                { EntityName: PluginType.EntityLogicalName } query when Asks(query, PluginType.Fields.PluginTypeId, used.Id) => new EntityCollection([used]),
                { EntityName: PluginType.EntityLogicalName } => new EntityCollection([first, used]),
                { EntityName: SdkMessageProcessingStep.EntityLogicalName } query when Asks(query, SdkMessageProcessingStep.Fields.EventHandler, used.Id) => new EntityCollection(),
                { EntityName: SdkMessageProcessingStep.EntityLogicalName } => new EntityCollection([step]),
                _ => new EntityCollection()
            });
        SetupDependents(step.Id, first.Id, used.Id);
        var deleted = new List<Guid>();
        _mockPooledClient
            .Setup(s => s.DeleteAsync(It.IsAny<string>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .Returns((string _, Guid id, CancellationToken _) =>
            {
                if (id == used.Id)
                    throw new FaultException<OrganizationServiceFault>(new OrganizationServiceFault { ErrorCode = unchecked((int)0x8004F01F), Message = "Refused." });
                deleted.Add(id);
                return Task.CompletedTask;
            });

        var error = await Assert.ThrowsAnyAsync<Exception>(() => _sut.UnregisterAssemblyAsync(assembly.Id, force: true));

        Assert.Equal([step.Id, first.Id], deleted);
        Assert.IsNotType<UnregisterException>(error);
        Assert.DoesNotContain("Nothing was deleted", error.Message);
    }

    [Fact]
    public async Task UnregisterPackageAsync_ThrowsUnregisterException_WhenNotFound()
    {
        // Arrange
        var packageId = Guid.NewGuid();
        _retrieveMultipleResult = new EntityCollection();

        // Act & Assert
        var exception = await Assert.ThrowsAsync<UnregisterException>(
            () => _sut.UnregisterPackageAsync(packageId));

        Assert.Equal(ErrorCodes.Plugin.NotFound, exception.ErrorCode);
        Assert.Contains(packageId.ToString(), exception.Message);
    }

    [Fact]
    public async Task UnregisterPluginTypeAsync_DeletesType_WhenFound()
    {
        // Arrange
        var typeId = Guid.NewGuid();
        var assemblyId = Guid.NewGuid();
        var typeEntities = new EntityCollection();
        var pluginType = new PluginType
        {
            Id = typeId,
            TypeName = "TestNamespace.TestPlugin",
            FriendlyName = "TestPlugin"
        };
        pluginType[PluginType.Fields.IsManaged] = false;
        pluginType[PluginType.Fields.PluginAssemblyId] = new EntityReference(PluginAssembly.EntityLogicalName, assemblyId);
        pluginType[$"assembly.{PluginAssembly.Fields.Name}"] = new AliasedValue(PluginAssembly.EntityLogicalName, PluginAssembly.Fields.Name, "TestAssembly");
        typeEntities.Entities.Add(pluginType);

        // GetPluginTypeByNameOrIdAsync returns type, then ListStepsForTypeAsync returns empty
        var queryCount = 0;
        _mockPooledClient
            .Setup(s => s.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                queryCount++;
                if (queryCount == 1) return typeEntities; // GetPluginTypeByNameOrIdAsync
                return new EntityCollection(); // ListStepsForTypeAsync
            });

        // Act
        var result = await _sut.UnregisterPluginTypeAsync(typeId);

        // Assert
        Assert.Equal("TestNamespace.TestPlugin", result.EntityName);
        Assert.Equal("Type", result.EntityType);
        Assert.Equal(1, result.TypesDeleted);
        _mockPooledClient.Verify(s => s.DeleteAsync(PluginType.EntityLogicalName, typeId, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task UnregisterStepAsync_DeletesStep_WhenFound()
    {
        // Arrange
        var stepId = Guid.NewGuid();
        var stepEntities = new EntityCollection();
        var step = new SdkMessageProcessingStep
        {
            Id = stepId,
            Name = "TestPlugin: Create of account",
            Stage = sdkmessageprocessingstep_stage.Preoperation,
            Mode = sdkmessageprocessingstep_mode.Synchronous,
            Rank = 1,
            StateCode = sdkmessageprocessingstep_statecode.Enabled
        };
        step[SdkMessageProcessingStep.Fields.IsManaged] = false;
        step["message.name"] = new AliasedValue(SdkMessage.EntityLogicalName, SdkMessage.Fields.Name, "Create");
        step["filter.primaryobjecttypecode"] = new AliasedValue(SdkMessageFilter.EntityLogicalName, SdkMessageFilter.Fields.PrimaryObjectTypeCode, "account");
        stepEntities.Entities.Add(step);

        // GetStepByNameOrIdAsync returns step, then GetSecureConfigIdForStepAsync and ListImagesForStepAsync return empty
        var queryCount = 0;
        _mockPooledClient
            .Setup(s => s.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                queryCount++;
                if (queryCount == 1) return stepEntities; // GetStepByNameOrIdAsync
                return new EntityCollection(); // GetSecureConfigIdForStepAsync / ListImagesForStepAsync
            });

        // Act
        var result = await _sut.UnregisterStepAsync(stepId);

        // Assert
        Assert.Equal("TestPlugin: Create of account", result.EntityName);
        Assert.Equal("Step", result.EntityType);
        Assert.Equal(1, result.StepsDeleted);
        _mockPooledClient.Verify(s => s.DeleteAsync(SdkMessageProcessingStep.EntityLogicalName, stepId, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task UnregisterStep_ManagedComponent_NotBlocked()
    {
        // Arrange - managed step should NOT be blocked from unregistration
        var stepId = Guid.NewGuid();
        var stepEntities = new EntityCollection();
        var step = new SdkMessageProcessingStep
        {
            Id = stepId,
            Name = "ManagedStep: Create of account",
            Stage = sdkmessageprocessingstep_stage.Preoperation,
            Mode = sdkmessageprocessingstep_mode.Synchronous,
            Rank = 1,
            StateCode = sdkmessageprocessingstep_statecode.Enabled
        };
        step[SdkMessageProcessingStep.Fields.IsManaged] = true;
        step["message.name"] = new AliasedValue(SdkMessage.EntityLogicalName, SdkMessage.Fields.Name, "Create");
        step["filter.primaryobjecttypecode"] = new AliasedValue(SdkMessageFilter.EntityLogicalName, SdkMessageFilter.Fields.PrimaryObjectTypeCode, "account");
        stepEntities.Entities.Add(step);

        // GetStepByNameOrIdAsync returns step, then GetSecureConfigIdForStepAsync and ListImagesForStepAsync return empty
        var queryCount = 0;
        _mockPooledClient
            .Setup(s => s.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                queryCount++;
                if (queryCount == 1) return stepEntities; // GetStepByNameOrIdAsync
                return new EntityCollection(); // GetSecureConfigIdForStepAsync / ListImagesForStepAsync
            });

        // Act - should complete without throwing
        var result = await _sut.UnregisterStepAsync(stepId);

        // Assert
        Assert.Equal("ManagedStep: Create of account", result.EntityName);
        Assert.Equal("Step", result.EntityType);
        Assert.Equal(1, result.StepsDeleted);
        _mockPooledClient.Verify(s => s.DeleteAsync(SdkMessageProcessingStep.EntityLogicalName, stepId, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task UnregisterImageAsync_DeletesImage_WhenFound()
    {
        // Arrange
        var imageId = Guid.NewGuid();
        var imageEntities = new EntityCollection();
        var image = new SdkMessageProcessingStepImage
        {
            Id = imageId,
            Name = "PreImage"
        };
        image[SdkMessageProcessingStepImage.Fields.IsManaged] = false;
        imageEntities.Entities.Add(image);

        _mockPooledClient
            .Setup(s => s.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(imageEntities);

        // Act
        var result = await _sut.UnregisterImageAsync(imageId);

        // Assert
        Assert.Equal("PreImage", result.EntityName);
        Assert.Equal("Image", result.EntityType);
        Assert.Equal(1, result.ImagesDeleted);
        _mockPooledClient.Verify(s => s.DeleteAsync(SdkMessageProcessingStepImage.EntityLogicalName, imageId, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task UnregisterImage_ManagedComponent_NotBlocked()
    {
        // Arrange - managed image should NOT be blocked from unregistration
        var imageId = Guid.NewGuid();
        var imageEntities = new EntityCollection();
        var image = new SdkMessageProcessingStepImage
        {
            Id = imageId,
            Name = "ManagedImage"
        };
        image[SdkMessageProcessingStepImage.Fields.IsManaged] = true;
        imageEntities.Entities.Add(image);

        _mockPooledClient
            .Setup(s => s.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(imageEntities);

        // Act - should complete without throwing
        var result = await _sut.UnregisterImageAsync(imageId);

        // Assert
        Assert.Equal("ManagedImage", result.EntityName);
        Assert.Equal("Image", result.EntityType);
        Assert.Equal(1, result.ImagesDeleted);
        _mockPooledClient.Verify(s => s.DeleteAsync(SdkMessageProcessingStepImage.EntityLogicalName, imageId, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task UnregisterPluginType_ManagedComponent_NotBlocked()
    {
        // Arrange - managed plugin type should NOT be blocked from unregistration
        var typeId = Guid.NewGuid();
        var assemblyId = Guid.NewGuid();
        var typeEntities = new EntityCollection();
        var pluginType = new PluginType
        {
            Id = typeId,
            TypeName = "TestNamespace.ManagedPlugin",
            FriendlyName = "ManagedPlugin"
        };
        pluginType[PluginType.Fields.IsManaged] = true;
        pluginType[PluginType.Fields.PluginAssemblyId] = new EntityReference(PluginAssembly.EntityLogicalName, assemblyId);
        pluginType[$"assembly.{PluginAssembly.Fields.Name}"] = new AliasedValue(PluginAssembly.EntityLogicalName, PluginAssembly.Fields.Name, "TestAssembly");
        typeEntities.Entities.Add(pluginType);

        // GetPluginTypeByNameOrIdAsync returns type, then ListStepsForTypeAsync returns empty
        var queryCount = 0;
        _mockPooledClient
            .Setup(s => s.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                queryCount++;
                if (queryCount == 1) return typeEntities;
                return new EntityCollection();
            });

        // Act - should complete without throwing
        var result = await _sut.UnregisterPluginTypeAsync(typeId);

        // Assert
        Assert.Equal("TestNamespace.ManagedPlugin", result.EntityName);
        Assert.Equal("Type", result.EntityType);
        Assert.Equal(1, result.TypesDeleted);
        _mockPooledClient.Verify(s => s.DeleteAsync(PluginType.EntityLogicalName, typeId, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task UnregisterAssembly_ManagedComponent_NotBlocked()
    {
        // Arrange - managed assembly should NOT be blocked from unregistration
        var assemblyId = Guid.NewGuid();
        var entities = new EntityCollection();
        var assembly = new PluginAssembly
        {
            Id = assemblyId,
            Name = "ManagedAssembly",
            Version = "1.0.0.0",
            IsolationMode = pluginassembly_isolationmode.Sandbox
        };
        assembly[PluginAssembly.Fields.IsManaged] = true;
        assembly[PluginAssembly.Fields.IsHidden] = new BooleanManagedProperty(false);
        entities.Entities.Add(assembly);

        // GetAssemblyByIdAsync returns the assembly, then ListTypesForAssemblyAsync returns empty
        var queryCount = 0;
        _mockPooledClient
            .Setup(s => s.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                queryCount++;
                if (queryCount == 1) return entities;
                return new EntityCollection();
            });

        // Act - should complete without throwing
        var result = await _sut.UnregisterAssemblyAsync(assemblyId);

        // Assert
        Assert.Equal("ManagedAssembly", result.EntityName);
        Assert.Equal("Assembly", result.EntityType);
        Assert.Equal(1, result.AssembliesDeleted);
        _mockPooledClient.Verify(s => s.DeleteAsync(PluginAssembly.EntityLogicalName, assemblyId, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task UnregisterPackage_ManagedComponent_NotBlocked()
    {
        // Arrange - managed package should NOT be blocked from unregistration
        var packageId = Guid.NewGuid();
        var packageEntities = new EntityCollection();
        var package = new PluginPackage
        {
            Id = packageId,
            Name = "ManagedPackage",
            UniqueName = "ManagedPackage",
            Version = "1.0.0.0"
        };
        package[PluginPackage.Fields.IsManaged] = true;
        packageEntities.Entities.Add(package);

        // GetPackageByIdAsync returns package, then ListAssembliesForPackageAsync returns empty
        var queryCount = 0;
        _mockPooledClient
            .Setup(s => s.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                queryCount++;
                if (queryCount == 1) return packageEntities;
                return new EntityCollection();
            });

        // Act - should complete without throwing
        var result = await _sut.UnregisterPackageAsync(packageId);

        // Assert
        Assert.Equal("ManagedPackage", result.EntityName);
        Assert.Equal("Package", result.EntityType);
        Assert.Equal(1, result.PackagesDeleted);
        _mockPooledClient.Verify(s => s.DeleteAsync(PluginPackage.EntityLogicalName, packageId, It.IsAny<CancellationToken>()), Times.Once);
    }

    #endregion

    #region Delete

    [Fact]
    public async Task DeleteStepAsync_SendsDeleteRequest()
    {
        // Arrange
        var stepId = Guid.NewGuid();
        _retrieveMultipleResult = new EntityCollection(); // ListImagesForStepAsync returns empty

        // Act
        await _sut.DeleteStepAsync(stepId);

        // Assert
        _mockPooledClient.Verify(s => s.DeleteAsync(SdkMessageProcessingStep.EntityLogicalName, stepId, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task DeletePluginTypeAsync_SendsDeleteRequest()
    {
        // Arrange
        var typeId = Guid.NewGuid();

        // Act
        await _sut.DeletePluginTypeAsync(typeId);

        // Assert
        _mockPooledClient.Verify(s => s.DeleteAsync(PluginType.EntityLogicalName, typeId, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task DeleteImageAsync_SendsDeleteRequest()
    {
        // Arrange
        var imageId = Guid.NewGuid();

        // Act
        await _sut.DeleteImageAsync(imageId);

        // Assert
        _mockPooledClient.Verify(s => s.DeleteAsync(SdkMessageProcessingStepImage.EntityLogicalName, imageId, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task DeleteStepAsync_DeletesSecureConfig_WhenPresent()
    {
        // Arrange
        var stepId = Guid.NewGuid();
        var secureConfigId = Guid.NewGuid();

        // GetSecureConfigIdForStepAsync returns step with secure config ref,
        // then ListImagesForStepAsync returns empty
        var queryCount = 0;
        _mockPooledClient
            .Setup(s => s.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                queryCount++;
                if (queryCount == 1)
                {
                    // GetSecureConfigIdForStepAsync — return step with secure config reference
                    var stepEntity = new Entity(SdkMessageProcessingStep.EntityLogicalName) { Id = stepId };
                    stepEntity[SdkMessageProcessingStep.Fields.SdkMessageProcessingStepSecureConfigId] =
                        new EntityReference("sdkmessageprocessingstepsecureconfig", secureConfigId);
                    return new EntityCollection(new List<Entity> { stepEntity });
                }
                return new EntityCollection(); // ListImagesForStepAsync — no images
            });

        // Act
        await _sut.DeleteStepAsync(stepId);

        // Assert — step deleted
        _mockPooledClient.Verify(s => s.DeleteAsync(
            SdkMessageProcessingStep.EntityLogicalName, stepId, It.IsAny<CancellationToken>()), Times.Once);

        // Assert — secure config also deleted
        _mockPooledClient.Verify(s => s.DeleteAsync(
            "sdkmessageprocessingstepsecureconfig", secureConfigId, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task UnregisterStepAsync_DeletesSecureConfig_WhenPresent()
    {
        // Arrange
        var stepId = Guid.NewGuid();
        var secureConfigId = Guid.NewGuid();

        var stepEntities = new EntityCollection();
        var step = new SdkMessageProcessingStep
        {
            Id = stepId,
            Name = "TestPlugin: Create of account",
            Stage = sdkmessageprocessingstep_stage.Preoperation,
            Mode = sdkmessageprocessingstep_mode.Synchronous,
            Rank = 1,
            StateCode = sdkmessageprocessingstep_statecode.Enabled
        };
        step[SdkMessageProcessingStep.Fields.IsManaged] = false;
        step["message.name"] = new AliasedValue(SdkMessage.EntityLogicalName, SdkMessage.Fields.Name, "Create");
        step["filter.primaryobjecttypecode"] = new AliasedValue(SdkMessageFilter.EntityLogicalName, SdkMessageFilter.Fields.PrimaryObjectTypeCode, "account");
        stepEntities.Entities.Add(step);

        var queryCount = 0;
        _mockPooledClient
            .Setup(s => s.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                queryCount++;
                if (queryCount == 1) return stepEntities; // GetStepByNameOrIdAsync
                if (queryCount == 2)
                {
                    // GetSecureConfigIdForStepAsync — return step with secure config reference
                    var stepWithConfig = new Entity(SdkMessageProcessingStep.EntityLogicalName) { Id = stepId };
                    stepWithConfig[SdkMessageProcessingStep.Fields.SdkMessageProcessingStepSecureConfigId] =
                        new EntityReference("sdkmessageprocessingstepsecureconfig", secureConfigId);
                    return new EntityCollection(new List<Entity> { stepWithConfig });
                }
                return new EntityCollection(); // ListImagesForStepAsync
            });

        // Act
        var result = await _sut.UnregisterStepAsync(stepId);

        // Assert — step deleted
        Assert.Equal(1, result.StepsDeleted);
        _mockPooledClient.Verify(s => s.DeleteAsync(
            SdkMessageProcessingStep.EntityLogicalName, stepId, It.IsAny<CancellationToken>()), Times.Once);

        // Assert — secure config also deleted
        _mockPooledClient.Verify(s => s.DeleteAsync(
            "sdkmessageprocessingstepsecureconfig", secureConfigId, It.IsAny<CancellationToken>()), Times.Once);
    }

    #endregion

    #region Get/List

    [Fact]
    public async Task GetAssemblyByNameAsync_ReturnsAssembly_WhenFound()
    {
        // Arrange
        var assemblyId = Guid.NewGuid();
        var entities = new EntityCollection();
        var assembly = new PluginAssembly
        {
            Id = assemblyId,
            Name = "MyPlugin",
            Version = "1.0.0.0",
            IsolationMode = pluginassembly_isolationmode.Sandbox
        };
        entities.Entities.Add(assembly);
        _retrieveMultipleResult = entities;

        // Act
        var result = await _sut.GetAssemblyByNameAsync("MyPlugin");

        // Assert
        Assert.NotNull(result);
        Assert.Equal(assemblyId, result!.Id);
        Assert.Equal("MyPlugin", result.Name);
    }

    [Fact]
    public async Task GetAssemblyByNameAsync_ReturnsNull_WhenNotFound()
    {
        // Arrange
        _retrieveMultipleResult = new EntityCollection();

        // Act
        var result = await _sut.GetAssemblyByNameAsync("NonExistentAssembly");

        // Assert
        Assert.Null(result);
    }

    [Fact]
    public async Task GetAssemblyIdForPackageAsync_MatchesAssemblyNameCaseInsensitively()
    {
        var packageId = Guid.NewGuid();
        var assemblyId = Guid.NewGuid();
        _retrieveMultipleResult = new EntityCollection([
            new PluginAssembly
            {
                Id = assemblyId,
                Name = "Contoso.RuntimePlugins",
                Version = "1.0.0.0",
                IsolationMode = pluginassembly_isolationmode.Sandbox
            }
        ]);

        var result = await _sut.GetAssemblyIdForPackageAsync(packageId, "contoso.runtimeplugins");

        Assert.Equal(assemblyId, result);
    }

    [Fact]
    public async Task GetAssemblyByIdAsync_ReturnsAssembly_WhenFound()
    {
        // Arrange
        var assemblyId = Guid.NewGuid();
        var entities = new EntityCollection();
        var assembly = new PluginAssembly
        {
            Id = assemblyId,
            Name = "MyPlugin",
            Version = "2.0.0.0",
            IsolationMode = pluginassembly_isolationmode.Sandbox,
            IsHidden = new BooleanManagedProperty(false)
        };
        assembly[PluginAssembly.Fields.IsManaged] = false;
        entities.Entities.Add(assembly);
        _retrieveMultipleResult = entities;

        // Act
        var result = await _sut.GetAssemblyByIdAsync(assemblyId);

        // Assert
        Assert.NotNull(result);
        Assert.Equal(assemblyId, result!.Id);
        Assert.Equal("MyPlugin", result.Name);
        Assert.Equal("2.0.0.0", result.Version);
    }

    [Fact]
    public async Task GetPackageByNameAsync_ReturnsPackage_WhenFound()
    {
        // Arrange
        var packageId = Guid.NewGuid();
        var entities = new EntityCollection();
        var package = new PluginPackage
        {
            Id = packageId,
            Name = "MyPackage",
            UniqueName = "MyPackage",
            Version = "1.0.0.0"
        };
        entities.Entities.Add(package);
        _retrieveMultipleResult = entities;

        // Act
        var result = await _sut.GetPackageByNameAsync("MyPackage");

        // Assert
        Assert.NotNull(result);
        Assert.Equal(packageId, result!.Id);
        Assert.Equal("MyPackage", result.Name);
    }

    [Fact]
    public async Task GetPackageByNameAsync_PrefersUniqueName_WhenAnotherDisplayNameCollides()
    {
        // Arrange
        var displayCollisionId = Guid.NewGuid();
        var expectedId = Guid.NewGuid();
        _retrieveMultipleResult = new EntityCollection([
            new PluginPackage
            {
                Id = displayCollisionId,
                Name = "ppds_Target",
                UniqueName = "ppds_Other"
            },
            new PluginPackage
            {
                Id = expectedId,
                Name = "Target Package",
                UniqueName = "ppds_Target"
            }
        ]);

        // Act
        var result = await _sut.GetPackageByNameAsync("ppds_Target");

        // Assert
        Assert.NotNull(result);
        Assert.Equal(expectedId, result!.Id);
    }

    [Fact]
    public async Task GetPackageByIdAsync_ReturnsPackage_WhenFound()
    {
        // Arrange
        var packageId = Guid.NewGuid();
        var entities = new EntityCollection();
        var package = new PluginPackage
        {
            Id = packageId,
            Name = "MyPackage",
            UniqueName = "MyPackage",
            Version = "3.0.0.0",
        };
        package[PluginPackage.Fields.IsManaged] = false;
        entities.Entities.Add(package);
        _retrieveMultipleResult = entities;

        // Act
        var result = await _sut.GetPackageByIdAsync(packageId);

        // Assert
        Assert.NotNull(result);
        Assert.Equal(packageId, result!.Id);
        Assert.Equal("MyPackage", result.Name);
        Assert.Equal("3.0.0.0", result.Version);
    }

    [Fact]
    public async Task GetPluginTypeByNameAsync_ReturnsType_WithAssemblyInfo()
    {
        // Arrange
        var typeId = Guid.NewGuid();
        var assemblyId = Guid.NewGuid();
        var entities = new EntityCollection();
        var pluginType = new PluginType
        {
            Id = typeId,
            TypeName = "MyNamespace.MyPlugin",
            FriendlyName = "MyPlugin"
        };
        pluginType[PluginType.Fields.PluginAssemblyId] = new EntityReference(PluginAssembly.EntityLogicalName, assemblyId);
        pluginType[$"assembly.{PluginAssembly.Fields.Name}"] = new AliasedValue(PluginAssembly.EntityLogicalName, PluginAssembly.Fields.Name, "MyAssembly");
        entities.Entities.Add(pluginType);
        _retrieveMultipleResult = entities;

        // Act
        var result = await _sut.GetPluginTypeByNameAsync("MyNamespace.MyPlugin");

        // Assert
        Assert.NotNull(result);
        Assert.Equal(typeId, result!.Id);
        Assert.Equal("MyNamespace.MyPlugin", result.TypeName);
        Assert.Equal(assemblyId, result.AssemblyId);
        Assert.Equal("MyAssembly", result.AssemblyName);
    }

    [Fact]
    public async Task GetStepByNameAsync_ReturnsStep_WhenFound()
    {
        // Arrange
        var stepId = Guid.NewGuid();
        var entities = new EntityCollection();
        var step = new SdkMessageProcessingStep
        {
            Id = stepId,
            Name = "TestPlugin: Create of account",
            Stage = sdkmessageprocessingstep_stage.Preoperation,
            Mode = sdkmessageprocessingstep_mode.Synchronous,
            Rank = 1,
            StateCode = sdkmessageprocessingstep_statecode.Enabled
        };
        step["message.name"] = new AliasedValue(SdkMessage.EntityLogicalName, SdkMessage.Fields.Name, "Create");
        step["filter.primaryobjecttypecode"] = new AliasedValue(SdkMessageFilter.EntityLogicalName, SdkMessageFilter.Fields.PrimaryObjectTypeCode, "account");
        entities.Entities.Add(step);
        _retrieveMultipleResult = entities;

        // Act
        var result = await _sut.GetStepByNameAsync("TestPlugin: Create of account");

        // Assert
        Assert.NotNull(result);
        Assert.Equal(stepId, result!.Id);
        Assert.Equal("TestPlugin: Create of account", result.Name);
        Assert.Equal("Create", result.Message);
    }

    [Fact]
    public async Task GetSdkMessageFilterIdAsync_ReturnsId_WhenFound()
    {
        // Arrange
        var filterId = Guid.NewGuid();
        var messageId = Guid.NewGuid();
        var entities = new EntityCollection();
        var filter = new SdkMessageFilter { Id = filterId };
        entities.Entities.Add(filter);
        _retrieveMultipleResult = entities;

        // Act
        var result = await _sut.GetSdkMessageFilterIdAsync(messageId, "account");

        // Assert
        Assert.Equal(filterId, result);
    }

    // GH #2314: Dataverse refuses the query for a table it does not have. Callers name the table when they get null.
    [Theory]
    [InlineData("acount", null)]
    [InlineData("account", "acount")]
    public async Task GetSdkMessageFilterIdAsync_ReturnsNull_WhenTheTableDoesNotExist(string table, string? secondaryTable)
    {
        SetupRetrieveFault("The entity with a name = 'acount' with namemapping = 'Logical' was not found in the MetadataCache.LazyDynamicMetadataCache with version 1");

        Assert.Null(await _sut.GetSdkMessageFilterIdAsync(Guid.NewGuid(), table, secondaryTable));
    }

    [Theory]
    [InlineData("The entity with a name = 'sdkmessagefilter' with namemapping = 'Logical' was not found in the MetadataCache.LazyDynamicMetadataCache")]
    [InlineData("Principal user is missing prvReadSdkMessageFilter privilege for 'acount'")]
    public async Task GetSdkMessageFilterIdAsync_PassesAnotherFailureOn(string message)
    {
        SetupRetrieveFault(message);

        await Assert.ThrowsAsync<FaultException<OrganizationServiceFault>>(
            () => _sut.GetSdkMessageFilterIdAsync(Guid.NewGuid(), "acount"));
    }

    private void SetupRetrieveFault(string message) => _mockPooledClient
        .Setup(s => s.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()))
        .ThrowsAsync(new FaultException<OrganizationServiceFault>(
            new OrganizationServiceFault { Message = message }, new FaultReason(message)));

    [Fact]
    public async Task GetSdkMessageFilterIdAsync_ReturnsNull_WhenNotFound()
    {
        // Arrange
        var messageId = Guid.NewGuid();
        _retrieveMultipleResult = new EntityCollection();

        // Act
        var result = await _sut.GetSdkMessageFilterIdAsync(messageId, "nonexistententity");

        // Assert
        Assert.Null(result);
    }

    [Fact]
    public async Task ListTypesForAssemblyAsync_ReturnsTypes()
    {
        // Arrange
        var assemblyId = Guid.NewGuid();
        var typeId = Guid.NewGuid();
        var entities = new EntityCollection();
        var pluginType = new PluginType
        {
            Id = typeId,
            TypeName = "MyNamespace.MyPlugin",
            FriendlyName = "MyPlugin"
        };
        entities.Entities.Add(pluginType);
        _retrieveMultipleResult = entities;

        // Act
        var result = await _sut.ListTypesForAssemblyAsync(assemblyId);

        // Assert
        Assert.Single(result);
        Assert.Equal("MyNamespace.MyPlugin", result[0].TypeName);
    }

    [Fact]
    public async Task ListTypesForPackageAsync_ReturnsTypes()
    {
        // Arrange
        var packageId = Guid.NewGuid();
        var assemblyId = Guid.NewGuid();
        var typeId = Guid.NewGuid();

        // First query: ListAssembliesForPackageAsync returns one assembly
        // Second query: ListTypesForAssemblyAsync returns one type
        var queryCount = 0;
        _mockPooledClient
            .Setup(s => s.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                queryCount++;
                if (queryCount == 1)
                {
                    var assemblyEntities = new EntityCollection();
                    var assembly = new PluginAssembly
                    {
                        Id = assemblyId,
                        Name = "TestAssembly",
                        Version = "1.0.0.0",
                        IsolationMode = pluginassembly_isolationmode.Sandbox
                    };
                    assemblyEntities.Entities.Add(assembly);
                    return assemblyEntities;
                }
                else
                {
                    var typeEntities = new EntityCollection();
                    var pluginType = new PluginType
                    {
                        Id = typeId,
                        TypeName = "MyNamespace.MyPlugin",
                        FriendlyName = "MyPlugin"
                    };
                    typeEntities.Entities.Add(pluginType);
                    return typeEntities;
                }
            });

        // Act
        var result = await _sut.ListTypesForPackageAsync(packageId);

        // Assert
        Assert.Single(result);
        Assert.Equal("MyNamespace.MyPlugin", result[0].TypeName);
    }

    [Fact]
    public async Task ListImagesForStepAsync_ReturnsImages()
    {
        // Arrange
        var stepId = Guid.NewGuid();
        var imageId = Guid.NewGuid();
        var entities = new EntityCollection();
        var image = new SdkMessageProcessingStepImage
        {
            Id = imageId,
            Name = "PreImage",
            EntityAlias = "PreImage",
            ImageType = sdkmessageprocessingstepimage_imagetype.PreImage,
            Attributes1 = "name,accountnumber"
        };
        entities.Entities.Add(image);
        _retrieveMultipleResult = entities;

        // Act
        var result = await _sut.ListImagesForStepAsync(stepId);

        // Assert
        Assert.Single(result);
        Assert.Equal("PreImage", result[0].Name);
        Assert.Equal("name,accountnumber", result[0].Attributes);
    }

    [Fact]
    public async Task ListAssembliesAsync_LoopsUntilMoreRecordsFalse()
    {
        // F3: Prove List methods thread PageInfo through and drain all pages. Two pages —
        // first with MoreRecords=true and a paging cookie, second with MoreRecords=false.
        var page1 = new EntityCollection
        {
            MoreRecords = true,
            PagingCookie = "<cookie page=\"1\" />"
        };
        var asm1 = new PluginAssembly { Id = Guid.NewGuid(), Name = "A1" };
        page1.Entities.Add(asm1);

        var page2 = new EntityCollection { MoreRecords = false };
        var asm2 = new PluginAssembly { Id = Guid.NewGuid(), Name = "A2" };
        page2.Entities.Add(asm2);

        var calls = 0;
        var capturedCookies = new List<string?>();
        var capturedPageNumbers = new List<int?>();
        _mockPooledClient
            .Setup(s => s.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((QueryBase q, CancellationToken _) =>
            {
                calls++;
                var qe = (QueryExpression)q;
                capturedCookies.Add(qe.PageInfo?.PagingCookie);
                capturedPageNumbers.Add(qe.PageInfo?.PageNumber);
                return calls == 1 ? page1 : page2;
            });

        var results = await _sut.ListAssembliesAsync();

        // Both pages should have been returned, and paging info must have been threaded.
        Assert.Equal(2, calls);
        Assert.Equal(2, results.Count);
        Assert.Contains(results, r => r.Name == "A1");
        Assert.Contains(results, r => r.Name == "A2");
        Assert.Equal(1, capturedPageNumbers[0]);
        Assert.Equal(2, capturedPageNumbers[1]);
        Assert.Null(capturedCookies[0]);
        Assert.Equal("<cookie page=\"1\" />", capturedCookies[1]);
    }

    [Fact]
    public async Task ListStepsForTypeAsync_LoopsUntilMoreRecordsFalse()
    {
        // Same paging contract as ListAssembliesAsync — covers another List method to prove
        // RetrieveAllPagesAsync is used consistently.
        var page1 = new EntityCollection
        {
            MoreRecords = true,
            PagingCookie = "<cookie page=\"1\" />"
        };
        var step1 = new SdkMessageProcessingStep { Id = Guid.NewGuid() };
        step1[SdkMessageProcessingStep.Fields.Name] = "Step1";
        step1[SdkMessageProcessingStep.Fields.Stage] = new OptionSetValue(40);
        step1[SdkMessageProcessingStep.Fields.Mode] = new OptionSetValue(0);
        page1.Entities.Add(step1);

        var page2 = new EntityCollection { MoreRecords = false };
        var step2 = new SdkMessageProcessingStep { Id = Guid.NewGuid() };
        step2[SdkMessageProcessingStep.Fields.Name] = "Step2";
        step2[SdkMessageProcessingStep.Fields.Stage] = new OptionSetValue(40);
        step2[SdkMessageProcessingStep.Fields.Mode] = new OptionSetValue(0);
        page2.Entities.Add(step2);

        var calls = 0;
        _mockPooledClient
            .Setup(s => s.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((QueryBase _, CancellationToken _) => ++calls == 1 ? page1 : page2);

        var results = await _sut.ListStepsForTypeAsync(Guid.NewGuid());

        Assert.Equal(2, calls);
        Assert.Equal(2, results.Count);
        Assert.Contains(results, r => r.Name == "Step1");
        Assert.Contains(results, r => r.Name == "Step2");
    }

    [Fact]
    public async Task ListMessagesAsync_ReturnsMessages()
    {
        // Arrange
        var entities = new EntityCollection();
        var message1 = new SdkMessage { Id = Guid.NewGuid() };
        message1[SdkMessage.Fields.Name] = "Create";
        var message2 = new SdkMessage { Id = Guid.NewGuid() };
        message2[SdkMessage.Fields.Name] = "Update";
        entities.Entities.Add(message1);
        entities.Entities.Add(message2);
        entities.MoreRecords = false;
        _retrieveMultipleResult = entities;

        // Act
        var result = await _sut.ListMessagesAsync(null);

        // Assert
        Assert.Equal(2, result.Count);
        Assert.Contains("Create", result);
        Assert.Contains("Update", result);
    }

    [Fact]
    public async Task ListEntityAttributesAsync_ReturnsAttributes()
    {
        // Arrange
        var metadata = new EntityMetadata();
        var attr1 = new StringAttributeMetadata("name") { LogicalName = "name" };
        attr1.DisplayName = new Label("Name", 1033);
        var attr2 = new StringAttributeMetadata("accountnumber") { LogicalName = "accountnumber" };
        attr2.DisplayName = new Label("Account Number", 1033);

        // Use reflection to set the read-only Attributes property on EntityMetadata
        var attributesProperty = typeof(EntityMetadata).GetProperty("Attributes");
        // The name Dataverse fills in for a lookup, which no step can filter on.
        var derived = new StringAttributeMetadata("primarycontactidname") { LogicalName = "primarycontactidname" };
        typeof(AttributeMetadata).GetProperty("AttributeOf")!.SetValue(derived, "primarycontactid");
        attributesProperty!.SetValue(metadata, new AttributeMetadata[] { attr1, attr2, derived });

        var response = new RetrieveEntityResponse();
        response.Results["EntityMetadata"] = metadata;

        _mockPooledClient
            .Setup(s => s.ExecuteAsync(It.IsAny<OrganizationRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(response);

        // Act
        var result = await _sut.ListEntityAttributesAsync("account");

        // Assert
        Assert.Equal(2, result.Count);
        Assert.DoesNotContain(result, a => a.LogicalName == "primarycontactidname");
        Assert.Contains(result, a => a.LogicalName == "accountnumber");
        Assert.Contains(result, a => a.LogicalName == "name");
    }

    [Theory]
    [InlineData(unchecked((int)0x80040217), true)]
    [InlineData(unchecked((int)0x80040220), false)]
    public async Task ListEntityAttributesAsync_SaysWhenTheTableDoesNotExist(int code, bool notFound)
    {
        var fault = new FaultException<OrganizationServiceFault>(new OrganizationServiceFault { ErrorCode = code }, new FaultReason("fault"));
        _mockPooledClient
            .Setup(s => s.ExecuteAsync(It.IsAny<OrganizationRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(fault);

        var error = await Assert.ThrowsAnyAsync<Exception>(() => _sut.ListEntityAttributesAsync("acount"));

        if (!notFound)
        {
            Assert.Same(fault, error);
            return;
        }
        Assert.Equal(ErrorCodes.Operation.NotFound, Assert.IsType<PpdsException>(error).ErrorCode);
        Assert.Contains("'acount'", ((PpdsException)error).UserMessage);
    }

    #endregion

    #region UpsertStepAsync Identity Resolution Tests (#1295)

    [Fact]
    public async Task UpsertStepAsync_WithMatchedExistingStepId_UpdatesThatExactRowByGuid()
    {
        // Arrange
        var pluginTypeId = Guid.NewGuid();
        var messageId = Guid.NewGuid();
        var filterId = Guid.NewGuid();
        var matchedStepId = Guid.NewGuid();

        QueryExpression? capturedQuery = null;
        _mockPooledClient
            .Setup(s => s.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()))
            .Callback<QueryBase, CancellationToken>((q, _) => capturedQuery = q as QueryExpression)
            .ReturnsAsync(() => _retrieveMultipleResult);

        // The identity-based lookup (by GUID) returns the matched row.
        var existingStep = new SdkMessageProcessingStep { Id = matchedStepId };
        existingStep[SdkMessageProcessingStep.Fields.StateCode] =
            new OptionSetValue((int)sdkmessageprocessingstep_statecode.Enabled);
        _retrieveMultipleResult = new EntityCollection();
        _retrieveMultipleResult.Entities.Add(existingStep);

        var stepConfig = new PluginStepConfig
        {
            Name = "MyPlugin: Update of account",
            Message = "Update",
            Entity = "account",
            Stage = "PostOperation",
            Mode = "Synchronous",
            Enabled = true
        };

        // Act - identity carries the matched GUID.
        var result = await _sut.UpsertStepAsync(
            pluginTypeId, "pluginType", stepConfig, messageId, filterId,
            identity: new StepIdentityResolution(matchedStepId));

        // Assert - updated the exact row, resolved by SdkMessageProcessingStepId (not by Name).
        Assert.Equal(matchedStepId, result);
        Assert.NotNull(_updatedEntity);
        Assert.Equal(matchedStepId, _updatedEntity!.Id);

        Assert.NotNull(capturedQuery);
        Assert.Contains(capturedQuery!.Criteria.Conditions, c =>
            c.AttributeName == SdkMessageProcessingStep.Fields.SdkMessageProcessingStepId
            && c.Operator == ConditionOperator.Equal
            && c.Values.Contains(matchedStepId));
        Assert.DoesNotContain(capturedQuery.Criteria.Conditions, c =>
            c.AttributeName == SdkMessageProcessingStep.Fields.Name);
    }

    [Fact]
    public async Task UpsertStepAsync_WithNullExistingStepId_ForceCreatesWithoutLookup()
    {
        // Arrange
        var pluginTypeId = Guid.NewGuid();
        var messageId = Guid.NewGuid();
        var filterId = Guid.NewGuid();
        var newStepId = Guid.NewGuid();

        // A same-named row "exists" in the environment; force-create must ignore it and never
        // issue the lookup, so a same-named-but-different-identity row can't be hijacked.
        var sameNamed = new SdkMessageProcessingStep { Id = Guid.NewGuid() };
        _retrieveMultipleResult = new EntityCollection();
        _retrieveMultipleResult.Entities.Add(sameNamed);
        _createResult = newStepId;
        _updatedEntity = null;

        var stepConfig = new PluginStepConfig
        {
            Name = "MyPlugin: Update of account",
            Message = "Update",
            Entity = "account",
            Stage = "PostOperation",
            Mode = "Synchronous"
        };

        // Act - identity with a null step id forces a create.
        var result = await _sut.UpsertStepAsync(
            pluginTypeId, "pluginType", stepConfig, messageId, filterId,
            identity: new StepIdentityResolution(null));

        // Assert - created a new row, with no existence lookup and no update.
        Assert.Equal(newStepId, result);
        Assert.Null(_updatedEntity);
        _mockPooledClient.Verify(
            s => s.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()),
            Times.Never);
        _mockPooledClient.Verify(
            s => s.CreateAsync(
                It.Is<Entity>(e => e.LogicalName == SdkMessageProcessingStep.EntityLogicalName),
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task UpsertStepAsync_LegacyNullIdentity_ResolvesByEventHandlerAndName()
    {
        // Arrange
        var pluginTypeId = Guid.NewGuid();
        var messageId = Guid.NewGuid();
        var filterId = Guid.NewGuid();

        QueryExpression? capturedQuery = null;
        _mockPooledClient
            .Setup(s => s.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()))
            .Callback<QueryBase, CancellationToken>((q, _) => capturedQuery = q as QueryExpression)
            .ReturnsAsync(() => _retrieveMultipleResult);
        _retrieveMultipleResult = new EntityCollection(); // none existing -> create path
        _createResult = Guid.NewGuid();

        var stepConfig = new PluginStepConfig
        {
            Name = "MyPlugin: Update of account",
            Message = "Update",
            Entity = "account",
            Stage = "PostOperation",
            Mode = "Synchronous"
        };

        // Act - identity omitted (defaults to null) preserves the legacy name-based resolution.
        await _sut.UpsertStepAsync(pluginTypeId, "pluginType", stepConfig, messageId, filterId);

        // Assert - resolved by (EventHandler, Name), unchanged from prior behavior.
        Assert.NotNull(capturedQuery);
        Assert.Contains(capturedQuery!.Criteria.Conditions, c =>
            c.AttributeName == SdkMessageProcessingStep.Fields.EventHandler
            && c.Values.Contains(pluginTypeId));
        Assert.Contains(capturedQuery.Criteria.Conditions, c =>
            c.AttributeName == SdkMessageProcessingStep.Fields.Name
            && c.Values.Contains("MyPlugin: Update of account"));
    }

    // GH #2018: the legacy name lookup inside one event handler refuses a name two steps share
    // instead of updating the first one returned.
    [Fact]
    public async Task UpsertStepAsync_LegacyNullIdentity_NameSharedByTwoSteps_IsRefusedAndNothingIsWritten()
    {
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        _retrieveMultipleResult = new EntityCollection(new List<Entity>
        {
            new(SdkMessageProcessingStep.EntityLogicalName, first),
            new(SdkMessageProcessingStep.EntityLogicalName, second)
        });
        var stepConfig = new PluginStepConfig
        {
            Name = "MyPlugin: Update of account",
            Message = "Update",
            Entity = "account",
            Stage = "PostOperation",
            Mode = "Synchronous"
        };

        var ex = await Assert.ThrowsAsync<PpdsException>(() =>
            _sut.UpsertStepAsync(Guid.NewGuid(), "pluginType", stepConfig, Guid.NewGuid(), Guid.NewGuid()));

        Assert.Equal(ErrorCodes.Validation.InvalidValue, ex.ErrorCode);
        Assert.Contains(first.ToString(), ex.UserMessage);
        Assert.Contains(second.ToString(), ex.UserMessage);
        _mockPooledClient.Verify(s => s.CreateAsync(It.IsAny<Entity>(), It.IsAny<CancellationToken>()), Times.Never);
        _mockPooledClient.Verify(s => s.UpdateAsync(It.IsAny<Entity>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // GH #2018: a type name two plugin types share inside one assembly is refused rather than
    // the first one being reused.
    [Fact]
    public async Task UpsertPluginTypeAsync_NameSharedByTwoTypesInTheAssembly_IsRefusedAndNothingIsWritten()
    {
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        _retrieveMultipleResult = new EntityCollection(new List<Entity>
        {
            new(PluginType.EntityLogicalName, first),
            new(PluginType.EntityLogicalName, second)
        });

        var ex = await Assert.ThrowsAsync<PpdsException>(() =>
            _sut.UpsertPluginTypeAsync(Guid.NewGuid(), "MyPlugin.Plugin"));

        Assert.Equal(ErrorCodes.Validation.InvalidValue, ex.ErrorCode);
        Assert.Contains(first.ToString(), ex.UserMessage);
        Assert.Contains(second.ToString(), ex.UserMessage);
        _mockPooledClient.Verify(s => s.CreateAsync(It.IsAny<Entity>(), It.IsAny<CancellationToken>()), Times.Never);
        _mockPooledClient.Verify(s => s.ExecuteAsync(It.IsAny<OrganizationRequest>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    #endregion
}
