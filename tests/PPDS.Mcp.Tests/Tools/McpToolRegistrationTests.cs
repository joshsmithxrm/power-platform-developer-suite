using FluentAssertions;
using ModelContextProtocol.Server;
using PPDS.Mcp.Infrastructure;
using Xunit;

namespace PPDS.Mcp.Tests.Tools;

/// <summary>What the server offers: 15 tools that read, and nothing else.</summary>
[Trait("Category", "Unit")]
public sealed class McpToolRegistrationTests
{
    /// <summary>
    /// A new tool belongs in this list only when it reads: it may change this session's own target
    /// (<c>ppds_env_select</c>), never Dataverse. A tool can be added in any minor release, but removed only in a major one.
    /// </summary>
    private static readonly string[] Tools =
    [
        "ppds_auth_who", "ppds_data_schema", "ppds_env_list", "ppds_env_select", "ppds_metadata_entities", "ppds_metadata_entity",
        "ppds_plugin_traces_get", "ppds_plugin_traces_list", "ppds_plugin_traces_timeline", "ppds_plugins_get", "ppds_plugins_list",
        "ppds_query_fetch", "ppds_query_sql", "ppds_solutions_components", "ppds_solutions_list",
    ];

    [Fact]
    public void TheServer_HasExactlyTheReadingTools()
    {
        var types = typeof(McpToolBase).Assembly.GetTypes();

        types.SelectMany(t => t.GetMethods())
            .SelectMany(m => m.GetCustomAttributes(typeof(McpServerToolAttribute), false))
            .Cast<McpServerToolAttribute>()
            .Select(a => a.Name)
            .Should().BeEquivalentTo(Tools);
        // No resources or prompts are served, so no route other than these tools exists.
        types.Should().NotContain(t => t.GetCustomAttributes(false)
            .Any(a => a.GetType().Name == "McpServerResourceTypeAttribute" || a.GetType().Name == "McpServerPromptTypeAttribute"));
    }

    [Fact]
    public void ARemovedTool_IsNotOffered_AndIsListedOnce()
    {
        RemovedTools.All.Select(t => t.Name).Should().HaveCount(26).And.OnlyHaveUniqueItems().And.BeInAscendingOrder(StringComparer.Ordinal)
            .And.NotIntersectWith(Tools);
    }

    [Fact]
    public void TheUpgradeGuide_HasTheSameTable()
    {
        const string start = "<!-- removed-tools:start -->", end = "<!-- removed-tools:end -->";
        var text = File.ReadAllText(Path.Combine(RepositoryRoot(), "website", "docs", "guides", "upgrade-to-2.0.md")).ReplaceLineEndings("\n");

        text.Should().Contain(start).And.Contain(end);
        text[(text.IndexOf(start, StringComparison.Ordinal) + start.Length)..text.IndexOf(end, StringComparison.Ordinal)].Trim()
            .Should().Be(RemovedTools.ToMarkdown());
    }

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "PPDS.sln"))) directory = directory.Parent;
        return directory?.FullName ?? throw new InvalidOperationException("PPDS.sln was not found above the test output.");
    }
}
