using System.ServiceModel;
using Microsoft.Xrm.Sdk;
using PPDS.Auth.Credentials;
using PPDS.Dataverse.Configuration;
using PPDS.Dataverse.Metadata;
using PPDS.Dataverse.Metadata.Authoring;
using PPDS.Dataverse.Query.Execution;
using PPDS.Dataverse.Resilience;
using PPDS.Dataverse.Security;
using PPDS.Migration.Import;

// DataverseAuthenticationException is in PPDS.Dataverse.Resilience

namespace PPDS.Cli.Infrastructure.Errors;

/// <summary>
/// Maps exceptions to StructuredError instances with appropriate codes.
/// </summary>
/// <remarks>
/// This class centralizes exception-to-error mapping to ensure consistent
/// error codes and messages across all CLI commands.
/// </remarks>
public static class ExceptionMapper
{
    /// <summary>
    /// The <see cref="PpdsException.Context"/> entry that lists the records a name matched, with their ids, when a
    /// name does not name one record (<see cref="ErrorCodes.Validation.NameMatchesMultipleRecords"/>). The ids stay
    /// out of <see cref="PpdsException.UserMessage"/>; <see cref="Map"/> adds this entry to the error's details.
    /// </summary>
    public const string MatchesContextKey = "matches";

    /// <summary>
    /// Maps an exception to a StructuredError.
    /// </summary>
    /// <param name="ex">The exception to map.</param>
    /// <param name="context">Optional context about what was happening.</param>
    /// <param name="debug">Whether to include full exception details (stack trace).</param>
    /// <returns>A StructuredError representing the exception.</returns>
    public static StructuredError Map(Exception ex, string? context = null, bool debug = false)
    {
        ex = FindSignInRefusal(ex) ?? ex;
        var (code, target) = MapExceptionToCode(ex);
        var details = BuildDetails(context, ex, debug);
        if (ex is PpdsException { Context: { } exceptionContext } &&
            exceptionContext.TryGetValue(MatchesContextKey, out var matches) && matches is not null)
        {
            details = details is null ? $"Matches: {matches}" : $"{details}\nMatches: {matches}";
        }

        var message = ex switch
        {
            PpdsException ppdsEx => ppdsEx.UserMessage,
            FaultException<OrganizationServiceFault> fault => DataverseRefusal.UnknownTable(fault) ?? ex.Message,
            _ => ex.Message
        };
        if (code == ErrorCodes.Operation.WriteNotConfirmed && (ex as PpdsException)?.ErrorCode != code)
            message = $"{message.TrimEnd()} {WriteNotConfirmedMessage}";
        return StructuredError.Create(code, message, details, target, debug);
    }

    /// <summary>Whether somebody stopped the command. A request that got no answer in time can end in the same exception.</summary>
    /// <param name="ex">The exception that ended the work.</param>
    /// <param name="cancellationToken">The token of the command.</param>
    internal static bool WasCancelled(OperationCanceledException ex, CancellationToken cancellationToken)
        => cancellationToken.IsCancellationRequested || Map(ex).Code == ErrorCodes.Operation.Cancelled;

    /// <summary>
    /// The code of a read that failed: a connection or sign-in that failed keeps its own, so that the exit code says it.
    /// Anything else gets <paramref name="otherwise"/>.
    /// </summary>
    internal static string CodeOfFailedRead(Exception ex, string otherwise = ErrorCodes.Query.ExecutionFailed)
    {
        var code = Map(ex).Code;
        return ErrorExitCodes.Of(code) is ExitCodes.ConnectionError or ExitCodes.AuthError ? code : otherwise;
    }

    /// <summary>
    /// Maps an exception to the exit code of its error code (<see cref="ErrorExitCodes"/>), so that the exit code and
    /// the code in the error <see cref="Map"/> builds always agree.
    /// </summary>
    /// <param name="ex">The exception to map.</param>
    /// <returns>The exit code for this exception.</returns>
    public static int ToExitCode(Exception ex)
    {
        ex = FindSignInRefusal(ex) ?? ex;
        var code = MapExceptionToCode(ex).Code;
        if (ErrorExitCodes.All.TryGetValue(code, out var exitCode))
            return exitCode;

        // A code without a row, such as one of PPDS.Auth that no command names.
        return ex switch
        {
            AuthenticationException or PpdsAuthException => ExitCodes.AuthError,
            PpdsNotFoundException => ExitCodes.NotFoundError,
            PpdsValidationException => ExitCodes.InvalidArguments,
            PpdsThrottleException => ExitCodes.ConnectionError,
            _ => ExitCodes.Failure
        };
    }

    /// <summary>
    /// Maps an exception and returns both the error and exit code.
    /// </summary>
    /// <param name="ex">The exception to map.</param>
    /// <param name="context">Optional context about what was happening.</param>
    /// <param name="debug">Whether to include full exception details.</param>
    /// <returns>A tuple of the structured error and exit code.</returns>
    public static (StructuredError Error, int ExitCode) MapWithExitCode(Exception ex, string? context = null, bool debug = false)
    {
        return (Map(ex, context, debug), ToExitCode(ex));
    }

    /// <summary>
    /// PPDS's own refusal to sign in (blocked, unreadable cache, another account), or a sign-in that was cancelled or not
    /// finished in time, wherever it is in the chain. Its message says what to do, so every host shows it. Null when the failure is something else.
    /// </summary>
    public static AuthenticationException? FindSignInRefusal(Exception exception)
    {
        for (var cause = exception; cause != null; cause = cause.InnerException)
        {
            if (cause is AuthenticationException { ErrorCode: ErrorCodes.Auth.InteractiveSignInBlocked or ErrorCodes.Auth.TokenCacheUnavailable
                    or ErrorCodes.Auth.WrongAccount or ErrorCodes.Auth.SignInTimedOut or ErrorCodes.Operation.Cancelled } refusal)
                return refusal;
            // PPDS.Dataverse can also refuse an SDK OAuth prompt. It does not reference PPDS.Auth.
            if (cause.Data["PPDS.DoNotRetrySignIn"] as string == ErrorCodes.Auth.InteractiveSignInBlocked)
                return new AuthenticationException(cause.Message, ErrorCodes.Auth.InteractiveSignInBlocked, cause);
        }
        return null;
    }

    /// <summary>
    /// The error for a client that must not see the exception's own text, such as the extension or an MCP client: the
    /// same code as in the CLI, with a message of PPDS's own. Null for a defect in PPDS.
    /// </summary>
    public static (string Code, string Message)? ForClient(Exception ex)
    {
        ArgumentNullException.ThrowIfNull(ex);
        // PPDS's own text, which says what to install.
        if (FindMissingKeyringLibrary(ex) is { } missing)
            return (MapExceptionToCode(ex).Code, missing.Message);

        return MapExceptionToCode(ex).Code switch
        {
            ErrorCodes.Operation.Internal => null,
            ErrorCodes.Operation.WriteNotConfirmed => (ErrorCodes.Operation.WriteNotConfirmed, WriteNotConfirmedMessage),
            ErrorCodes.Connection.Failed => (ErrorCodes.Connection.Failed, "Dataverse or another service could not be reached."),
            ErrorCodes.Connection.Timeout => (ErrorCodes.Connection.Timeout, "Dataverse or another service did not answer in time."),
            ErrorCodes.Connection.Throttled => (ErrorCodes.Connection.Throttled, "Dataverse asked PPDS to slow down. Try again later."),
            ErrorCodes.Auth.Expired => (ErrorCodes.Auth.Expired, "The sign-in expired or was refused. Sign in again."),
            // Clients answer an Auth code with a new sign-in, which would not help here.
            ErrorCodes.Auth.InsufficientPermissions => (ErrorCodes.External.MissingPrivilege, "The signed-in user is not allowed to do this."),
            ErrorCodes.Operation.FileAccessFailed => (ErrorCodes.Operation.FileAccessFailed, "A file could not be read or written."),
            ErrorCodes.Validation.SchemaInvalid => (ErrorCodes.Validation.SchemaInvalid, "A file does not have the expected format."),
            var code => (code, $"The request failed ({code}).")
        };
    }

    /// <summary>
    /// The refusal as the daemon and the MCP server pass it on: with the code and message that <see cref="Map"/> gives a
    /// write that Dataverse did not answer. Any other refusal is returned as it is.
    /// </summary>
    public static PpdsException ForClient(PpdsException ex)
    {
        ArgumentNullException.ThrowIfNull(ex);
        return Map(ex) is { Code: ErrorCodes.Operation.WriteNotConfirmed } error && error.Code != ex.ErrorCode
            ? new PpdsException(error.Code, error.Message, ex) { Context = ex.Context }
            : ex;
    }

    private const string WriteNotConfirmedMessage =
        "The change was sent and Dataverse did not answer, so it may have been made. Look at the environment before you try again.";

    /// <summary>What a pooled client sets on such a failure; <c>ErrorCodeData.WriteNotAnswered</c> in the libraries.</summary>
    public const string WriteNotAnsweredKey = "PPDS.WriteNotAnswered";

    private static (string Code, string? Target) MapExceptionToCode(Exception ex)
    {
        var (code, target) = CodeOf(ex);
        // Whatever a service calls the failure, a write without an answer may have been made (#1672). A more exact code stays.
        return ErrorExitCodes.Of(code) is ExitCodes.Failure or ExitCodes.ConnectionError && WriteWasNotAnswered(ex)
            ? (ErrorCodes.Operation.WriteNotConfirmed, target)
            : (code, target);
    }

    private static bool WriteWasNotAnswered(Exception ex)
    {
        for (Exception? cause = ex; cause is not null; cause = cause.InnerException)
        {
            if (cause.Data[WriteNotAnsweredKey] is true)
                return true;
        }

        return false;
    }

    /// <summary>
    /// The sign-in service was not reached, did not answer or is busy. A certificate file that cannot be read is not this,
    /// although <see cref="AuthenticationErrorDetector"/> takes any <see cref="IOException"/> for one of the network.
    /// </summary>
    private static bool IsSignInServiceOutage(Exception ex)
        => AuthenticationErrorDetector.IsTokenFailure(ex) && !AuthenticationErrorDetector.RequiresReauthentication(ex)
            && Chain(ex).Any(cause => cause is Microsoft.Identity.Client.MsalException or Azure.Identity.AuthenticationFailedException
                or HttpRequestException or System.Net.Sockets.SocketException or TimeoutException or TaskCanceledException);

    /// <summary>On Linux, the library of the keyring that holds the secret is not installed (#2547).</summary>
    public static AuthenticationException? FindMissingKeyringLibrary(Exception ex)
        => Chain(ex).OfType<AuthenticationException>().FirstOrDefault(cause =>
            cause is { ErrorCode: ErrorCodes.Auth.CredentialStoreFailure, InnerException: DllNotFoundException });

    private static bool SignInWasRefused(Exception ex)
        => FindMissingKeyringLibrary(ex) is null
            && AuthenticationErrorDetector.RequiresReauthentication(ex)
            && (!AuthenticationErrorDetector.IsTokenFailure(ex)
                || Chain(ex).Any(cause => cause is Microsoft.Identity.Client.MsalException or Azure.Identity.AuthenticationFailedException
                    or AuthenticationException { ErrorCode: not null }));

    private static IEnumerable<Exception> Chain(Exception ex)
    {
        for (Exception? cause = ex; cause is not null; cause = cause.InnerException)
            yield return cause;
    }

    private static (string Code, string? Target) CodeOf(Exception ex)
    {
        return ex switch
        {
            // Dataverse authentication exceptions (mid-operation token/permission failures)
            DataverseAuthenticationException authEx when authEx.RequiresReauthentication =>
                (ErrorCodes.Auth.Expired, authEx.ConnectionName),
            DataverseAuthenticationException authEx =>
                (ErrorCodes.Auth.InsufficientPermissions, authEx.ConnectionName),

            // Auth exceptions from PPDS.Auth (credential issues)
            AuthenticationException authEx when authEx.ErrorCode != null =>
                (authEx.ErrorCode, null),
            AuthenticationException authEx when IsSignInServiceOutage(authEx) =>
                (ErrorCodes.Connection.Failed, null),
            AuthenticationException =>
                (ErrorCodes.Auth.InvalidCredentials, null),

            // The connection failed because the sign-in was refused. Without proof of a refusal it is a failure of the
            // connection: for some profiles the SDK hides that the network is down.
            DataverseConnectionException { InnerException: { } signIn } connEx when SignInWasRefused(signIn) =>
                (ErrorCodes.Auth.Expired, connEx.ConnectionName),

            // Connection exceptions
            DataverseConnectionException connEx =>
                (ErrorCodes.Connection.Failed, connEx.ConnectionName),

            ServiceProtectionException throttleEx =>
                (ErrorCodes.Connection.Throttled, throttleEx.ConnectionName),

            TimeoutException =>
                (ErrorCodes.Connection.Timeout, null),

            // The environments file holds a value PPDS cannot read (#1829)
            PPDS.Auth.Profiles.EnvironmentConfigFileException fileEx =>
                (fileEx.ErrorCode, fileEx.Field),

            // The profiles file cannot be read (#2001), or a change was refused because another process changed the
            // profile meanwhile (#1828); nothing was written in either case
            PPDS.Auth.Profiles.ProfileStoreException profilesEx =>
                (profilesEx.ErrorCode, null),

            // A data archive value not in its column type's format (#1943)
            PPDS.Migration.Formats.ArchiveValueFormatException valueEx =>
                (valueEx.ErrorCode, valueEx.FieldName),
            // A migration schema holds a per-table or per-field setting PPDS cannot read (#2081)
            PPDS.Migration.Formats.SchemaAttributeException schemaEx =>
                (schemaEx.ErrorCode, schemaEx.AttributeName),

            // Configuration exceptions
            ConfigurationException configEx =>
                (ErrorCodes.Validation.InvalidValue, configEx.PropertyName),

            // Schema exceptions
            SchemaMismatchException =>
                (ErrorCodes.Validation.SchemaInvalid, null),
            ImportRefusedException refused =>
                (ErrorCodes.Validation.SchemaInvalid, refused.Reason == "SharedPluginDisable" ? "disableplugins" : null),

            // File system exceptions
            FileNotFoundException fileEx =>
                (ErrorCodes.Validation.FileNotFound, fileEx.FileName),

            DirectoryNotFoundException =>
                (ErrorCodes.Validation.DirectoryNotFound, null),

            // A global choice that exists in no spelling (the query service cannot throw PpdsNotFoundException)
            OptionSetNotFoundException =>
                (ErrorCodes.Operation.NotFound, null),

            // Argument exceptions
            ArgumentNullException argNullEx =>
                (ErrorCodes.Validation.RequiredField, argNullEx.ParamName),

            ArgumentException argEx =>
                (ErrorCodes.Validation.InvalidValue, argEx.ParamName),

            // A metadata name or value that PPDS refused
            MetadataValidationException metadataEx =>
                (metadataEx.ErrorCode, metadataEx.Field),

            // Query execution exceptions (must be before InvalidOperationException — subclass)
            QueryExecutionException queryEx =>
                (queryEx.ErrorCode, null),

            // Operation exceptions
            OperationCanceledException { InnerException: TimeoutException } =>
                (ErrorCodes.Connection.Timeout, null),
            OperationCanceledException =>
                (ErrorCodes.Operation.Cancelled, null),

            // A library's own failure, or one that wraps what really happened. Without either it is a defect in PPDS.
            InvalidOperationException when ex.Data[ErrorExitCodes.DataKey] is string libraryCode =>
                (libraryCode, null),
            InvalidOperationException { InnerException: { } cause } when CodeOf(cause) is var inner && inner.Code != ErrorCodes.Operation.Internal =>
                inner,
            InvalidOperationException =>
                (ErrorCodes.Operation.Internal, null),

            NotSupportedException =>
                (ErrorCodes.Operation.NotSupported, null),

            // Ambiguous match (environment resolution)
            System.Reflection.AmbiguousMatchException =>
                (ErrorCodes.Connection.AmbiguousEnvironment, null),

            // Dataverse answered and refused the request
            FaultException<OrganizationServiceFault> fault when ServiceProtectionException.IsServiceProtectionError(fault.Detail?.ErrorCode ?? 0) =>
                (ErrorCodes.Connection.Throttled, null),
            FaultException<OrganizationServiceFault> fault =>
                (DataverseRefusal.Code(fault), null),

            HttpRequestException { StatusCode: { } status } when StatusCode(status) is { } statusCode =>
                (statusCode, null),

            // No answer, or no sign-in
            HttpRequestException or HttpIOException or CommunicationException and not FaultException =>
                (ErrorCodes.Connection.Failed, null),
            Microsoft.Identity.Client.MsalException or Azure.Identity.AuthenticationFailedException when IsSignInServiceOutage(ex) =>
                (ErrorCodes.Connection.Failed, null),
            Microsoft.Identity.Client.MsalException or Azure.Identity.AuthenticationFailedException =>
                (ErrorCodes.Auth.InvalidCredentials, null),

            IOException { InnerException: System.Net.Sockets.SocketException } or System.Net.Sockets.SocketException =>
                (ErrorCodes.Connection.Failed, null),

            // A file that is not what the command needs, or that cannot be read or written
            System.Xml.XmlException or System.Text.Json.JsonException or InvalidDataException =>
                (ErrorCodes.Validation.SchemaInvalid, null),
            IOException or UnauthorizedAccessException =>
                (ErrorCodes.Operation.FileAccessFailed, null),

            // PPDS exceptions - preserve the error code
            PpdsException ppdsEx => (ppdsEx.ErrorCode, null),

            // Default fallback
            _ => (ErrorCodes.Operation.Internal, null)
        };
    }

    /// <summary>What an HTTP status without a reason from Dataverse means; null when a proxy may have given up waiting.</summary>
    private static string? StatusCode(System.Net.HttpStatusCode status) => status switch
    {
        System.Net.HttpStatusCode.Unauthorized => ErrorCodes.Auth.Expired,
        System.Net.HttpStatusCode.Forbidden => ErrorCodes.Auth.InsufficientPermissions,
        System.Net.HttpStatusCode.TooManyRequests => ErrorCodes.Connection.Throttled,
        System.Net.HttpStatusCode.RequestTimeout => null,
        >= System.Net.HttpStatusCode.BadRequest and < System.Net.HttpStatusCode.InternalServerError => ErrorCodes.External.DataverseRefused,
        _ => null
    };

    private static string? BuildDetails(string? context, Exception ex, bool debug)
    {
        if (!debug && context == null)
        {
            return null;
        }

        if (debug)
        {
            return context != null
                ? $"{context}\n{ex.StackTrace}"
                : ex.StackTrace;
        }

        return context;
    }
}
