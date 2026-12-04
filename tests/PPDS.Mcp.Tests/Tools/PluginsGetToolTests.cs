using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol;
using Moq;
using PPDS.Cli.Plugins.Registration;
using PPDS.Auth.Credentials;
using PPDS.Auth.Profiles;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Dataverse.Query;
using PPDS.Mcp.Infrastructure;
using PPDS.Mcp.Tools;
using Xunit;

namespace PPDS.Mcp.Tests.Tools;

/// <summary>
/// Unit tests for <see cref="PluginsGetTool"/>.
/// </summary>
[Trait("Category", "Unit")]
public sealed class PluginsGetToolTests
{
    #region Constructor Tests

    [Fact]
    public void Constructor_NullContext_ThrowsArgumentNullException()
    {
        // Act
        var act = () => new PluginsGetTool(null!);

        // Assert
        act.Should().Throw<ArgumentNullException>()
            .WithParameterName("context");
    }

    #endregion

    #region Parameter Validation Tests

    [Fact]
    public async Task ExecuteAsync_NullType_ThrowsArgumentNullException()
    {
        // Arrange
        var context = CreateContext();
        var tool = new PluginsGetTool(context);

        // Act
        Func<Task> act = () => tool.ExecuteAsync(null!, "test-name");

        // Assert
        await act.Should().ThrowAsync<ArgumentNullException>()
            .WithParameterName("type");
    }

    [Fact]
    public async Task ExecuteAsync_InvalidType_ThrowsArgumentException()
    {
        // Arrange
        var context = CreateContext();
        var tool = new PluginsGetTool(context);

        // Act
        Func<Task> act = () => tool.ExecuteAsync("invalid", "test-name");

        // Assert
        await act.Should().ThrowAsync<ArgumentException>()
            .WithMessage("*Invalid type*");
    }

    #endregion

    #region Step and image name resolution (GH #1714)

    [Fact]
    public async Task GetStepAsync_NameMatchingTwoSteps_IsRefusedWithBothIds()
    {
        var first = Guid.Parse("11111111-1111-1111-1111-111111111111");
        var second = Guid.Parse("22222222-2222-2222-2222-222222222222");
        var executor = ExecutorReturning(out var sentFetchXml,
            StepRecord(second, "Shared step", "PluginB"),
            StepRecord(first, "Shared step", "PluginA"));

        Func<Task> act = () => PluginsGetTool.GetStepAsync("Shared step", executor, CancellationToken.None);

        var thrown = await act.Should().ThrowAsync<PpdsException>();
        thrown.Which.ErrorCode.Should().Be(ErrorCodes.Validation.InvalidValue);
        thrown.Which.UserMessage.Should().Contain($"{first} (Update of account, plugin type PluginA)")
            .And.Contain($"{second} (Update of account, plugin type PluginB)")
            .And.Contain("matches 2 steps");
        sentFetchXml().Should().NotContain("top=", "a name lookup must read every match to detect ambiguity");
        sentFetchXml().Should().Contain(@"attribute=""name"" operator=""eq"" value=""Shared step""");
    }

    [Fact]
    public async Task GetStepAsync_NameMatchingOneStep_ReturnsIt()
    {
        var id = Guid.NewGuid();
        var executor = ExecutorReturning(out _, StepRecord(id, "Only step", "PluginA"));

        var result = await PluginsGetTool.GetStepAsync("Only step", executor, CancellationToken.None);

        result.Found.Should().BeTrue();
        result.Step!.Id.Should().Be(id);
    }

    [Fact]
    public async Task GetStepAsync_NameMatchingNothing_IsNotFound()
    {
        var executor = ExecutorReturning(out _);

        var result = await PluginsGetTool.GetStepAsync("Missing step", executor, CancellationToken.None);

        result.Found.Should().BeFalse();
    }

    [Fact]
    public async Task GetStepAsync_ById_StillAsksForOneRow()
    {
        var id = Guid.NewGuid();
        var executor = ExecutorReturning(out var sentFetchXml, StepRecord(id, "Any", "PluginA"));

        var result = await PluginsGetTool.GetStepAsync(id.ToString(), executor, CancellationToken.None);

        result.Step!.Id.Should().Be(id);
        sentFetchXml().Should().Contain(@"top=""1""");
    }

    [Fact]
    public async Task GetImageAsync_NameMatchingImagesOnTwoSteps_IsRefusedWithIdsAndParentSteps()
    {
        var imageA = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001");
        var imageB = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000002");
        var stepA = Guid.NewGuid();
        var stepB = Guid.NewGuid();
        // Dataverse compares names ignoring case, so both spellings come back for "PreImage".
        var executor = ExecutorReturning(out var sentFetchXml,
            ImageRecord(imageA, "PreImage", stepA, "Step A"),
            ImageRecord(imageB, "preimage", stepB, "Step B"));

        Func<Task> act = () => PluginsGetTool.GetImageAsync("PreImage", executor, CancellationToken.None);

        var thrown = await act.Should().ThrowAsync<PpdsException>();
        thrown.Which.ErrorCode.Should().Be(ErrorCodes.Validation.InvalidValue);
        thrown.Which.UserMessage.Should().Contain($"{imageA} (step 'Step A' {stepA})")
            .And.Contain($"{imageB} (step 'Step B' {stepB})");
        sentFetchXml().Should().NotContain("top=");
    }

    [Fact]
    public async Task GetImageAsync_NameMatchingOneImage_ReturnsIt()
    {
        var id = Guid.NewGuid();
        var executor = ExecutorReturning(out _, ImageRecord(id, "PreImage", Guid.NewGuid(), "Step A"));

        var result = await PluginsGetTool.GetImageAsync("PreImage", executor, CancellationToken.None);

        result.Found.Should().BeTrue();
        result.Image!.Id.Should().Be(id);
    }

    [Fact]
    public async Task GetImageAsync_NameMatchingNothing_IsNotFound()
    {
        var executor = ExecutorReturning(out _);

        var result = await PluginsGetTool.GetImageAsync("PreImage", executor, CancellationToken.None);

        result.Found.Should().BeFalse();
    }

    [Fact]
    public async Task ExecuteAsync_ImageNameMatchingTwoImages_ReturnsStructuredErrorWithCandidateIdsInContext()
    {
        var imageA = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001");
        var imageB = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000002");
        var executor = ExecutorReturning(out _,
            ImageRecord(imageB, "PreImage", Guid.NewGuid(), "Step B"),
            ImageRecord(imageA, "PreImage", Guid.NewGuid(), "Step A"));
        var directory = Path.Combine(Path.GetTempPath(), "ppds-plugins-get-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            using var store = new ProfileStore(Path.Combine(directory, "profiles.json"));
            await store.SaveAsync(new ProfileCollection
            {
                ActiveProfileIndex = 1,
                Profiles = [new AuthProfile { Index = 1, Name = "fixture", Environment = new() { Url = "https://fixture.example.test" } }]
            });
            using var context = new McpToolContext(new Mock<IMcpConnectionPoolManager>(MockBehavior.Strict).Object, store,
                new Mock<ISecureCredentialStore>(MockBehavior.Strict).Object, new McpSessionOptions())
            {
                ServiceProviderFactory = (_, _, _, _) => new ServiceCollection().AddSingleton(executor).BuildServiceProvider()
            };
            await context.InitializeAsync();

            Func<Task> act = () => new PluginsGetTool(context).ExecuteAsync("image", "PreImage");

            var thrown = await act.Should().ThrowAsync<McpException>();
            using var payload = JsonDocument.Parse(thrown.Which.Message);
            payload.RootElement.GetProperty("errorCode").GetString().Should().Be(ErrorCodes.Validation.InvalidValue);
            payload.RootElement.GetProperty("userMessage").GetString().Should().Contain("matches 2 images, so none was selected");
            var errorContext = payload.RootElement.GetProperty("context");
            errorContext.GetProperty(PluginNameAmbiguity.CandidateIdsKey).GetString().Should().Be($"{imageA},{imageB}");
            errorContext.GetProperty(PluginNameAmbiguity.MatchCountKey).GetString().Should().Be("2");
            errorContext.GetProperty(PluginNameAmbiguity.MoreMatchesKey).GetString().Should().Be("False");
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static IQueryExecutor ExecutorReturning(
        out Func<string> sentFetchXml,
        params IReadOnlyDictionary<string, QueryValue>[] records)
    {
        string? captured = null;
        var executor = new Mock<IQueryExecutor>(MockBehavior.Strict);
        executor
            .Setup(e => e.ExecuteFetchXmlAsync(It.IsAny<string>(), null, null, false, It.IsAny<CancellationToken>()))
            .Callback<string, int?, string?, bool, CancellationToken>((xml, _, _, _, _) => captured = xml)
            .ReturnsAsync(new PPDS.Dataverse.Query.QueryResult
            {
                EntityLogicalName = "any",
                Columns = [],
                Records = records,
                Count = records.Length
            });
        sentFetchXml = () => captured ?? string.Empty;
        return executor.Object;
    }

    private static IReadOnlyDictionary<string, QueryValue> StepRecord(Guid id, string name, string pluginType) =>
        new Dictionary<string, QueryValue>
        {
            ["sdkmessageprocessingstepid"] = QueryValue.Simple(id),
            ["name"] = QueryValue.Simple(name),
            ["messagename"] = QueryValue.Simple("Update"),
            ["primaryentity"] = QueryValue.Simple("account"),
            ["plugintypename"] = QueryValue.Simple(pluginType)
        };

    private static IReadOnlyDictionary<string, QueryValue> ImageRecord(Guid id, string name, Guid stepId, string stepName) =>
        new Dictionary<string, QueryValue>
        {
            ["sdkmessageprocessingstepimageid"] = QueryValue.Simple(id),
            ["name"] = QueryValue.Simple(name),
            ["sdkmessageprocessingstepid"] = QueryValue.Simple(stepId),
            ["stepname"] = QueryValue.Simple(stepName)
        };

    #endregion

    private static McpToolContext CreateContext()
    {
        return new McpToolContext(
            new Mock<IMcpConnectionPoolManager>().Object,
            new ProfileStore(),
            new Mock<ISecureCredentialStore>().Object,
            new McpSessionOptions());
    }
}
