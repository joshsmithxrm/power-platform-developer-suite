using FluentAssertions;
using ModelContextProtocol;
using Moq;
using PPDS.Auth.Credentials;
using PPDS.Auth.Profiles;
using PPDS.Mcp.Infrastructure;
using PPDS.Mcp.Tools;
using Xunit;

namespace PPDS.Mcp.Tests.Tools;

/// <summary>
/// Unit tests for <see cref="PluginTracesGetTool"/>.
/// </summary>
[Trait("Category", "Unit")]
public sealed class PluginTracesGetToolTests
{
    #region Constructor Tests

    [Fact]
    public void Constructor_NullContext_ThrowsArgumentNullException()
    {
        // Act
        var act = () => new PluginTracesGetTool(null!);

        // Assert
        act.Should().Throw<ArgumentNullException>()
            .WithParameterName("context");
    }

    #endregion

    #region Parameter Validation Tests

    [Fact]
    public async Task ExecuteAsync_NullTraceId_IsRefusedWithAReason()
    {
        // Arrange
        var context = CreateContext();
        var tool = new PluginTracesGetTool(context);

        // Act
        Func<Task> act = () => tool.ExecuteAsync(null!);

        // Assert
        await act.Should().ThrowAsync<McpException>()
            .WithMessage("*Invalid*traceId*");
    }

    [Fact]
    public async Task ExecuteAsync_EmptyTraceId_IsRefusedWithAReason()
    {
        // Arrange
        var context = CreateContext();
        var tool = new PluginTracesGetTool(context);

        // Act
        Func<Task> act = () => tool.ExecuteAsync("");

        // Assert
        await act.Should().ThrowAsync<McpException>()
            .WithMessage("*traceId*36 characters*");
    }

    [Fact]
    public async Task ExecuteAsync_WhitespaceTraceId_IsRefusedWithAReason()
    {
        // Arrange
        var context = CreateContext();
        var tool = new PluginTracesGetTool(context);

        // Act
        Func<Task> act = () => tool.ExecuteAsync("   ");

        // Assert
        await act.Should().ThrowAsync<McpException>()
            .WithMessage("*traceId*36 characters*");
    }

    [Fact]
    public async Task ExecuteAsync_InvalidGuidTraceId_IsRefusedWithAReason()
    {
        // Arrange
        var context = CreateContext();
        var tool = new PluginTracesGetTool(context);

        // Act
        Func<Task> act = () => tool.ExecuteAsync("not-a-guid");

        // Assert
        await act.Should().ThrowAsync<McpException>()
            .WithMessage("*traceId*36 characters*");
    }

    #endregion

    private static McpToolContext CreateContext()
    {
        return new McpToolContext(
            new ProfileStore(),
            new Mock<ISecureCredentialStore>().Object,
            new McpSessionOptions());
    }
}
