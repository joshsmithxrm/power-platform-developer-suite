using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using PPDS.Auth.Profiles;
using PPDS.Cli.Commands.Metadata;
using PPDS.Cli.Infrastructure;
using PPDS.Cli.Services.Metadata.Authoring;
using PPDS.Cli.Tests.TestHelpers;
using PPDS.Dataverse.Metadata.Authoring;
using Xunit;

namespace PPDS.Cli.Tests.Commands.Metadata;

/// <summary>
/// #1649: after a global choice update (display name or description, the only properties it changes) the CLI does not
/// ask for a publish: edits to both were observed live to be visible to a published read at once. The text message is
/// the service's, so the CLI and the TUI (which shows the service's message) agree.
/// </summary>
[Trait("Category", "Unit")]
[Collection(nameof(ConsoleCaptureCollection))]
public sealed class GlobalChoiceUpdateMessageTests
{
    [Theory]
    [InlineData("optionset update --solution Sol --name new_choice --display-name Renamed")]
    [InlineData("optionset update --solution Sol --name new_choice --description Changed")]
    [InlineData("optionset update --solution Sol --name new_choice --display-name Renamed --description Changed")]
    public async Task Text_SaysUpdated_WithoutAskingForAPublish(string command)
    {
        var (exit, stdout, stderr) = await Invoke(command);
        Assert.Equal(0, exit);
        Assert.Empty(stdout);
        Assert.Contains("Global choice 'new_choice' updated.", stderr);
        Assert.DoesNotContain("publish", stderr, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("optionset update --solution Sol --name new_choice --display-name Renamed")]
    [InlineData("optionset update --solution Sol --name new_choice --description Changed")]
    public async Task Json_ReportsNoPublishRequirement(string command)
    {
        var (exit, stdout, _) = await Invoke(command + " --output-format json");
        Assert.Equal(0, exit);
        using var doc = JsonDocument.Parse(stdout);
        var data = doc.RootElement.GetProperty("data");
        Assert.False(data.GetProperty("requiresPublish").GetBoolean());
        Assert.True(!data.TryGetProperty("publishHint", out var hint) || hint.ValueKind == JsonValueKind.Null);
    }

    private static async Task<(int Exit, string Stdout, string Stderr)> Invoke(string command)
    {
        var service = new Mock<IMetadataAuthoringService>(MockBehavior.Strict);
        service.Setup(s => s.UpdateGlobalChoiceAsync(It.IsAny<UpdateGlobalChoiceRequest>(), It.IsAny<IMetadataAuthoringProgressReporter?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(MetadataLabelWriteResult.None);

        Task<ServiceProvider> Provider(CancellationToken _) => Task.FromResult(new ServiceCollection().AddEnvironmentConfirmation()
            .AddSingleton(service.Object)
            .AddSingleton(new ResolvedConnectionInfo { Profile = new AuthProfile { Name = "synthetic-only" }, EnvironmentUrl = "https://fixture.example.test" })
            .BuildServiceProvider());

        using var stdout = new StringWriter(); using var stderr = new StringWriter();
        var oldOut = Console.Out; var oldError = Console.Error;
        try
        {
            Console.SetOut(stdout); Console.SetError(stderr);
            var parsed = MetadataCommandGroup.Create(Provider).Parse(command.Split(' '));
            Assert.Empty(parsed.Errors);
            var exit = await parsed.InvokeAsync();
            return (exit, stdout.ToString(), stderr.ToString());
        }
        finally { Console.SetOut(oldOut); Console.SetError(oldError); }
    }
}
