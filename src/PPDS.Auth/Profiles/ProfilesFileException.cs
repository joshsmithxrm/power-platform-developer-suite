using System;
using System.Text.Json;

namespace PPDS.Auth.Profiles;

/// <summary>
/// The profiles file exists but PPDS cannot read it: it is empty, cut short, not valid JSON, or not in the profile
/// format. The message names the file by its full path and says what to do. The file is left where it is, unchanged.
/// </summary>
/// <remarks>
/// <see cref="ProfileStore"/> throws it from every load and every change, so nothing writes over a file it could not
/// read. Before, a file that could not be parsed was taken for the old v1 format and deleted, losing every profile
/// (#2001). Each surface reports it with <see cref="ErrorCode"/>.
/// </remarks>
public sealed class ProfilesFileException : Exception
{
    /// <summary>The error code every surface reports (<c>ErrorCodes.Validation.ProfilesFileInvalid</c> in the CLI).</summary>
    public const string Code = "Validation.ProfilesFileInvalid";

    private ProfilesFileException(string message, string filePath, Exception inner)
        : base(message, inner)
    {
        FilePath = filePath;
    }

    /// <summary>The error code: <see cref="Code"/>.</summary>
    public string ErrorCode => Code;

    /// <summary>The full path of the profiles file.</summary>
    public string FilePath { get; }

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
