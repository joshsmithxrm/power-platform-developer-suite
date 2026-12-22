using System;
using Azure.Core;
using Azure.Identity;
using Microsoft.Identity.Client;

namespace PPDS.Auth.Credentials;

/// <summary>Says why a sign-in through Azure.Identity failed.</summary>
internal static class SignInFailure
{
    private const string BeforeServerMessage = "Original exception: ";

    /// <summary>
    /// The failure's own message, with Microsoft's reason. Azure.Identity can end its message at "authentication failed:"
    /// and keep the reason, such as an expired client secret, only in the MSAL exception inside it.
    /// </summary>
    public static string Describe(Exception failure, TokenCredential? credential = null)
    {
        var message = failure.Message.Trim();
        for (var cause = failure.InnerException; cause != null; cause = cause.InnerException)
        {
            if (cause is not MsalException)
                continue;

            var start = cause.Message.IndexOf(BeforeServerMessage, StringComparison.Ordinal);
            var reason = (start < 0 ? cause.Message : cause.Message[(start + BeforeServerMessage.Length)..]).Trim();
            if (!message.Contains(reason, StringComparison.Ordinal))
                message = $"{message} {reason}";
            break;
        }

        // The library does not say that Azure DevOps refused the pipeline's own token.
        if (credential is AzurePipelinesCredential)
            message = $"{message} Check that SYSTEM_ACCESSTOKEN is set to $(System.AccessToken), and that the pipeline may use the service connection.";

        return SensitiveValueRedactor.Redact(message);
    }
}
