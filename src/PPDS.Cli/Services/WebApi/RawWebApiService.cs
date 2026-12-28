using System.Net.Http.Headers;
using System.Text;
using Microsoft.Extensions.Logging;
using PPDS.Auth.Credentials;
using PPDS.Auth;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Infrastructure.Progress;
using PPDS.Cli.Services.Environment;
using PPDS.Internal;

namespace PPDS.Cli.Services.WebApi;

public sealed class RawWebApiService : IRawWebApiService, IDisposable
{
    private readonly IEnvironmentConfirmationService _confirmation;
    private readonly IPowerPlatformTokenProvider _tokenProvider;
    private readonly HttpClient _httpClient;
    private readonly ILogger<RawWebApiService> _logger;

    public RawWebApiService(
        IEnvironmentConfirmationService confirmation,
        IPowerPlatformTokenProvider tokenProvider,
        HttpClient httpClient,
        ILogger<RawWebApiService> logger)
    {
        _confirmation = confirmation ?? throw new ArgumentNullException(nameof(confirmation));
        _tokenProvider = tokenProvider ?? throw new ArgumentNullException(nameof(tokenProvider));
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<RawWebApiResponse> SendAsync(
        RawWebApiRequest request,
        IProgressReporter? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (WebApiWriteGuard.IsMutating(request.Method))
            await _confirmation.EnsureConfirmedAsync("api.request", cancellationToken: cancellationToken).ConfigureAwait(false);

        var environmentUrl = EnvironmentAddress.Secure(request.EnvironmentUrl);
        var baseUrl = environmentUrl.TrimEnd('/');
        var path = request.Path.StartsWith('/') ? request.Path : "/" + request.Path;
        var url = baseUrl + path;

        PowerPlatformToken token;
        try
        {
            token = await _tokenProvider.GetTokenForResourceAsync(environmentUrl, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Without a connection nobody refused the sign-in.
            var code = ExceptionMapper.Map(ex).Code;
            throw new PpdsException(
                code.StartsWith("Connection.", StringComparison.Ordinal) ? code : ErrorCodes.Api.AuthFailed,
                $"Failed to acquire token for '{environmentUrl}': {ex.Message}",
                ex);
        }

        using var httpRequest = new HttpRequestMessage(request.Method, url);
        httpRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.AccessToken);

        // Merge defaults with user-supplied headers; user wins on conflict.
        var effectiveHeaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["OData-Version"] = "4.0",
            ["OData-MaxVersion"] = "4.0",
            ["Accept"] = "application/json"
        };
        if (request.Headers != null)
        {
            foreach (var (key, value) in request.Headers)
                effectiveHeaders[key] = value;
        }

        // Set body before applying content headers so Content-Type lands on HttpContent.
        if (!string.IsNullOrEmpty(request.Body))
        {
            var contentType = effectiveHeaders.TryGetValue("Content-Type", out var ct)
                ? ct
                : "application/json";
            httpRequest.Content = new StringContent(request.Body, Encoding.UTF8);
            httpRequest.Content.Headers.ContentType = new MediaTypeHeaderValue(contentType);
        }

        foreach (var (key, value) in effectiveHeaders)
        {
            if (key.Equals("Content-Type", StringComparison.OrdinalIgnoreCase))
                continue;
            // Try request headers first; fall back to content headers for content-specific ones
            // (e.g., Content-Encoding, Content-Language) that TryAddWithoutValidation rejects.
            if (!httpRequest.Headers.TryAddWithoutValidation(key, value))
                httpRequest.Content?.Headers.TryAddWithoutValidation(key, value);
        }

        progress?.ReportPhase("Sending request");
        _logger.LogDebug("Sending {Method} {Url}", request.Method, url);

        HttpResponseMessage response;
        string body;
        try
        {
            response = await _httpClient.SendAsync(httpRequest, cancellationToken).ConfigureAwait(false);
            body = response.Content != null
                ? await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false)
                : string.Empty;
        }
        catch (Exception ex) when (WebApiWriteGuard.IsMutating(request.Method) && WriteTransport.IsUnanswered(ex))
        {
            throw new PpdsException(
                ErrorCodes.Operation.WriteNotConfirmed,
                $"The {request.Method} request was sent and Dataverse did not answer, so whether it was carried out is unknown. " +
                "Look at the environment before you send it again.",
                ex);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new PpdsException(ErrorCodes.Connection.Timeout, $"Dataverse did not answer the {request.Method} request in time.", ex);
        }

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var header in response.Headers)
            headers[header.Key] = string.Join(", ", header.Value);
        if (response.Content != null)
        {
            foreach (var header in response.Content.Headers)
                headers[header.Key] = string.Join(", ", header.Value);
        }

        return new RawWebApiResponse
        {
            StatusCode = (int)response.StatusCode,
            ReasonPhrase = response.ReasonPhrase,
            Headers = headers,
            Body = body
        };
    }

    public void Dispose()
    {
        _httpClient.Dispose();
        _tokenProvider.Dispose();
    }
}
