using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;

namespace PPDS.Auth.Profiles;

/// <summary>
/// User configuration for a specific Dataverse environment.
/// Stores label, type classification, and color override.
/// </summary>
public sealed class EnvironmentConfig
{
    /// <summary>
    /// Normalized environment URL (lowercase, trailing slash). This is the key.
    /// </summary>
    [JsonPropertyName("url")]
    public string Url { get; set; } = string.Empty;

    /// <summary>
    /// Short label for status bar and tab display (e.g., "Contoso Dev").
    /// Null means use the environment's DisplayName.
    /// </summary>
    [JsonPropertyName("label")]
    public string? Label { get; set; }

    /// <summary>
    /// User-configured environment type override.
    /// Drives protection levels and default color theming.
    /// Null means that DiscoveredType or the address decides what is shown, and the type that the environment itself
    /// reports decides whether it is protected.
    /// </summary>
    [JsonPropertyName("type")]
    [JsonConverter(typeof(DefinedEnumNameConverter<EnvironmentType>))]
    public EnvironmentType? Type { get; set; }

    /// <summary>
    /// Raw environment type from the Discovery API (e.g., "Sandbox", "Developer", "Production").
    /// Stored separately from user Type override. Not user-editable. It can be out of date, so it never decides whether
    /// a write needs a confirmation.
    /// </summary>
    [JsonPropertyName("discovered_type")]
    public string? DiscoveredType { get; set; }

    /// <summary>
    /// Explicit color override for this specific environment.
    /// Takes priority over type-based color. Null means use type default.
    /// </summary>
    [JsonPropertyName("color")]
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public EnvironmentColor? Color { get; set; }

    /// <summary>
    /// Explicit protection level override. Null means auto-detect from Type.
    /// </summary>
    [JsonPropertyName("protection")]
    [JsonConverter(typeof(DefinedEnumNameConverter<ProtectionLevel>))]
    public ProtectionLevel? Protection { get; set; }

    /// <summary>
    /// Profile names that have accessed this environment.
    /// Used to filter environments per-profile in the VS Code tree and TUI selector.
    /// </summary>
    [JsonPropertyName("profiles")]
    public List<string> Profiles { get; set; } = new();

    /// <summary>
    /// The protection that a saved type and an explicit protection value give: the explicit value wins, and only
    /// Production is protected. An unknown type, and a value that is not a defined member, is Production.
    /// </summary>
    public static ProtectionLevel ResolveProtection(EnvironmentType type, ProtectionLevel? explicitProtection)
    {
        if (explicitProtection is { } level)
            return Enum.IsDefined(level) ? level : ProtectionLevel.Production;

        return type is EnvironmentType.Production or EnvironmentType.Unknown || !Enum.IsDefined(type)
            ? ProtectionLevel.Production
            : ProtectionLevel.Development;
    }

    /// <summary>
    /// Takes over what another entry for the same environment has and this one lacks. Of two saved choices (a type or a
    /// protection) the stricter one stays, so that putting two entries together never lowers the protection.
    /// </summary>
    internal void MergeFrom(EnvironmentConfig other)
    {
        static ProtectionLevel? Saved(EnvironmentConfig entry)
            => entry.Type is null && entry.Protection is null
                ? null
                : ResolveProtection(entry.Type ?? EnvironmentType.Unknown, entry.Protection);

        if (Saved(other) is { } theirs && (Saved(this) is not { } ours || theirs > ours))
        {
            Type = other.Type ?? Type;
            Protection = other.Protection;
        }

        Label ??= other.Label;
        Color ??= other.Color;
        DiscoveredType ??= other.DiscoveredType;
        foreach (var profile in other.Profiles)
        {
            if (!Profiles.Contains(profile, StringComparer.OrdinalIgnoreCase))
                Profiles.Add(profile);
        }
    }

    /// <summary>
    /// Normalizes a URL for use as a lookup key (lowercase, ensures trailing slash). http and https, with or without the
    /// default port, name the same environment, so its saved type and protection are found under either.
    /// </summary>
    public static string NormalizeUrl(string url)
    {
        var secured = EnvironmentAddress.Secure(url.Trim());
        if (Uri.TryCreate(secured, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps
            && uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0)
            secured = uri.GetComponents(UriComponents.SchemeAndServer, UriFormat.UriEscaped) + uri.AbsolutePath;

        var normalized = secured.ToLowerInvariant();
        if (!normalized.EndsWith('/'))
            normalized += '/';
        return normalized;
    }
}
