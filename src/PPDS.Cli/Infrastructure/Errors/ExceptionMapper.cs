using PPDS.Auth.Credentials;
using PPDS.Dataverse.Configuration;
using PPDS.Dataverse.Metadata;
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

        var message = ex is PpdsException ppdsEx ? ppdsEx.UserMessage : ex.Message;
        return StructuredError.Create(code, message, details, target, debug);
    }

    /// <summary>
    /// Maps an exception to an appropriate exit code.
    /// </summary>
    /// <param name="ex">The exception to map.</param>
    /// <returns>The exit code for this exception type.</returns>
    public static int ToExitCode(Exception ex)
    {
        return (FindSignInRefusal(ex) ?? ex) switch
        {
            // Auth errors
            DataverseAuthenticationException => ExitCodes.AuthError,
            AuthenticationException => ExitCodes.AuthError,

            // The profiles lock is a local lock held by another PPDS command, not a connection (#1828)
            PPDS.Auth.Profiles.ProfileStoreLockException => ExitCodes.Failure,

            // Connection errors
            DataverseConnectionException => ExitCodes.ConnectionError,
            ServiceProtectionException => ExitCodes.ConnectionError,
            TimeoutException => ExitCodes.ConnectionError,

            // Not found errors
            FileNotFoundException => ExitCodes.NotFoundError,
            DirectoryNotFoundException => ExitCodes.NotFoundError,
            OptionSetNotFoundException => ExitCodes.NotFoundError,

            // Validation/argument errors
            PPDS.Auth.Profiles.EnvironmentConfigFileException => ExitCodes.InvalidArguments,
            PPDS.Auth.Profiles.ProfilesFileException => ExitCodes.InvalidArguments,
            PPDS.Auth.Profiles.ProfileConflictException => ExitCodes.Failure,
            PPDS.Migration.Formats.ArchiveValueFormatException => ExitCodes.InvalidArguments,
            PPDS.Migration.Formats.SchemaAttributeException => ExitCodes.InvalidArguments,
            SchemaMismatchException => ExitCodes.InvalidArguments,
            ImportRefusedException => ExitCodes.InvalidArguments,
            ArgumentException => ExitCodes.InvalidArguments,
            ConfigurationException => ExitCodes.InvalidArguments,

            // Query execution errors
            QueryExecutionException => ExitCodes.Failure,

            // Cancellation
            OperationCanceledException => ExitCodes.Failure,

            // Preserve only the explicitly captured metadata-acquisition mapping.
            MetadataConnectionAcquisitionException acquisition => acquisition.ExitCode,

            // Schema-delete refusals keep the exit code the dependency preview reports (blocked 10, incomplete 12).
            DeleteRefusalException refusal => refusal.ExitCode,

            // PPDS exceptions - use error code category to determine exit code
            PpdsNotFoundException => ExitCodes.NotFoundError,
            PpdsValidationException => ExitCodes.InvalidArguments,
            PpdsAuthException => ExitCodes.AuthError,
            PpdsThrottleException => ExitCodes.ConnectionError,
            PpdsException { ErrorCode: PPDS.Cli.Services.Environment.EnvironmentConfirmationErrorCodes.ProtectionLoweringConfirmationRequired
                or PPDS.Cli.Services.Environment.EnvironmentConfirmationErrorCodes.Required
                or PPDS.Cli.Services.Environment.EnvironmentConfirmationErrorCodes.TargetMismatch } => ExitCodes.ConfirmationRequired,
            PpdsException { ErrorCode: PPDS.Cli.Services.Environment.EnvironmentConfirmationErrorCodes.InvalidUrl } => ExitCodes.InvalidArguments,
            PpdsException { ErrorCode: ErrorCodes.Operation.ConfirmationRequired } => ExitCodes.ConfirmationRequired,
            PpdsException { ErrorCode: ErrorCodes.Operation.Timeout } => ExitCodes.ConnectionError,
            PpdsException { ErrorCode: var code } when code.StartsWith("Plugin.") => ExitCodes.Failure,
            PpdsException { ErrorCode: var code } when code.StartsWith("Validation.") => ExitCodes.InvalidArguments,
            PpdsException { ErrorCode: var code } when code.StartsWith("Auth.") => ExitCodes.AuthError,
            PpdsException { ErrorCode: var code } when code.StartsWith("Connection.") => ExitCodes.ConnectionError,
            PpdsException => ExitCodes.Failure,

            // Default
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
    /// PPDS's own refusal to sign in (blocked, unreadable cache, another account), wherever it is in the chain. Its
    /// message says what to do, so every host shows it. Null when the failure is something else.
    /// </summary>
    public static AuthenticationException? FindSignInRefusal(Exception exception)
    {
        for (var cause = exception; cause != null; cause = cause.InnerException)
        {
            if (cause is AuthenticationException { ErrorCode: ErrorCodes.Auth.InteractiveSignInBlocked or ErrorCodes.Auth.TokenCacheUnavailable
                    or ErrorCodes.Auth.WrongAccount } refusal)
                return refusal;
            // PPDS.Dataverse can also refuse an SDK OAuth prompt. It does not reference PPDS.Auth.
            if (cause.Data["PPDS.DoNotRetrySignIn"] as string == ErrorCodes.Auth.InteractiveSignInBlocked)
                return new AuthenticationException(cause.Message, ErrorCodes.Auth.InteractiveSignInBlocked, cause);
        }
        return null;
    }

    private static (string Code, string? Target) MapExceptionToCode(Exception ex)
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
            AuthenticationException =>
                (ErrorCodes.Auth.InvalidCredentials, null),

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

            // Query execution exceptions (must be before InvalidOperationException — subclass)
            QueryExecutionException queryEx =>
                (queryEx.ErrorCode, null),

            // Operation exceptions
            OperationCanceledException =>
                (ErrorCodes.Operation.Cancelled, null),

            InvalidOperationException =>
                (ErrorCodes.Operation.Internal, null),

            NotSupportedException =>
                (ErrorCodes.Operation.NotSupported, null),

            // Ambiguous match (environment resolution)
            System.Reflection.AmbiguousMatchException =>
                (ErrorCodes.Connection.AmbiguousEnvironment, null),

            // PPDS exceptions - preserve the error code
            PpdsException ppdsEx => (ppdsEx.ErrorCode, null),

            // Default fallback
            _ => (ErrorCodes.Operation.Internal, null)
        };
    }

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
