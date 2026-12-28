using Microsoft.Extensions.DependencyInjection;
using Moq;
using PPDS.Auth.Profiles;
using PPDS.Cli.Commands;
using PPDS.Cli.Commands.Plugins;
using PPDS.Cli.Commands.Query.History;
using PPDS.Cli.Infrastructure;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Plugins.Registration;
using PPDS.Cli.Services.History;
using PPDS.Cli.Services.PluginTraces;
using PPDS.Cli.Services.WebResources;
using PPDS.Cli.Tests.TestHelpers;
using PPDS.Dataverse.Models;
using Xunit;
using TraceDelete = PPDS.Cli.Commands.PluginTraces.DeleteCommand;
using WebResourceGet = PPDS.Cli.Commands.WebResources.GetCommand;
using WebResourceInfo = PPDS.Cli.Services.WebResources.WebResourceInfo;

namespace PPDS.Cli.Tests.Commands;

/// <summary>
/// The output format changes what is printed, never what is done (#1707): the same questions are asked and the same files
/// are written with text and with JSON output. <c>plugins extract</c> has its own tests, in ExtractSchemaUrlTests.
/// </summary>
[Collection(nameof(ConsoleCaptureCollection))]
[Trait("Category", "Unit")]
public sealed class OutputFormatSideEffectTests : IDisposable
{
    private const string Url = "https://example.invalid";

    private readonly TextWriter _originalOut = Console.Out;
    private readonly TextWriter _originalError = Console.Error;
    private readonly StringWriter _out = new();
    private readonly StringWriter _error = new();
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("ppds-format-");
    private int _changes;
    private int _connects;
    private int _questions;

    public OutputFormatSideEffectTests()
    {
        Console.SetOut(_out);
        Console.SetError(_error);
    }

    public void Dispose()
    {
        Console.SetOut(_originalOut);
        Console.SetError(_originalError);
        _folder.Delete(recursive: true);
    }

    public static TheoryData<string, OutputFormat> Deletes()
    {
        var data = new TheoryData<string, OutputFormat>();
        foreach (var command in new[] { "history clear", "traces --ids", "traces --older-than" })
        {
            data.Add(command, OutputFormat.Text);
            data.Add(command, OutputFormat.Json);
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(Deletes))]
    public async Task ADelete_ThatNobodyCanConfirm_IsRefusedBeforeConnecting(string command, OutputFormat format)
    {
        Assert.Equal(ExitCodes.ConfirmationRequired, await DeleteAsync(command, format, force: false, redirected: true));

        Assert.Equal((0, 0, 0), (_connects, _questions, _changes));
        Assert.Contains("--force", _out.ToString() + _error);
        if (format == OutputFormat.Json) Assert.Contains($"\"{ErrorCodes.Operation.ConfirmationRequired}\"", _out.ToString());
    }

    [Theory]
    [MemberData(nameof(Deletes))]
    public async Task ADelete_AtATerminal_AsksAndDoesNothingUntilTheAnswerIsYes(string command, OutputFormat format)
    {
        await DeleteAsync(command, format, force: false, redirected: false, answer: "n");
        Assert.Equal((1, 0), (_questions, _changes));

        Assert.Equal(ExitCodes.Success, await DeleteAsync(command, format, force: false, redirected: false, answer: "y"));
        Assert.Equal((2, 1), (_questions, _changes));
        Assert.DoesNotContain("[y/N]", _out.ToString());
    }

    [Theory]
    [MemberData(nameof(Deletes))]
    public async Task ADelete_WithForce_DoesNotAsk(string command, OutputFormat format)
    {
        Assert.Equal(ExitCodes.Success, await DeleteAsync(command, format, force: true, redirected: true));
        Assert.Equal((0, 1), (_questions, _changes));
    }

    [Theory]
    [InlineData(true, OutputFormat.Text)]
    [InlineData(true, OutputFormat.Json)]
    [InlineData(false, OutputFormat.Text)]
    [InlineData(false, OutputFormat.Json)]
    public async Task ADownload_WritesItsFile_AndReplacesOneOnlyWithOverwrite(bool package, OutputFormat format)
    {
        var path = Path.Combine(_folder.FullName, "out.bin");

        Assert.Equal(ExitCodes.Success, await DownloadAsync(package, format, path, force: false));
        Assert.Equal([1, 2, 3], await File.ReadAllBytesAsync(path));
        if (format == OutputFormat.Json) Assert.Contains(System.Text.Json.JsonEncodedText.Encode(path).ToString(), _out.ToString());

        await File.WriteAllBytesAsync(path, [9]);
        Assert.Equal(ExitCodes.InvalidArguments, await DownloadAsync(package, format, path, force: false));
        Assert.Equal([9], await File.ReadAllBytesAsync(path));

        Assert.Equal(ExitCodes.Success, await DownloadAsync(package, format, path, force: true));
        Assert.Equal([1, 2, 3], await File.ReadAllBytesAsync(path));

        // A folder that cannot be made, because a file has its name, is not a folder that somebody named wrongly.
        foreach (var below in new[] { Path.Combine(path, "a.bin"), Path.Combine(path, "a") + Path.DirectorySeparatorChar })
        {
            Assert.Equal(ExitCodes.Failure, await DownloadAsync(package, OutputFormat.Json, below, force: false));
            Assert.Contains(ErrorCodes.Operation.FileAccessFailed, _out.ToString());
        }
    }

    [Theory]
    [InlineData(OutputFormat.Text)]
    [InlineData(OutputFormat.Json)]
    public async Task WebResourceGet_WithOutput_WritesTheFile_AndDoesNotPrintTheContent(OutputFormat format)
    {
        var resource = new WebResourceInfo(Guid.NewGuid(), "new_/app.js", null, 3, false, null, null, null, null);
        var service = new Mock<IWebResourceService>(MockBehavior.Strict);
        service.Setup(s => s.ListAsync(It.IsAny<Guid?>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ListResult<WebResourceInfo> { Items = [resource], TotalCount = 1 });
        service.Setup(s => s.GetContentAsync(resource.Id, true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WebResourceContent(resource.Id, resource.Name, 3, "let written = 1;", null));
        var path = Path.Combine(_folder.FullName, "app.js");

        WebResourceGet.ConnectOverride.Value = _ => Task.FromResult(Services().AddSingleton(service.Object).BuildServiceProvider());
        try
        {
            var parsed = WebResourceGet.Create().Parse([resource.Name, "--output", path, "--output-format", format.ToString()]);
            Assert.Empty(parsed.Errors);
            Assert.Equal(ExitCodes.Success, await parsed.InvokeAsync());
        }
        finally
        {
            WebResourceGet.ConnectOverride.Value = null;
        }

        Assert.Equal("let written = 1;", await File.ReadAllTextAsync(path));
        Assert.DoesNotContain("let written", _out.ToString());
        if (format == OutputFormat.Json) Assert.Contains(System.Text.Json.JsonEncodedText.Encode(path).ToString(), _out.ToString());
    }

    private Task<int> DeleteAsync(string command, OutputFormat format, bool force, bool redirected, string? answer = null)
    {
        var history = new Mock<IQueryHistoryService>(MockBehavior.Strict);
        history.Setup(h => h.ClearHistoryAsync(Url, It.IsAny<CancellationToken>())).Callback(() => _changes++).Returns(Task.CompletedTask);
        var traces = new Mock<IPluginTraceService>(MockBehavior.Strict);
        traces.Setup(t => t.CountAsync(It.IsAny<PluginTraceFilter>(), It.IsAny<CancellationToken>())).ReturnsAsync(2);
        traces.Setup(t => t.DeleteByIdsAsync(It.IsAny<IEnumerable<Guid>>(), It.IsAny<IProgress<int>?>(), It.IsAny<CancellationToken>()))
            .Callback(() => _changes++).ReturnsAsync(2);
        traces.Setup(t => t.DeleteCreatedBeforeAsync(It.IsAny<DateTime>(), It.IsAny<IProgress<int>?>(), It.IsAny<CancellationToken>()))
            .Callback(() => _changes++).ReturnsAsync(2);

        Func<CancellationToken, Task<ServiceProvider>> connect = _ =>
        {
            _connects++;
            return Task.FromResult(Services().AddSingleton(history.Object).AddSingleton(traces.Object).BuildServiceProvider());
        };
        Func<string?> readLine = () => { _questions++; return answer; };
        var options = new GlobalOptionValues { OutputFormat = format };

        return command switch
        {
            "history clear" => ClearCommand.ExecuteAsync(null, null, force, options, CancellationToken.None, connect, redirected, readLine),
            _ => TraceDelete.ExecuteAsync(
                null, command == "traces --ids" ? $"{Guid.NewGuid()},{Guid.NewGuid()}" : null, command == "traces --ids" ? null : "7d",
                all: false, dryRun: false, force, null, null, options, CancellationToken.None, connect, null, redirected, readLine)
        };
    }

    private static Task<int> DownloadAsync(bool package, OutputFormat format, string path, bool force)
    {
        var id = Guid.NewGuid();
        var service = new Mock<IPluginRegistrationService>(MockBehavior.Strict);
        service.Setup(s => s.DownloadAssemblyAsync(id, It.IsAny<CancellationToken>())).ReturnsAsync((new byte[] { 1, 2, 3 }, "A.dll"));
        service.Setup(s => s.DownloadPackageAsync(id, It.IsAny<CancellationToken>())).ReturnsAsync((new byte[] { 1, 2, 3 }, "A.1.0.0.nupkg"));
        Func<CancellationToken, Task<ServiceProvider>> connect =
            _ => Task.FromResult(Services().AddSingleton(service.Object).BuildServiceProvider());
        var options = new GlobalOptionValues { OutputFormat = format };
        return package
            ? DownloadCommand.ExecutePackageAsync(id.ToString(), path, force, null, null, options, CancellationToken.None, connect)
            : DownloadCommand.ExecuteAssemblyAsync(id.ToString(), path, force, null, null, options, CancellationToken.None, connect);
    }

    private static IServiceCollection Services() => new ServiceCollection().AddEnvironmentConfirmation()
        .AddSingleton(new ResolvedConnectionInfo { Profile = new AuthProfile { Name = "test" }, EnvironmentUrl = Url });
}
