using System.CommandLine;
using System.Text.Json;
using FluentAssertions;
using PPDS.Cli.Commands.Data;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Tests.TestHelpers;
using PPDS.Migration.Progress;
using Xunit;

namespace PPDS.Cli.Tests.Commands;

[Trait("Category", "Unit")]
[Collection(nameof(ConsoleCaptureCollection))]
public sealed class ImportCommandUserMappingTests : IDisposable
{
    private readonly string _dataFile = Path.Combine(Path.GetTempPath(), $"ppds-import-2038-{Guid.NewGuid():N}.zip");

    public ImportCommandUserMappingTests()
    {
        File.WriteAllBytes(_dataFile, [0x50, 0x4B, 0x05, 0x06, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0]); // Empty ZIP
    }

    public void Dispose()
    {
        if (File.Exists(_dataFile))
        {
            File.Delete(_dataFile);
        }
    }

    // --strip-owner-fields without --user-mapping must not build a mapping: a mapping with the
    // importing user as default rewrote every lookup to a user or a team that is not an owner
    // field (#2038). Before-proof: the helper was first extracted with the old logic, and this
    // test then failed ("found UserMappingCollection").
    [Fact]
    public async Task StripOwnerFields_WithoutMappingFile_UsesNoUserMapping()
    {
        var mappings = await ImportCommand.LoadUserMappingsAsync(
            userMappingFile: null,
            stripOwnerFields: true,
            IProgressReporter.Silent,
            CancellationToken.None);

        mappings.Should().BeNull();
    }

    [Fact]
    public async Task NoMappingFile_NoStrip_UsesNoUserMapping()
    {
        var mappings = await ImportCommand.LoadUserMappingsAsync(
            userMappingFile: null,
            stripOwnerFields: false,
            IProgressReporter.Silent,
            CancellationToken.None);

        mappings.Should().BeNull();
    }

    // --impersonate-owners without --user-mapping is refused by the command itself, before any
    // sign-in, WhoAmI request or archive read. ExecuteAsync, the only path that opens a connection,
    // never returns InvalidArguments (3), so that exit code shows the action stopped before it.
    [Theory]
    [InlineData("--strip-owner-fields", "--impersonate-owners")]
    [InlineData("--impersonate-owners")]
    public async Task ImpersonateOwners_WithoutUserMapping_IsRefusedBeforeAnyConnection_Json(params string[] flags)
    {
        var (exit, stdout, stderr) = await RunAsync(["data", "import", "--data", _dataFile, .. flags, "--output-format", "json"]);

        exit.Should().Be(ExitCodes.InvalidArguments);
        using var json = JsonDocument.Parse(stdout);
        var error = json.RootElement.GetProperty("error");
        error.GetProperty("code").GetString().Should().Be(ErrorCodes.Validation.InvalidArguments);
        error.GetProperty("message").GetString().Should().Contain("--user-mapping");
        stderr.Should().NotContain("Connected as").And.NotContain("Pool:");
    }

    [Fact]
    public async Task ImpersonateOwners_WithoutUserMapping_IsRefusedBeforeAnyConnection_Text()
    {
        var (exit, _, stderr) = await RunAsync(
            ["data", "import", "--data", _dataFile, "--strip-owner-fields", "--impersonate-owners"]);

        exit.Should().Be(ExitCodes.InvalidArguments);
        stderr.Should().Contain("--impersonate-owners requires --user-mapping");
        stderr.Should().NotContain("Connected as").And.NotContain("Pool:").And.NotContain("Import failed");
    }

    private static async Task<(int Exit, string Stdout, string Stderr)> RunAsync(string[] args)
    {
        var previousOut = Console.Out;
        var previousError = Console.Error;
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        try
        {
            Console.SetOut(stdout);
            Console.SetError(stderr);
            var parsed = Program.CreateRootCommand(includeInternal: false).Parse(args);
            parsed.Errors.Should().BeEmpty();
            var exit = await parsed.InvokeAsync();
            return (exit, stdout.ToString(), stderr.ToString());
        }
        finally
        {
            Console.SetOut(previousOut);
            Console.SetError(previousError);
        }
    }
}
