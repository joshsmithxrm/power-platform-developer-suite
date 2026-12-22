using FluentAssertions;
using Moq;
using PPDS.Auth.Credentials;
using PPDS.Auth.Profiles;
using PPDS.Mcp.Infrastructure;
using PPDS.Mcp.Tools;
using Xunit;

namespace PPDS.Mcp.Tests.Tools;

/// <summary>
/// Unit tests for <see cref="PluginTracesDeleteTool"/>.
/// </summary>
[Trait("Category", "Unit")]
public sealed class PluginTracesDeleteToolTests
{
    #region Constructor Tests

    [Fact]
    public void Constructor_NullContext_ThrowsArgumentNullException()
    {
        // Act
        var act = () => new PluginTracesDeleteTool(null!);

        // Assert
        act.Should().Throw<ArgumentNullException>()
            .WithParameterName("context");
    }

    #endregion

    #region Parameter Validation Tests

    [Fact]
    public async Task ExecuteAsync_NoParameters_IsRefusedWithAStructuredError()
    {
        // Arrange
        var context = CreateContext();
        var tool = new PluginTracesDeleteTool(context);

        // Act
        Func<Task> act = () => tool.ExecuteAsync();

        // Assert: an McpException carrying the code and message, which the SDK passes to the client.
        var message = (await act.Should().ThrowAsync<ModelContextProtocol.McpException>()).Which.Message;
        message.Should().Contain("Validation.RequiredField").And.Contain("At least one parameter is required");
    }

    [Fact]
    public async Task ExecuteAsync_MultipleModesProvided_IsRefusedWithAStructuredError()
    {
        // Arrange
        var context = CreateContext();
        var tool = new PluginTracesDeleteTool(context);

        // Act
        Func<Task> act = () => tool.ExecuteAsync(
            ids: new[] { Guid.NewGuid().ToString() },
            olderThanDays: 7);

        // Assert
        var message = (await act.Should().ThrowAsync<ModelContextProtocol.McpException>()).Which.Message;
        message.Should().Contain("Validation.RequiredField").And.Contain("Only one deletion mode");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(36501)]
    [InlineData(int.MaxValue)]
    public async Task ExecuteAsync_OlderThanDaysOutOfRange_IsRefusedWithACode_BeforeTheScopeIsCreated(int days)
    {
        // Arrange
        var scopes = 0;
        var tool = new PluginTracesDeleteTool(new McpToolContext(
            new ProfileStore(), new Mock<ISecureCredentialStore>().Object, new McpSessionOptions { ReadOnly = false })
        {
            ServiceProviderFactory = (_, _, _, _) =>
            {
                scopes++;
                throw new InvalidOperationException("No service scope may be created.");
            }
        });

        // Act
        Func<Task> act = () => tool.ExecuteAsync(olderThanDays: days);

        // Assert
        // The tool's own check (PluginTraceAge.FromDays), not the service's after the scope is built.
        var message = (await act.Should().ThrowAsync<Exception>()).Which.Message;
        message.Should().Contain("Validation.InvalidValue");
        message.Should().Contain("from 1 to 36500");
        scopes.Should().Be(0);
    }

    #endregion

    private static McpToolContext CreateContext()
    {
        return new McpToolContext(
            new ProfileStore(),
            new Mock<ISecureCredentialStore>().Object,
            new McpSessionOptions { ReadOnly = false });
    }
}
