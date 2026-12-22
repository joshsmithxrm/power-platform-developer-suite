using System.CommandLine;
using PPDS.Cli.Commands;
using PPDS.Cli.Services.UpdateCheck;
using Xunit;

namespace PPDS.Cli.Tests.Commands;

/// <summary>
/// Tests for the structure of the 'version' command.
/// </summary>
public class VersionCommandTests
{
    private readonly Command _command;

    public VersionCommandTests()
    {
        _command = VersionCommand.Create();
    }

    [Fact]
    public void Create_ReturnsCommandWithCorrectName()
    {
        Assert.Equal("version", _command.Name);
    }

    [Fact]
    public void Create_ReturnsCommandWithDescription()
    {
        Assert.NotNull(_command.Description);
        Assert.NotEmpty(_command.Description);
    }

    [Fact]
    public void Create_HasNoSubcommands()
    {
        // version is a standalone command, not a command group
        Assert.Empty(_command.Subcommands);
    }

    [Fact]
    public void Create_HasCheckOption()
    {
        var checkOption = _command.Options.FirstOrDefault(o => o.Name == "--check");
        Assert.NotNull(checkOption);
    }

    [Fact]
    public void Create_CheckOption_IsNotRequired()
    {
        var checkOption = _command.Options.FirstOrDefault(o => o.Name == "--check");
        Assert.NotNull(checkOption);
        Assert.False(checkOption!.Required);
    }

    [Fact]
    public void Create_HasAction()
    {
        // The command should have a handler set
        Assert.NotNull(_command.Action);
    }

    [Fact]
    public void VersionCommand_HasUpdateOption()
    {
        var command = VersionCommand.Create();
        Assert.Contains(command.Options, o => o.Name == "--update");
    }

    [Fact]
    public void VersionCommand_HasStableOption()
    {
        var command = VersionCommand.Create();
        Assert.Contains(command.Options, o => o.Name == "--stable");
    }

    [Fact]
    public void VersionCommand_HasPreReleaseOption()
    {
        var command = VersionCommand.Create();
        Assert.Contains(command.Options, o => o.Name == "--prerelease");
    }

    [Fact]
    public void VersionCommand_HasYesOption()
    {
        var command = VersionCommand.Create();
        Assert.Contains(command.Options, o => o.Name == "--yes");
    }

    // #1744: the --update confirmation follows the installed version's SemVer label, not minor
    // parity. Each check comes from UpdateCheckService.CheckAsync over a fake NuGet index.

    [Theory]
    // Stable odd minor: confirms the newer stable, not the higher rc (old rule: the rc).
    [InlineData("1.3.0", "1.3.0,1.4.0,2.0.0-rc.1", UpdateChannel.Current, "Update to 1.4.0? [Y/n] ")]
    // Stable even minor with a newer stable: the stable (control: same under both rules).
    [InlineData("1.4.0", "1.4.0,1.6.0,2.0.0-rc.1", UpdateChannel.Current, "Update to 1.6.0? [Y/n] ")]
    // Pre-release even minor: the next rc (old rule: stable 1.4.0, a downgrade).
    [InlineData("2.0.0-rc.1", "1.4.0,2.0.0-rc.1,2.0.0-rc.2", UpdateChannel.Current, "Update to 2.0.0-rc.2? [Y/n] ")]
    // Pre-release odd minor: the next rc (control: same under both rules).
    [InlineData("1.5.0-rc.1", "1.4.0,1.5.0-rc.1,1.5.0-rc.2", UpdateChannel.Current, "Update to 1.5.0-rc.2? [Y/n] ")]
    // Explicit flags keep their meaning.
    [InlineData("1.4.0", "1.4.0,2.0.0-rc.1", UpdateChannel.PreRelease, "Update to 2.0.0-rc.1? [Y/n] ")]
    [InlineData("2.0.0-rc.1", "1.4.0,2.0.0-rc.1,2.0.0-rc.2", UpdateChannel.Stable, "Update to 1.4.0? [Y/n] ")]
    [Trait("AC", "AC-28")]
    public async Task GetConfirmationPrompt_ConfirmsTargetOnInstalledTrack(
        string installed, string feed, UpdateChannel channel, string expectedPrompt)
    {
        var check = await CheckFromFeedAsync(installed, feed);

        var prompt = VersionCommand.GetConfirmationPrompt(check, channel, out var upToDate);

        Assert.False(upToDate);
        Assert.Equal(expectedPrompt, prompt);
    }

    [Theory]
    // Stable odd minor, only an rc is newer: no prompt, "already up to date" (old rule: prompts for the rc).
    [InlineData("1.3.0", "1.3.0,2.0.0-rc.1")]
    // Stable even minor, only an rc is newer: no prompt (old code prompted "Update to 1.4.0?").
    [InlineData("1.4.0", "1.4.0,2.0.0-rc.1")]
    // Nothing newer at all.
    [InlineData("1.4.0", "1.4.0")]
    [Trait("AC", "AC-28")]
    public async Task GetConfirmationPrompt_StableInstallWithOnlyPreReleaseNewer_IsUpToDate(
        string installed, string feed)
    {
        var check = await CheckFromFeedAsync(installed, feed);

        var prompt = VersionCommand.GetConfirmationPrompt(check, UpdateChannel.Current, out var upToDate);

        Assert.True(upToDate);
        Assert.Null(prompt);
    }

    /// <summary>Runs <see cref="UpdateCheckService.CheckAsync"/> against a fake NuGet index; no network.</summary>
    private static async Task<UpdateCheckResult> CheckFromFeedAsync(string installed, string feed)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"ppds-version-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var json = System.Text.Json.JsonSerializer.Serialize(new { versions = feed.Split(',') });
            using var handler = new FakeNuGetIndexHandler(json);
            var svc = new UpdateCheckService(handler, Path.Combine(dir, "update-check.json"));
            var result = await svc.CheckAsync(installed);
            Assert.NotNull(result);
            return result!;
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
        }
    }

    private sealed class FakeNuGetIndexHandler(string json) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(CreateResponse());

        // Returned to HttpClient: the caller (UpdateCheckService) owns and disposes the response.
        private HttpResponseMessage CreateResponse() =>
            new(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json")
            };
    }
}
