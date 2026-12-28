using System.IO.Compression;
using System.Xml;

namespace PPDS.Cli.Services.Solutions;

/// <summary>Reads what a solution ZIP file says about itself.</summary>
internal static class SolutionFile
{
    /// <summary>
    /// Whether the file holds a managed solution, or null when it does not say so in a way PPDS can read. Dataverse
    /// decides whether the file can be imported, so an unreadable one is no error here.
    /// </summary>
    internal static bool? IsManaged(byte[] solutionZip)
    {
        try
        {
            using var archive = new ZipArchive(new MemoryStream(solutionZip, writable: false), ZipArchiveMode.Read);
            if (archive.GetEntry("solution.xml") is not { } manifest)
            {
                return null;
            }

            using var reader = XmlReader.Create(manifest.Open(), new XmlReaderSettings { CloseInput = true });
            return reader.ReadToFollowing("Managed")
                ? reader.ReadElementContentAsString().Trim() switch { "1" => true, "0" => false, _ => null }
                : null;
        }
        catch (Exception ex) when (ex is InvalidDataException or XmlException or NotSupportedException)
        {
            return null;
        }
    }
}
