using System.Globalization;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Plugins.Models;
using PPDS.Cli.Plugins.Registration;

namespace PPDS.Cli.Services.Plugins;

/// <summary>
/// The rule for pairing a configured step image with a stored image on the same step. Deploy
/// (update-versus-create counting), image pruning, diff, the version 2.0 post-deploy verification,
/// the legacy preservation advisory and extraction merge all use it, so a case-only difference is
/// never "the same image" to one of them and "missing plus orphaned" to another.
/// </summary>
/// <remarks>
/// <para>
/// Deploy's write path locates the row to update with a Dataverse <c>Equal</c> condition on <c>name</c>. Dataverse
/// finds <c>pic</c> also as <c>PIC</c>, <c>píc</c> and <c>pic </c>, but not as <c> pic</c> (observed in a live
/// environment, #1666). So names are compared here without case, accents, character width and trailing spaces. A
/// narrower rule would let two configured images overwrite one row, and list a row as an orphan that deploy writes to.
/// Deploy writes the configured name to the row it finds, and diff reports such a difference as a <c>name</c> change.
/// </para>
/// <para>
/// Dataverse can still treat names as equal that differ here, such as a dotless i. The write path refuses a row
/// whose name differs under this rule (<see cref="Same"/>) and does not overwrite it.
/// </para>
/// <para>
/// Configured names on one step that collide under this rule are rejected before any connection
/// (<see cref="EnsureUniqueConfigured"/>). Stored names that collide with a configured name cannot be
/// paired: diff reports them as incomplete and pruning refuses its plan. Only the write path must still
/// choose a row when several stored rows match; it prefers the exact-case row, otherwise the earliest
/// created (then lowest ID), and writes the configured name to it.
/// </para>
/// </remarks>
internal static class PluginImageNames
{
    /// <summary>Comparer for configured-to-stored image name pairing.</summary>
    internal static readonly IEqualityComparer<string?> Comparer = new DataverseTextComparer();

    /// <summary>What <see cref="Comparer"/> ignores, for messages.</summary>
    internal const string Ignoring = "ignoring case, accents and trailing spaces";

    /// <summary>True when the two names identify the same image on a step.</summary>
    internal static bool Same(string? first, string? second) => Comparer.Equals(first, second);

    /// <summary>
    /// Rejects a file whose step configures image names that are equal under <see cref="Comparer"/>:
    /// every such entry would be written to the same stored image.
    /// </summary>
    /// <param name="assembly">The configured assembly.</param>
    /// <param name="extracted">
    /// True when the images come from freshly extracted plugin attributes rather than a registration file, so the
    /// message points at the source code.
    /// </param>
    internal static void EnsureUniqueConfigured(PluginAssemblyConfig assembly, bool extracted = false)
    {
        foreach (var type in assembly.Types)
        foreach (var step in type.Steps)
        {
            if (step.Images is null) continue;
            var collisions = step.Images.Where(i => !string.IsNullOrWhiteSpace(i?.Name))
                .GroupBy(i => i.Name, Comparer).Where(g => g.Count() > 1).ToList();
            if (collisions.Count == 0) continue;
            var names = string.Join("; ", collisions.Select(g => string.Join(", ", g.Select(i => $"'{i.Name}'"))));
            var source = extracted ? "the plugin's [PluginImage] attributes" : "the registration file";
            // Same-named pre and post images are the usual cause; one image of type Both covers both.
            var mixedTypes = collisions.Any(g => g.Select(i => TryImageType(i.ImageType)).Distinct().Count() > 1);
            throw new PpdsException(ErrorCodes.Validation.InvalidValue,
                $"Step '{PluginStepMatcher.ResolveConfigName(type, step)}' (type '{type.TypeName}', assembly '{assembly.Name}') " +
                $"in {source} has image names that are equal {Ignoring}: {names}. Image names must be unique on a step " +
                "in that way, because every such entry would be written to the same stored image. " +
                (mixedTypes
                    ? "To register one image as both the pre-image and the post-image, use a single entry with imageType \"Both\"; " +
                      "otherwise give each image its own name. "
                    : "Rename or remove the duplicates. ") +
                $"Nothing was changed.");
        }
    }

    private static string? TryImageType(string? value)
    {
        try { return PluginRegistrationNormalizer.NormalizeImageType(value); }
        catch (PpdsException) { return value; }
    }

    private sealed class DataverseTextComparer : IEqualityComparer<string?>
    {
        private static readonly StringComparer Text = CultureInfo.InvariantCulture.CompareInfo.GetStringComparer(
            CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace | CompareOptions.IgnoreWidth | CompareOptions.IgnoreKanaType);

        public bool Equals(string? x, string? y) => Text.Equals(x?.TrimEnd(' '), y?.TrimEnd(' '));

        public int GetHashCode(string? obj) => obj is null ? 0 : Text.GetHashCode(obj.TrimEnd(' '));
    }
}
