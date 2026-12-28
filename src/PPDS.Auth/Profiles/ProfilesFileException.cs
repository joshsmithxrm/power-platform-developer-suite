using System;
using System.Text.Json;

namespace PPDS.Auth.Profiles;

/// <summary>
/// The profiles file exists but PPDS cannot read it: it is empty, cut short, not valid JSON, or not in the profile
/// format; or a newer PPDS wrote it and this one would have to change it. The message names the file by its full path and
/// says what to do. The file is left where it is, unchanged.
/// </summary>
/// <remarks>
/// <see cref="ProfileStore"/> throws it from every load and every change, so nothing writes over a file it could not
/// read. Before, a file that could not be parsed was taken for the old v1 format and deleted, losing every profile
/// (#2001).
/// </remarks>
public sealed class ProfilesFileException : ProfileStoreException
{
    /// <summary>The error code (<c>ErrorCodes.Validation.ProfilesFileInvalid</c> in the CLI).</summary>
    public const string Code = "Validation.ProfilesFileInvalid";

    private ProfilesFileException(string message, string filePath, Exception? inner)
        : base(message, filePath, inner)
    {
    }

    /// <summary>The error code: <see cref="Code"/>.</summary>
    public override string ErrorCode => Code;

    /// <summary>Builds the exception for a change to a file that a newer PPDS wrote in format <paramref name="version"/>.</summary>
    internal static ProfilesFileException Newer(string filePath, int version)
    {
        var fullPath = System.IO.Path.GetFullPath(filePath);
        return new ProfilesFileException(
            $"The profiles file '{fullPath}' was written by a newer version of PPDS (file version {version}; this one writes " +
            $"{ProfileStore.CurrentVersion}). Saving it here would lose what only the newer version stores, so nothing was changed. " +
            "Update PPDS, then run the command again.",
            fullPath, null);
    }

    /// <summary>Builds the exception for a failed read of <paramref name="filePath"/> whose content is <paramref name="text"/>.</summary>
    internal static ProfilesFileException From(string filePath, string text, JsonException failure)
    {
        var fullPath = System.IO.Path.GetFullPath(filePath);
        var problem = string.IsNullOrWhiteSpace(text)
            ? "it is empty"
            : failure.LineNumber is { } line
                ? $"it is not a valid profiles file (the problem is at line {line + 1})"
                : "it is not a valid profiles file";

        var message =
            $"The profiles file '{fullPath}' cannot be read: {problem}. PPDS has not changed or deleted it. " +
            "Correct the file by hand or restore it from a backup, then run the command again. " +
            "To start again without profiles instead, move the file out of that folder and create profiles with 'ppds auth create'.";
        return new ProfilesFileException(message, fullPath, failure);
    }
}
