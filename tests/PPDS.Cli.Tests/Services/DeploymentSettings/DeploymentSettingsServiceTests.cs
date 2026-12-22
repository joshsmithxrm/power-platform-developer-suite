using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using PPDS.Cli.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using PPDS.Dataverse.Configuration;
using PPDS.Dataverse.DependencyInjection;
using PPDS.Dataverse.Pooling;
using PPDS.Dataverse.Models;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Services.ConnectionReferences;
using PPDS.Cli.Services.DeploymentSettings;
using PPDS.Cli.Services.EnvironmentVariables;
using Xunit;

namespace PPDS.Cli.Tests.Services.DeploymentSettings;

public class DeploymentSettingsServiceTests
{
    [Fact]
    public void Constructor_ThrowsOnNullEnvVarService()
    {
        // Arrange
        var connectionRefService = new Mock<IConnectionReferenceService>().Object;
        var logger = new NullLogger<DeploymentSettingsService>();

        // Act
        var act = () => new DeploymentSettingsService(null!, connectionRefService, logger);

        // Assert
        act.Should().Throw<ArgumentNullException>()
            .And.ParamName.Should().Be("envVarService");
    }

    [Fact]
    public void Constructor_ThrowsOnNullConnectionRefService()
    {
        // Arrange
        var envVarService = new Mock<IEnvironmentVariableService>().Object;
        var logger = new NullLogger<DeploymentSettingsService>();

        // Act
        var act = () => new DeploymentSettingsService(envVarService, null!, logger);

        // Assert
        act.Should().Throw<ArgumentNullException>()
            .And.ParamName.Should().Be("connectionRefService");
    }

    [Fact]
    public void Constructor_ThrowsOnNullLogger()
    {
        // Arrange
        var envVarService = new Mock<IEnvironmentVariableService>().Object;
        var connectionRefService = new Mock<IConnectionReferenceService>().Object;

        // Act
        var act = () => new DeploymentSettingsService(envVarService, connectionRefService, null!);

        // Assert
        act.Should().Throw<ArgumentNullException>()
            .And.ParamName.Should().Be("logger");
    }

    [Fact]
    public void Constructor_CreatesInstance()
    {
        // Arrange
        var envVarService = new Mock<IEnvironmentVariableService>().Object;
        var connectionRefService = new Mock<IConnectionReferenceService>().Object;
        var logger = new NullLogger<DeploymentSettingsService>();

        // Act
        var service = new DeploymentSettingsService(envVarService, connectionRefService, logger);

        // Assert
        service.Should().NotBeNull();
    }

    [Fact]
    public void AddCliApplicationServices_RegistersIDeploymentSettingsService()
    {
        // Arrange
        var services = new ServiceCollection();
        services.AddLogging();
        services.RegisterDataverseServices();
        services.AddSingleton<IDataverseConnectionPool>(new Mock<IDataverseConnectionPool>().Object);
        services.AddCliApplicationServices();
        // Act
        var provider = services.BuildServiceProvider();
        var dsService = provider.GetService<IDeploymentSettingsService>();

        // Assert
        dsService.Should().NotBeNull();
        dsService.Should().BeOfType<DeploymentSettingsService>();
    }

    [Fact]
    public void AddCliApplicationServices_DeploymentSettingsServiceIsTransient()
    {
        // Arrange
        var services = new ServiceCollection();
        services.AddLogging();
        services.RegisterDataverseServices();
        services.AddSingleton<IDataverseConnectionPool>(new Mock<IDataverseConnectionPool>().Object);
        services.AddCliApplicationServices();
        // Act
        var provider = services.BuildServiceProvider();
        var service1 = provider.GetService<IDeploymentSettingsService>();
        var service2 = provider.GetService<IDeploymentSettingsService>();

        // Assert
        service1.Should().NotBeSameAs(service2);
    }

    [Fact]
    public async Task GenerateAsync_ReturnsSettingsWithEnvVarsAndConnectionRefs()
    {
        // Arrange
        var envVarService = new Mock<IEnvironmentVariableService>();
        envVarService.Setup(s => s.ListAsync(It.IsAny<string?>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ListResult<EnvironmentVariableInfo> { Items =
            [
                new()
                {
                    Id = Guid.NewGuid(),
                    SchemaName = "cr_TestVar1",
                    DisplayName = "Test Variable 1",
                    Type = "String",
                    CurrentValue = "value1"
                },
                new()
                {
                    Id = Guid.NewGuid(),
                    SchemaName = "cr_TestVar2",
                    DisplayName = "Test Variable 2",
                    Type = "String",
                    DefaultValue = "default2"
                }
            ] });

        var connectionRefService = new Mock<IConnectionReferenceService>();
        connectionRefService.Setup(s => s.ListAsync(It.IsAny<string?>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ListResult<ConnectionReferenceInfo> { Items = new List<ConnectionReferenceInfo>
            {
                new()
                {
                    Id = Guid.NewGuid(),
                    LogicalName = "cr_dataverse",
                    ConnectionId = "conn-123",
                    ConnectorId = "/providers/Microsoft.PowerApps/apis/shared_commondataserviceforapps"
                }
            } });

        var logger = new NullLogger<DeploymentSettingsService>();
        var service = new DeploymentSettingsService(envVarService.Object, connectionRefService.Object, logger);

        // Act
        var result = await service.GenerateAsync("TestSolution");

        // Assert
        result.EnvironmentVariables.Should().HaveCount(2);
        result.EnvironmentVariables[0].SchemaName.Should().Be("cr_TestVar1");
        result.EnvironmentVariables[0].Value.Should().Be("value1");
        result.EnvironmentVariables[1].SchemaName.Should().Be("cr_TestVar2");
        result.EnvironmentVariables[1].Value.Should().Be("default2");

        result.ConnectionReferences.Should().HaveCount(1);
        result.ConnectionReferences[0].LogicalName.Should().Be("cr_dataverse");
        result.ConnectionReferences[0].ConnectionId.Should().Be("conn-123");
    }

    [Fact]
    public async Task GenerateAsync_ExcludesSecretEnvironmentVariables()
    {
        // Arrange
        var envVarService = new Mock<IEnvironmentVariableService>();
        envVarService.Setup(s => s.ListAsync(It.IsAny<string?>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ListResult<EnvironmentVariableInfo> { Items =
            [
                new() { Id = Guid.NewGuid(), SchemaName = "cr_NormalVar", Type = "String", CurrentValue = "normal" },
                new() { Id = Guid.NewGuid(), SchemaName = "cr_SecretVar", Type = "Secret", CurrentValue = "secret-value" }
            ] });

        var connectionRefService = new Mock<IConnectionReferenceService>();
        connectionRefService.Setup(s => s.ListAsync(It.IsAny<string?>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ListResult<ConnectionReferenceInfo> { Items = [] });

        var logger = new NullLogger<DeploymentSettingsService>();
        var service = new DeploymentSettingsService(envVarService.Object, connectionRefService.Object, logger);

        // Act
        var result = await service.GenerateAsync("TestSolution");

        // Assert
        result.EnvironmentVariables.Should().HaveCount(1);
        result.EnvironmentVariables[0].SchemaName.Should().Be("cr_NormalVar");
    }

    [Fact]
    public async Task GenerateAsync_SortsEntriesByName()
    {
        // Arrange
        var envVarService = new Mock<IEnvironmentVariableService>();
        envVarService.Setup(s => s.ListAsync(It.IsAny<string?>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ListResult<EnvironmentVariableInfo> { Items =
            [
                new() { Id = Guid.NewGuid(), SchemaName = "cr_Zebra", Type = "String" },
                new() { Id = Guid.NewGuid(), SchemaName = "cr_Apple", Type = "String" },
                new() { Id = Guid.NewGuid(), SchemaName = "cr_Mango", Type = "String" }
            ] });

        var connectionRefService = new Mock<IConnectionReferenceService>();
        connectionRefService.Setup(s => s.ListAsync(It.IsAny<string?>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ListResult<ConnectionReferenceInfo> { Items = new List<ConnectionReferenceInfo>
            {
                new() { Id = Guid.NewGuid(), LogicalName = "cr_zebra_conn" },
                new() { Id = Guid.NewGuid(), LogicalName = "cr_apple_conn" }
            } });

        var logger = new NullLogger<DeploymentSettingsService>();
        var service = new DeploymentSettingsService(envVarService.Object, connectionRefService.Object, logger);

        // Act
        var result = await service.GenerateAsync("TestSolution");

        // Assert
        result.EnvironmentVariables.Select(ev => ev.SchemaName)
            .Should().BeEquivalentTo(new[] { "cr_Apple", "cr_Mango", "cr_Zebra" },
                options => options.WithStrictOrdering());

        result.ConnectionReferences.Select(cr => cr.LogicalName)
            .Should().BeEquivalentTo(new[] { "cr_apple_conn", "cr_zebra_conn" },
                options => options.WithStrictOrdering());
    }

    [Fact]
    public async Task SyncAsync_PreservesExistingValues()
    {
        // Arrange
        var envVarService = new Mock<IEnvironmentVariableService>();
        envVarService.Setup(s => s.ListAsync(It.IsAny<string?>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ListResult<EnvironmentVariableInfo> { Items =
            [
                new() { Id = Guid.NewGuid(), SchemaName = "cr_Var1", Type = "String", CurrentValue = "new-value" }
            ] });

        var connectionRefService = new Mock<IConnectionReferenceService>();
        connectionRefService.Setup(s => s.ListAsync(It.IsAny<string?>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ListResult<ConnectionReferenceInfo> { Items = new List<ConnectionReferenceInfo>
            {
                new() { Id = Guid.NewGuid(), LogicalName = "cr_conn1", ConnectionId = "new-conn-id" }
            } });

        var existingSettings = new DeploymentSettingsFile
        {
            EnvironmentVariables = new List<EnvironmentVariableEntry>
            {
                new() { SchemaName = "cr_Var1", Value = "preserved-value" }
            },
            ConnectionReferences = new List<ConnectionReferenceEntry>
            {
                new() { LogicalName = "cr_conn1", ConnectionId = "preserved-conn-id", ConnectorId = "preserved-connector" }
            }
        };

        var logger = new NullLogger<DeploymentSettingsService>();
        var service = new DeploymentSettingsService(envVarService.Object, connectionRefService.Object, logger);

        // Act
        var result = await service.SyncAsync("TestSolution", existingSettings);

        // Assert
        result.Settings.EnvironmentVariables[0].Value.Should().Be("preserved-value");
        result.Settings.ConnectionReferences[0].ConnectionId.Should().Be("preserved-conn-id");
        result.EnvironmentVariables.Preserved.Should().Be(1);
        result.ConnectionReferences.Preserved.Should().Be(1);
    }

    [Fact]
    public async Task SyncAsync_AddsNewEntries()
    {
        // Arrange
        var envVarService = new Mock<IEnvironmentVariableService>();
        envVarService.Setup(s => s.ListAsync(It.IsAny<string?>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ListResult<EnvironmentVariableInfo> { Items =
            [
                new() { Id = Guid.NewGuid(), SchemaName = "cr_NewVar", Type = "String", CurrentValue = "new-value" }
            ] });

        var connectionRefService = new Mock<IConnectionReferenceService>();
        connectionRefService.Setup(s => s.ListAsync(It.IsAny<string?>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ListResult<ConnectionReferenceInfo> { Items = new List<ConnectionReferenceInfo>
            {
                new() { Id = Guid.NewGuid(), LogicalName = "cr_new_conn", ConnectionId = "new-conn-id", ConnectorId = "new-connector" }
            } });

        var existingSettings = new DeploymentSettingsFile
        {
            EnvironmentVariables = new List<EnvironmentVariableEntry>(),
            ConnectionReferences = new List<ConnectionReferenceEntry>()
        };

        var logger = new NullLogger<DeploymentSettingsService>();
        var service = new DeploymentSettingsService(envVarService.Object, connectionRefService.Object, logger);

        // Act
        var result = await service.SyncAsync("TestSolution", existingSettings);

        // Assert
        result.Settings.EnvironmentVariables.Should().HaveCount(1);
        result.Settings.EnvironmentVariables[0].Value.Should().Be("new-value");
        result.EnvironmentVariables.Added.Should().Be(1);
        result.ConnectionReferences.Added.Should().Be(1);
    }

    private static readonly EnvironmentVariableInfo TextVariable = new() { Id = Guid.NewGuid(), SchemaName = "cr_Url", Type = "String", CurrentValue = "from environment" };
    private static readonly EnvironmentVariableInfo SecretVariable = new() { Id = Guid.NewGuid(), SchemaName = "cr_Secret", Type = "Secret" };

    private static DeploymentSettingsService ServiceFor(EnvironmentVariableInfo[] variables, params ConnectionReferenceInfo[] references)
    {
        var envVarService = new Mock<IEnvironmentVariableService>();
        envVarService.Setup(s => s.ListAsync(It.IsAny<string?>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ListResult<EnvironmentVariableInfo> { Items = variables });
        var connectionRefService = new Mock<IConnectionReferenceService>();
        connectionRefService.Setup(s => s.ListAsync(It.IsAny<string?>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ListResult<ConnectionReferenceInfo> { Items = references });
        return new DeploymentSettingsService(envVarService.Object, connectionRefService.Object, new NullLogger<DeploymentSettingsService>());
    }

    private static DeploymentSettingsFile FileWith(params (string Name, string Value)[] variables) => new()
    {
        EnvironmentVariables = variables.Select(v => new EnvironmentVariableEntry { SchemaName = v.Name, Value = v.Value }).ToList()
    };

    [Fact]
    public async Task SyncAsync_ReportsRemovedEntries()
    {
        var settings = FileWith(("cr_Url", "typed"), ("cr_OldVar", "old-value"));
        settings.ConnectionReferences.Add(new() { LogicalName = "cr_old_conn", ConnectionId = "old-id" });

        var result = await ServiceFor([TextVariable]).SyncAsync("TestSolution", settings);

        result.Settings.EnvironmentVariables.Select(e => e.SchemaName).Should().Equal("cr_Url");
        result.Settings.ConnectionReferences.Should().BeEmpty();
        result.EnvironmentVariables.Removed.Should().Be(1);
        result.ConnectionReferences.Removed.Should().Be(1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SyncAsync_WhenNoEntryIsInTheSolution_IsRefused(bool solutionHoldsOthers)
    {
        var settings = FileWith(("cr_OldVar", "typed"));
        settings.ConnectionReferences.Add(new() { LogicalName = "cr_old_conn", ConnectionId = "typed" });
        var service = ServiceFor(solutionHoldsOthers ? [TextVariable] : []);

        var error = await Assert.ThrowsAsync<PpdsException>(() => service.SyncAsync("TestSolution", settings));

        error.ErrorCode.Should().Be(ErrorCodes.Validation.InvalidValue);
        error.UserMessage.Should().Contain("nothing in it is in the chosen solution");
    }

    [Fact]
    public async Task SyncAsync_KeepsTheOtherList_WhenOnlyOneListMatches()
    {
        var settings = FileWith(("cr_OldVar", "typed"));
        settings.ConnectionReferences.Add(new() { LogicalName = "cr_conn", ConnectionId = "typed" });

        var result = await ServiceFor([], new ConnectionReferenceInfo { Id = Guid.NewGuid(), LogicalName = "cr_conn" }).SyncAsync("TestSolution", settings);

        result.Settings.ConnectionReferences.Single().ConnectionId.Should().Be("typed");
        result.EnvironmentVariables.Removed.Should().Be(1);
    }

    [Fact]
    public async Task SyncAsync_KeepsATypedEntryForASecret_AndNeverAddsOne()
    {
        var service = ServiceFor([TextVariable, SecretVariable]);

        var kept = await service.SyncAsync("TestSolution", FileWith(("cr_Url", "typed"), ("cr_Secret", "typed reference")));
        kept.Settings.EnvironmentVariables.Select(e => (e.SchemaName, e.Value)).Should().Equal(("cr_Secret", "typed reference"), ("cr_Url", "typed"));
        (kept.EnvironmentVariables.Preserved, kept.EnvironmentVariables.Removed).Should().Be((2, 0));

        var withoutOne = await service.SyncAsync("TestSolution", FileWith(("cr_Url", "typed")));
        withoutOne.Settings.EnvironmentVariables.Select(e => e.SchemaName).Should().Equal("cr_Url");
    }

    [Fact]
    public async Task SyncAsync_KeepsAValueTypedUnderANameInAnotherLetterCase()
    {
        var result = await ServiceFor([TextVariable]).SyncAsync("TestSolution", FileWith(("CR_URL", "typed")));

        result.Settings.EnvironmentVariables.Select(e => (e.SchemaName, e.Value)).Should().Equal(("cr_Url", "typed"));
        (result.EnvironmentVariables.Preserved, result.EnvironmentVariables.Added, result.EnvironmentVariables.Removed).Should().Be((1, 0, 0));
    }

    [Fact]
    public async Task SyncAsync_WhenTheFileListsANameTwice_IsRefused()
    {
        var error = await Assert.ThrowsAsync<PpdsException>(() =>
            ServiceFor([TextVariable]).SyncAsync("TestSolution", FileWith(("cr_Url", "one"), ("CR_Url", "two"))));

        error.UserMessage.Should().Contain("lists 'CR_Url' more than once");
    }

    [Fact]
    public async Task SyncAsync_WithNoFileOrAnEmptyOne_StartsFromTheSolution()
    {
        foreach (var existing in new[] { null, new DeploymentSettingsFile() })
            (await ServiceFor([TextVariable]).SyncAsync("TestSolution", existing)).EnvironmentVariables.Added.Should().Be(1);
        (await ServiceFor([]).SyncAsync("TestSolution", null)).Settings.EnvironmentVariables.Should().BeEmpty();
    }

    [Fact]
    public async Task ValidateAsync_DetectsStaleEntries()
    {
        // Arrange
        var envVarService = new Mock<IEnvironmentVariableService>();
        envVarService.Setup(s => s.ListAsync(It.IsAny<string?>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ListResult<EnvironmentVariableInfo> { Items = [] });

        var connectionRefService = new Mock<IConnectionReferenceService>();
        connectionRefService.Setup(s => s.ListAsync(It.IsAny<string?>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ListResult<ConnectionReferenceInfo> { Items = [] });

        var settings = new DeploymentSettingsFile
        {
            EnvironmentVariables = new List<EnvironmentVariableEntry>
            {
                new() { SchemaName = "cr_StaleVar", Value = "value" }
            },
            ConnectionReferences = new List<ConnectionReferenceEntry>
            {
                new() { LogicalName = "cr_stale_conn", ConnectionId = "id" }
            }
        };

        var logger = new NullLogger<DeploymentSettingsService>();
        var service = new DeploymentSettingsService(envVarService.Object, connectionRefService.Object, logger);

        // Act
        var result = await service.ValidateAsync("TestSolution", settings);

        // Assert
        result.Issues.Should().Contain(i => i.Name == "cr_StaleVar" && i.Severity == ValidationSeverity.Warning);
        result.Issues.Should().Contain(i => i.Name == "cr_stale_conn" && i.Severity == ValidationSeverity.Warning);
    }

    [Fact]
    public async Task ValidateAsync_DetectsMissingRequiredEnvVars()
    {
        // Arrange
        var envVarService = new Mock<IEnvironmentVariableService>();
        envVarService.Setup(s => s.ListAsync(It.IsAny<string?>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ListResult<EnvironmentVariableInfo> { Items =
            [
                new() { Id = Guid.NewGuid(), SchemaName = "cr_RequiredVar", Type = "String", IsRequired = true }
            ] });

        var connectionRefService = new Mock<IConnectionReferenceService>();
        connectionRefService.Setup(s => s.ListAsync(It.IsAny<string?>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ListResult<ConnectionReferenceInfo> { Items = [] });

        var settings = new DeploymentSettingsFile
        {
            EnvironmentVariables = new List<EnvironmentVariableEntry>(),
            ConnectionReferences = new List<ConnectionReferenceEntry>()
        };

        var logger = new NullLogger<DeploymentSettingsService>();
        var service = new DeploymentSettingsService(envVarService.Object, connectionRefService.Object, logger);

        // Act
        var result = await service.ValidateAsync("TestSolution", settings);

        // Assert
        result.Issues.Should().Contain(i =>
            i.Name == "cr_RequiredVar" &&
            i.Severity == ValidationSeverity.Error &&
            i.Message.Contains("missing"));
    }

    [Fact]
    public async Task ValidateAsync_DetectsEmptyRequiredEnvVarValues()
    {
        // Arrange
        var envVarService = new Mock<IEnvironmentVariableService>();
        envVarService.Setup(s => s.ListAsync(It.IsAny<string?>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ListResult<EnvironmentVariableInfo> { Items =
            [
                new() { Id = Guid.NewGuid(), SchemaName = "cr_RequiredVar", Type = "String", IsRequired = true }
            ] });

        var connectionRefService = new Mock<IConnectionReferenceService>();
        connectionRefService.Setup(s => s.ListAsync(It.IsAny<string?>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ListResult<ConnectionReferenceInfo> { Items = [] });

        var settings = new DeploymentSettingsFile
        {
            EnvironmentVariables = new List<EnvironmentVariableEntry>
            {
                new() { SchemaName = "cr_RequiredVar", Value = "" }
            },
            ConnectionReferences = new List<ConnectionReferenceEntry>()
        };

        var logger = new NullLogger<DeploymentSettingsService>();
        var service = new DeploymentSettingsService(envVarService.Object, connectionRefService.Object, logger);

        // Act
        var result = await service.ValidateAsync("TestSolution", settings);

        // Assert
        result.Issues.Should().Contain(i =>
            i.Name == "cr_RequiredVar" &&
            i.Severity == ValidationSeverity.Error &&
            i.Message.Contains("empty"));
    }

    [Fact]
    public async Task ValidateAsync_WarnsOnMissingConnectionId()
    {
        // Arrange
        var envVarService = new Mock<IEnvironmentVariableService>();
        envVarService.Setup(s => s.ListAsync(It.IsAny<string?>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ListResult<EnvironmentVariableInfo> { Items = [] });

        var connectionRefService = new Mock<IConnectionReferenceService>();
        connectionRefService.Setup(s => s.ListAsync(It.IsAny<string?>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ListResult<ConnectionReferenceInfo> { Items = new List<ConnectionReferenceInfo>
            {
                new() { Id = Guid.NewGuid(), LogicalName = "cr_unbound", ConnectorId = "connector-id" }
            } });

        var settings = new DeploymentSettingsFile
        {
            EnvironmentVariables = new List<EnvironmentVariableEntry>(),
            ConnectionReferences = new List<ConnectionReferenceEntry>
            {
                new() { LogicalName = "cr_unbound", ConnectionId = "", ConnectorId = "connector-id" }
            }
        };

        var logger = new NullLogger<DeploymentSettingsService>();
        var service = new DeploymentSettingsService(envVarService.Object, connectionRefService.Object, logger);

        // Act
        var result = await service.ValidateAsync("TestSolution", settings);

        // Assert
        result.Issues.Should().Contain(i =>
            i.Name == "cr_unbound" &&
            i.Severity == ValidationSeverity.Warning &&
            i.Message.Contains("ConnectionId"));
    }
}
