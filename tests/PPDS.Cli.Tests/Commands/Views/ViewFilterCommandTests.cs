using System.CommandLine;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using PPDS.Auth.Profiles;
using PPDS.Cli.Commands.Views;
using PPDS.Cli.Infrastructure;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Infrastructure.Progress;
using PPDS.Cli.Services.Environment;
using PPDS.Cli.Services.Views;
using PPDS.Cli.Tests.TestHelpers;
using Xunit;

namespace PPDS.Cli.Tests.Commands.Views;

/// <summary>What the filter commands and <c>views get</c> say about the filters of a view.</summary>
[Collection(nameof(ConsoleCaptureCollection))]
[Trait("Category", "Unit")]
public sealed class ViewFilterCommandTests
{
    private const string ActiveOnly = """<filter type="and"><condition attribute="statecode" operator="eq" value="0" /></filter>""";
    private const string FindName = """<filter type="or" isquickfindfields="1"><condition attribute="name" operator="like" value="{0}" /></filter>""";

    private readonly Mock<IViewService> _service = new();

    [Theory]
    [InlineData(false, false, "Filter cleared for view 'View'.")]
    [InlineData(true, false, "Filter cleared for view 'View'; find columns kept.")]
    [InlineData(false, true, "Filter cleared for view 'View'; filters on related tables kept.")]
    [InlineData(true, true, "Filter cleared for view 'View'; find columns and filters on related tables kept.")]
    public async Task ClearFilter_SaysWhatItKept(bool findColumns, bool related, string message)
    {
        _service.Setup(s => s.ClearFilterAsync("account", "View", false, null, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ViewFilterSummary(findColumns, Ordinary: true, related));

        await AssertMessage(ClearFilterCommand.Create(Provider), [], message);
    }

    [Theory]
    [InlineData(false, "Filter set for view 'View'.")]
    [InlineData(true, "Filter set for view 'View'; find columns kept.")]
    public async Task SetFilter_Ordinary_SaysThatItKeptTheFindColumns(bool findColumns, string message)
    {
        SetupSetFilter(new ViewFilterSummary(findColumns, Ordinary: true, Related: false));

        await AssertMessage(SetFilterCommand.Create(Provider), ["--condition", "statecode:eq:0"], message);
    }

    [Theory]
    [InlineData(true, true, "Find columns replaced for view 'View'; ordinary filter kept.")]
    [InlineData(true, false, "Find columns replaced for view 'View'.")]
    [InlineData(false, true, "Find columns set for view 'View'; ordinary filter kept.")]
    public async Task SetFilter_FindColumns_SaysThatItKeptTheOrdinaryFilter(bool findColumns, bool ordinary, string message)
    {
        SetupSetFilter(new ViewFilterSummary(findColumns, ordinary, Related: false));
        var file = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(file, FindName);
            await AssertMessage(SetFilterCommand.Create(Provider), ["--filter-file", file], message);
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Theory]
    [InlineData(ErrorCodes.View.FilterKindsMixed)]
    [InlineData(ErrorCodes.View.NotQuickFind)]
    public async Task SetFilter_Refused_ExitsWithPreconditionFailed(string code)
    {
        _service.Setup(s => s.SetFilterAsync("account", "View", It.IsAny<string>(), false, null, It.IsAny<IProgressReporter?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new PpdsException(code, "Use set-fetchxml."));

        var (exit, stdout, _) = await Run(SetFilterCommand.Create(Provider), ["--condition", "statecode:eq:0", "--output-format", "Json"]);

        Assert.Equal(ExitCodes.PreconditionFailed, exit);
        using var json = JsonDocument.Parse(stdout);
        Assert.Equal(code, json.RootElement.GetProperty("error").GetProperty("code").GetString());
    }

    [Fact]
    public async Task Get_Json_ListsEveryFilterBesideTheUnchangedActiveFilter()
    {
        SetupGet(new ViewFilter(ActiveOnly),
            new ViewFilterEntry(ViewFilterKind.Ordinary, ActiveOnly),
            new ViewFilterEntry(ViewFilterKind.FindColumns, FindName),
            new ViewFilterEntry(ViewFilterKind.Mixed, "<filter />", "contact", "pc"));

        var (exit, stdout, _) = await Run(GetCommand.Create(Provider), ["--output-format", "Json"]);

        Assert.Equal(ExitCodes.Success, exit);
        using var json = JsonDocument.Parse(stdout);
        var data = json.RootElement.GetProperty("data");
        Assert.Equal(ActiveOnly, data.GetProperty("activeFilter").GetString());
        Assert.Equal(
            [("ordinary", ActiveOnly, null, null), ("findColumns", FindName, null, null), ("mixed", "<filter />", "contact", "pc")],
            data.GetProperty("filters").EnumerateArray().Select(f =>
                (Text(f, "kind"), Text(f, "fetchXml"), Text(f, "relatedEntityName"), Text(f, "relatedEntityAlias"))));

        static string? Text(JsonElement element, string name) => element.TryGetProperty(name, out var value) ? value.GetString() : null;
    }

    [Fact]
    public async Task Get_Text_LabelsEveryFilter()
    {
        SetupGet(new ViewFilter(ActiveOnly),
            new ViewFilterEntry(ViewFilterKind.Ordinary, ActiveOnly),
            new ViewFilterEntry(ViewFilterKind.FindColumns, FindName),
            new ViewFilterEntry(ViewFilterKind.Ordinary, ActiveOnly, "contact", "pc"));

        Assert.EndsWith(Lines("Filters (3):", $"  [ordinary] {ActiveOnly}", $"  [find columns] {FindName}",
            $"  [ordinary, related table contact, alias pc] {ActiveOnly}"), await GetText());
    }

    [Fact]
    public async Task Get_Text_OneOrdinaryFilterOrNone_IsShownWithoutLabel()
    {
        SetupGet(new ViewFilter(ActiveOnly), new ViewFilterEntry(ViewFilterKind.Ordinary, ActiveOnly));
        Assert.EndsWith(Lines("Filter:", $"  {ActiveOnly}"), await GetText());

        SetupGet(null);
        Assert.EndsWith(Lines("Filter: (none)"), await GetText());
    }

    private static string Lines(params string[] lines) => string.Concat(lines.Select(line => line + Environment.NewLine));

    private async Task<string> GetText()
    {
        var (exit, stdout, _) = await Run(GetCommand.Create(Provider), []);
        Assert.Equal(ExitCodes.Success, exit);
        return stdout;
    }

    private void SetupGet(ViewFilter? active, params ViewFilterEntry[] filters)
        => _service.Setup(s => s.GetAsync("account", "View", false, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ViewDetail(Guid.NewGuid(), "View", 4, "Quick Find", "account", [], [], active, Filters: filters));

    private void SetupSetFilter(ViewFilterSummary before)
        => _service.Setup(s => s.SetFilterAsync("account", "View", It.IsAny<string>(), false, null, It.IsAny<IProgressReporter?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(before);

    private static async Task AssertMessage(Command command, string[] args, string message)
    {
        var (exit, stdout, stderr) = await Run(command, args);
        Assert.Equal(ExitCodes.Success, exit);
        Assert.Empty(stdout);
        Assert.EndsWith(Lines(message), stderr);

        (exit, stdout, stderr) = await Run(command, [.. args, "--output-format", "Json"]);
        Assert.Equal(ExitCodes.Success, exit);
        Assert.Empty(stderr);
        using var json = JsonDocument.Parse(stdout);
        Assert.Equal(message, json.RootElement.GetProperty("data").GetProperty("message").GetString());
    }

    private Task<ServiceProvider> Provider(string? profile, string? environment, GlobalOptionValues options, CancellationToken cancellationToken)
        => Task.FromResult(new ServiceCollection()
            .AddSingleton(new ResolvedConnectionInfo { Profile = new AuthProfile { Name = "test" }, EnvironmentUrl = "https://views.example.test" })
            .AddSingleton(Mock.Of<IEnvironmentConfirmationService>())
            .AddSingleton(_service.Object)
            .BuildServiceProvider());

    private static async Task<(int Exit, string Stdout, string Stderr)> Run(Command command, string[] args)
    {
        var (priorOut, priorError) = (Console.Out, Console.Error);
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        try
        {
            Console.SetOut(stdout);
            Console.SetError(stderr);
            var parsed = command.Parse(["--entity", "account", "--view", "View", .. args]);
            Assert.Empty(parsed.Errors);
            return (await parsed.InvokeAsync(), stdout.ToString(), stderr.ToString());
        }
        finally
        {
            Console.SetOut(priorOut);
            Console.SetError(priorError);
        }
    }
}
