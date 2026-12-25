using System.CommandLine;
using PPDS.Cli.Commands.ModelDrivenApps;
using Xunit;

namespace PPDS.Cli.Tests.Commands.ModelDrivenApps;

public class GetCommandTests
{
    private readonly Command _command;

    public GetCommandTests()
    {
        _command = GetCommand.Create();
    }

    [Fact]
    public void Create_ReturnsCommandWithCorrectName()
    {
        Assert.Equal("get", _command.Name);
    }

    [Fact]
    public void Create_HasDescription()
    {
        Assert.False(string.IsNullOrEmpty(_command.Description));
    }

    [Fact]
    public void Create_HasAppOption()
    {
        Assert.Contains(_command.Options, o => o.Name == "--app");
    }

    [Fact]
    public void Create_HasProfileOption()
    {
        Assert.Contains(_command.Options, o => o.Name == "--profile");
    }

    [Fact]
    public void Create_HasEnvironmentOption()
    {
        Assert.Contains(_command.Options, o => o.Name == "--environment");
    }

    [Fact]
    public void TextAndJson_BothSayThatTheCountsAreThePublishedOnes()
    {
        var details = new PPDS.Cli.Services.ModelDrivenApps.ModelDrivenAppDetails(
            Guid.NewGuid(), "App", "ppds_app", null, null, 0, 0, 0, 0, 0);

        var text = new StringWriter();
        GetCommand.WriteText(details, text);
        var json = System.Text.Json.JsonSerializer.Serialize(new GetCommand.AppDetailsOutput(details));

        Assert.Contains("Components (published):", text.ToString());
        Assert.Contains(GetCommand.CountsNote, text.ToString());
        using var document = System.Text.Json.JsonDocument.Parse(json);
        Assert.Equal(GetCommand.CountsNote, document.RootElement.GetProperty("countsNote").GetString());
        Assert.Equal(0, document.RootElement.GetProperty("entityCount").GetInt32());
    }
}
