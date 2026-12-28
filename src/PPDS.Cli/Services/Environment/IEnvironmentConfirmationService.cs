using PPDS.Auth.Profiles;

namespace PPDS.Cli.Services.Environment;

/// <summary>Immutable target identity shared by the guard and the operation's connection pool.</summary>
public interface IEnvironmentConfirmationContext
{
    string SessionId { get; }
    string ProfileIdentity { get; }
    string EnvironmentUrl { get; }
    bool IsReadOnly { get; }
}

/// <summary>Captured operation context. An absent target never authorizes writing.</summary>
public sealed record EnvironmentConfirmationContext(
    string SessionId,
    string ProfileIdentity,
    string EnvironmentUrl,
    bool IsReadOnly = false) : IEnvironmentConfirmationContext
{
    public static EnvironmentConfirmationContext FromProfile(
        AuthProfile profile, string environmentUrl, string? sessionId = null, bool isReadOnly = false)
        => new(sessionId ?? Guid.NewGuid().ToString("N"),
            string.Join("|", profile.Index, profile.CreatedAt.ToString("O"), profile.AuthMethod,
                profile.TenantId, profile.ObjectId, profile.HomeAccountId, profile.ApplicationId,
                profile.Username),
            environmentUrl, isReadOnly);
}

/// <summary>Service-layer first-write acknowledgement, independent of surface permissions.</summary>
public interface IEnvironmentConfirmationService
{
    IEnvironmentConfirmationContext Context { get; }

    Task EnsureConfirmedAsync(
        string operation,
        string? confirmedEnvironment = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// The target and its write protection now. Reads only; it neither asks the user nor acknowledges. It connects when
    /// no type or protection is saved, to read the type.
    /// </summary>
    Task<EnvironmentWriteProtection> GetProtectionAsync(CancellationToken cancellationToken = default);
}

/// <summary>The write protection of one environment.</summary>
/// <param name="EnvironmentUrl">The normalized address.</param>
/// <param name="Type">The saved type, or else the one Dataverse reports; Unknown when neither is known.</param>
/// <param name="Protection">The protection that follows from it.</param>
/// <param name="Note">Says what the type and the protection leave open: why an environment without a saved type is protected, or under
/// which other address the type is saved. Empty otherwise.</param>
/// <param name="ReportedType">The type as Dataverse reports it, when that is what decided; null otherwise.</param>
/// <param name="IsTypeSaved">Whether <paramref name="Type"/> is one that the user saved.</param>
public sealed record EnvironmentWriteProtection(
    string EnvironmentUrl, EnvironmentType Type, ProtectionLevel Protection, string Note, string? ReportedType = null,
    bool IsTypeSaved = false)
{
    /// <summary>
    /// Whether a write needs the environment confirmed. Anything but Development does, so a level that is not a defined
    /// member can never pass unconfirmed (#1829).
    /// </summary>
    public bool NeedsConfirmation => Protection is not ProtectionLevel.Development;

    /// <summary>
    /// The type, where it comes from, and the protection, for example "(saved type: Production, protection: Production)".
    /// </summary>
    public string Describe()
    {
        var type = ReportedType is not null ? $"type from Dataverse: {ReportedType}"
            : IsTypeSaved ? $"saved type: {Type}"
            : "type: Unknown";
        return $"({type}, protection: {Protection})";
    }
}

/// <summary>Stable codes for target acknowledgement failures.</summary>
public static class EnvironmentConfirmationErrorCodes
{
    public const string Required = "Environment.ConfirmationRequired";
    public const string TargetMismatch = "Environment.ConfirmationTargetMismatch";
    public const string ReadOnly = "Environment.ReadOnly";
    public const string Unresolved = "Environment.TargetUnresolved";
    public const string InvalidUrl = "Environment.InvalidConfirmationUrl";
    public const string PolicyUnavailable = "Environment.ConfirmationPolicyUnavailable";

    /// <summary>A configuration change would lower write protection and was not confirmed (#1829).</summary>
    public const string ProtectionLoweringConfirmationRequired = "Environment.ProtectionLoweringConfirmationRequired";

    /// <summary>A configuration change would lower write protection, and this host never allows that (the MCP server).</summary>
    public const string ProtectionLoweringRefused = "Environment.ProtectionLoweringRefused";
}

