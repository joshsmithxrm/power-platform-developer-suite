using PPDS.Cli.Tests.TestHelpers;
using System.ServiceModel;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using Moq;
using PPDS.Cli.Commands;
using PPDS.Cli.Commands.Plugins;
using PPDS.Cli.Infrastructure;
using PPDS.Cli.Infrastructure.Output;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Plugins.Models;
using PPDS.Cli.Plugins.Registration;
using PPDS.Cli.Services;
using PPDS.Cli.Services.Plugins;
using Xunit;

namespace PPDS.Cli.Tests.Plugins.Registration;

public partial class PluginReconciliationWriteTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedFollowOn_RetainsAcknowledgedRowAndUnknownPhase(bool create)
    {
        var failure = new InvalidOperationException("DO-NOT-ECHO");
        var rowId = create ? Guid.NewGuid() : _existing.Id;
        _client.Setup(c => c.CreateAsync(It.IsAny<Entity>(), It.IsAny<CancellationToken>())).ReturnsAsync(rowId);
        _client.Setup(c => c.ExecuteAsync(It.IsAny<OrganizationRequest>(), It.IsAny<CancellationToken>())).ThrowsAsync(failure);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => _service.UpsertStepAsync(
            Guid.NewGuid(), "pluginType", Step(), Guid.NewGuid(), null, "solution", new StepIdentityResolution(create ? null : rowId)));
        Assert.Same(failure, error);
        var outcomes = PluginMutationJournal.Read(error);
        Assert.Contains(outcomes, o => o.Phase == "row" && o.RecordId == rowId && o.Outcome == "acknowledged" && o.Operation == (create ? "create" : "update"));
        Assert.Contains(outcomes, o => o.Phase == "solution" && o.Outcome == "unknown");
        Assert.DoesNotContain("DO-NOT-ECHO", JsonSerializer.Serialize(outcomes));
    }

    [Theory]
    [InlineData(null, ErrorCodes.Solution.NotFound)]
    [InlineData(true, ErrorCodes.Validation.InvalidValue)]
    [InlineData(false, null)]
    public async Task RegisterStep_SolutionThatCannotTakeIt_IsRefusedBeforeAnyWrite(bool? managed, string? expected)
    {
        var solution = new Entity("solution", Guid.NewGuid()) { ["ismanaged"] = managed };
        _client.Setup(c => c.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((QueryBase q, CancellationToken _) =>
                ((QueryExpression)q).EntityName == "solution" && managed is not null ? new EntityCollection([solution]) : new EntityCollection());
        var created = new List<string>();
        _client.Setup(c => c.CreateAsync(It.IsAny<Entity>(), It.IsAny<CancellationToken>()))
            .Callback<Entity, CancellationToken>((e, _) => created.Add(e.LogicalName)).ReturnsAsync(Guid.NewGuid());
        _client.Setup(c => c.ExecuteAsync(It.IsAny<AddSolutionComponentRequest>(), It.IsAny<CancellationToken>()))
            .Callback(() => created.Add("solution membership")).ReturnsAsync(new OrganizationResponse());
        var step = Step(); step.SecureConfiguration = "PRIVATE-SECRET";
        var register = () => _service.UpsertStepAsync(Guid.NewGuid(), "pluginType", step, Guid.NewGuid(), null, "typo");

        if (expected is null)
        {
            await register();
            Assert.Equal(["sdkmessageprocessingstepsecureconfig", "sdkmessageprocessingstep", "solution membership"], created);
            return;
        }
        var error = await Assert.ThrowsAsync<PpdsException>(register);
        Assert.Equal(expected, error.ErrorCode);
        Assert.Contains("'typo'", error.UserMessage);
        Assert.Empty(created);
    }

    [Fact]
    public async Task SecureWriteThenRowFailure_RetainsSecureAcknowledgementWithoutPlaintextOrFalseRowCount()
    {
        var secretId = Guid.NewGuid();
        _existing["sdkmessageprocessingstepsecureconfigid"] = new EntityReference("sdkmessageprocessingstepsecureconfig", secretId);
        _client.Setup(c => c.UpdateAsync(It.Is<Entity>(e => e.LogicalName == "sdkmessageprocessingstep"), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("DO-NOT-ECHO"));
        var step = Step(); step.SecureConfiguration = "PRIVATE-SECRET";
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => _service.UpsertStepAsync(Guid.NewGuid(), "pluginType", step, Guid.NewGuid(), null, identity: new StepIdentityResolution(_existing.Id)));
        var outcomes = PluginMutationJournal.Read(error);
        Assert.Contains(outcomes, o => o.Phase == "secureConfiguration" && o.RecordId == secretId && o.Outcome == "acknowledged");
        Assert.Contains(outcomes, o => o.Phase == "row" && o.Outcome == "unknown");
        Assert.DoesNotContain(outcomes, o => o.Phase == "row" && o.Outcome == "acknowledged");
        Assert.DoesNotContain("PRIVATE-SECRET", JsonSerializer.Serialize(outcomes));
    }

    private static FaultException<OrganizationServiceFault> Refusal(string text)
        => new(new OrganizationServiceFault { ErrorCode = unchecked((int)0x80044191), Message = text }, new FaultReason(text));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RefusedStep_LeavesNoNewSecureConfigurationBehind(bool create)
    {
        var secretId = Guid.NewGuid();
        var refusal = Refusal("Dataverse says no");
        _client.Setup(c => c.CreateAsync(It.Is<Entity>(e => e.LogicalName == "sdkmessageprocessingstepsecureconfig"), It.IsAny<CancellationToken>())).ReturnsAsync(secretId);
        _client.Setup(c => c.CreateAsync(It.Is<Entity>(e => e.LogicalName == "sdkmessageprocessingstep"), It.IsAny<CancellationToken>())).ThrowsAsync(refusal);
        _client.Setup(c => c.UpdateAsync(It.Is<Entity>(e => e.LogicalName == "sdkmessageprocessingstep"), It.IsAny<CancellationToken>())).ThrowsAsync(refusal);
        var step = Step(); step.SecureConfiguration = "PRIVATE-SECRET";

        var error = await Assert.ThrowsAsync<FaultException<OrganizationServiceFault>>(() => _service.UpsertStepAsync(
            Guid.NewGuid(), "pluginType", step, Guid.NewGuid(), null, identity: new StepIdentityResolution(create ? null : _existing.Id)));

        Assert.Same(refusal, error);
        _client.Verify(c => c.DeleteAsync("sdkmessageprocessingstepsecureconfig", secretId, It.IsAny<CancellationToken>()), Times.Once);
        Assert.Contains(PluginMutationJournal.Read(error), o => o.Operation == "delete" && o.RecordId == secretId && o.Outcome == "acknowledged");
    }

    [Theory]
    [InlineData("no answer")]
    [InlineData("step was written")]
    [InlineData("secret was there before")]
    public async Task FailedStep_KeepsASecureConfigurationThatAStepMayUse(string why)
    {
        Exception failure = why == "no answer" ? new TimeoutException() : Refusal("Dataverse says no");
        var step = Step(); step.SecureConfiguration = "PRIVATE-SECRET";
        _client.Setup(c => c.CreateAsync(It.IsAny<Entity>(), It.IsAny<CancellationToken>())).ReturnsAsync(Guid.NewGuid());
        if (why == "step was written")
        {
            step.Enabled = false;
            _client.Setup(c => c.ExecuteAsync(It.IsAny<OrganizationRequest>(), It.IsAny<CancellationToken>())).ThrowsAsync(failure);
        }
        else
        {
            _client.Setup(c => c.UpdateAsync(It.Is<Entity>(e => e.LogicalName == "sdkmessageprocessingstep"), It.IsAny<CancellationToken>())).ThrowsAsync(failure);
        }
        if (why == "secret was there before")
            _existing["sdkmessageprocessingstepsecureconfigid"] = new EntityReference("sdkmessageprocessingstepsecureconfig", Guid.NewGuid());

        var error = await Record.ExceptionAsync(() => _service.UpsertStepAsync(
            Guid.NewGuid(), "pluginType", step, Guid.NewGuid(), null, identity: new StepIdentityResolution(_existing.Id)));

        Assert.Same(failure, error);
        Assert.Contains(PluginMutationJournal.Read(error!), o => o.Phase == "secureConfiguration" && o.Outcome == "acknowledged");
        _client.Verify(c => c.DeleteAsync(It.IsAny<string>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task RefusedStep_WhoseSecureConfigurationCannotBeDeleted_StillReportsTheRefusal()
    {
        var refusal = Refusal("Dataverse says no");
        _client.Setup(c => c.CreateAsync(It.IsAny<Entity>(), It.IsAny<CancellationToken>())).ReturnsAsync(Guid.NewGuid());
        _client.Setup(c => c.UpdateAsync(It.Is<Entity>(e => e.LogicalName == "sdkmessageprocessingstep"), It.IsAny<CancellationToken>())).ThrowsAsync(refusal);
        _client.Setup(c => c.DeleteAsync(It.IsAny<string>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ThrowsAsync(new TimeoutException());
        var step = Step(); step.SecureConfiguration = "PRIVATE-SECRET";

        var error = await Record.ExceptionAsync(() => _service.UpsertStepAsync(
            Guid.NewGuid(), "pluginType", step, Guid.NewGuid(), null, identity: new StepIdentityResolution(_existing.Id)));

        Assert.Same(refusal, error);
        Assert.Contains(PluginMutationJournal.Read(error!), o => o.Operation == "delete" && o.Outcome == "unknown");
    }

    [Fact]
    public async Task RefusedType_IsNamed_AndNotTheStepWrittenBeforeIt()
    {
        var artifact = Path.Combine(Path.GetTempPath(), $"ppds-{Guid.NewGuid():N}.dll");
        File.WriteAllBytes(artifact, PluginPackageTestFixture.CreateAssembly("Second"));
        try
        {
            var registration = new Mock<IPluginRegistrationService>();
            registration.Setup(s => s.ListTypesForAssemblyAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
            registration.Setup(s => s.UpsertPluginTypeAsync(It.IsAny<Guid>(), "Handler", It.IsAny<CancellationToken>())).ReturnsAsync(Guid.NewGuid());
            registration.Setup(s => s.UpsertPluginTypeAsync(It.IsAny<Guid>(), "Other", It.IsAny<CancellationToken>())).ThrowsAsync(Refusal("Dataverse says no"));
            registration.Setup(s => s.GetSdkMessageIdAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(Guid.NewGuid());
            registration.Setup(s => s.GetSdkMessageFilterIdAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync(Guid.NewGuid());
            var assembly = new PluginAssemblyConfig { Name = "Second", Type = "Assembly", Path = artifact, Types = [new() { TypeName = "Handler", Steps = [Step()] }, new() { TypeName = "Other" }] };

            var result = await DeployCommand.DeployAssemblyAsync(registration.Object, assembly, Path.GetTempPath(), null, false, false, new() { OutputFormat = OutputFormat.Json }, CancellationToken.None);

            Assert.Equal(1, result.StepsCreated);
            Assert.Equal("Type 'Other': Dataverse refused the request: Dataverse says no", result.Error);
        }
        finally { File.Delete(artifact); }
    }

    [Fact]
    public async Task StateCancellation_PreservesOriginalExceptionAndAcknowledgedRow()
    {
        var step = Step(); step.Enabled = false;
        var cancellation = new OperationCanceledException("private diagnostic");
        _client.Setup(c => c.ExecuteAsync(It.IsAny<OrganizationRequest>(), It.IsAny<CancellationToken>())).ThrowsAsync(cancellation);
        var error = await Assert.ThrowsAsync<OperationCanceledException>(() => _service.UpsertStepAsync(Guid.NewGuid(), "pluginType", step, Guid.NewGuid(), null, identity: new StepIdentityResolution(_existing.Id)));
        Assert.Same(cancellation, error);
        Assert.Contains(PluginMutationJournal.Read(error), o => o.Phase == "row" && o.Outcome == "acknowledged");
        Assert.Contains(PluginMutationJournal.Read(error), o => o.Phase == "state" && o.Outcome == "unknown");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeployFollowOnFailure_CountsAcknowledgedRow_AndCancellationRetainsPreviousAssembly(bool cancel)
    {
        var artifact = Path.Combine(Path.GetTempPath(), $"ppds-outcomes-{Guid.NewGuid():N}.dll");
        var configFile = artifact + ".json";
        File.WriteAllBytes(artifact, PluginPackageTestFixture.CreateAssembly("Second"));
        File.WriteAllBytes(artifact + ".first.dll", PluginPackageTestFixture.CreateAssembly("First"));
        File.WriteAllBytes(artifact + ".last.dll", PluginPackageTestFixture.CreateAssembly("Never"));
        try
        {
            Exception failure = cancel ? new OperationCanceledException("PRIVATE-FAILURE") : new InvalidOperationException("PRIVATE-FAILURE");
            _client.Setup(c => c.ExecuteAsync(It.IsAny<OrganizationRequest>(), It.IsAny<CancellationToken>())).ThrowsAsync(failure);
            var registration = new Mock<IPluginRegistrationService>();
            var typeId = Guid.NewGuid();
            registration.Setup(s => s.UpsertAssemblyAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync(Guid.NewGuid());
            registration.Setup(s => s.ListTypesForAssemblyAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ReturnsAsync([new() { Id = typeId, TypeName = "Handler" }]);
            registration.Setup(s => s.ListStepsForTypeAsync(It.IsAny<Guid>(), It.IsAny<PluginListOptions?>(), It.IsAny<CancellationToken>())).ReturnsAsync([new() { Id = _existing.Id, Name = "research", Message = "Update", PrimaryEntity = "account", Stage = "PostOperation", Mode = "Asynchronous" }]);
            registration.Setup(s => s.UpsertPluginTypeAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(typeId);
            registration.Setup(s => s.GetSdkMessageIdAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(Guid.NewGuid());
            registration.Setup(s => s.GetSdkMessageFilterIdAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync(Guid.NewGuid());
            registration.Setup(s => s.UpsertStepAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<PluginStepConfig>(), It.IsAny<Guid>(), It.IsAny<Guid?>(), It.IsAny<string?>(), It.IsAny<StepIdentityResolution?>(), It.IsAny<CancellationToken>()))
                .Returns((Guid id, string kind, PluginStepConfig cfg, Guid message, Guid? filter, string? solution, StepIdentityResolution? identity, CancellationToken ct) => _service.UpsertStepAsync(id, kind, cfg, message, filter, solution, identity, ct));
            var second = new PluginAssemblyConfig { Name = "Second", Type = "Assembly", Path = artifact, Solution = "solution", Types = [new() { TypeName = "Handler", Steps = [Step()] }] };
            if (!cancel)
            {
                var result = await DeployCommand.DeployAssemblyAsync(registration.Object, second, Path.GetTempPath(), null, false, false, new() { OutputFormat = OutputFormat.Json }, CancellationToken.None);
                Assert.False(result.Success); Assert.True(result.Partial); Assert.Equal(1, result.StepsUpdated);
                Assert.Contains(result.Outcomes, o => o.Phase == "solution" && o.Outcome == "unknown");
                Assert.DoesNotContain("PRIVATE-FAILURE", JsonSerializer.Serialize(result));
                return;
            }
            File.WriteAllText(configFile, JsonSerializer.Serialize(new PluginRegistrationConfig { Assemblies = [
                new() { Name = "First", Type = "Assembly", Path = artifact + ".first.dll" }, second,
                new() { Name = "Never", Type = "Assembly", Path = artifact + ".last.dll" }] }));
            using var output = new StringWriter();
            var exit = await DeployCommand.ExecuteAsync(new(configFile), null, null, null, false, false,
                new() { OutputFormat = OutputFormat.Json }, CancellationToken.None,
                _ => Task.FromResult(new ServiceCollection().AddEnvironmentConfirmation().AddSingleton(registration.Object).AddSingleton(Mock.Of<ICustomApiService>()).BuildServiceProvider()),
                outputWriter: new JsonOutputWriter(output));
            Assert.True(exit == ExitCodes.Failure, output.ToString());
            using var json = JsonDocument.Parse(output.ToString());
            Assert.False(json.RootElement.GetProperty("success").GetBoolean());
            var data = json.RootElement.GetProperty("data");
            Assert.True(data.GetArrayLength() == 2, output.ToString());
            Assert.Equal("completed", data[0].GetProperty("status").GetString());
            Assert.Equal("cancelled", data[1].GetProperty("status").GetString());
            Assert.True(data[1].GetProperty("partial").GetBoolean());
            Assert.Equal(1, data[1].GetProperty("stepsUpdated").GetInt32());
            Assert.DoesNotContain("PRIVATE-FAILURE", output.ToString());
            registration.Verify(s => s.UpsertAssemblyAsync("Never", It.IsAny<byte[]>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);
        }
        finally { File.Delete(artifact); File.Delete(artifact + ".first.dll"); File.Delete(artifact + ".last.dll"); File.Delete(configFile); }
    }
}
