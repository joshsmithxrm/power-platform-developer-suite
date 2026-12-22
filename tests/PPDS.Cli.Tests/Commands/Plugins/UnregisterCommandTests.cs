using PPDS.Cli.Tests.TestHelpers;
using System.CommandLine;
using System.CommandLine.Parsing;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using PPDS.Cli.Commands;
using PPDS.Cli.Commands.Plugins;
using PPDS.Cli.Infrastructure;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Infrastructure.Output;
using PPDS.Cli.Plugins.Registration;
using Xunit;

namespace PPDS.Cli.Tests.Commands.Plugins;

public class UnregisterCommandTests
{
    private readonly Command _command;

    public UnregisterCommandTests()
    {
        _command = UnregisterCommand.Create();
    }

    // A script can tell "something is in the way" from a failure by the exit code.
    [Theory]
    [InlineData(ErrorCodes.Plugin.HasChildren, ExitCodes.PreconditionFailed)]
    [InlineData(ErrorCodes.Plugin.HasHiddenSteps, ExitCodes.PreconditionFailed)]
    [InlineData(ErrorCodes.Plugin.InUse, ExitCodes.PreconditionFailed)]
    [InlineData(ErrorCodes.Plugin.NotFound, ExitCodes.NotFoundError)]
    [InlineData(ErrorCodes.Operation.NotSupported, ExitCodes.Failure)]
    public async Task ExecuteAsync_ExitCodeFollowsTheRefusal(string code, int expected)
    {
        var id = Guid.NewGuid();
        var service = new Mock<IPluginRegistrationService>();
        service.Setup(s => s.GetPluginTypeByNameOrIdAsync(id.ToString(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PluginTypeInfo { Id = id, TypeName = "Contoso.Plugin" });
        service.Setup(s => s.UnregisterPluginTypeAsync(id, false, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new UnregisterException("Refused.", "Contoso.Plugin", "Type", code));
        using var output = new StringWriter();

        var exit = await UnregisterCommand.ExecuteAsync("type", id.ToString(), force: false, null, null,
            new GlobalOptionValues { OutputFormat = OutputFormat.Json }, CancellationToken.None,
            _ => Task.FromResult(new ServiceCollection().AddEnvironmentConfirmation().AddSingleton(service.Object).BuildServiceProvider()), new JsonOutputWriter(output));

        Assert.Equal(expected, exit);
        Assert.Contains($"\"{code}\"", output.ToString());
    }

    #region Command Structure Tests

    [Fact]
    public void Create_ReturnsCommandWithCorrectName()
    {
        Assert.Equal("unregister", _command.Name);
    }

    [Fact]
    public void Create_ReturnsCommandWithDescription()
    {
        Assert.Contains("Unregister", _command.Description);
    }

    [Fact]
    public void Create_HasTypeArgument()
    {
        var argument = _command.Arguments.FirstOrDefault(a => a.Name == "type");
        Assert.NotNull(argument);
    }

    [Fact]
    public void Create_HasNameOrIdArgument()
    {
        var argument = _command.Arguments.FirstOrDefault(a => a.Name == "name-or-id");
        Assert.NotNull(argument);
    }

    [Fact]
    public void Create_HasOptionalForceOption()
    {
        var option = _command.Options.FirstOrDefault(o => o.Name == "--force");
        Assert.NotNull(option);
        Assert.False(option.Required);
        Assert.Contains("-f", option.Aliases);
    }

    [Fact]
    public void Create_HasOptionalProfileOption()
    {
        var option = _command.Options.FirstOrDefault(o => o.Name == "--profile");
        Assert.NotNull(option);
        Assert.False(option.Required);
    }

    [Fact]
    public void Create_HasOptionalEnvironmentOption()
    {
        var option = _command.Options.FirstOrDefault(o => o.Name == "--environment");
        Assert.NotNull(option);
        Assert.False(option.Required);
    }

    [Fact]
    public void Create_HasOptionalOutputFormatOption()
    {
        var option = _command.Options.FirstOrDefault(o => o.Name == "--output-format");
        Assert.NotNull(option);
        Assert.False(option.Required);
    }

    #endregion

    #region Argument Parsing Tests

    [Theory]
    [InlineData("assembly", "MyPlugin")]
    [InlineData("package", "MyPlugin.Plugins")]
    [InlineData("type", "MyNamespace.CreateHandler")]
    [InlineData("step", "MyPlugin: Create of account")]
    [InlineData("image", "MyPlugin: Create PreImage")]
    public void Parse_WithValidTypeAndName_Succeeds(string entityType, string nameOrId)
    {
        var result = _command.Parse($"{entityType} \"{nameOrId}\"");
        Assert.Empty(result.Errors);
    }

    [Fact]
    public void Parse_WithGuid_Succeeds()
    {
        var guid = Guid.NewGuid();
        var result = _command.Parse($"step {guid}");
        Assert.Empty(result.Errors);
    }

    [Fact]
    public void Parse_WithForceOption_Succeeds()
    {
        var result = _command.Parse("assembly MyPlugin --force");
        Assert.Empty(result.Errors);
    }

    [Fact]
    public void Parse_WithForceShortAlias_Succeeds()
    {
        var result = _command.Parse("assembly MyPlugin -f");
        Assert.Empty(result.Errors);
    }

    [Fact]
    public void Parse_MissingArguments_HasError()
    {
        var result = _command.Parse("");
        Assert.NotEmpty(result.Errors);
    }

    [Fact]
    public void Parse_MissingNameOrId_HasError()
    {
        var result = _command.Parse("assembly");
        Assert.NotEmpty(result.Errors);
    }

    [Fact]
    public void Parse_WithOptionalProfile_Succeeds()
    {
        var result = _command.Parse("assembly MyPlugin --profile dev");
        Assert.Empty(result.Errors);
    }

    [Fact]
    public void Parse_WithOptionalEnvironment_Succeeds()
    {
        var result = _command.Parse("assembly MyPlugin --environment https://org.crm.dynamics.com");
        Assert.Empty(result.Errors);
    }

    [Fact]
    public void Parse_WithOptionalJson_Succeeds()
    {
        var result = _command.Parse("assembly MyPlugin --output-format Json");
        Assert.Empty(result.Errors);
    }

    [Fact]
    public void Parse_WithAllOptions_Succeeds()
    {
        var result = _command.Parse(
            "assembly MyPlugin " +
            "--force " +
            "--profile dev " +
            "--environment https://org.crm.dynamics.com " +
            "--output-format Json");
        Assert.Empty(result.Errors);
    }

    #endregion
}
