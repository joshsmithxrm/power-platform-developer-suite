using PPDS.Cli.Tests.Plugins;
using System.Text.Json;
using Moq;
using PPDS.Cli.Commands;
using PPDS.Cli.Commands.Plugins;
using PPDS.Cli.Infrastructure;
using PPDS.Cli.Plugins.Models;
using PPDS.Cli.Plugins.Registration;
using Xunit;

namespace PPDS.Cli.Tests.Commands.Plugins;

public class PluginReleaseRegressionTests
{
    [Theory]
    [InlineData("account", null, "entity 'account'")]
    [InlineData("", "contact", "secondary entity 'contact'")]
    [InlineData("none", "contact", "secondary entity 'contact'")]
    [InlineData("account", "contact", "entity 'account' with secondary entity 'contact'")]
    public void MissingFilter_DescribesOnlySpecifiedEntities(string primary, string? secondary, string expected)
    {
        var message = PluginRegistrationService.DescribeMissingMessageFilter("Associate", primary, secondary);
        Assert.Contains(expected, message);
        Assert.DoesNotContain("entity ''", message);
        Assert.DoesNotContain("entity 'none'", message);
    }

    [Fact]
    public async Task Deploy_DoubleFault_PreservesBothStepErrorsAndDeletesNothing()
    {
        var file = Path.Combine(Path.GetTempPath(), $"deploy-double-fault-{Guid.NewGuid():N}.dll");
        await File.WriteAllBytesAsync(file, PluginPackageTestFixture.CreateAssembly("Example"));
        try
        {
            var typeId = Guid.NewGuid();
            var orphanId = Guid.NewGuid();
            var mock = new Mock<IPluginRegistrationService>();
            mock.Setup(s => s.UpsertAssemblyAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(Guid.NewGuid());
            mock.Setup(s => s.ListTypesForAssemblyAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync([new() { Id = typeId, TypeName = "Example.Handler" }]);
            mock.Setup(s => s.ListStepsForTypeAsync(typeId, It.IsAny<PluginListOptions?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync([new() { Id = orphanId, Name = "old step", Message = "Delete", PrimaryEntity = "account", Stage = "PostOperation", Mode = "Synchronous" }]);
            mock.Setup(s => s.UpsertPluginTypeAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(typeId);
            mock.Setup(s => s.GetSdkMessageIdAsync("Create", It.IsAny<CancellationToken>()))
                .ReturnsAsync(Guid.NewGuid());
            mock.Setup(s => s.GetSdkMessageFilterIdAsync(It.IsAny<Guid>(), "acount", It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                .Returns(Task.FromResult<Guid?>(null));
            mock.Setup(s => s.GetSdkMessageFilterIdAsync(It.IsAny<Guid>(), "contact", It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(Guid.NewGuid());
            mock.Setup(s => s.UpsertStepAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<PluginStepConfig>(), It.IsAny<Guid>(),
                    It.IsAny<Guid?>(), It.IsAny<string?>(), It.IsAny<StepIdentityResolution?>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(new InvalidOperationException("step rejected"));
            var config = new PluginAssemblyConfig
            {
                Name = "Example", Type = "Assembly", Path = file,
                Types = [new() { TypeName = "Example.Handler", Steps = [
                    new() { Message = "Create", Entity = "acount", Stage = "PostOperation", Mode = "Synchronous" },
                    new() { Message = "Create", Entity = "contact", Stage = "PostOperation", Mode = "Synchronous" }] }]
            };

            var result = await DeployCommand.DeployAssemblyAsync(mock.Object, config, Path.GetTempPath(),
                null, clean: true, dryRun: false, new GlobalOptionValues { OutputFormat = OutputFormat.Json }, CancellationToken.None);

            Assert.False(result.Success);
            using var json = JsonDocument.Parse(JsonSerializer.Serialize(result));
            var error = json.RootElement.GetProperty("error").GetString()!;
            Assert.Contains("acount", error);
            Assert.Contains("No SDK message filter", error);
            Assert.DoesNotContain("step rejected", error);
            Assert.Contains(result.Outcomes, o => o.Phase == "step" && o.Outcome == "unknown");
            mock.Verify(s => s.DeleteStepAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
        }
        finally
        {
            File.Delete(file);
        }
    }

    // A typing mistake in a registered step makes the live step look orphaned. --clean must not delete it when
    // its replacement failed, or neither step is left.
    [Theory]
    [InlineData("Updaet", "account", false)]
    [InlineData("Update", "acount", false)]
    [InlineData("Updaet", "account", true)]
    [InlineData("Update", "contact", false)]
    public async Task Deploy_Clean_DeletesNoStepWhenAStepFailed(string message, string entity, bool dryRun)
    {
        var fails = entity != "contact";
        var file = Path.Combine(Path.GetTempPath(), $"deploy-clean-failed-{Guid.NewGuid():N}.dll");
        await File.WriteAllBytesAsync(file, PluginPackageTestFixture.CreateAssembly("Example"));
        try
        {
            var typeId = Guid.NewGuid();
            var liveId = Guid.NewGuid();
            var assemblyId = Guid.NewGuid();
            var mock = new Mock<IPluginRegistrationService>();
            mock.Setup(s => s.GetAssemblyByNameAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new PluginAssemblyInfo { Id = assemblyId, Name = "Example" });
            mock.Setup(s => s.UpsertAssemblyAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(assemblyId);
            mock.Setup(s => s.ListTypesForAssemblyAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync([new() { Id = typeId, TypeName = "Example.Handler" }]);
            mock.Setup(s => s.ListStepsForTypeAsync(typeId, It.IsAny<PluginListOptions?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync([new() { Id = liveId, Name = "live step", Message = "Update", PrimaryEntity = "account", Stage = "PostOperation", Mode = "Synchronous" }]);
            mock.Setup(s => s.UpsertPluginTypeAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(typeId);
            mock.Setup(s => s.GetSdkMessageIdAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((string name, CancellationToken _) => name == "Update" ? Guid.NewGuid() : null);
            mock.Setup(s => s.GetSdkMessageFilterIdAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((Guid _, string name, string? _, CancellationToken _) => name == "acount" ? null : Guid.NewGuid());
            var config = new PluginAssemblyConfig
            {
                Name = "Example", Type = "Assembly", Path = file,
                Types = [new() { TypeName = "Example.Handler", Steps = [new() { Message = message, Entity = entity, Stage = "PostOperation", Mode = "Synchronous" }] }]
            };

            var result = await DeployCommand.DeployAssemblyAsync(mock.Object, config, Path.GetTempPath(),
                null, clean: true, dryRun, new GlobalOptionValues { OutputFormat = OutputFormat.Json }, CancellationToken.None);

            Assert.Equal(!fails, result.Success);
            Assert.Equal(fails ? 0 : 1, result.StepsDeleted);
            Assert.Equal(fails, result.Warnings.Any(w => w.Contains("live step") && w.Contains("--clean deleted no steps")));
            mock.Verify(s => s.DeleteStepAsync(liveId, It.IsAny<CancellationToken>()), fails ? Times.Never() : Times.Once());
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public async Task Diff_PreCancelled_DoesNotLookUpAssembly()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var mock = new Mock<IPluginRegistrationService>(MockBehavior.Strict);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            DiffCommand.ComputeDriftAsync(mock.Object, new() { Name = "Example" }, cts.Token));
        mock.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Diff_CancellationDuringStepLookup_StopsOtherTypes()
    {
        using var cts = new CancellationTokenSource();
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var assemblyId = Guid.NewGuid();
        var mock = new Mock<IPluginRegistrationService>(MockBehavior.Strict);
        mock.Setup(s => s.GetAssemblyByNameAsync("Example", cts.Token))
            .ReturnsAsync(new PluginAssemblyInfo { Id = assemblyId, Name = "Example" });
        mock.Setup(s => s.ListTypesForAssemblyAsync(assemblyId, cts.Token))
            .ReturnsAsync([new() { Id = first, TypeName = "First" }, new() { Id = second, TypeName = "Second" }]);
        mock.Setup(s => s.ListStepsForTypeAsync(first, new PluginListOptions(IncludeHidden: true), cts.Token))
            .Returns(() => { cts.Cancel(); return Task.FromCanceled<List<PluginStepInfo>>(cts.Token); });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            DiffCommand.ComputeDriftAsync(mock.Object, new() { Name = "Example" }, cts.Token));

        mock.Verify(s => s.ListStepsForTypeAsync(second, It.IsAny<PluginListOptions?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Diff_PassesTokenToMessageFilterAndImageLookups()
    {
        using var cts = new CancellationTokenSource();
        var assemblyId = Guid.NewGuid();
        var typeId = Guid.NewGuid();
        var stepId = Guid.NewGuid();
        var messageId = Guid.NewGuid();
        var mock = new Mock<IPluginRegistrationService>(MockBehavior.Strict);
        mock.Setup(s => s.GetAssemblyByNameAsync("Example", cts.Token))
            .ReturnsAsync(new PluginAssemblyInfo { Id = assemblyId, Name = "Example" });
        mock.Setup(s => s.ListTypesForAssemblyAsync(assemblyId, cts.Token))
            .ReturnsAsync([new() { Id = typeId, TypeName = "Handler" }]);
        mock.Setup(s => s.ListStepsForTypeAsync(typeId, new PluginListOptions(IncludeHidden: true), cts.Token))
            .ReturnsAsync([new() { Id = stepId, Name = "existing", Message = "Update", PrimaryEntity = "account", Stage = "PostOperation", Mode = "Synchronous" }]);
        mock.Setup(s => s.ListImagesForStepAsync(stepId, cts.Token)).ReturnsAsync([]);
        mock.Setup(s => s.GetSdkMessageIdAsync("Create", cts.Token)).ReturnsAsync(messageId);
        mock.Setup(s => s.GetSdkMessageFilterIdAsync(messageId, "account", null, cts.Token)).Returns(Task.FromResult<Guid?>(null));
        var config = new PluginAssemblyConfig
        {
            Name = "Example", Types = [new() { TypeName = "Handler", Steps = [
                new() { Message = "Update", Entity = "account", Stage = "PostOperation", Mode = "Synchronous" },
                new() { Message = "Create", Entity = "account", Stage = "PostOperation", Mode = "Synchronous" }] }]
        };

        await DiffCommand.ComputeDriftAsync(mock.Object, config, cts.Token);
        mock.VerifyAll();
    }
}
