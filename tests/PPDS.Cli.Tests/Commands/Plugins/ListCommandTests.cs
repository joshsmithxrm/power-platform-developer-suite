using System.CommandLine;
using System.CommandLine.Parsing;
using System.Text.Json;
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

public class ListCommandTests
{
    private readonly Command _command;

    public ListCommandTests()
    {
        _command = ListCommand.Create();
    }

    #region Command Structure Tests

    [Fact]
    public void Create_ReturnsCommandWithCorrectName()
    {
        Assert.Equal("list", _command.Name);
    }

    [Fact]
    public void Create_ReturnsCommandWithDescription()
    {
        Assert.Contains("List", _command.Description);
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
    public void Create_HasOptionalAssemblyOption()
    {
        var option = _command.Options.FirstOrDefault(o => o.Name == "--assembly");
        Assert.NotNull(option);
        Assert.False(option.Required);
    }

    [Fact]
    public void Create_HasOptionalPackageOption()
    {
        var option = _command.Options.FirstOrDefault(o => o.Name == "--package");
        Assert.NotNull(option);
        Assert.False(option.Required);
        Assert.Contains("-pkg", option.Aliases);
    }

    [Fact]
    public void Create_HasOptionalOutputFormatOption()
    {
        var option = _command.Options.FirstOrDefault(o => o.Name == "--output-format");
        Assert.NotNull(option);
        Assert.False(option.Required);
    }

    [Fact]
    public void Create_HasOptionalIncludeHiddenOption()
    {
        var option = _command.Options.FirstOrDefault(o => o.Name == "--include-hidden");
        Assert.NotNull(option);
        Assert.False(option.Required);
    }

    [Fact]
    public void Create_HasOptionalIncludeMicrosoftOption()
    {
        var option = _command.Options.FirstOrDefault(o => o.Name == "--include-microsoft");
        Assert.NotNull(option);
        Assert.False(option.Required);
    }

    [Fact]
    public void Create_HasOptionalAllOption()
    {
        var option = _command.Options.FirstOrDefault(o => o.Name == "--all");
        Assert.NotNull(option);
        Assert.False(option.Required);
    }

    #endregion

    #region Argument Parsing Tests

    [Fact]
    public void Parse_WithNoOptions_Succeeds()
    {
        var result = _command.Parse("");
        Assert.Empty(result.Errors);
    }

    [Fact]
    public void Parse_WithOptionalProfile_Succeeds()
    {
        var result = _command.Parse("--profile dev");
        Assert.Empty(result.Errors);
    }

    [Fact]
    public void Parse_WithOptionalEnvironment_Succeeds()
    {
        var result = _command.Parse("--environment https://org.crm.dynamics.com");
        Assert.Empty(result.Errors);
    }

    [Fact]
    public void Parse_WithOptionalAssembly_Succeeds()
    {
        var result = _command.Parse("--assembly MyPlugins");
        Assert.Empty(result.Errors);
    }

    [Fact]
    public void Parse_WithOptionalPackage_Succeeds()
    {
        var result = _command.Parse("--package MyPackage");
        Assert.Empty(result.Errors);
    }

    [Fact]
    public void Parse_WithPackageShortAlias_Succeeds()
    {
        var result = _command.Parse("-pkg MyPackage");
        Assert.Empty(result.Errors);
    }

    [Fact]
    public void Parse_WithOptionalJson_Succeeds()
    {
        var result = _command.Parse("--output-format Json");
        Assert.Empty(result.Errors);
    }

    [Fact]
    public void Parse_WithAllOptions_Succeeds()
    {
        var result = _command.Parse(
            "--profile dev " +
            "--environment https://org.crm.dynamics.com " +
            "--assembly MyPlugins " +
            "--output-format Json");
        Assert.Empty(result.Errors);
    }

    [Fact]
    public void Parse_WithIncludeHidden_Succeeds()
    {
        var result = _command.Parse("--include-hidden");
        Assert.Empty(result.Errors);
    }

    [Fact]
    public void Parse_WithIncludeMicrosoft_Succeeds()
    {
        var result = _command.Parse("--include-microsoft");
        Assert.Empty(result.Errors);
    }

    [Fact]
    public void Parse_WithAll_Succeeds()
    {
        var result = _command.Parse("--all");
        Assert.Empty(result.Errors);
    }

    [Fact]
    public void Parse_WithAllFilteringOptions_Succeeds()
    {
        var result = _command.Parse("--include-hidden --include-microsoft");
        Assert.Empty(result.Errors);
    }

    [Fact]
    public void Parse_WithAllAndFilteringOptions_Succeeds()
    {
        // --all combined with individual options should still parse
        var result = _command.Parse("--all --include-hidden --include-microsoft");
        Assert.Empty(result.Errors);
    }

    #endregion

    #region Packaged Assemblies (GH #2360)

    // Dataverse returns a package's assembly in the list of all assemblies too.
    [Theory]
    [InlineData(null, new[] { "Plain" }, new[] { "Packaged" })]
    [InlineData("Packaged", new[] { "Packaged" }, new string[0])]
    public async Task ExecuteAsync_ListsAnAssemblyInAPackageOnce(string? assemblyFilter, string[] alone, string[] inPackages)
    {
        var plain = new PluginAssemblyInfo { Id = Guid.NewGuid(), Name = "Plain" };
        var packaged = new PluginAssemblyInfo { Id = Guid.NewGuid(), Name = "Packaged" };
        var package = new PluginPackageInfo { Id = Guid.NewGuid(), Name = "ppds_Package" };
        var service = new Mock<IPluginRegistrationService>(MockBehavior.Strict);
        service.Setup(s => s.ListAssembliesAsync(assemblyFilter, It.IsAny<PluginListOptions?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(assemblyFilter is null ? [packaged, plain] : [packaged]);
        service.Setup(s => s.ListPackagesAsync(null, It.IsAny<PluginListOptions?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([package]);
        service.Setup(s => s.ListAssembliesForPackageAsync(package.Id, It.IsAny<CancellationToken>())).ReturnsAsync([packaged]);
        service.Setup(s => s.ListTypesForAssemblyAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        var output = new StringWriter();

        var exit = await ListCommand.ExecuteAsync(null, null, assemblyFilter, null, new PluginListOptions(),
            new GlobalOptionValues { OutputFormat = OutputFormat.Json }, CancellationToken.None,
            _ => Task.FromResult(new ServiceCollection().AddSingleton(service.Object).BuildServiceProvider()),
            new JsonOutputWriter(output));

        Assert.Equal(ExitCodes.Success, exit);
        using var json = JsonDocument.Parse(output.ToString());
        var data = json.RootElement.GetProperty("data");
        Assert.Equal(alone, Names(data.GetProperty("assemblies")));
        Assert.Equal(inPackages, data.GetProperty("packages").EnumerateArray().SelectMany(p => Names(p.GetProperty("assemblies"))));

        static IEnumerable<string?> Names(JsonElement assemblies)
            => assemblies.EnumerateArray().Select(a => a.GetProperty("name").GetString()).ToList();
    }

    #endregion
}
