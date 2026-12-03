using System.CommandLine;
using System.CommandLine.Parsing;
using PPDS.Cli.Commands.PluginTraces;
using PPDS.Cli.Infrastructure;
using Xunit;

namespace PPDS.Cli.Tests.Commands.PluginTraces;

public class PluginTracesCommandGroupTests
{
    private readonly Command _command;

    public PluginTracesCommandGroupTests()
    {
        _command = PluginTracesCommandGroup.Create();
    }

    #region Command Structure Tests

    [Fact]
    public void Create_ReturnsCommandWithCorrectName()
    {
        Assert.Equal("plugin-traces", _command.Name);
    }

    [Fact]
    public void Create_ReturnsCommandWithDescription()
    {
        Assert.Contains("plugin trace", _command.Description, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Create_HasListSubcommand()
    {
        var subcommand = _command.Subcommands.FirstOrDefault(c => c.Name == "list");
        Assert.NotNull(subcommand);
    }

    [Fact]
    public void Create_HasGetSubcommand()
    {
        var subcommand = _command.Subcommands.FirstOrDefault(c => c.Name == "get");
        Assert.NotNull(subcommand);
    }

    [Fact]
    public void Create_HasSettingsSubcommand()
    {
        var subcommand = _command.Subcommands.FirstOrDefault(c => c.Name == "settings");
        Assert.NotNull(subcommand);
    }

    [Fact]
    public void Create_HasRelatedSubcommand()
    {
        var subcommand = _command.Subcommands.FirstOrDefault(c => c.Name == "related");
        Assert.NotNull(subcommand);
    }

    [Fact]
    public void Create_HasTimelineSubcommand()
    {
        var subcommand = _command.Subcommands.FirstOrDefault(c => c.Name == "timeline");
        Assert.NotNull(subcommand);
    }

    [Fact]
    public void Create_HasDeleteSubcommand()
    {
        var subcommand = _command.Subcommands.FirstOrDefault(c => c.Name == "delete");
        Assert.NotNull(subcommand);
    }

    [Fact]
    public void Create_HasSixSubcommands()
    {
        Assert.Equal(6, _command.Subcommands.Count);
    }

    #endregion

    #region List Subcommand Tests

    [Fact]
    public void ListSubcommand_HasTypeOption()
    {
        var listCommand = _command.Subcommands.First(c => c.Name == "list");
        var option = listCommand.Options.FirstOrDefault(o => o.Name == "--type");
        Assert.NotNull(option);
    }

    [Fact]
    public void ListSubcommand_HasMessageOption()
    {
        var listCommand = _command.Subcommands.First(c => c.Name == "list");
        var option = listCommand.Options.FirstOrDefault(o => o.Name == "--message");
        Assert.NotNull(option);
    }

    [Fact]
    public void ListSubcommand_HasEntityOption()
    {
        var listCommand = _command.Subcommands.First(c => c.Name == "list");
        var option = listCommand.Options.FirstOrDefault(o => o.Name == "--entity");
        Assert.NotNull(option);
    }

    [Fact]
    public void ListSubcommand_HasModeOption()
    {
        var listCommand = _command.Subcommands.First(c => c.Name == "list");
        var option = listCommand.Options.FirstOrDefault(o => o.Name == "--mode");
        Assert.NotNull(option);
    }

    [Fact]
    public void ListSubcommand_HasErrorsOnlyOption()
    {
        var listCommand = _command.Subcommands.First(c => c.Name == "list");
        var option = listCommand.Options.FirstOrDefault(o => o.Name == "--errors-only");
        Assert.NotNull(option);
    }

    [Fact]
    public void ListSubcommand_HasSinceOption()
    {
        var listCommand = _command.Subcommands.First(c => c.Name == "list");
        var option = listCommand.Options.FirstOrDefault(o => o.Name == "--since");
        Assert.NotNull(option);
    }

    [Fact]
    public void ListSubcommand_HasUntilOption()
    {
        var listCommand = _command.Subcommands.First(c => c.Name == "list");
        var option = listCommand.Options.FirstOrDefault(o => o.Name == "--until");
        Assert.NotNull(option);
    }

    [Fact]
    public void ListSubcommand_HasFilterOption()
    {
        var listCommand = _command.Subcommands.First(c => c.Name == "list");
        var option = listCommand.Options.FirstOrDefault(o => o.Name == "--filter");
        Assert.NotNull(option);
    }

    [Fact]
    public void ListSubcommand_HasTopOption()
    {
        var listCommand = _command.Subcommands.First(c => c.Name == "list");
        var option = listCommand.Options.FirstOrDefault(o => o.Name == "--top");
        Assert.NotNull(option);
    }

    [Fact]
    public void ListSubcommand_HasLastHourOption()
    {
        var listCommand = _command.Subcommands.First(c => c.Name == "list");
        var option = listCommand.Options.FirstOrDefault(o => o.Name == "--last-hour");
        Assert.NotNull(option);
    }

    [Fact]
    public void ListSubcommand_HasLast24hOption()
    {
        var listCommand = _command.Subcommands.First(c => c.Name == "list");
        var option = listCommand.Options.FirstOrDefault(o => o.Name == "--last-24h");
        Assert.NotNull(option);
    }

    [Fact]
    public void ListSubcommand_HasAsyncOnlyOption()
    {
        var listCommand = _command.Subcommands.First(c => c.Name == "list");
        var option = listCommand.Options.FirstOrDefault(o => o.Name == "--async-only");
        Assert.NotNull(option);
    }

    [Fact]
    public void ListSubcommand_HasRecursiveOption()
    {
        var listCommand = _command.Subcommands.First(c => c.Name == "list");
        var option = listCommand.Options.FirstOrDefault(o => o.Name == "--recursive");
        Assert.NotNull(option);
    }

    [Fact]
    public void ListSubcommand_HasRecordOption()
    {
        var listCommand = _command.Subcommands.First(c => c.Name == "list");
        var option = listCommand.Options.FirstOrDefault(o => o.Name == "--record");
        Assert.NotNull(option);
    }

    #endregion

    #region Get Subcommand Tests

    [Fact]
    public void GetSubcommand_HasTraceIdArgument()
    {
        var getCommand = _command.Subcommands.First(c => c.Name == "get");
        Assert.Single(getCommand.Arguments);
        Assert.Equal("trace-id", getCommand.Arguments[0].Name);
    }

    #endregion

    #region Delete Subcommand Tests

    [Fact]
    public void DeleteSubcommand_HasTraceIdArgument()
    {
        var deleteCommand = _command.Subcommands.First(c => c.Name == "delete");
        Assert.Single(deleteCommand.Arguments);
        Assert.Equal("trace-id", deleteCommand.Arguments[0].Name);
    }

    [Fact]
    public void DeleteSubcommand_HasIdsOption()
    {
        var deleteCommand = _command.Subcommands.First(c => c.Name == "delete");
        var option = deleteCommand.Options.FirstOrDefault(o => o.Name == "--ids");
        Assert.NotNull(option);
    }

    [Fact]
    public void DeleteSubcommand_HasOlderThanOption()
    {
        var deleteCommand = _command.Subcommands.First(c => c.Name == "delete");
        var option = deleteCommand.Options.FirstOrDefault(o => o.Name == "--older-than");
        Assert.NotNull(option);
    }

    [Fact]
    public void DeleteSubcommand_HasAllOption()
    {
        var deleteCommand = _command.Subcommands.First(c => c.Name == "delete");
        var option = deleteCommand.Options.FirstOrDefault(o => o.Name == "--all");
        Assert.NotNull(option);
    }

    [Fact]
    public void DeleteSubcommand_HasDryRunOption()
    {
        var deleteCommand = _command.Subcommands.First(c => c.Name == "delete");
        var option = deleteCommand.Options.FirstOrDefault(o => o.Name == "--dry-run");
        Assert.NotNull(option);
    }

    [Fact]
    public void DeleteSubcommand_HasForceOption()
    {
        var deleteCommand = _command.Subcommands.First(c => c.Name == "delete");
        var option = deleteCommand.Options.FirstOrDefault(o => o.Name == "--force");
        Assert.NotNull(option);
    }

    #endregion

    #region Related Subcommand Tests

    [Fact]
    public void RelatedSubcommand_HasTraceIdArgument()
    {
        var relatedCommand = _command.Subcommands.First(c => c.Name == "related");
        Assert.Single(relatedCommand.Arguments);
        Assert.Equal("trace-id", relatedCommand.Arguments[0].Name);
    }

    [Fact]
    public void RelatedSubcommand_HasCorrelationIdOption()
    {
        var relatedCommand = _command.Subcommands.First(c => c.Name == "related");
        var option = relatedCommand.Options.FirstOrDefault(o => o.Name == "--correlation-id");
        Assert.NotNull(option);
    }

    [Fact]
    public void RelatedSubcommand_HasTopOption()
    {
        var relatedCommand = _command.Subcommands.First(c => c.Name == "related");
        var option = relatedCommand.Options.FirstOrDefault(o => o.Name == "--top");
        Assert.NotNull(option);
    }

    [Fact]
    public void RelatedSubcommand_HasRecordOption()
    {
        var relatedCommand = _command.Subcommands.First(c => c.Name == "related");
        var option = relatedCommand.Options.FirstOrDefault(o => o.Name == "--record");
        Assert.NotNull(option);
    }

    #endregion

    #region Timeline Subcommand Tests

    [Fact]
    public void TimelineSubcommand_HasTraceIdArgument()
    {
        var timelineCommand = _command.Subcommands.First(c => c.Name == "timeline");
        Assert.Single(timelineCommand.Arguments);
        Assert.Equal("trace-id", timelineCommand.Arguments[0].Name);
    }

    [Fact]
    public void TimelineSubcommand_HasCorrelationIdOption()
    {
        var timelineCommand = _command.Subcommands.First(c => c.Name == "timeline");
        var option = timelineCommand.Options.FirstOrDefault(o => o.Name == "--correlation-id");
        Assert.NotNull(option);
    }

    #endregion

    #region Settings Subcommand Tests

    [Fact]
    public void SettingsSubcommand_HasGetSubcommand()
    {
        var settingsCommand = _command.Subcommands.First(c => c.Name == "settings");
        var subcommand = settingsCommand.Subcommands.FirstOrDefault(c => c.Name == "get");
        Assert.NotNull(subcommand);
    }

    [Fact]
    public void SettingsSubcommand_HasSetSubcommand()
    {
        var settingsCommand = _command.Subcommands.First(c => c.Name == "settings");
        var subcommand = settingsCommand.Subcommands.FirstOrDefault(c => c.Name == "set");
        Assert.NotNull(subcommand);
    }

    [Fact]
    public void SettingsSetSubcommand_HasValueArgument()
    {
        var settingsCommand = _command.Subcommands.First(c => c.Name == "settings");
        var setCommand = settingsCommand.Subcommands.First(c => c.Name == "set");
        Assert.Single(setCommand.Arguments);
        Assert.Equal("value", setCommand.Arguments[0].Name);
    }

    #endregion

    #region Shared Options Tests

    [Fact]
    public void ProfileOption_HasCorrectName()
    {
        Assert.Equal("--profile", PluginTracesCommandGroup.ProfileOption.Name);
    }

    [Fact]
    public void ProfileOption_HasShortAlias()
    {
        Assert.Contains("-p", PluginTracesCommandGroup.ProfileOption.Aliases);
    }

    [Fact]
    public void EnvironmentOption_HasCorrectName()
    {
        Assert.Equal("--environment", PluginTracesCommandGroup.EnvironmentOption.Name);
    }

    [Fact]
    public void EnvironmentOption_HasShortAlias()
    {
        Assert.Contains("-e", PluginTracesCommandGroup.EnvironmentOption.Aliases);
    }

    #endregion

    #region Deprecated Alias Tests (#1246)

    [Fact]
    public void Create_OldNameIsRegisteredAsAlias()
    {
        Assert.Contains("plugintraces", _command.Aliases);
    }

    [Fact]
    public void OldAlias_SubcommandInvocation_ResolvesToSameGroup()
    {
        var root = new RootCommand { _command };
        var parseResult = root.Parse(["plugintraces", "list"]);

        Assert.Empty(parseResult.Errors);
        var groupResult = Assert.IsType<CommandResult>(parseResult.CommandResult.Parent);
        Assert.Same(_command, groupResult.Command);
    }

    [Fact]
    public void OldAlias_Invocation_EmitsDeprecationWarningOnStderr()
    {
        var root = new RootCommand { _command };
        var parseResult = root.Parse(["plugintraces", "list"]);
        using var writer = new StringWriter();

        CommandAliasDeprecation.WarnIfDeprecatedAliasUsed(parseResult, writer);

        Assert.Equal("warning: 'plugintraces' is deprecated; use 'plugin-traces'" + Environment.NewLine, writer.ToString());
    }

    [Fact]
    public void NewName_Invocation_EmitsNoWarning()
    {
        var root = new RootCommand { _command };
        var parseResult = root.Parse(["plugin-traces", "list"]);
        using var writer = new StringWriter();

        CommandAliasDeprecation.WarnIfDeprecatedAliasUsed(parseResult, writer);

        Assert.Equal(string.Empty, writer.ToString());
    }

    #endregion

    #region --record

    [Theory]
    [InlineData("/")]
    [InlineData("a/b/c")]
    [InlineData("account/00000000-0000-0000-0000-000000000000")]
    [InlineData("account/+ccccccc-0000-0000-0000-000000000001")]
    public void RecordOption_Refusal_GivesAnAcceptedExample(string record)
    {
        var result = PluginTracesCommandGroup.ParseRecordOption(record);

        Assert.False(result.Success);
        Assert.Contains($"Example: {PluginTracesCommandGroup.RecordExample}.", result.ErrorMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void RecordOption_Example_IsAccepted()
    {
        foreach (var example in PluginTracesCommandGroup.RecordExample.Split(" or "))
        {
            Assert.True(PluginTracesCommandGroup.ParseRecordOption(example).Success, example);
        }

        Assert.Contains('/', PluginTracesCommandGroup.RecordExample);
    }

    #endregion
}
