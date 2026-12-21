namespace PPDS.Auth.Profiles;

/// <summary>
/// A change to the profiles was refused and nothing was written: the profile it was made against was deleted, or
/// replaced by a different profile, by another PPDS process since this one read it; or the change would leave the
/// active profile pointing at no profile, or two profiles with one name.
/// </summary>
/// <remarks>
/// Profile indexes are reused (a profile created after one was deleted can get its index), so <see cref="ProfileStore"/>
/// matches a profile across a re-read by its index, its creation time and its sign-in identity. A change made against
/// one profile is never applied to another. Running the command again reads the profiles as they are now.
/// </remarks>
public sealed class ProfileConflictException : ProfileStoreException
{
    /// <summary>The error code (<c>ErrorCodes.Profile.ChangedElsewhere</c> in the CLI).</summary>
    public const string Code = "Profile.ChangedElsewhere";

    internal ProfileConflictException(string filePath, string problem)
        : base(
            $"The profiles were not changed: {problem} Another PPDS command changed the profiles file " +
            $"'{System.IO.Path.GetFullPath(filePath)}' after this one read it. Run the command again.",
            System.IO.Path.GetFullPath(filePath),
            null)
    {
    }

    /// <summary>The error code: <see cref="Code"/>.</summary>
    public override string ErrorCode => Code;
}
