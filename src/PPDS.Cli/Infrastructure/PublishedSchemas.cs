namespace PPDS.Cli.Infrastructure;

/// <summary>
/// Locations of the JSON schemas for the files the CLI writes (the plugin registration file and the
/// CSV mapping file). Each CLI release publishes its schemas at its own release tag, so a file names the
/// schema of the CLI release that wrote it rather than whatever is newest on a branch.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="ReleaseTag"/> is the tag of the latest CLI release: the version in the topmost dated
/// heading of <c>src/PPDS.Cli/CHANGELOG.md</c>, with the <c>Cli-v</c> prefix. The <c>$id</c> of each file
/// under <c>schemas/</c> must equal the URL built from it here. A unit test checks both, so a release
/// commit that dates a new CLI changelog heading must update this tag and the two <c>$id</c> values in
/// the same commit; the tagged commit then serves schemas whose <c>$id</c> is the URL they are served at.
/// </para>
/// <para>
/// The CLI never reads a file's <c>$schema</c> value. A file that names another location, including the
/// <c>main</c>-branch URL that earlier releases wrote, is read exactly as before.
/// </para>
/// </remarks>
public static class PublishedSchemas
{
    /// <summary>
    /// Tag of the CLI release whose schemas the CLI names (<c>Cli-v</c> followed by the version).
    /// </summary>
    public const string ReleaseTag = "Cli-v1.4.2";

    /// <summary>
    /// Raw-content base for the repository at <see cref="ReleaseTag"/>, ending in <c>/schemas/</c>.
    /// </summary>
    public const string BaseUrl =
        "https://raw.githubusercontent.com/joshsmithxrm/power-platform-developer-suite/" + ReleaseTag + "/schemas/";

    /// <summary>
    /// URL of the plugin registration file schema; the <c>$schema</c> value <c>plugins extract</c> writes.
    /// </summary>
    public const string PluginRegistrationUrl = BaseUrl + "plugin-registration.schema.json";

    /// <summary>
    /// URL of the CSV mapping file schema; the <c>$schema</c> value of a generated mapping file.
    /// </summary>
    public const string CsvMappingUrl = BaseUrl + "csv-mapping.schema.json";
}
