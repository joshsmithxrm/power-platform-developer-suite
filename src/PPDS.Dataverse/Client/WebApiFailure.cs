using System;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.ServiceModel;
using System.Text.Json;
using Microsoft.Xrm.Sdk;

namespace PPDS.Dataverse.Client;

/// <summary>
/// Turns a failed Web API response into the exception the organization service throws for the same refusal, so throttle
/// detection, sign-in errors and fault codes are handled in one way whichever of the two was called.
/// </summary>
internal static class WebApiFailure
{
    /// <summary>
    /// A <see cref="FaultException{OrganizationServiceFault}"/> when the body carries a Dataverse error code, otherwise an
    /// <see cref="HttpRequestException"/> that names the status.
    /// </summary>
    internal static Exception ToException(HttpStatusCode? status, string? content, string? retryAfter, Exception? inner)
    {
        if (TryReadError(content, out var code, out var message))
        {
            var fault = new OrganizationServiceFault
            {
                ErrorCode = code, Message = message, Timestamp = DateTime.UtcNow, ErrorDetails = new ErrorDetailCollection()
            };
            // Dataverse sends whole seconds. ThrottleDetector uses its own fallback when this is absent.
            if (int.TryParse(retryAfter, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds))
                fault.ErrorDetails["Retry-After"] = TimeSpan.FromSeconds(seconds);
            return new FaultException<OrganizationServiceFault>(fault, new FaultReason(message));
        }

        var text = status is { } known
            ? $"The Dataverse Web API answered {(int)known} ({known})."
            : "The Dataverse Web API request failed.";
        return new HttpRequestException(text, inner, status);
    }

    private static bool TryReadError(string? content, out int code, out string message)
    {
        code = 0;
        message = "The Dataverse Web API refused the request.";
        if (string.IsNullOrWhiteSpace(content))
            return false;
        try
        {
            using var document = JsonDocument.Parse(content);
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("error", out var error) || error.ValueKind != JsonValueKind.Object
                || !error.TryGetProperty("code", out var codeText) || codeText.ValueKind != JsonValueKind.String)
                return false;

            var hex = codeText.GetString()!;
            if (!hex.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
                || !uint.TryParse(hex.AsSpan(2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var value))
                return false;

            code = unchecked((int)value);
            if (error.TryGetProperty("message", out var text) && text.ValueKind == JsonValueKind.String
                && !string.IsNullOrWhiteSpace(text.GetString()))
                message = text.GetString()!;
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
