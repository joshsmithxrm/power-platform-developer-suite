using System;
using System.Text.Json.Serialization;

namespace PPDS.Auth.Profiles;

/// <summary>
/// Information about a Dataverse environment bound to a profile.
/// </summary>
public sealed class EnvironmentInfo
{
    /// <summary>
    /// Gets or sets the environment URL.
    /// Example: https://contoso.crm.dynamics.com/. An http address is read and kept as https
    /// (<see cref="EnvironmentAddress"/>), so the profile gets the https address the next time it is saved.
    /// </summary>
    [JsonPropertyName("url")]
    public string Url
    {
        get => _url;
        set
        {
            _url = EnvironmentAddress.Secure(value);
            SavedWithHttp = !string.Equals(_url, value, StringComparison.Ordinal);
        }
    }

    private string _url = string.Empty;

    /// <summary>Whether <see cref="Url"/> was set from an http address.</summary>
    [JsonIgnore]
    internal bool SavedWithHttp { get; private set; }

    /// <summary>
    /// Gets or sets the display name (friendly name).
    /// Example: Contoso Dev
    /// </summary>
    [JsonPropertyName("displayName")]
    public string DisplayName { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the unique name.
    /// Example: unq00000000000000000000000000000001
    /// </summary>
    [JsonPropertyName("uniqueName")]
    public string? UniqueName { get; set; }

    /// <summary>
    /// Gets or sets the organization ID (GUID).
    /// </summary>
    [JsonPropertyName("organizationId")]
    public string? OrganizationId { get; set; }

    /// <summary>
    /// Gets or sets the Power Platform environment ID.
    /// </summary>
    [JsonPropertyName("environmentId")]
    public string? EnvironmentId { get; set; }

    /// <summary>
    /// Gets or sets the environment type.
    /// Example: Sandbox, Production
    /// </summary>
    [JsonPropertyName("type")]
    public string? Type { get; set; }

    /// <summary>
    /// Gets or sets the geographic region.
    /// Example: NA, EMEA, APAC
    /// </summary>
    [JsonPropertyName("region")]
    public string? Region { get; set; }

    /// <summary>
    /// Creates a new instance with the minimum required information.
    /// </summary>
    /// <param name="url">The environment URL.</param>
    /// <param name="displayName">The display name.</param>
    /// <returns>A new EnvironmentInfo instance.</returns>
    public static EnvironmentInfo Create(string url, string displayName)
    {
        return new EnvironmentInfo
        {
            Url = url ?? throw new ArgumentNullException(nameof(url)),
            DisplayName = displayName ?? throw new ArgumentNullException(nameof(displayName))
        };
    }

    /// <summary>
    /// Returns a string representation of the environment.
    /// </summary>
    public override string ToString()
    {
        return $"{DisplayName} ({Url})";
    }

    /// <summary>
    /// Creates a deep copy of this environment info.
    /// </summary>
    public EnvironmentInfo Clone()
    {
        return new EnvironmentInfo
        {
            Url = Url,
            DisplayName = DisplayName,
            UniqueName = UniqueName,
            OrganizationId = OrganizationId,
            EnvironmentId = EnvironmentId,
            Type = Type,
            Region = Region,
            SavedWithHttp = SavedWithHttp
        };
    }
}
