using FluentAssertions;
using PPDS.Cli.Services.UpdateCheck;
using PPDS.Mcp.Infrastructure;
using Xunit;

namespace PPDS.Mcp.Tests.Infrastructure;

public sealed class McpVersionWarningsTests
{
    private static readonly InstallLocation Install = new("PPDS.Mcp", InstallKind.GlobalTool);

    private static readonly VersionWarning Warning = new()
    {
        Version = "7.1.0", Message = "Text from outside.", Reasons = ["CriticalBugs"], UpdateTo = "7.1.1"
    };

    [Fact]
    public void KnownWarning_IsGivenToTheAgent_WithoutTheTextFromOutside()
    {
        var instructions = new McpVersionWarnings(new FakeService { LastKnown = Warning }, Install).ShowLastKnown();

        instructions.Should().Contain("PPDS.Mcp 7.1.0 has a known serious problem")
            .And.Contain("dotnet tool update PPDS.Mcp -g")
            .And.NotContain("Text from outside");
    }

    [Fact]
    public void NoWarning_NoInstructions()
    {
        new McpVersionWarnings(new FakeService(), Install).ShowLastKnown().Should().BeNull();
    }

    [Fact]
    public async Task ServerStopsDuringTheCheck_IsNoFailure()
    {
        using var stopping = new CancellationTokenSource();
        await stopping.CancelAsync();

        var refresh = () => new McpVersionWarnings(new FakeService(), Install).RefreshAsync(stopping.Token);

        await refresh.Should().NotThrowAsync();
    }

    private sealed class FakeService : IVersionWarningService
    {
        public VersionWarning? LastKnown { get; init; }

        public VersionWarning? GetLastKnown() => LastKnown;

        public Task<(bool Checked, VersionWarning? Warning)> CheckAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult((true, LastKnown));

        public Task<VersionWarning?> RefreshIfStaleAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(LastKnown);
        }
    }
}
