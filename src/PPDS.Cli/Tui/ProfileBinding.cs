namespace PPDS.Cli.Tui;

/// <summary>
/// The profile a TUI tab (or one of its presenters) works under: the profile name or index it was
/// opened with and, from its first connection on, the sign-in identity that name had then.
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

    /// <summary>The profile name or index this binding was created with, or null for the session default.</summary>
    public string? ProfileName { get; }

    /// <summary>The sign-in identity bound at the first connection, or null before it.</summary>
    public string? Identity => Volatile.Read(ref _identity);

    /// <summary>Binds <paramref name="identity"/> unless an identity is already bound; returns the bound one.</summary>
    internal string Bind(string identity) =>
        Interlocked.CompareExchange(ref _identity, identity, null) ?? identity;
}
