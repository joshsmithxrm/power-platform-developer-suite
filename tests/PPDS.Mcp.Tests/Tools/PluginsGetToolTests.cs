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

    #endregion

    #region Assembly, plugin type and package name resolution (GH #2018)

    private static readonly Guid FirstId = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid SecondId = Guid.Parse("22222222-2222-2222-2222-222222222222");

    [Fact]
    public async Task GetAssemblyAsync_NameMatchingTwoAssemblies_IsRefusedWithIdsAndVersions()
    {
        // Two versions of one assembly registered side by side.
        var executor = ExecutorReturning(out var sentFetchXml,
            AssemblyRecord(SecondId, "2.0.0.0"), AssemblyRecord(FirstId, "1.0.0.0"));

        Func<Task> act = () => PluginsGetTool.GetAssemblyAsync("Contoso.Plugins", executor, CancellationToken.None);

        var thrown = await act.Should().ThrowAsync<PpdsException>();
        thrown.Which.ErrorCode.Should().Be(ErrorCodes.Validation.InvalidValue);
        thrown.Which.UserMessage.Should().Contain("Assembly name 'Contoso.Plugins' is ambiguous: it matches 2 assemblies, so none was selected.")
            .And.Contain($"{FirstId} (version 1.0.0.0)")
            .And.Contain($"{SecondId} (version 2.0.0.0)");
        thrown.Which.Context![PluginNameAmbiguity.CandidateIdsKey].Should().Be($"{FirstId},{SecondId}");
        sentFetchXml().Should().NotContain("top=", "a name lookup must read every match to detect ambiguity");
    }

    [Fact]
    public async Task GetAssemblyAsync_NameMatchingOneAssembly_ReturnsIt()
    {
        var executor = ExecutorReturning(out _, AssemblyRecord(FirstId, "1.0.0.0"));

        var result = await PluginsGetTool.GetAssemblyAsync("Contoso.Plugins", executor, CancellationToken.None);

        result.Found.Should().BeTrue();
        result.Assembly!.Id.Should().Be(FirstId);
    }

    [Fact]
    public async Task GetAssemblyAsync_NameMatchingNothing_IsNotFound()
    {
        var result = await PluginsGetTool.GetAssemblyAsync("Missing", ExecutorReturning(out _), CancellationToken.None);

        result.Found.Should().BeFalse();
    }

    [Fact]
    public async Task GetAssemblyAsync_ById_StillAsksForOneRow()
    {
        var executor = ExecutorReturning(out var sentFetchXml, AssemblyRecord(FirstId, "1.0.0.0"));

        var result = await PluginsGetTool.GetAssemblyAsync(FirstId.ToString(), executor, CancellationToken.None);

        result.Assembly!.Id.Should().Be(FirstId);
        sentFetchXml().Should().Contain(@"top=""1""");
    }

    [Fact]
    public async Task GetPluginTypeAsync_NameMatchingTypesInTwoAssemblyVersions_IsRefusedWithIdsAndAssemblies()
    {
        var executor = ExecutorReturning(out var sentFetchXml,
            TypeRecord(SecondId, "2.0.0.0"), TypeRecord(FirstId, "1.0.0.0"));

        Func<Task> act = () => PluginsGetTool.GetPluginTypeAsync("Contoso.Plugins.AccountPlugin", executor, CancellationToken.None);

        var thrown = await act.Should().ThrowAsync<PpdsException>();
        thrown.Which.ErrorCode.Should().Be(ErrorCodes.Validation.InvalidValue);
        thrown.Which.UserMessage.Should().Contain("Plugin type name 'Contoso.Plugins.AccountPlugin' is ambiguous: it matches 2 plugin types")
            .And.Contain($"{FirstId} (assembly 'Contoso.Plugins' version 1.0.0.0)")
            .And.Contain($"{SecondId} (assembly 'Contoso.Plugins' version 2.0.0.0)");
        sentFetchXml().Should().NotContain("top=");
    }

    [Fact]
    public async Task GetPluginTypeAsync_NameMatchingOneType_ReturnsIt()
    {
        var executor = ExecutorReturning(out _, TypeRecord(FirstId, "1.0.0.0"));

        var result = await PluginsGetTool.GetPluginTypeAsync("Contoso.Plugins.AccountPlugin", executor, CancellationToken.None);

        result.Found.Should().BeTrue();
        result.PluginType!.Id.Should().Be(FirstId);
    }

    [Fact]
    public async Task GetPluginTypeAsync_NameMatchingNothing_IsNotFound()
    {
        var result = await PluginsGetTool.GetPluginTypeAsync("Missing", ExecutorReturning(out _), CancellationToken.None);

        result.Found.Should().BeFalse();
    }

    [Fact]
    public async Task GetPackageAsync_NameMatchingTwoPackages_IsRefusedWithIds()
    {
        // Neither has the selector as its unique name, so both display-name matches remain.
        var executor = ExecutorReturning(out var sentFetchXml,
            PackageRecord(SecondId, "Contoso", "contoso_B"), PackageRecord(FirstId, "Contoso", "contoso_A"));

        Func<Task> act = () => PluginsGetTool.GetPackageAsync("Contoso", executor, CancellationToken.None);

        var thrown = await act.Should().ThrowAsync<PpdsException>();
        thrown.Which.ErrorCode.Should().Be(ErrorCodes.Validation.InvalidValue);
        thrown.Which.UserMessage.Should().Contain("Package name 'Contoso' is ambiguous: it matches 2 packages")
            .And.Contain($"{FirstId} (unique name contoso_A, version 1.0.0)")
            .And.Contain($"{SecondId} (unique name contoso_B, version 1.0.0)");
        sentFetchXml().Should().NotContain("top=");
    }

    [Fact]
    public async Task GetPackageAsync_UniqueNameMatchOutranksDisplayNameMatch_AsInTheCli()
    {
        var executor = ExecutorReturning(out _,
            PackageRecord(SecondId, "contoso_A", "contoso_other"), PackageRecord(FirstId, "Contoso", "contoso_A"));

        var result = await PluginsGetTool.GetPackageAsync("contoso_A", executor, CancellationToken.None);

        result.Package!.Id.Should().Be(FirstId);
    }

    [Theory]
    [InlineData("demo ", false, false)]
    [InlineData("demo ", true, false)]
    [InlineData("DEMO", false, true)]
    [InlineData("DEMO", true, true)]
    public async Task GetPackageAsync_SelectsTheSameExactMatchAcrossPages(string selector, bool paged, bool expectUnique)
    {
        var display = PackageRecord(FirstId, selector, "other");
        var unique = PackageRecord(SecondId, "Different", "demo");
        var executor = new Mock<IQueryExecutor>(MockBehavior.Strict);
        executor.Setup(e => e.ExecuteFetchXmlAsync(It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<string?>(), false, It.IsAny<CancellationToken>()))
            .ReturnsAsync((string xml, int? page, string? cookie, bool count, CancellationToken ct) =>
            {
                var conditions = System.Xml.Linq.XDocument.Parse(xml).Descendants("condition").ToArray();
                Assert.All(conditions, condition => Assert.Equal(selector, (string?)condition.Attribute("value")));
                // The server can include 'demo' for an equality filter on 'demo '.
                var uniqueOnly = conditions.Length == 1 && (string?)conditions[0].Attribute("attribute") == "uniquename";
                Assert.Equal(page == 2 ? "next" : null, cookie);
                var more = paged && !uniqueOnly && page is null;
                var records = uniqueOnly || page == 2 ? new[] { unique } : more ? [display] : [display, unique];
                return new PPDS.Dataverse.Query.QueryResult
                {
                    EntityLogicalName = "pluginpackage", Columns = [], Count = records.Length,
                    MoreRecords = more, PagingCookie = more ? "next" : null, Records = records
                };
            });

        var result = await PluginsGetTool.GetPackageAsync(selector, executor.Object, CancellationToken.None);

        result.Package!.Id.Should().Be(expectUnique ? SecondId : FirstId);
    }

    [Theory]
    [InlineData(true, "empty page 1")]
    [InlineData(false, "previous paging cookie on page 2")]
    public async Task GetPackageAsync_RefusesPagingWithoutProgress(bool emptyFirstPage, string reason)
    {
        var executor = new Mock<IQueryExecutor>(MockBehavior.Strict);
        var page = new PPDS.Dataverse.Query.QueryResult
        {
            EntityLogicalName = "pluginpackage", Columns = [], Count = emptyFirstPage ? 0 : 1,
            Records = emptyFirstPage ? [] : [PackageRecord(FirstId, "Demo", "a")],
            MoreRecords = true, PagingCookie = "next"
        };
        executor.Setup(e => e.ExecuteFetchXmlAsync(It.IsAny<string>(), null, null, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(page);
        if (!emptyFirstPage)
        {
            executor.Setup(e => e.ExecuteFetchXmlAsync(It.IsAny<string>(), 2, "next", false, It.IsAny<CancellationToken>()))
                .ReturnsAsync(page);
        }

        Func<Task> act = () => PluginsGetTool.GetPackageAsync("Demo", executor.Object, CancellationToken.None);
        var thrown = await act.Should().ThrowAsync<PpdsException>();
        thrown.Which.ErrorCode.Should().Be(ErrorCodes.Query.ExecutionFailed);
        thrown.Which.UserMessage.Should().Contain(reason);
    }

    [Fact]
    public async Task GetPackageAsync_DisplayMatchesOnDifferentPagesAreAmbiguous()
    {
        var executor = new Mock<IQueryExecutor>(MockBehavior.Strict);
        executor.Setup(e => e.ExecuteFetchXmlAsync(It.IsAny<string>(), null, null, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PPDS.Dataverse.Query.QueryResult
            {
                EntityLogicalName = "pluginpackage", Columns = [], Count = 1, MoreRecords = true,
                Records = [PackageRecord(FirstId, "Demo", "a")]
            });
        executor.Setup(e => e.ExecuteFetchXmlAsync(It.IsAny<string>(), 2, null, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PPDS.Dataverse.Query.QueryResult
            {
                EntityLogicalName = "pluginpackage", Columns = [], Count = 1,
                Records = [PackageRecord(SecondId, "DEMO", "b")]
            });

        Func<Task> act = () => PluginsGetTool.GetPackageAsync("demo", executor.Object, CancellationToken.None);
        var thrown = await act.Should().ThrowAsync<PpdsException>();
        thrown.Which.ErrorCode.Should().Be(ErrorCodes.Validation.InvalidValue);
        thrown.Which.UserMessage.Should().Contain(FirstId.ToString()).And.Contain(SecondId.ToString());
    }

    [Fact]
    public async Task GetPackageAsync_NameMatchingOneOrNoPackage_ReturnsItOrNotFound()
    {
        (await PluginsGetTool.GetPackageAsync("Contoso", ExecutorReturning(out _, PackageRecord(FirstId, "Contoso", "contoso_A")), CancellationToken.None))
            .Package!.Id.Should().Be(FirstId);
        (await PluginsGetTool.GetPackageAsync("Contoso", ExecutorReturning(out _), CancellationToken.None))
            .Found.Should().BeFalse();
        (await PluginsGetTool.GetPackageAsync("demo ", ExecutorReturning(out _, PackageRecord(SecondId, "Different", "demo")), CancellationToken.None))
            .Found.Should().BeFalse();
    }

    private static IReadOnlyDictionary<string, QueryValue> AssemblyRecord(Guid id, string version) =>
        new Dictionary<string, QueryValue>
        {
            ["pluginassemblyid"] = QueryValue.Simple(id),
            ["name"] = QueryValue.Simple("Contoso.Plugins"),
            ["version"] = QueryValue.Simple(version)
        };

    private static IReadOnlyDictionary<string, QueryValue> TypeRecord(Guid id, string assemblyVersion) =>
        new Dictionary<string, QueryValue>
        {
            ["plugintypeid"] = QueryValue.Simple(id),
            ["typename"] = QueryValue.Simple("Contoso.Plugins.AccountPlugin"),
            ["assemblyname"] = QueryValue.Simple("Contoso.Plugins"),
            ["assemblyversion"] = QueryValue.Simple(assemblyVersion)
        };

    private static IReadOnlyDictionary<string, QueryValue> PackageRecord(Guid id, string name, string uniqueName) =>
        new Dictionary<string, QueryValue>
        {
            ["pluginpackageid"] = QueryValue.Simple(id),
            ["name"] = QueryValue.Simple(name),
            ["uniquename"] = QueryValue.Simple(uniqueName),
            ["version"] = QueryValue.Simple("1.0.0")
        };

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
