namespace PPDS.Auth.Profiles;

/// <summary>
/// Whether a write to an environment needs a confirmation. Every CLI command and every daemon request that writes to
/// Dataverse reads it. The libraries do not.
/// </summary>
public enum ProtectionLevel
{
    /// <summary>Writes need no confirmation.</summary>
    Development,
    /// <summary>Writes need a confirmation. No type gives this level: it applies only when it is set for the environment.</summary>
    Test,
    /// <summary>Writes need a confirmation. Production environments, and those without a known type.</summary>
    Production
}
