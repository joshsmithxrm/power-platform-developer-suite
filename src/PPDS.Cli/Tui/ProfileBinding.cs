namespace PPDS.Cli.Tui;

/// <summary>
/// The profile a TUI tab (or one of its presenters) works under: the profile name or index it was
/// opened with and the sign-in identity that name had when the tab was created (<see cref="ForTab"/>), or, for a
/// binding created by name alone, at its first connection.
/// </summary>
/// <remarks>
/// A profile name is only an alias: it can be deleted and given to another account, or renamed. Once
/// bound, <see cref="InteractiveSession"/> serves the binding only with that identity, following a
/// rename, and refuses it when no profile has that identity any more, so a tab never goes on working
/// as a different account than the one it connected with (#1825).
/// </remarks>
internal sealed class ProfileBinding
{
    private string? _identity;

    /// <summary>
    /// Creates a binding for a profile name or index; null or empty follows the session's default profile
    /// and is never bound to an identity.
    /// </summary>
    public ProfileBinding(string? profileName)
    {
        ProfileName = string.IsNullOrEmpty(profileName) ? null : profileName;
    }

    /// <summary>
    /// Creates the binding of a tab, fixed when the tab is created (#1824): bound to the sign-in identity of the
    /// profile the tab shows. A tab created when its profile could not be read has no identity and is refused once
    /// a profile exists, rather than run as whichever account the name or the session default leads to later.
    /// </summary>
    internal static ProfileBinding ForTab(TabProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        var identity = string.IsNullOrEmpty(profile.Name) ? null : profile.SignInIdentity;
        var binding = new ProfileBinding(profile.Name) { OpenedWithoutAccount = identity is null };
        if (identity is not null)
        {
            binding.Bind(identity);
        }

        return binding;
    }

    /// <summary>The profile name or index this binding was created with, or null for the session default.</summary>
    public string? ProfileName { get; }

    /// <summary>
    /// Whether this is a tab's binding created without a sign-in identity (see <see cref="ForTab"/>): it is refused
    /// whenever a profile exists.
    /// </summary>
    internal bool OpenedWithoutAccount { get; private init; }

    /// <summary>The bound sign-in identity, or null before it is bound.</summary>
    public string? Identity => Volatile.Read(ref _identity);

    /// <summary>Binds <paramref name="identity"/> unless an identity is already bound; returns the bound one.</summary>
    internal string Bind(string identity) =>
        Interlocked.CompareExchange(ref _identity, identity, null) ?? identity;
}
