using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Xrm.Sdk;
using Moq;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Services.Solutions;
using PPDS.Cli.Services.WebResources;
using PPDS.Cli.Tests.Services.Shared;
using PPDS.Cli.Tests.Services.WebResources;
using PPDS.Cli.Tui.Screens;
using PPDS.Dataverse.Client;
using PPDS.Dataverse.Pooling;
using Xunit;

namespace PPDS.Cli.Tests.Tui.Screens;

/// <summary>
/// #2084 for the TUI content viewer: <see cref="WebResourcesScreen.ViewerText"/> decides what the viewer shows for a
/// draft read, so a missing resource and a read without content are errors, never an empty viewer, and valid empty
/// text opens empty. The pipeline tests run the real <see cref="WebResourceService"/> over a fake pooled client and
/// pass its result to the helper, as the screen does.
/// </summary>
[Trait("Category", "TuiUnit")]
public sealed class WebResourcesScreenTests
{
    private static readonly Guid Id = Guid.Parse("22222222-2222-2222-2222-222222222222");

    private static readonly WebResourceInfo Resource =
        new(Id, "new_/app.js", null, 3, false, null, null, null, null);

    [Fact]
    public void ViewerText_MissingResource_IsNotFound_NotAnEmptyViewer()
    {
        var error = Assert.Throws<PpdsException>(() => WebResourcesScreen.ViewerText(Resource, null));

        Assert.Equal(ErrorCodes.WebResource.NotFound, error.ErrorCode);
        Assert.Contains("new_/app.js", error.UserMessage);
    }

    [Theory]
    [InlineData(3)]
    [InlineData(0)]
    [InlineData(5)]
    public void ViewerText_ResultWithoutContent_IsServiceUnavailable_NotAnEmptyViewer(int type)
    {
        var content = new WebResourceContent(Id, "new_/app.js", type, null, null);

        var error = Assert.Throws<PpdsException>(() => WebResourcesScreen.ViewerText(Resource, content));

        Assert.Equal(ErrorCodes.External.ServiceUnavailable, error.ErrorCode);
        Assert.Contains("without its content", error.UserMessage);
    }

    [Fact]
    public void ViewerText_ValidEmptyText_IsShownEmpty()
    {
        var content = new WebResourceContent(Id, "new_/app.js", 3, string.Empty, null);

        Assert.Equal(string.Empty, WebResourcesScreen.ViewerText(Resource, content));
    }

    [Fact]
    public void ViewerText_Text_IsShownAsIs()
    {
        var content = new WebResourceContent(Id, "new_/app.js", 3, "draft();", null);

        Assert.Equal("draft();", WebResourcesScreen.ViewerText(Resource, content));
    }

    // ---- The screen's draft read through the real service ----

    [Fact]
    public async Task Viewer_DraftReadOfADeletedResource_IsNotFound()
    {
        var client = new Mock<IPooledClient>(MockBehavior.Loose);
        client.Setup(c => c.ExecuteAsync(It.IsAny<OrganizationRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(WebResourceContentReadFailureTests.DoesNotExist());

        var content = await Service(client).GetContentAsync(Id, published: false);
        var error = Assert.Throws<PpdsException>(() => WebResourcesScreen.ViewerText(Resource, content));

        Assert.Equal(ErrorCodes.WebResource.NotFound, error.ErrorCode);
    }

    [Theory]
    [InlineData("text reply without content")]
    [InlineData("entity-less reply")]
    public async Task Viewer_DraftReadWithoutContent_IsServiceUnavailable_BeforeTheViewerOpens(string kind)
    {
        var client = new Mock<IPooledClient>(MockBehavior.Loose);
        client.Setup(c => c.ExecuteAsync(It.IsAny<OrganizationRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(kind == "entity-less reply"
                ? new Microsoft.Crm.Sdk.Messages.RetrieveUnpublishedResponse()
                : WebResourceContentReadFailureTests.DraftReply(WebResourceContentReadFailureTests.TextRow(null)));

        var error = await Assert.ThrowsAsync<PpdsException>(async () =>
            WebResourcesScreen.ViewerText(Resource, await Service(client).GetContentAsync(Id, published: false)));

        Assert.Equal(ErrorCodes.External.ServiceUnavailable, error.ErrorCode);
    }

    [Fact]
    public async Task Viewer_DraftReadOfEmptyText_IsShownEmpty()
    {
        var client = new Mock<IPooledClient>(MockBehavior.Loose);
        client.Setup(c => c.ExecuteAsync(It.IsAny<OrganizationRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(WebResourceContentReadFailureTests.DraftReply(WebResourceContentReadFailureTests.TextRow(string.Empty)));

        var content = await Service(client).GetContentAsync(Id, published: false);

        Assert.Equal(string.Empty, WebResourcesScreen.ViewerText(Resource, content));
    }

    private static WebResourceService Service(Mock<IPooledClient> client)
    {
        var pool = new Mock<IDataverseConnectionPool>(MockBehavior.Strict);
        pool.Setup(p => p.GetClientAsync(It.IsAny<DataverseClientOptions?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(client.Object);
        return new WebResourceService(pool.Object, new Mock<ISolutionService>().Object,
            new InactiveFakeShakedownGuard(), NullLogger<WebResourceService>.Instance);
    }
}
