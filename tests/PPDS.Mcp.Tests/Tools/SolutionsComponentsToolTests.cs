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
/// Unit tests for <see cref="SolutionsComponentsTool"/>.
/// </summary>
[Trait("Category", "Unit")]
public sealed class SolutionsComponentsToolTests
{
    #region Constructor Tests

    [Fact]
    public void Constructor_NullContext_ThrowsArgumentNullException()
    {
        // Act
        var act = () => new SolutionsComponentsTool(null!);

        // Assert
        act.Should().Throw<ArgumentNullException>()
            .WithParameterName("context");
    }

    #endregion

    #region Parameter Validation Tests

    [Fact]
    public async Task ExecuteAsync_NullSolutionId_IsRefusedWithAReason()
    {
        // Arrange
        var context = new McpToolContext(
            new ProfileStore(),
            new Mock<ISecureCredentialStore>().Object,
            new McpSessionOptions());
        var tool = new SolutionsComponentsTool(context);

        // Act
        Func<Task> act = () => tool.ExecuteAsync(null!);

        // Assert
        await act.Should().ThrowAsync<McpException>();
    }

    [Fact]
    public async Task ExecuteAsync_InvalidGuidSolutionId_IsRefusedWithAReason()
    {
        // Arrange
        var context = new McpToolContext(
            new ProfileStore(),
            new Mock<ISecureCredentialStore>().Object,
            new McpSessionOptions());
        var tool = new SolutionsComponentsTool(context);

        // Act
        Func<Task> act = () => tool.ExecuteAsync("not-a-guid");

        // Assert
        await act.Should().ThrowAsync<McpException>()
            .WithMessage("*Validation.InvalidValue*36 characters*");
    }

    #endregion
}
