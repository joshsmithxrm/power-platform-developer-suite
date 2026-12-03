using System;

namespace PPDS.Auth.Profiles;

/// <summary>
/// A failure of <see cref="ProfileStore"/> that every surface reports with its <see cref="ErrorCode"/> and its message:
/// the profiles file cannot be read (<see cref="ProfilesFileException"/>), or a change was refused because the profile it
/// was made against was changed or replaced by another process (<see cref="ProfileConflictException"/>). In both cases
/// nothing was written.
/// </summary>
public abstract class ProfileStoreException : Exception
{
    /// <summary>Creates the exception.</summary>
    /// <param name="message">The message shown to the user; it names the file and says what to do.</param>
    /// <param name="filePath">The full path of the profiles file.</param>
    /// <param name="inner">The underlying failure, if any.</param>
    private protected ProfileStoreException(string message, string filePath, Exception? inner)
        : base(message, inner)
    {
        FilePath = filePath;
    }

    /// <summary>The error code every surface reports.</summary>
    public abstract string ErrorCode { get; }

    /// <summary>The full path of the profiles file.</summary>
    public string FilePath { get; }
}
