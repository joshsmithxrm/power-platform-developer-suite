using FluentAssertions;
using PPDS.Mcp.Tools;
using Xunit;

namespace PPDS.Mcp.Tests.Tools;

/// <summary>
/// Unit tests for <see cref="ServiceEndpointsListTool"/>.
/// </summary>
[Trait("Category", "Unit")]
public sealed class ServiceEndpointsListToolTests
{
    #region Constructor Tests

    [Fact]
    public void Constructor_NullContext_ThrowsArgumentNullException()
    {
        // Act
        var act = () => new ServiceEndpointsListTool(null!);

        // Assert
        act.Should().Throw<ArgumentNullException>()
            .WithParameterName("context");
    }

    #endregion

    // GH #2270: Dataverse registers queues as 6; older endpoints can still hold 2.
    [Theory]
    [InlineData(2, "Queue")]
    [InlineData(6, "Queue")]
    [InlineData(5, "Topic")]
    public void MapContract_ShowsBothQueueContractsAsQueue(int stored, string shown)
        => ServiceEndpointsListTool.MapContract(stored).Should().Be(shown);
}
