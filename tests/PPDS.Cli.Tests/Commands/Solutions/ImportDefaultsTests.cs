using System.CommandLine;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using PPDS.Auth.Profiles;
using PPDS.Cli.Commands.Solutions;
using PPDS.Cli.Infrastructure;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Services.Solutions;
using PPDS.Cli.Tests.TestHelpers;
using Xunit;

namespace PPDS.Cli.Tests.Commands.Solutions;

/// <summary>
/// The real command, from its arguments to the service call: what an import replaces or activates is asked for, never a
/// default, and the output says which it was (#1715).
/// </summary>
[Trait("Category", "Unit")]
[Collection(EnvironmentVariableMutatingCollection.Name)]
public sealed class ImportDefaultsTests : IDisposable
{
    private static readonly Guid JobId = Guid.NewGuid();

    private readonly string _file = Path.GetTempFileName();
    private readonly TextWriter _originalOut = Console.Out;
    private readonly TextWriter _originalError = Console.Error;
    private readonly StringWriter _out = new();
    private readonly StringWriter _error = new();
    private readonly List<(bool Overwrite, bool PublishWorkflows)> _imports = [];

    public ImportDefaultsTests()
    {
        Console.SetOut(_out);
        Console.SetError(_error);
    }

    public void Dispose()
    {
        Console.SetOut(_originalOut);
        Console.SetError(_originalError);
        File.Delete(_file);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false, "--overwrite")]
    [InlineData(true, false, "-w")]
    [InlineData(false, true, "--publish-workflows")]
    [InlineData(true, true, "--overwrite", "--publish-workflows")]
    [InlineData(false, false, "--overwrite", "false", "--publish-workflows", "false")]
    public async Task AnImport_DoesOnlyWhatWasAskedFor_AndSaysSo(bool overwrite, bool publishWorkflows, params string[] options)
    {
        Assert.Equal(ExitCodes.Success, await RunAsync(options));
        Assert.Equal(ExitCodes.Success, await RunAsync([.. options, "--output-format", "json"]));

        Assert.Equal([(overwrite, publishWorkflows), (overwrite, publishWorkflows)], _imports);
        var text = _error.ToString();
        Assert.Contains(overwrite ? "Unmanaged customizations: replaced" : "Unmanaged customizations: kept (use --overwrite", text);
        Assert.Contains(publishWorkflows ? "Workflows: activated" : "Workflows: not activated by this import (use --publish-workflows", text);
        using var json = JsonDocument.Parse(_out.ToString());
        var data = json.RootElement.GetProperty("data");
        Assert.Equal(JobId, data.GetProperty("importJobId").GetGuid());
        Assert.Equal(overwrite, data.GetProperty("overwrite").GetBoolean());
        Assert.Equal(publishWorkflows, data.GetProperty("publishWorkflows").GetBoolean());
    }

    private Task<int> RunAsync(string[] options) => ImportCommand.Create(_ =>
    {
        var solutions = new Mock<ISolutionService>(MockBehavior.Strict);
        solutions.Setup(s => s.ImportAsync(It.IsAny<byte[]>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Callback((byte[] _, bool overwrite, bool publish, CancellationToken _) => _imports.Add((overwrite, publish)))
            .ReturnsAsync(JobId);
        return Task.FromResult(new ServiceCollection()
            .AddSingleton(solutions.Object)
            .AddSingleton(new ResolvedConnectionInfo { Profile = new AuthProfile { Name = "test" }, EnvironmentUrl = "https://example.invalid" })
            .BuildServiceProvider());
    }).Parse([_file, .. options]).InvokeAsync();
}
