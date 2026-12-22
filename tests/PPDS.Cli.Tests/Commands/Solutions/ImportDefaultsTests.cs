using System.CommandLine;
using System.IO.Compression;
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
/// The real command, from its arguments to the service call: what an import may replace or activate is asked for, never a
/// default, and the output promises no more than Dataverse does (#1715).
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
        Assert.Contains($"Replacing unmanaged customizations: {(overwrite ? "requested" : "not requested")} (--overwrite)", text);
        Assert.Contains($"Activating classic workflows: {(publishWorkflows ? "requested" : "not requested")} (--publish-workflows)", text);
        using var json = JsonDocument.Parse(_out.ToString());
        var data = json.RootElement.GetProperty("data");
        Assert.Equal(JobId, data.GetProperty("importJobId").GetGuid());
        Assert.Equal(overwrite, data.GetProperty("overwrite").GetBoolean());
        Assert.Equal(publishWorkflows, data.GetProperty("publishWorkflows").GetBoolean());
    }

    public static TheoryData<string?, bool, string> Effects() => new()
    {
        { "1", false, "Managed solution: unmanaged customizations in the target are kept (use --overwrite to replace them)" },
        { "1", true, "Managed solution: unmanaged customizations of its components in the target are replaced" },
        { "0", false, "Unmanaged solution: its components replace those in the target, with or without --overwrite" },
        { "0", true, "Unmanaged solution: its components replace those in the target, with or without --overwrite" },
        { "2", false, "Replacing unmanaged customizations: not requested (--overwrite)" },
        { null, true, "Replacing unmanaged customizations: requested (--overwrite)" }
    };

    // An unmanaged solution replaces local changes whatever the option says, so only a managed one can promise to keep them.
    [Theory]
    [MemberData(nameof(Effects))]
    public async Task TheOutput_SaysWhatTheImportDoesToLocalChanges(string? managed, bool overwrite, string expected)
    {
        if (managed != null) WriteSolution(managed);
        string[] options = overwrite ? ["--overwrite"] : [];

        Assert.Equal(ExitCodes.Success, await RunAsync(options));
        Assert.Equal(ExitCodes.Success, await RunAsync([.. options, "--output-format", "json"]));

        Assert.Contains($"  {expected}{Environment.NewLine}", _error.ToString());
        using var json = JsonDocument.Parse(_out.ToString());
        var value = json.RootElement.GetProperty("data").GetProperty("managed");
        Assert.Equal(managed switch { "1" => JsonValueKind.True, "0" => JsonValueKind.False, _ => JsonValueKind.Null }, value.ValueKind);
    }

    private void WriteSolution(string managed)
    {
        using var archive = new ZipArchive(File.Create(_file), ZipArchiveMode.Create);
        using var writer = new StreamWriter(archive.CreateEntry("solution.xml").Open());
        writer.Write($"<ImportExportXml><SolutionManifest><UniqueName>Sample</UniqueName><Managed>{managed}</Managed></SolutionManifest></ImportExportXml>");
    }

    private Task<int> RunAsync(string[] options) => ImportCommand.Create(_ =>
    {
        var solutions = new Mock<ISolutionService>(MockBehavior.Strict);
        solutions.Setup(s => s.ImportAsync(It.IsAny<byte[]>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Callback((byte[] _, bool overwrite, bool publish, CancellationToken _) => _imports.Add((overwrite, publish)))
            .ReturnsAsync(JobId);
        return Task.FromResult(new ServiceCollection()
            .AddSingleton(solutions.Object)
            .AddEnvironmentConfirmation()
            .AddSingleton(new ResolvedConnectionInfo { Profile = new AuthProfile { Name = "test" }, EnvironmentUrl = "https://example.invalid" })
            .BuildServiceProvider());
    }).Parse([_file, .. options]).InvokeAsync();
}
