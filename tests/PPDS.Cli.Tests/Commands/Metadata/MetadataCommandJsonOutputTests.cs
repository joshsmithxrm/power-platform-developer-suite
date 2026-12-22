using System.CommandLine;
using PPDS.Cli.Commands.Metadata;
using PPDS.Cli.Commands.Metadata.Choice;
using PPDS.Cli.Commands.Metadata.Column;
using PPDS.Cli.Commands.Metadata.Key;
using PPDS.Cli.Commands.Metadata.Relationship;
using PPDS.Cli.Commands.Metadata.Table;
using Xunit;

namespace PPDS.Cli.Tests.Commands.Metadata;

/// <summary>
/// Verifies that all metadata authoring commands accept --output-format json.
/// </summary>
[Trait("Category", "Unit")]
public class MetadataCommandJsonOutputTests
{
    [Theory]
    [MemberData(nameof(AllAuthoringCommands))]
    public void Command_HasOutputFormatOption(string _groupName, string _subcommandName, Command command)
    {
        // groupName and subcommandName used by xUnit for test display naming
        var option = command.Options.FirstOrDefault(o => o.Name == "--output-format");
        Assert.NotNull(option);
    }

    [Theory]
    [MemberData(nameof(AllAuthoringCommands))]
    public void Command_HasVerboseOption(string _groupName, string _subcommandName, Command command)
    {
        var option = command.Options.FirstOrDefault(o => o.Name == "--verbose");
        Assert.NotNull(option);
    }

    [Theory]
    [MemberData(nameof(AllAuthoringCommands))]
    public void Command_HasDebugOption(string _groupName, string _subcommandName, Command command)
    {
        var option = command.Options.FirstOrDefault(o => o.Name == "--debug");
        Assert.NotNull(option);
    }

    [Theory]
    [MemberData(nameof(AllAuthoringCommands))]
    public void Command_HasProfileOption(string _groupName, string _subcommandName, Command command)
    {
        var option = command.Options.FirstOrDefault(o => o.Name == "--profile");
        Assert.NotNull(option);
    }

    [Theory]
    [MemberData(nameof(AllAuthoringCommands))]
    public void Command_HasEnvironmentOption(string _groupName, string _subcommandName, Command command)
    {
        var option = command.Options.FirstOrDefault(o => o.Name == "--environment");
        Assert.NotNull(option);
    }

    public static IEnumerable<object[]> AllAuthoringCommands()
    {
        var entityGroup = EntityCommand.Create();
        foreach (var sub in entityGroup.Subcommands)
            yield return new object[] { "entity", sub.Name, sub };

        var attributeGroup = AttributeCommandGroup.Create();
        foreach (var sub in attributeGroup.Subcommands)
            yield return new object[] { "attribute", sub.Name, sub };

        var relGroup = RelationshipCommandGroup.Create();
        foreach (var sub in relGroup.Subcommands)
            yield return new object[] { "relationship", sub.Name, sub };

        var optionSetGroup = OptionSetCommand.Create();
        foreach (var sub in optionSetGroup.Subcommands)
            yield return new object[] { "optionset", sub.Name, sub };

        var keyGroup = KeyCommandGroup.Create();
        foreach (var sub in keyGroup.Subcommands)
            yield return new object[] { "key", sub.Name, sub };
    }
}

/// <summary>
/// Verifies that the MetadataCommandGroup has all authoring command groups registered.
/// </summary>
[Trait("Category", "Unit")]
public class MetadataAuthoringRegistrationTests
{
    private readonly Command _command;

    public MetadataAuthoringRegistrationTests()
    {
        _command = MetadataCommandGroup.Create();
    }

    [Fact]
    public void MetadataGroup_HasEntitySubcommand()
    {
        Assert.Contains(_command.Subcommands, c => c.Name == "entity");
    }

    [Fact]
    public void MetadataGroup_HasAttributeSubcommand()
    {
        Assert.Contains(_command.Subcommands, c => c.Name == "attribute");
    }

    [Fact]
    public void MetadataGroup_HasRelationshipSubcommand()
    {
        Assert.Contains(_command.Subcommands, c => c.Name == "relationship");
    }

    [Fact]
    public void MetadataGroup_HasOptionSetSubcommand()
    {
        Assert.Contains(_command.Subcommands, c => c.Name == "optionset");
    }

    [Fact]
    public void MetadataGroup_HasKeySubcommand()
    {
        Assert.Contains(_command.Subcommands, c => c.Name == "key");
    }
}
