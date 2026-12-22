using System.Net;
using System.ServiceModel;
using Microsoft.Xrm.Sdk;
using Moq;
using PPDS.Dataverse.Client;
using PPDS.Dataverse.Pooling;
using PPDS.Dataverse.Resilience;
using Xunit;

namespace PPDS.Dataverse.Tests.Client;

/// <summary>
/// #2272: a request the Web API refuses is reported with the exception the organization service throws for the same
/// refusal, so throttling, sign-in errors and fault codes are handled alike.
/// </summary>
[Trait("Category", "Unit")]
public sealed class WebApiFailureTests
{
    private const string Throttled = """{"error":{"code":"0x80072322","message":"Number of requests exceeded the limit."}}""";

    [Fact]
    public void DataverseError_BecomesTheFaultWithItsCodeAndMessage()
    {
        var ex = WebApiFailure.ToException(HttpStatusCode.NotFound, """{"error":{"code":"0x80060888","message":"No such column."}}""", null, null);

        var fault = Assert.IsType<FaultException<OrganizationServiceFault>>(ex);
        Assert.Equal(unchecked((int)0x80060888), fault.Detail.ErrorCode);
        Assert.Equal("No such column.", fault.Detail.Message);
        Assert.Equal("No such column.", fault.Message);
        Assert.False(fault.Detail.ErrorDetails.ContainsKey("Retry-After"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("<html>Bad gateway</html>")]
    [InlineData("[]")]
    [InlineData("""{"error":"text"}""")]
    [InlineData("""{"error":{"code":"","message":"m"}}""")]
    [InlineData("""{"error":{"code":"0xZZ","message":"m"}}""")]
    [InlineData("""{"error":{"code":5,"message":"m"}}""")]
    public void AnswerWithoutADataverseCode_BecomesAnHttpErrorThatNamesTheStatus(string? body)
    {
        var inner = new InvalidOperationException("cause");

        var ex = Assert.IsType<HttpRequestException>(WebApiFailure.ToException(HttpStatusCode.BadGateway, body, null, inner));

        Assert.Equal(HttpStatusCode.BadGateway, ex.StatusCode);
        Assert.Contains("502", ex.Message);
        Assert.Same(inner, ex.InnerException);
    }

    [Fact]
    public async Task ThrottledRequest_IsRecordedForTheConnectionWithItsRetryTime()
    {
        var recorded = new List<(string Name, TimeSpan RetryAfter)>();
        await using var client = Pooled(WebApiFailure.ToException(HttpStatusCode.TooManyRequests, Throttled, "17", null),
            (name, retryAfter) => recorded.Add((name, retryAfter)));

        await Assert.ThrowsAsync<FaultException<OrganizationServiceFault>>(
            () => client.SendWebApiAsync(HttpMethod.Get, "x", null, null, CancellationToken.None));

        Assert.Equal(("primary", TimeSpan.FromSeconds(17)), Assert.Single(recorded));
    }

    [Fact]
    public async Task RejectedSignIn_IsReportedAsOne()
    {
        await using var client = Pooled(WebApiFailure.ToException(HttpStatusCode.Unauthorized, "", null, null));

        var ex = await Assert.ThrowsAsync<DataverseAuthenticationException>(
            () => client.SendWebApiAsync(HttpMethod.Get, "x", null, null, CancellationToken.None));

        Assert.True(ex.RequiresReauthentication);
    }

    [Fact]
    public async Task PooledClient_PassesTheRequestOnUnchanged()
    {
        var headers = new Dictionary<string, string> { ["MSCRM.MergeLabels"] = "true" };
        var inner = new Mock<IDataverseClient>();
        inner.Setup(c => c.SendWebApiAsync(HttpMethod.Put, "path", "{}", headers, CancellationToken.None)).ReturnsAsync("answer");
        await using var client = new PooledClient(inner.Object, "primary", _ => { });

        Assert.Equal("answer", await client.SendWebApiAsync(HttpMethod.Put, "path", "{}", headers, CancellationToken.None));
    }

    private static PooledClient Pooled(Exception failure, Action<string, TimeSpan>? onThrottle = null)
    {
        var inner = new Mock<IDataverseClient>();
        inner.Setup(c => c.SendWebApiAsync(It.IsAny<HttpMethod>(), It.IsAny<string>(), It.IsAny<string?>(),
            It.IsAny<IReadOnlyDictionary<string, string>?>(), It.IsAny<CancellationToken>())).ThrowsAsync(failure);
        return new PooledClient(inner.Object, "primary", _ => { }, onThrottle);
    }
}
