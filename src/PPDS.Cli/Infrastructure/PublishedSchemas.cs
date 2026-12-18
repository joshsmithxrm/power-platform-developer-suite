using PPDS.Cli.Plugins.Models;
using PPDS.Cli.Services.Plugins;

namespace PPDS.Cli.Infrastructure;

/// <summary>
/// Locations of the JSON schemas for the files the CLI writes (the plugin registration file and the
/// CSV mapping file). Each format major has one schema, served from the <c>main</c> branch under
/// <c>schemas/v{major}/</c>, and a file names the schema of the major it is written in.
/// </summary>
/// <remarks>
/// <para>
/// The <c>$id</c> of each of those schema files must equal its URL here, which a unit test checks. A schema
/// changes only additively (docs/VERSIONING.md 3.7), so a URL does not depend on the CLI version and a CLI
/// release does not change it.
/// </para>
/// <para>
/// The schemas directly under <c>schemas/</c> stay at the URLs that earlier releases wrote and cover every
/// version of their format. The CLI no longer writes those URLs.
/// </para>
/// <para>
/// The CLI deserializes a file's <c>$schema</c> value but neither fetches the URL nor uses it to select the
/// format. A file that names another location, including the URLs that earlier releases wrote, is still
/// supported.
/// </para>
/// </remarks>
public static class PublishedSchemas
{
    /// <summary>
    /// URL of the schema for plugin registration files of version 1.0 or with no version.
    /// </summary>
    public const string PluginRegistrationV1Url =
        "https://raw.githubusercontent.com/joshsmithxrm/power-platform-developer-suite/main/schemas/v1/plugin-registration.schema.json";

    /// <summary>
    /// URL of the schema for plugin registration files of version 2.0.
    /// </summary>
    public const string PluginRegistrationV2Url =
        "https://raw.githubusercontent.com/joshsmithxrm/power-platform-developer-suite/main/schemas/v2/plugin-registration.schema.json";

    /// <summary>
    /// URL of the schema for CSV mapping files of major version 1, which is the <c>$schema</c> value of a
    /// generated mapping file.
    /// </summary>
    public const string CsvMappingV1Url =
        "https://raw.githubusercontent.com/joshsmithxrm/power-platform-developer-suite/main/schemas/v1/csv-mapping.schema.json";

    /// <summary>
    /// Selects the <c>$schema</c> value for a plugin registration file written with <paramref name="version"/>.
    /// An unknown version is refused by <see cref="PluginRegistrationContract.ResolveVersion"/>.
    /// </summary>
    internal static string PluginRegistrationUrlFor(string version) =>
        PluginRegistrationContract.ResolveVersion(version) == RegistrationOperationIntent.Reconcile
            ? PluginRegistrationV2Url
            : PluginRegistrationV1Url;
}
