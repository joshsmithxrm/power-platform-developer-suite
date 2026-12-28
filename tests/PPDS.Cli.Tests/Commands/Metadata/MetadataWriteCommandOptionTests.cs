using PPDS.Cli.Commands.Metadata;
using PPDS.Cli.Commands.Metadata.Attribute;
using PPDS.Cli.Infrastructure.Errors;
using Xunit;

namespace PPDS.Cli.Tests.Commands.Metadata;

/// <summary>Which options the metadata write commands require, and how they read a list of options or an order.</summary>
[Trait("Category", "Unit")]
public sealed class MetadataWriteCommandOptionTests
{
    [Theory]
    [InlineData("entity create", "--solution --name --display-name --plural-name --ownership")]
    [InlineData("entity update", "--solution")]
    [InlineData("entity delete", "--solution")]
    [InlineData("attribute create", "--solution --entity --name --display-name --type")]
    [InlineData("attribute update", "--solution --entity --column")]
    [InlineData("attribute delete", "--solution --entity --column")]
    [InlineData("optionset create", "--solution --name --display-name --options")]
    [InlineData("optionset update", "--solution --name")]
    [InlineData("optionset delete", "--solution --name")]
    [InlineData("optionset add-option", "--solution --name --label")]
    [InlineData("optionset update-option", "--solution --name")]
    [InlineData("optionset remove-option", "--solution --name")]
    [InlineData("optionset reorder", "--solution --name --order")]
    public void RequiredOptions_AreExactlyThese(string path, string required)
    {
        var names = path.Split(' ');
        var command = MetadataCommandGroup.Create().Subcommands.Single(c => c.Name == names[0]).Subcommands.Single(c => c.Name == names[1]);

        Assert.Equal(required.Split(' ').Order(), command.Options.Where(o => o.Required).Select(o => o.Name).Order());
    }

    [Theory]
    [InlineData("UserOwned", true)]
    [InlineData("OrganizationOwned", true)]
    [InlineData("Invalid", false)]
    public void EntityCreate_AcceptsOnlyAKnownOwnership(string ownership, bool accepted)
    {
        var result = EntityCommand.CreateCreateCommand().Parse(
            ["--solution", "S", "--name", "new_Table", "--display-name", "Table", "--plural-name", "Tables", "--ownership", ownership]);

        Assert.Equal(accepted, result.Errors.Count == 0);
    }

    [Fact]
    public void AttributeCreate_HasTheOptionsOfEachType()
    {
        var names = AttributeCommandGroup.CreateCreateCommand().Options.Select(o => o.Name).ToList();

        string[] expected =
            ["--max-length", "--min-value", "--max-value", "--precision", "--format", "--date-time-behavior", "--choice", "--options", "--default-value", "--true-label", "--false-label"];
        Assert.Empty(expected.Except(names));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void AttributeOptions_WithoutText_AreNotGiven(string? raw) => Assert.Null(AttributeCommandGroup.ParseOptionDefinitions(raw));

    [Fact]
    public void Options_AreTrimmed_AndKeepTheirOrder()
    {
        foreach (var options in new[]
        {
            AttributeCommandGroup.ParseOptionDefinitions(" Active = 1 , Bare , Inactive = 2 ")!,
            OptionSetCommand.ParseOptionDefinitions(" Active = 1 , Bare , Inactive = 2 ")
        })
        {
            Assert.Equal(["Active", "Bare", "Inactive"], options.Select(o => o.Label));
            Assert.Equal([true, false, true], options.Select(o => o.HasExplicitValue));
            Assert.Equal((1, 2), (options[0].Value, options[2].Value));
        }
    }

    [Theory]
    [InlineData("1,3,2,4", new[] { 1, 3, 2, 4 })]
    [InlineData(" 1 , 3 , 2 ", new[] { 1, 3, 2 })]
    public void Order_IsReadAsTyped(string raw, int[] expected) => Assert.Equal(expected, OptionSetCommand.ParseOrder(raw));

    // GH #2514: such an entry was left out, and the rest was sent as the order.
    [Theory]
    [InlineData("1,3,2x,4", "'2x'")]
    [InlineData("1,1.5,2", "'1.5'")]
    [InlineData("1,99999999999", "'99999999999'")]
    [InlineData("abc", "'abc'")]
    [InlineData("1,,3", "empty entry")]
    [InlineData("1,3,", "empty entry")]
    [InlineData("", "empty entry")]
    public void Order_WithAnEntryThatIsNotANumber_IsRefused(string raw, string named)
    {
        var error = Assert.Throws<PpdsException>(() => OptionSetCommand.ParseOrder(raw));

        Assert.Equal(ErrorCodes.Validation.InvalidValue, error.ErrorCode);
        Assert.Equal(ExitCodes.InvalidArguments, ExceptionMapper.ToExitCode(error));
        Assert.Contains(named, error.UserMessage);
    }
}
