using System.CommandLine;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using PPDS.Cli.Commands.Metadata;
using PPDS.Cli.Services.Metadata.Authoring;
using PPDS.Dataverse.Metadata.Authoring;
using Xunit;

namespace PPDS.Cli.Tests.Commands.Metadata;

/// <summary>
/// Covers AC-50: --state/--state-code flags on add-statusreason; mutual exclusion.
/// </summary>
[Trait("Category", "Unit")]
public class MetadataStatusReasonCommandTests
{
    private readonly Command _entityCommand;
    private readonly Command _addStatusReasonCmd;
    private readonly Command _updateStatusReasonCmd;
    private readonly Command _removeStatusReasonCmd;

    public MetadataStatusReasonCommandTests()
    {
        _entityCommand = EntityCommand.Create();
        _addStatusReasonCmd = _entityCommand.Subcommands.First(c => c.Name == "add-statusreason");
        _updateStatusReasonCmd = _entityCommand.Subcommands.First(c => c.Name == "update-statusreason");
        _removeStatusReasonCmd = _entityCommand.Subcommands.First(c => c.Name == "remove-statusreason");
    }

    // ---- add-statusreason state/state-code options ----

    [Fact]
    public void AddStatusReason_HasStateOption()
    {
        _addStatusReasonCmd.Options.Should().Contain(o => o.Name == "--state");
    }

    [Fact]
    public void AddStatusReason_HasStateCodeOption()
    {
        _addStatusReasonCmd.Options.Should().Contain(o => o.Name == "--state-code");
    }

    [Fact]
    public void AddStatusReason_StateOption_AcceptsActiveAndInactive()
    {
        var resultActive = _addStatusReasonCmd.Parse(
            "--entity account --label Foo --state Active --solution MySol");
        Assert.Empty(resultActive.Errors);

        var resultInactive = _addStatusReasonCmd.Parse(
            "--entity account --label Foo --state Inactive --solution MySol");
        Assert.Empty(resultInactive.Errors);
    }

    [Theory]
    [InlineData("--state Active", 1)]
    [InlineData("--state-code 0", 0)]
    public async Task AddStatusReason_State_SendsTheCodeOfTheTablesState(string state, int expected)
    {
        var service = new Mock<IMetadataAuthoringService>();
        service.Setup(s => s.ResolveStateCodeAsync("quote", "Active", It.IsAny<CancellationToken>())).ReturnsAsync(1); // 0 is Draft
        AddStatusReasonRequest? sent = null;
        service.Setup(s => s.AddStatusReasonAsync(It.IsAny<AddStatusReasonRequest>(), It.IsAny<IMetadataAuthoringProgressReporter?>(), It.IsAny<CancellationToken>()))
            .Callback((AddStatusReasonRequest r, IMetadataAuthoringProgressReporter? _, CancellationToken _) => sent = r).ReturnsAsync(100000900);
        var command = EntityCommand.Create(_ => Task.FromResult(new ServiceCollection().AddSingleton(service.Object).BuildServiceProvider()));

        await command.Parse($"add-statusreason quote --label Sample {state} --value 100000900 --dry-run --output-format Json").InvokeAsync();

        sent.Should().NotBeNull();
        sent!.StateCode.Should().Be(expected);
    }

    [Fact]
    public void AddStatusReason_StateCodeOption_AcceptsInteger()
    {
        var result = _addStatusReasonCmd.Parse(
            "--entity account --label Foo --state-code 0 --solution MySol");
        Assert.Empty(result.Errors);
    }

    [Fact]
    public void AddStatusReason_HasPublishOption()
    {
        _addStatusReasonCmd.Options.Should().Contain(o => o.Name == "--publish");
    }

    [Fact]
    public void AddStatusReason_HasDryRunOption()
    {
        _addStatusReasonCmd.Options.Should().Contain(o => o.Name == "--dry-run");
    }

    [Fact]
    public void AddStatusReason_HasValueOption()
    {
        _addStatusReasonCmd.Options.Should().Contain(o => o.Name == "--value");
    }

    [Fact]
    public void AddStatusReason_HasSolutionOption()
    {
        _addStatusReasonCmd.Options.Should().Contain(o => o.Name == "--solution");
    }

    [Fact]
    public void AddStatusReason_HasColorOption()
    {
        _addStatusReasonCmd.Options.Should().Contain(o => o.Name == "--color");
    }

    // ---- update-statusreason ----

    [Fact]
    public void UpdateStatusReason_HasEntityOption()
    {
        var opt = _updateStatusReasonCmd.Options.FirstOrDefault(o => o.Name == "--entity");
        Assert.NotNull(opt);
        // #1208: optional — the entity can come from the positional <entity> instead
        Assert.False(opt!.Required);
    }

    [Fact]
    public void UpdateStatusReason_HasValueAndLabelOptions()
    {
        _updateStatusReasonCmd.Options.Should().Contain(o => o.Name == "--value");
        _updateStatusReasonCmd.Options.Should().Contain(o => o.Name == "--label");
    }

    [Fact]
    public void UpdateStatusReason_HasNewLabelOption()
    {
        _updateStatusReasonCmd.Options.Should().Contain(o => o.Name == "--new-label");
    }

    [Fact]
    public void UpdateStatusReason_HasPublishOption()
    {
        _updateStatusReasonCmd.Options.Should().Contain(o => o.Name == "--publish");
    }

    [Fact]
    public void UpdateStatusReason_ParsesWithValue()
    {
        var result = _updateStatusReasonCmd.Parse(
            "--entity account --value 1 --new-label Updated");
        Assert.Empty(result.Errors);
    }

    [Fact]
    public void UpdateStatusReason_ParsesWithLabel()
    {
        var result = _updateStatusReasonCmd.Parse(
            "--entity account --label Active --new-label Updated");
        Assert.Empty(result.Errors);
    }

    // ---- remove-statusreason ----

    [Fact]
    public void RemoveStatusReason_HasEntityOption()
    {
        var opt = _removeStatusReasonCmd.Options.FirstOrDefault(o => o.Name == "--entity");
        Assert.NotNull(opt);
        Assert.False(opt!.Required);
    }

    [Fact]
    public void RemoveStatusReason_HasForceOption()
    {
        _removeStatusReasonCmd.Options.Should().Contain(o => o.Name == "--force");
    }

    [Fact]
    public void RemoveStatusReason_HasPublishOption()
    {
        _removeStatusReasonCmd.Options.Should().Contain(o => o.Name == "--publish");
    }

    [Fact]
    public void RemoveStatusReason_ParsesWithValue()
    {
        var result = _removeStatusReasonCmd.Parse(
            "--entity account --value 1 --force");
        Assert.Empty(result.Errors);
    }

    [Fact]
    public void RemoveStatusReason_ParsesWithLabel()
    {
        var result = _removeStatusReasonCmd.Parse(
            "--entity account --label Active --force");
        Assert.Empty(result.Errors);
    }

    // ---- list-statusreasons ----

    [Fact]
    public void ListStatusReasons_HasEntityOption()
    {
        var listCmd = _entityCommand.Subcommands.First(c => c.Name == "list-statusreasons");
        var opt = listCmd.Options.FirstOrDefault(o => o.Name == "--entity");
        Assert.NotNull(opt);
        Assert.False(opt!.Required);
    }

    [Fact]
    public void ListStatusReasons_ParsesWithEntity()
    {
        var listCmd = _entityCommand.Subcommands.First(c => c.Name == "list-statusreasons");
        var result = listCmd.Parse("--entity account");
        Assert.Empty(result.Errors);
    }
}
