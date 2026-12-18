namespace PPDS.Cli.Tui;

/// <summary>
/// The profile a TUI tab (or one of its presenters) works under: the profile name or index it was
/// opened with and, from its first connection on, the sign-in identity that name had then.
/// </summary>
/// <remarks>
/// A profile name is only an alias: it can be deleted and given to another account, or renamed. Once
/// bound, <see cref="InteractiveSession"/> serves the binding only with that identity, following a
/// rename, and refuses it when no profile has that identity any more, so a tab never goes on working
/// as a different account than the one it connected with (#1825). When a sign-in later records the
/// profile's own account id (HomeAccountId), the binding is moved to the identity with that id
/// (<see cref="Rebind"/>), so any further change of it is refused; <see cref="Key"/> keeps the identity
/// of the first connection, which keys the tab's providers.
/// </remarks>
internal sealed class ProfileBinding
{
    private readonly object _gate = new();
    private string? _key;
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

    /// <summary>The sign-in identity the binding is served with now, or null before the first connection.</summary>
    public string? Identity
    {
        get { lock (_gate) return _identity; }
    }

    /// <summary>The sign-in identity bound at the first connection (it keys the providers), or null before it.</summary>
    public string? Key
    {
        get { lock (_gate) return _key; }
    }

    /// <summary>Binds <paramref name="identity"/> unless an identity is already bound; returns the bound one.</summary>
    internal string Bind(string identity)
    {
        lock (_gate)
        {
            if (_identity is null)
            {
                _identity = identity;
                _key = identity;
            }

            return _identity;
        }
    }

    /// <summary>
    /// Moves the binding from <paramref name="from"/> to <paramref name="to"/> (the same account with its HomeAccountId
    /// now recorded), unless it was moved meanwhile; <see cref="Key"/> is unchanged. Returns the identity bound now.
    /// </summary>
    internal string Rebind(string from, string to)
    {
        lock (_gate)
        {
            if (string.Equals(_identity, from, StringComparison.Ordinal))
            {
                _identity = to;
            }

            return _identity ?? to;
        }
    }
}
