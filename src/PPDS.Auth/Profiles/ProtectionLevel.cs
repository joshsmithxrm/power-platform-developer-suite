namespace PPDS.Auth.Profiles;

/// <summary>
/// Whether a write to an environment needs a confirmation. These writes read it: forms, views, flows, model-driven apps,
/// <c>api request</c> and every write through the MCP server. Other commands, such as <c>data</c>, <c>plugins</c> and
/// <c>solutions</c>, do not.
/// </summary>
public enum ProtectionLevel
{
    /// <summary>These writes need no confirmation.</summary>
    Development,
    /// <summary>These writes need a confirmation, except <c>api request</c>.</summary>
    Test,
    /// <summary>These writes need a confirmation. Production environments, and those without a known type.</summary>
    Production
}
