using System;

namespace PPDS.Auth.Profiles;

/// <summary>
/// <see cref="ProfileStore"/> could not take its cross-process lock (<c>profiles.json.lock</c>) within its time-out,
/// usually because another PPDS command is holding it; the profiles were not read or changed. Running the command again
/// once the other command has finished succeeds. This is a local lock, not a connection.
/// </summary>
public sealed class ProfileStoreLockException : ProfileStoreException
{
    /// <summary>The error code (<c>ErrorCodes.Profile.Locked</c> in the CLI).</summary>
    public const string Code = "Profile.Locked";

    internal ProfileStoreLockException(string message, string filePath, Exception inner)
        : base(message, System.IO.Path.GetFullPath(filePath), inner)
    {
    }

    /// <summary>The error code: <see cref="Code"/>.</summary>
    public override string ErrorCode => Code;
}
