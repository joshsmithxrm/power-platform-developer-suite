namespace PPDS.Auth.Profiles;

/// <summary>How carefully PPDS writes to an environment.</summary>
public enum ProtectionLevel
{
    /// <summary>Writes need no confirmation.</summary>
    Development,
    /// <summary>Writes need a confirmation, except <c>api request</c>.</summary>
    Test,
    /// <summary>Writes need a confirmation. Production environments, and those without a known type.</summary>
    Production
}
