namespace PPDS.Cli.Infrastructure.Errors;

/// <summary>
/// Standard exit codes for the CLI tool.
/// </summary>
public static class ExitCodes
{
    /// <summary>Operation completed successfully.</summary>
    public const int Success = 0;

    /// <summary>Some of the work was done and some was not, or a comparison found differences.</summary>
    public const int PartialSuccess = 1;

    /// <summary>The operation failed, and no other code says more.</summary>
    public const int Failure = 2;

    /// <summary>An argument, or a file that was named, cannot be used as it is. Nothing was sent to Dataverse to change it.</summary>
    public const int InvalidArguments = 3;

    /// <summary>Dataverse or another service was not reached, did not answer in time, or asked to slow down.</summary>
    public const int ConnectionError = 4;

    /// <summary>Authentication failed.</summary>
    public const int AuthError = 5;

    /// <summary>Resource not found (profile, environment, file).</summary>
    public const int NotFoundError = 6;

    /// <summary>Mapping required - auto-mapping incomplete, need --generate-mapping or --skip-unmapped.</summary>
    public const int MappingRequired = 7;

    /// <summary>The input was read and did not pass a check: a mapping file, a filter that matches nothing, a limit.</summary>
    public const int ValidationError = 8;

    /// <summary>Not allowed: a read-only environment, a managed component, or a missing privilege.</summary>
    public const int Forbidden = 9;

    /// <summary>What is there now is in the way: dependents, a name in use, a draft or record that changed meanwhile.</summary>
    public const int PreconditionFailed = 10;

    /// <summary>Confirmation required - interactive prompt needed but stdin is redirected. Use --force to bypass.</summary>
    public const int ConfirmationRequired = 11;

    /// <summary>
    /// The command ran and could not establish the outcome: a check that was not completed, or a write that was not
    /// confirmed (maintainer decision, #1672).
    /// </summary>
    public const int Incomplete = 12;
}
