using PPDS.Auth.Profiles;

namespace PPDS.Cli.Services.Environment;

/// <summary>
/// Single source of truth for resolving the effective <see cref="ProtectionLevel"/> of an environment
/// from its saved configuration, for every writer that gates on it, and for deciding whether a change
/// to that configuration lowers protection (issues #1195, #1706, #1829).
/// </summary>
/// <remarks>
/// <para>
/// Every writer uses one rule: an explicit per-environment protection value wins, then the saved type, under whichever
/// address of the environment it is saved. With neither,
/// the type that the environment itself reports decides (<see cref="IEnvironmentTypeReader"/>): a sandbox, developer or
/// trial environment is not protected, and anything else, or no answer, is Production. The type that discovery saved and
/// the words in the address never decide. Every CLI command and daemon request that writes reads it through
/// <see cref="IEnvironmentConfirmationService"/>.
/// </para>
/// <para>
/// Saving an entry without a type changes nothing (#1829). Recording a weaker type is a lowering, and so is removing a
/// saved type or protection that protects the environment, because the reported type decides from then on.
/// </para>
/// </remarks>
public static class WriteProtectionResolver
{
    /// <summary>
    /// Resolves the effective protection level from a type and an optional explicit protection value.
    /// Fail-safe: an unknown/undetectable environment type resolves to Production so mutating
    /// requests are blocked without confirmation. Only Production is protected; the other defined types are not.
    /// An explicit per-environment protection override always wins. A value that is not a defined member of
    /// <see cref="EnvironmentType"/> or <see cref="ProtectionLevel"/> (a number cast in, for example) is
    /// Production: it never resolves weaker than Production (#1829).
    /// </summary>
    public static ProtectionLevel Resolve(EnvironmentType envType, ProtectionLevel? configuredProtection)
    {
        if (configuredProtection is { } explicitProtection)
            return Enum.IsDefined(explicitProtection) ? explicitProtection : ProtectionLevel.Production;

        return envType is EnvironmentType.Production or EnvironmentType.Unknown || !Enum.IsDefined(envType)
            ? ProtectionLevel.Production
            : ProtectionLevel.Development;
    }

    /// <summary>
    /// The protection that every write reads: <see cref="Resolve"/> of the saved type and the protection set for the
    /// environment, or of <paramref name="reported"/> when neither is saved.
    /// </summary>
    /// <param name="config">The saved entry; null when there is none.</param>
    /// <param name="reported">The type the environment reports; Unknown when it was not asked or did not answer.</param>
    public static ProtectionLevel ResolveForConfirmation(
        EnvironmentConfig? config, EnvironmentType reported = EnvironmentType.Unknown)
        => Resolve(config?.Type ?? reported, config?.Protection);

    /// <summary>
    /// Whether the user saved a type or a protection. If so, it decides, and the environment is not asked. A saved
    /// type Unknown counts: it keeps the environment protected whatever it reports.
    /// </summary>
    internal static bool HasSavedChoice(EnvironmentConfig? config) => config?.Type is not null || config?.Protection is not null;

    /// <summary>
    /// The sentence a refusal ends with when the environment is Production although no saved type or protection says so;
    /// empty otherwise. It names no command that changes the type: a caller refused for a missing confirmation must not
    /// be shown how to switch the protection off (#1829).
    /// </summary>
    /// <param name="config">The saved entry; null when there is none.</param>
    /// <param name="asked">Whether the environment was asked for its type.</param>
    /// <param name="reported">What it answered; null when the type could not be read.</param>
    internal static string ExplainMissingType(EnvironmentConfig? config, bool asked = false, string? reported = null)
    {
        if (config?.Protection is not null || config?.Type is not (null or EnvironmentType.Unknown))
            return string.Empty;
        if (config?.Type is not null)
            return " A saved type Unknown is treated as Production.";
        if (reported is null)
            return " This environment has no saved type, so it is treated as Production."
                + (asked ? " Its type could not be read from Dataverse." : string.Empty);
        return EnvironmentConfigService.ParseDiscoveryType(reported) switch
        {
            EnvironmentType.Production => " This environment has no saved type, so the type that Dataverse reports counts.",
            EnvironmentType.Unknown => $" This environment has no saved type. Dataverse reports {reported}, which is treated as Production.",
            _ => string.Empty
        };
    }

    /// <summary>
    /// Describes how the change from <paramref name="before"/> to <paramref name="after"/> weakens the
    /// environment's protection (Production, then Test, then Development), or returns null when it keeps
    /// or raises it. One rule serves every writer, so one comparison covers them all.
    /// </summary>
    /// <param name="before">The saved entry before the change; null when there is none.</param>
    /// <param name="after">The entry the change would save; null when it removes the entry.</param>
    /// <remarks>
    /// Creating an entry without a type never lowers protection: with no entry, the same reported type decides.
    /// Removing a saved choice that protects the environment counts as a lowering to Development, because that is what
    /// follows if the environment reports a sandbox. It is not asked here: these changes work without a connection.
    /// </remarks>
    public static ProtectionLowering? FindLowering(EnvironmentConfig? before, EnvironmentConfig? after)
    {
        var from = ResolveForConfirmation(before);
        var to = HasSavedChoice(before) && !HasSavedChoice(after) ? ProtectionLevel.Development : ResolveForConfirmation(after);

        // ProtectionLevel is declared weakest first: Development < Test < Production.
        return to < from ? new ProtectionLowering(from, to) : null;
    }
}

/// <summary>How a configuration change would weaken an environment's protection.</summary>
/// <param name="From">The protection before the change.</param>
/// <param name="To">The protection after the change.</param>
/// <remarks>
/// Every CLI command and daemon request that writes reads the same protection.
/// </remarks>
public sealed record ProtectionLowering(ProtectionLevel From, ProtectionLevel To)
{
    /// <summary>Short description for messages, for example "Production to Development".</summary>
    public string Describe() => $"{From} to {To}";
}
