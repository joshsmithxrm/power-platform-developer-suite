using System.IO.Compression;
using System.Xml;
using System.Xml.Linq;
using PPDS.Cli.Infrastructure.Errors;

namespace PPDS.Cli.Services.Plugins;

/// <summary>
/// Reads the authoritative package identity from the root .nuspec in a NuGet plugin package.
/// </summary>
internal static class PluginPackageMetadataReader
{
    private static readonly string[] DataverseSupportedFrameworks = ["net462", "net471", "net48"];

    /// <summary>
    /// Reads and validates the package ID, version, and framework asset group required to
    /// register a Dataverse <c>pluginpackage</c> row.
    /// </summary>
    public static PluginPackageMetadata Read(byte[] nupkgContent)
    {
        if (nupkgContent is not { Length: > 0 })
        {
            throw new PpdsException(
                ErrorCodes.Validation.InvalidValue,
                "Plugin package content is empty.");
        }

        try
        {
            using var stream = new MemoryStream(nupkgContent, writable: false);
            using var archive = new ZipArchive(stream, ZipArchiveMode.Read);

            var nuspecEntries = archive.Entries.Where(entry =>
                entry.FullName.EndsWith(".nuspec", StringComparison.OrdinalIgnoreCase)
                && !entry.FullName.Contains('/')
                && !entry.FullName.Contains('\\')).ToArray();

            if (nuspecEntries.Length == 0)
            {
                throw new PpdsException(
                    ErrorCodes.Validation.RequiredField,
                    "Plugin package does not contain a root-level .nuspec file.");
            }

            if (nuspecEntries.Length != 1)
                throw new PpdsException(ErrorCodes.Validation.InvalidValue,
                    "Plugin package contains multiple root-level .nuspec entries; its artifact identity is ambiguous.");

            var nuspecEntry = nuspecEntries[0];
            using var nuspecStream = nuspecEntry.Open();
            var document = XDocument.Load(nuspecStream);
            var ns = document.Root?.GetDefaultNamespace() ?? XNamespace.None;
            var metadata = document.Root?.Element(ns + "metadata");
            var id = metadata?.Element(ns + "id")?.Value.Trim();
            var version = metadata?.Element(ns + "version")?.Value.Trim();

            if (string.IsNullOrWhiteSpace(id))
            {
                throw new PpdsException(
                    ErrorCodes.Validation.RequiredField,
                    "Plugin package .nuspec is missing the required <id> element.");
            }

            if (string.IsNullOrWhiteSpace(version))
            {
                throw new PpdsException(
                    ErrorCodes.Validation.RequiredField,
                    "Plugin package .nuspec is missing the required <version> element.");
            }

            var packageFrameworks = archive.Entries
                .Select(entry => new
                {
                    Parts = entry.FullName.Replace('\\', '/').Split('/'),
                    IsDll = entry.Name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
                })
                .Where(entry => entry.IsDll
                    && entry.Parts.Length >= 3
                    && entry.Parts[0].Equals("lib", StringComparison.OrdinalIgnoreCase)
                    && !string.IsNullOrWhiteSpace(entry.Parts[1]))
                .Select(entry => entry.Parts[1])
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(framework => framework, StringComparer.OrdinalIgnoreCase)
                .ToArray();

            // Prefer PPDS's net462 compatibility baseline when a package includes both groups.
            var targetFramework = DataverseSupportedFrameworks
                .Select(supported => packageFrameworks.FirstOrDefault(found =>
                    found.Equals(supported, StringComparison.OrdinalIgnoreCase)))
                .FirstOrDefault(found => found != null);

            // .NET SDK 11 builds a plug-in package like this for a project that targets a supported framework.
            if (packageFrameworks.Length == 0)
            {
                throw new PpdsException(
                    ErrorCodes.Validation.InvalidValue,
                    "This plug-in package contains no plug-in DLL: it has no DLL in a lib/<framework> folder, and Dataverse needs one in " +
                    "lib/net462, lib/net471 or lib/net48. .NET SDK 11 can leave the DLL out when it builds a plug-in package. " +
                    "Select .NET SDK 10 in the project's global.json and build the package again.");
            }

            if (targetFramework == null)
            {
                var found = string.Join(", ", packageFrameworks.Select(framework => $"lib/{framework}"));

                throw new PpdsException(
                    ErrorCodes.Validation.InvalidValue,
                    "Dataverse cannot register this NuGet plugin package because it does not contain " +
                    "a supported framework asset group. Dataverse currently accepts plugin packages " +
                    "with lib/net462, lib/net471, or lib/net48. " +
                    $"Found: {found}. To keep using a NuGet plugin package, retarget the plugin project " +
                    "to net462, net471, or net48. A loose plugin assembly must also target a " +
                    "Dataverse-supported .NET Framework version and be strong-name-signed; " +
                    "changing the packaging alone does not make other target frameworks supported.");
            }

            return new PluginPackageMetadata(id, version, targetFramework);
        }
        catch (PpdsException)
        {
            throw;
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or XmlException)
        {
            throw new PpdsException(
                ErrorCodes.Validation.InvalidValue,
                "Plugin package content is not a valid NuGet package.",
                ex);
        }
    }
}

/// <summary>
/// Authoritative identity and deployable framework read from a NuGet plugin package.
/// </summary>
internal sealed record PluginPackageMetadata(string Id, string Version, string TargetFramework);
