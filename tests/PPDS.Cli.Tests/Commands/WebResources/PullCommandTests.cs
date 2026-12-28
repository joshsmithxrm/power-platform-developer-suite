using System.CommandLine;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using PPDS.Auth.Profiles;
using PPDS.Cli.Infrastructure;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Services.Solutions;
using PPDS.Cli.Services.WebResources;
using PPDS.Cli.Tests.TestHelpers;
using PPDS.Dataverse.Models;
using FluentAssertions;
using PPDS.Cli.Commands.WebResources;
using Xunit;

namespace PPDS.Cli.Tests.Commands.WebResources;

[Collection(nameof(ConsoleCaptureCollection))]
public class PullCommandTests
{
    private readonly Command _command = PullCommand.Create();

    [Fact]
    public void Create_ReturnsCommandWithCorrectName()
    {
        _command.Name.Should().Be("pull");
    }

    [Fact]
    public void Create_HasFolderArgument()
    {
        _command.Arguments.Should().ContainSingle();
        _command.Arguments[0].Name.Should().Be("folder");
    }

    [Theory]
    [InlineData("--solution")]
    [InlineData("--type")]
    [InlineData("--name")]
    [InlineData("--strip-prefix")]
    [InlineData("--overwrite")]
    [InlineData("--profile")]
    [InlineData("--environment")]
    public void Create_HasOption(string optionName)
    {
        _command.Options.Should().Contain(o => o.Name == optionName);
    }

    [Theory]
    [InlineData("https://other.example.test", false)]
    [InlineData("https://current.example.test", true)]
    [InlineData("", true)]
    [InlineData(null, true)]
    public async Task SolutionFilteredPull_ValidatesFolderOriginBeforeAnyRemoteRead(string? folderOrigin, bool allowed)
    {
        const string current = "https://current.example.test";
        var folder = Directory.CreateTempSubdirectory("ppds-pull-origin-");
        var marker = Path.Combine(folder.FullName, WebResourceTrackingFile.TrackingFileRelativePath);
        byte[]? original = null;
        if (folderOrigin != null)
        {
            await WebResourceTrackingFile.WriteAsync(folder.FullName, new WebResourceTrackingFile(
                1, folderOrigin, null, false, DateTime.UtcNow, new Dictionary<string, TrackedResource>()));
            original = await File.ReadAllBytesAsync(marker);
        }

        var id = Guid.NewGuid();
        var solutions = new Mock<ISolutionService>(MockBehavior.Strict);
        solutions.Setup(s => s.GetAsync("core", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SolutionInfo(id, "core", "Core", null, false, null, null, null, null, null));
        var resources = new Mock<IWebResourceService>(MockBehavior.Strict);
        resources.Setup(s => s.ListAsync(id, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ListResult<WebResourceInfo> { Items = [], TotalCount = 0 });
        var sync = new WebResourceSyncService(resources.Object, NullLogger<WebResourceSyncService>.Instance);
        var parsed = PPDS.Cli.Program.CreateRootCommand(includeInternal: true).Parse(
            ["webresources", "pull", folder.FullName, "--solution", "core", "--overwrite", "--output-format", "json"]);
        Assert.Empty(parsed.Errors);
        Assert.Equal("pull", parsed.CommandResult.Command.Name);

        var oldOut = Console.Out;
        using var output = new StringWriter();
        PullCommand.ConnectOverride.Value = _ => Task.FromResult(new ServiceCollection()
            .AddSingleton(solutions.Object)
            .AddSingleton<IWebResourceSyncService>(sync)
            .AddSingleton(new ResolvedConnectionInfo { Profile = new AuthProfile { Name = "fixture" }, EnvironmentUrl = current })
            .BuildServiceProvider());
        try
        {
            Console.SetOut(output);
            var exit = await parsed.InvokeAsync();
            if (allowed)
            {
                Assert.Equal(ExitCodes.Success, exit);
                solutions.Verify(s => s.GetAsync("core", It.IsAny<CancellationToken>()), Times.Once);
                resources.Verify(s => s.ListAsync(id, false, It.IsAny<CancellationToken>()), Times.Once);
                Assert.Equal(current, (await WebResourceTrackingFile.ReadAsync(folder.FullName))!.EnvironmentUrl);
            }
            else
            {
                using var json = JsonDocument.Parse(output.ToString());
                Assert.Equal(ErrorCodes.Connection.InvalidEnvironmentUrl, json.RootElement.GetProperty("error").GetProperty("code").GetString());
                Assert.NotEqual(ExitCodes.Success, exit);
                Assert.Equal(original, await File.ReadAllBytesAsync(marker));
            }
            solutions.VerifyNoOtherCalls();
            resources.VerifyNoOtherCalls();
        }
        finally
        {
            Console.SetOut(oldOut);
            PullCommand.ConnectOverride.Value = null;
            folder.Delete(recursive: true);
        }
    }

    // #2534
    [Fact]
    public async Task AFileThatCouldNotBeRead_IsNamed_AndTheCommandFails()
    {
        var sync = new Mock<IWebResourceSyncService>();
        sync.Setup(s => s.PullAsync(It.IsAny<PullOptions>(), It.IsAny<IOperationProgress?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PullResult(2, [new("new_/good.js", "new_/good.js", true)], [], [new("new_/old.js", "it is not valid UTF-8 text")]));
        var oldError = Console.Error;
        using var errors = new StringWriter();
        PullCommand.ConnectOverride.Value = _ => Task.FromResult(new ServiceCollection()
            .AddSingleton(sync.Object)
            .AddSingleton(new ResolvedConnectionInfo { Profile = new AuthProfile { Name = "fixture" }, EnvironmentUrl = "https://current.example.test" })
            .BuildServiceProvider());
        try
        {
            Console.SetError(errors);
            var exit = await PPDS.Cli.Program.CreateRootCommand(includeInternal: true).Parse(["webresources", "pull", "folder"]).InvokeAsync();

            exit.Should().Be(ExitCodes.PartialSuccess);
        }
        finally
        {
            Console.SetError(oldError);
            PullCommand.ConnectOverride.Value = null;
        }

        errors.ToString().Should().Contain("new_/old.js").And.Contain("it is not valid UTF-8 text");
    }

    // #2622
    [Fact]
    public async Task Summary_StartsOnALineOfItsOwn_AfterTheProgress()
    {
        var sync = new Mock<IWebResourceSyncService>();
        sync.Setup(s => s.PullAsync(It.IsAny<PullOptions>(), It.IsAny<IOperationProgress?>(), It.IsAny<CancellationToken>()))
            .Callback((PullOptions _, IOperationProgress? progress, CancellationToken _) => progress!.ReportProgress(1, 1, "new_/good.js"))
            .ReturnsAsync(new PullResult(3, [new("new_/good.js", "new_/good.js", true)], [], []));
        var oldError = Console.Error;
        using var errors = new StringWriter();
        PullCommand.ConnectOverride.Value = _ => Task.FromResult(new ServiceCollection()
            .AddSingleton(sync.Object)
            .AddSingleton(new ResolvedConnectionInfo { Profile = new AuthProfile { Name = "fixture" }, EnvironmentUrl = "https://current.example.test" })
            .BuildServiceProvider());
        try
        {
            Console.SetError(errors);
            await PPDS.Cli.Program.CreateRootCommand(includeInternal: true).Parse(["webresources", "pull", "folder"]).InvokeAsync();
        }
        finally
        {
            Console.SetError(oldError);
            PullCommand.ConnectOverride.Value = null;
        }

        errors.ToString().ReplaceLineEndings("\n").Should().Contain(
            "new_/good.js\nPulled 1 of 1 matched web resource(s) to folder (filtered from 3 total) (1 new, 0 updated, 0 skipped, 0 errors)\n");
    }

    // #2473
    [Fact]
    public async Task SkippedFiles_AreNamedByReason_AndALongListSaysHowToSeeTheRest()
    {
        SkippedResource[] skipped =
        [
            new("new_/edited.js", "locally modified"),
            .. Enumerable.Range(1, 22).Select(i => new SkippedResource($"new_/image{i:00}.png", "binary type"))
        ];
        var sync = new Mock<IWebResourceSyncService>();
        sync.Setup(s => s.PullAsync(It.IsAny<PullOptions>(), It.IsAny<IOperationProgress?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PullResult(23, [], skipped, []));
        var oldError = Console.Error;
        using var errors = new StringWriter();
        PullCommand.ConnectOverride.Value = _ => Task.FromResult(new ServiceCollection()
            .AddSingleton(sync.Object)
            .AddSingleton(new ResolvedConnectionInfo { Profile = new AuthProfile { Name = "fixture" }, EnvironmentUrl = "https://current.example.test" })
            .BuildServiceProvider());
        try
        {
            Console.SetError(errors);
            var exit = await PPDS.Cli.Program.CreateRootCommand(includeInternal: true).Parse(["webresources", "pull", "folder"]).InvokeAsync();

            exit.Should().Be(ExitCodes.Success);
        }
        finally
        {
            Console.SetError(oldError);
            PullCommand.ConnectOverride.Value = null;
        }

        var text = errors.ToString().ReplaceLineEndings("\n");
        text.Should().Contain("Skipped, locally modified (1):\n  new_/edited.js\n")
            .And.Contain("Skipped, binary type (22):\n  new_/image01.png\n")
            .And.Contain("  new_/image20.png\n  ... and 2 more. Use -f json to list them all.")
            .And.NotContain("image21");
    }

    [Fact]
    public void Create_RegisteredInWebResourcesCommandGroup()
    {
        var group = WebResourcesCommandGroup.Create();
        group.Subcommands.Should().Contain(c => c.Name == "pull");
    }
}
