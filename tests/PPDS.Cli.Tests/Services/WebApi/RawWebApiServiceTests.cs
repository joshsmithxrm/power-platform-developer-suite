using PPDS.Cli.Tests.TestHelpers;
using PPDS.Cli.Services.Environment;
using System.Net;
using System.Text;
using Microsoft.Extensions.Logging;
using Moq;
using Moq.Protected;
using PPDS.Auth.Credentials;
using PPDS.Auth.Profiles;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Services.WebApi;
using PPDS.Cli.Tests.Services.Shared;
using Xunit;

namespace PPDS.Cli.Tests.Services.WebApi;

public class RawWebApiServiceTests
{
    private const string EnvironmentUrl = "https://org.crm.dynamics.com";

    private readonly Mock<IPowerPlatformTokenProvider> _tokenProvider;
    private readonly Mock<ILogger<RawWebApiService>> _logger;

    public RawWebApiServiceTests()
    {
        _tokenProvider = new Mock<IPowerPlatformTokenProvider>();
        _tokenProvider
            .Setup(p => p.GetTokenForResourceAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PowerPlatformToken
            {
                AccessToken = "test-token",
                ExpiresOn = DateTimeOffset.UtcNow.AddHours(1),
                Resource = EnvironmentUrl
            });

        _logger = new Mock<ILogger<RawWebApiService>>();
    }

    private RawWebApiService CreateService(HttpClient httpClient, IEnvironmentConfirmationService? confirmation = null)
        => new(confirmation ?? TestEnvironmentConfirmation.Create(), _tokenProvider.Object, httpClient, _logger.Object);

    private static HttpClient CreateHttpClient(HttpStatusCode statusCode, string body, string contentType = "application/json")
    {
        var handler = new Mock<HttpMessageHandler>();
        handler.Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync(new HttpResponseMessage
            {
                StatusCode = statusCode,
                Content = new StringContent(body, Encoding.UTF8, contentType)
            });
        return new HttpClient(handler.Object);
    }

    private static HttpClient CreateCapturingHttpClient(
        HttpStatusCode statusCode,
        string body,
        out Func<HttpRequestMessage?> getLastRequest)
    {
        HttpRequestMessage? captured = null;
        var handler = new Mock<HttpMessageHandler>();
        handler.Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .Callback<HttpRequestMessage, CancellationToken>((req, _) => captured = req)
            .ReturnsAsync(new HttpResponseMessage
            {
                StatusCode = statusCode,
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            });
        getLastRequest = () => captured;
        return new HttpClient(handler.Object);
    }

    [Fact]
    public async Task DuringAShakedown_AWriteIsRefusedBeforeSigningIn_AndAReadStillWorks()
    {
        var service = new RawWebApiService(TestEnvironmentConfirmation.Create(shakedown: new ActiveFakeShakedownGuard()), _tokenProvider.Object,
            CreateHttpClient(HttpStatusCode.OK, "{}"), _logger.Object);
        RawWebApiRequest Request(HttpMethod method) => new()
        {
            EnvironmentUrl = EnvironmentUrl,
            Path = "/api/data/v9.2/accounts",
            Method = method
        };

        var refused = await Assert.ThrowsAsync<PpdsException>(() => service.SendAsync(Request(HttpMethod.Post)));

        Assert.Equal(ErrorCodes.Safety.ShakedownActive, refused.ErrorCode);
        _tokenProvider.Verify(p => p.GetTokenForResourceAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        Assert.True((await service.SendAsync(Request(HttpMethod.Get))).IsSuccess);
    }

    /// <summary>The token never goes to an http address, whoever calls the service.</summary>
    [Fact]
    public async Task AnHttpAddress_IsCalledOverHttps()
    {
        var service = CreateService(CreateCapturingHttpClient(HttpStatusCode.OK, "{}", out var getLastRequest));

        await service.SendAsync(new RawWebApiRequest
        {
            EnvironmentUrl = "http://org.crm.dynamics.com",
            Path = "/api/data/v9.2/accounts",
            Method = HttpMethod.Get
        });

        Assert.Equal("https://org.crm.dynamics.com/api/data/v9.2/accounts", getLastRequest()!.RequestUri!.ToString());
        _tokenProvider.Verify(p => p.GetTokenForResourceAsync(EnvironmentUrl, It.IsAny<CancellationToken>()), Times.Once);
    }

    // AC-01: GET valid path returns response body
    [Fact]
    public async Task Get_ValidPath_ReturnsBody()
    {
        var httpClient = CreateHttpClient(HttpStatusCode.OK, "{\"value\":[]}");
        var service = CreateService(httpClient);

        var result = await service.SendAsync(new RawWebApiRequest
        {
            EnvironmentUrl = EnvironmentUrl,
            Path = "/api/data/v9.2/accounts",
            Method = HttpMethod.Get
        });

        Assert.Equal(200, result.StatusCode);
        Assert.Contains("\"value\":[]", result.Body);
        Assert.True(result.IsSuccess);
    }

    // A confirmed POST to a production environment is sent
    [Fact]
    public async Task Post_Production_WithConfirm_Sends()
    {
        var httpClient = CreateHttpClient(HttpStatusCode.Created, "{}");
        var confirmation = TestEnvironmentConfirmation.Create(EnvironmentType.Production);
        await confirmation.EnsureConfirmedAsync("test", TestEnvironmentConfirmation.Url);
        var service = CreateService(httpClient, confirmation);

        var result = await service.SendAsync(new RawWebApiRequest
        {
            EnvironmentUrl = EnvironmentUrl,
            Path = "/api/data/v9.2/accounts",
            Method = HttpMethod.Post,
            Body = "{}"
        });

        Assert.Equal(201, result.StatusCode);
        Assert.True(result.IsSuccess);
    }

    [Theory]
    [InlineData(EnvironmentType.Production)]
    [InlineData(null)]
    public async Task Post_Production_NotConfirmed_IsRefusedBeforeSigningIn(EnvironmentType? type)
    {
        var httpClient = CreateHttpClient(HttpStatusCode.OK, "{}");
        var service = CreateService(httpClient, TestEnvironmentConfirmation.Create(type));

        var ex = await Assert.ThrowsAsync<PpdsException>(() => service.SendAsync(new RawWebApiRequest
        {
            EnvironmentUrl = EnvironmentUrl,
            Path = "/api/data/v9.2/accounts",
            Method = HttpMethod.Post,
            Body = "{}"
        }));

        Assert.Equal(EnvironmentConfirmationErrorCodes.Required, ex.ErrorCode);
        _tokenProvider.Verify(p => p.GetTokenForResourceAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // AC-04: Mutating request on development is allowed without a confirmation
    [Theory]
    [InlineData("POST")]
    [InlineData("PATCH")]
    [InlineData("DELETE")]
    public async Task Mutating_Development_Allowed(string methodName)
    {
        var httpClient = CreateHttpClient(HttpStatusCode.NoContent, string.Empty);
        var service = CreateService(httpClient);

        var result = await service.SendAsync(new RawWebApiRequest
        {
            EnvironmentUrl = EnvironmentUrl,
            Path = "/api/data/v9.2/accounts(00000000-0000-0000-0000-000000000001)",
            Method = new HttpMethod(methodName)
        });

        Assert.True(result.IsSuccess || result.StatusCode == 204);
    }

    // AC-06: Non-2xx returns IsSuccess=false
    [Fact]
    public async Task Non2xx_ReturnsErrorResponse()
    {
        var httpClient = CreateHttpClient(HttpStatusCode.NotFound, "{\"error\":{\"message\":\"Not Found\"}}");
        var service = CreateService(httpClient);

        var result = await service.SendAsync(new RawWebApiRequest
        {
            EnvironmentUrl = EnvironmentUrl,
            Path = "/api/data/v9.2/accounts(00000000-0000-0000-0000-000000000099)",
            Method = HttpMethod.Get
        });

        Assert.Equal(404, result.StatusCode);
        Assert.False(result.IsSuccess);
        Assert.Contains("Not Found", result.Body);
    }

    // AC-07: User-supplied headers override defaults
    [Fact]
    public async Task UserHeaders_OverrideDefaults()
    {
        var httpClient = CreateCapturingHttpClient(HttpStatusCode.OK, "{}", out var getRequest);
        var service = CreateService(httpClient);

        await service.SendAsync(new RawWebApiRequest
        {
            EnvironmentUrl = EnvironmentUrl,
            Path = "/api/data/v9.2/accounts",
            Method = HttpMethod.Get,
            Headers = new Dictionary<string, string>
            {
                ["Accept"] = "text/plain",
                ["X-Custom-Header"] = "custom-value"
            }
        });

        var request = getRequest();
        Assert.NotNull(request);
        Assert.Contains("text/plain", request!.Headers.GetValues("Accept"));
        Assert.Contains("custom-value", request.Headers.GetValues("X-Custom-Header"));
    }

    // AC-11: Token acquired for the correct environment URL
    [Fact]
    public async Task Token_AcquiredForEnvironmentUrl()
    {
        var httpClient = CreateHttpClient(HttpStatusCode.OK, "{}");
        var service = CreateService(httpClient);

        await service.SendAsync(new RawWebApiRequest
        {
            EnvironmentUrl = EnvironmentUrl,
            Path = "/api/data/v9.2/WhoAmI",
            Method = HttpMethod.Get
        });

        _tokenProvider.Verify(
            p => p.GetTokenForResourceAsync(EnvironmentUrl, It.IsAny<CancellationToken>()),
            Times.Once);
    }

    // AC-12: Default OData headers applied
    [Fact]
    public async Task DefaultHeaders_Applied()
    {
        var httpClient = CreateCapturingHttpClient(HttpStatusCode.OK, "{}", out var getRequest);
        var service = CreateService(httpClient);

        await service.SendAsync(new RawWebApiRequest
        {
            EnvironmentUrl = EnvironmentUrl,
            Path = "/api/data/v9.2/accounts",
            Method = HttpMethod.Get
        });

        var request = getRequest();
        Assert.NotNull(request);
        Assert.Contains("4.0", request!.Headers.GetValues("OData-Version"));
        Assert.Contains("4.0", request.Headers.GetValues("OData-MaxVersion"));
        Assert.Contains("application/json", request.Headers.GetValues("Accept"));
    }

    // Edge: environment URL trailing slash stripped
    [Fact]
    public async Task TrailingSlash_StrippedFromEnvironmentUrl()
    {
        var httpClient = CreateCapturingHttpClient(HttpStatusCode.OK, "{}", out var getRequest);
        var service = CreateService(httpClient);

        await service.SendAsync(new RawWebApiRequest
        {
            EnvironmentUrl = "https://org.crm.dynamics.com/",
            Path = "/api/data/v9.2/accounts",
            Method = HttpMethod.Get
        });

        var request = getRequest();
        Assert.NotNull(request);
        Assert.Equal("https://org.crm.dynamics.com/api/data/v9.2/accounts", request!.RequestUri?.ToString());
    }

    // Edge: path with query string preserved
    [Fact]
    public async Task PathWithQueryString_PreservedAsIs()
    {
        var httpClient = CreateCapturingHttpClient(HttpStatusCode.OK, "{}", out var getRequest);
        var service = CreateService(httpClient);

        await service.SendAsync(new RawWebApiRequest
        {
            EnvironmentUrl = EnvironmentUrl,
            Path = "/api/data/v9.2/accounts?$top=1",
            Method = HttpMethod.Get
        });

        var request = getRequest();
        Assert.NotNull(request);
        Assert.Equal("https://org.crm.dynamics.com/api/data/v9.2/accounts?$top=1", request!.RequestUri?.ToString());
    }

    // Edge: 204 empty body returns success with empty body
    [Fact]
    public async Task EmptyBody_204_ReturnsSuccessWithEmptyBody()
    {
        var handler = new Mock<HttpMessageHandler>();
        handler.Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync(new HttpResponseMessage
            {
                StatusCode = HttpStatusCode.NoContent,
                Content = new StringContent(string.Empty)
            });
        var service = CreateService(new HttpClient(handler.Object));

        var result = await service.SendAsync(new RawWebApiRequest
        {
            EnvironmentUrl = EnvironmentUrl,
            Path = "/api/data/v9.2/accounts(00000000-0000-0000-0000-000000000001)",
            Method = HttpMethod.Delete
        });

        Assert.Equal(204, result.StatusCode);
        Assert.True(result.IsSuccess);
        Assert.Equal(string.Empty, result.Body);
    }

    // AC-08 foundation: body from string is sent in request
    [Fact]
    public async Task Body_SentInRequest()
    {
        const string body = "{\"name\":\"test\"}";
        string? capturedBody = null;

        var handler = new Mock<HttpMessageHandler>();
        handler.Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .Returns<HttpRequestMessage, CancellationToken>(async (req, ct) =>
            {
                // Read body before the request is disposed.
                capturedBody = await req.Content!.ReadAsStringAsync(ct);
                return new HttpResponseMessage
                {
                    StatusCode = HttpStatusCode.Created,
                    Content = new StringContent("{}")
                };
            });

        var service = CreateService(new HttpClient(handler.Object));

        await service.SendAsync(new RawWebApiRequest
        {
            EnvironmentUrl = EnvironmentUrl,
            Path = "/api/data/v9.2/accounts",
            Method = HttpMethod.Post,
            Body = body
        });

        Assert.Equal(body, capturedBody);
    }

    public static TheoryData<string, Exception, string> RequestsWithoutAnAnswer => new()
    {
        { "POST", new TaskCanceledException("timeout", new TimeoutException()), ErrorCodes.Operation.WriteNotConfirmed },
        { "DELETE", new HttpRequestException(HttpRequestError.ResponseEnded), ErrorCodes.Operation.WriteNotConfirmed },
        { "PATCH", new HttpRequestException("reset", new IOException("reset")), ErrorCodes.Operation.WriteNotConfirmed },
        // These never left the computer, or change nothing.
        { "POST", new HttpRequestException(HttpRequestError.ConnectionError, "timed out", new System.Net.Sockets.SocketException(10060)), ErrorCodes.Connection.Failed },
        { "POST", new HttpRequestException(HttpRequestError.NameResolutionError), ErrorCodes.Connection.Failed },
        { "GET", new HttpRequestException(HttpRequestError.ResponseEnded), ErrorCodes.Connection.Failed },
        { "GET", new TaskCanceledException("timeout", new TimeoutException()), ErrorCodes.Connection.Timeout },
    };

    [Theory]
    [MemberData(nameof(RequestsWithoutAnAnswer))]
    public async Task WithoutAnAnswer_AWriteThatWasSentIsNotConfirmed(string method, Exception failure, string expectedCode)
    {
        var handler = new Mock<HttpMessageHandler>();
        handler.Protected()
            .Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
            .ThrowsAsync(failure);
        var service = CreateService(new HttpClient(handler.Object));

        var ex = await Assert.ThrowsAnyAsync<Exception>(() => service.SendAsync(new RawWebApiRequest
        {
            EnvironmentUrl = EnvironmentUrl, Path = "/api/data/v9.2/accounts", Method = new HttpMethod(method)
        }));

        Assert.Equal(expectedCode, ExceptionMapper.Map(ex).Code);
        Assert.Equal(expectedCode == ErrorCodes.Operation.WriteNotConfirmed ? 12 : 4, ExceptionMapper.ToExitCode(ex));
    }

    public static TheoryData<Exception, string> TokenFailures => new()
    {
        { new HttpRequestException(HttpRequestError.NameResolutionError), ErrorCodes.Connection.Failed },
        // As PowerPlatformTokenProvider passes it on.
        { new AuthenticationException("Failed to acquire token", new Azure.Identity.AuthenticationFailedException("failed",
            new HttpRequestException(HttpRequestError.ConnectionError, "refused", new System.Net.Sockets.SocketException(10061)))), ErrorCodes.Connection.Failed },
        { new AuthenticationException("Failed to acquire token", new Azure.Identity.AuthenticationFailedException("failed",
            new Microsoft.Identity.Client.MsalServiceException("invalid_client", "expired", 401))), ErrorCodes.Api.AuthFailed },
        { new AuthenticationException("No password found", ErrorCodes.Auth.InvalidCredentials), ErrorCodes.Api.AuthFailed },
    };

    [Theory]
    [MemberData(nameof(TokenFailures))]
    public async Task ATokenRequestWithoutAConnection_IsNotARefusedSignIn(Exception failure, string expectedCode)
    {
        _tokenProvider
            .Setup(p => p.GetTokenForResourceAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(failure);
        var service = CreateService(CreateHttpClient(HttpStatusCode.OK, "{}"));

        var ex = await Assert.ThrowsAsync<PpdsException>(() => service.SendAsync(new RawWebApiRequest
        {
            EnvironmentUrl = EnvironmentUrl, Path = "/api/data/v9.2/accounts", Method = HttpMethod.Get
        }));

        Assert.Equal(expectedCode, ex.ErrorCode);
    }
}
