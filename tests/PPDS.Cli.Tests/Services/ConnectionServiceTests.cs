using System.Net;
using System.Text;
using Microsoft.Extensions.Logging;
using Moq;
using Moq.Protected;
using PPDS.Auth.Cloud;
using PPDS.Auth.Credentials;
using PPDS.Cli.Services;
using Xunit;

namespace PPDS.Cli.Tests.Services;

public class ConnectionServiceTests
{
    private readonly Mock<IPowerPlatformTokenProvider> _mockTokenProvider;
    private readonly Mock<ILogger<ConnectionService>> _mockLogger;
    private readonly string _environmentId;
    private readonly CloudEnvironment _cloud;

    public ConnectionServiceTests()
    {
        _mockTokenProvider = new Mock<IPowerPlatformTokenProvider>();
        _mockLogger = new Mock<ILogger<ConnectionService>>();
        _environmentId = "test-environment-id";
        _cloud = CloudEnvironment.Public;
    }

    /// <summary>
    /// Creates an <see cref="HttpClient"/> backed by a mock handler that returns the given response.
    /// </summary>
    private static HttpClient CreateMockHttpClient(HttpStatusCode statusCode, string jsonContent)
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
                Content = new StringContent(jsonContent, Encoding.UTF8, "application/json")
            });

        return new HttpClient(handler.Object);
    }

    #region Constructor Tests

    [Fact]
    public void Constructor_WithValidParameters_CreatesInstance()
    {
        var service = new ConnectionService(
            _mockTokenProvider.Object,
            _cloud,
            _environmentId,
            _mockLogger.Object);

        Assert.NotNull(service);
    }

    [Fact]
    public void Constructor_WithNullTokenProvider_ThrowsArgumentNullException()
    {
        Assert.Throws<ArgumentNullException>(() => new ConnectionService(
            null!,
            _cloud,
            _environmentId,
            _mockLogger.Object));
    }

    [Fact]
    public void Constructor_WithNullEnvironmentId_ThrowsArgumentNullException()
    {
        Assert.Throws<ArgumentNullException>(() => new ConnectionService(
            _mockTokenProvider.Object,
            _cloud,
            null!,
            _mockLogger.Object));
    }

    [Fact]
    public void Constructor_WithNullLogger_ThrowsArgumentNullException()
    {
        Assert.Throws<ArgumentNullException>(() => new ConnectionService(
            _mockTokenProvider.Object,
            _cloud,
            _environmentId,
            null!));
    }

    #endregion

    #region ListAsync Tests

    [Fact]
    public async Task ListAsync_CallsGetFlowApiTokenAsync()
    {
        // Arrange
        _mockTokenProvider
            .Setup(x => x.GetFlowApiTokenAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PowerPlatformToken
            {
                AccessToken = "test-token",
                ExpiresOn = DateTimeOffset.UtcNow.AddHours(1),
                Resource = "https://service.powerapps.com"
            });

        var httpClient = CreateMockHttpClient(HttpStatusCode.OK, """{"value":[]}""");

        var service = new ConnectionService(
            _mockTokenProvider.Object,
            _cloud,
            _environmentId,
            _mockLogger.Object,
            httpClient);

        // Act
        var result = await service.ListAsync();

        // Assert
        Assert.NotNull(result);
        Assert.Empty(result);
        _mockTokenProvider.Verify(x => x.GetFlowApiTokenAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ListAsync_WithConnectorFilter_FiltersByApiSuffix()
    {
        // The Power Apps Admin API returns connections with apiId in the
        // environment-scoped form (.../scopes/admin/environments/{env}/apis/<name>),
        // but the panel passes the simple form (/providers/Microsoft.PowerApps/apis/<name>).
        // The server-side $filter cannot match either form against the other,
        // so we filter client-side on the /apis/<name> suffix.
        _mockTokenProvider
            .Setup(x => x.GetFlowApiTokenAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PowerPlatformToken
            {
                AccessToken = "test-token",
                ExpiresOn = DateTimeOffset.UtcNow.AddHours(1),
                Resource = "https://service.powerapps.com"
            });

        // Two connections — different connectors. Server may return both even
        // when filter is set (observed in practice). Client must narrow.
        var json = """
        {
          "value": [
            {
              "name": "conn-1",
              "properties": {
                "displayName": "Dataverse Connection",
                "apiId": "/providers/Microsoft.PowerApps/scopes/admin/environments/env-1/apis/shared_commondataserviceforapps",
                "statuses": [{"status": "Connected"}],
                "createdBy": {"displayName": "Test User"}
              }
            },
            {
              "name": "conn-2",
              "properties": {
                "displayName": "Conversion Connection",
                "apiId": "/providers/Microsoft.PowerApps/scopes/admin/environments/env-1/apis/shared_conversionservice",
                "statuses": [{"status": "Connected"}],
                "createdBy": {"displayName": "Test User"}
              }
            }
          ]
        }
        """;

        var httpClient = CreateMockHttpClient(HttpStatusCode.OK, json);

        var service = new ConnectionService(
            _mockTokenProvider.Object,
            _cloud,
            _environmentId,
            _mockLogger.Object,
            httpClient);

        // Caller passes simple form, as stored on the connection reference.
        var result = await service.ListAsync(
            "/providers/Microsoft.PowerApps/apis/shared_conversionservice");

        Assert.Single(result);
        Assert.Equal("conn-2", result[0].ConnectionId);
        Assert.EndsWith(
            "/apis/shared_conversionservice",
            result[0].ConnectorId,
            StringComparison.OrdinalIgnoreCase);
    }

    #endregion

    #region GetAsync Tests

    [Fact]
    public async Task GetAsync_CallsGetFlowApiTokenAsync()
    {
        // Arrange
        _mockTokenProvider
            .Setup(x => x.GetFlowApiTokenAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PowerPlatformToken
            {
                AccessToken = "test-token",
                ExpiresOn = DateTimeOffset.UtcNow.AddHours(1),
                Resource = "https://service.powerapps.com"
            });

        var httpClient = CreateMockHttpClient(HttpStatusCode.NotFound, "");

        var service = new ConnectionService(
            _mockTokenProvider.Object,
            _cloud,
            _environmentId,
            _mockLogger.Object,
            httpClient);

        // Act
        var result = await service.GetAsync("test-connection-id");

        // Assert — 404 returns null, no exception thrown
        Assert.Null(result);
        _mockTokenProvider.Verify(x => x.GetFlowApiTokenAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.Unauthorized)]
    public async Task ListAsync_Denied_EndsWithTheAuthExitCode(HttpStatusCode status)
    {
        _mockTokenProvider
            .Setup(x => x.GetFlowApiTokenAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PowerPlatformToken
            {
                AccessToken = "test-token",
                ExpiresOn = DateTimeOffset.UtcNow.AddHours(1),
                Resource = "https://service.powerapps.com"
            });
        var service = new ConnectionService(
            _mockTokenProvider.Object, _cloud, _environmentId, _mockLogger.Object, CreateMockHttpClient(status, "{}"));

        var ex = await Assert.ThrowsAnyAsync<Exception>(() => service.ListAsync());

        // What 'connections list' does with it (#2515).
        var (error, exit) = PPDS.Cli.Infrastructure.Errors.ExceptionMapper.MapWithExitCode(ex);
        Assert.Equal(PPDS.Cli.Infrastructure.Errors.ErrorCodes.Auth.InsufficientPermissions, error.Code);
        Assert.Equal(PPDS.Cli.Infrastructure.Errors.ExitCodes.AuthError, exit);
        Assert.Contains("Service principals have limited access", error.Message);
    }

    // Guard (#1827): GetAsync keeps the code and message it has always given a denied caller, so CLI output is unchanged.
    [Theory]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.Unauthorized)]
    public async Task GetAsync_Denied_KeepsServiceUnavailable(HttpStatusCode status)
    {
        _mockTokenProvider
            .Setup(x => x.GetFlowApiTokenAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PowerPlatformToken
            {
                AccessToken = "test-token",
                ExpiresOn = DateTimeOffset.UtcNow.AddHours(1),
                Resource = "https://service.powerapps.com"
            });
        var service = new ConnectionService(
            _mockTokenProvider.Object, _cloud, _environmentId, _mockLogger.Object, CreateMockHttpClient(status, "{}"));

        var ex = await Assert.ThrowsAnyAsync<PPDS.Cli.Infrastructure.Errors.PpdsException>(() => service.GetAsync("id"));

        Assert.Equal(PPDS.Cli.Infrastructure.Errors.ErrorCodes.External.ServiceUnavailable, ex.ErrorCode);
        Assert.Equal($"Power Apps Admin API error: {status}", ex.UserMessage);
        Assert.IsNotType<PPDS.Cli.Infrastructure.Errors.PpdsAuthException>(ex);
    }

    #endregion

    #region Cloud Environment Tests

    [Theory]
    [InlineData(CloudEnvironment.Public)]
    [InlineData(CloudEnvironment.UsGov)]
    [InlineData(CloudEnvironment.UsGovHigh)]
    [InlineData(CloudEnvironment.UsGovDod)]
    [InlineData(CloudEnvironment.China)]
    public void Constructor_AcceptsAllCloudEnvironments(CloudEnvironment cloud)
    {
        var service = new ConnectionService(
            _mockTokenProvider.Object,
            cloud,
            _environmentId,
            _mockLogger.Object);

        Assert.NotNull(service);
    }

    #endregion
}
