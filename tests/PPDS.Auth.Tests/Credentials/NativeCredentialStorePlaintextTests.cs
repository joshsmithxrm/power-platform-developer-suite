using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using PPDS.Auth.Credentials;
using PPDS.Auth.Internal.CredentialStore;
using PPDS.Auth.Internal.CredentialStore.Linux;
using Xunit;

namespace PPDS.Auth.Tests.Credentials;

/// <summary>
/// The Linux plaintext file is chosen once, by <c>auth create --accept-cleartext-caching</c>. The commands after it open
/// the store without that choice and must still find and delete the secret, also where there is no keyring (#2490).
/// </summary>
public sealed class NativeCredentialStorePlaintextTests : IDisposable
{
    private const string App = "app-id";

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"ppds-plaintext-{Guid.NewGuid():N}");
    private readonly Keyring _keyring = new();

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LaterCommand_ReadsThePlaintextSecret(bool noKeyring)
    {
        await Create().StoreAsync(Secret("chosen"));
        _keyring.Missing = noKeyring;

        Assert.Equal("chosen", (await Later().GetAsync(App))?.ClientSecret);
        Assert.True(await Later().ExistsAsync(App));
    }

    [Fact]
    public async Task PlaintextChoice_PutsNothingInTheKeyring()
    {
        await Create().StoreAsync(Secret("chosen"));

        Assert.Empty(_keyring.Entries);
        Assert.Contains(SecretFiles(), f => File.ReadAllText(f).Contains("chosen"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LaterCommand_RemovesThePlaintextSecret(bool noKeyring)
    {
        await Create().StoreAsync(Secret("chosen"));
        _keyring.Missing = noKeyring;

        Assert.True(await Later().RemoveAsync(App));
        Assert.Empty(SecretFiles());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LaterCommand_ClearsThePlaintextSecrets(bool noKeyring)
    {
        await Create().StoreAsync(Secret("chosen"));
        await Create().StoreAsync(Secret("another", "other-app"));
        _keyring.Missing = noKeyring;

        await Later().ClearAsync();

        Assert.Empty(SecretFiles());
    }

    [Fact]
    public async Task Remove_WhenTheKeyringRefuses_DeletesThePlaintextAndSaysThatASecretMayBeLeft()
    {
        await Later().StoreAsync(Secret("keyring"));
        await Create().StoreAsync(Secret("chosen"));
        _keyring.Locked = true;

        var error = await Assert.ThrowsAsync<AuthenticationException>(() => Later().RemoveAsync(App));

        AssertSaysWhatIsLeft(error);
        Assert.Contains($"delete only the entry for the account '{App}'", error.Message);
    }

    [Fact]
    public async Task Clear_WhenTheKeyringRefuses_DeletesThePlaintextAndSaysThatASecretMayBeLeft()
    {
        await Later().StoreAsync(Secret("keyring", "other-app"));
        await Create().StoreAsync(Secret("chosen"));
        _keyring.Locked = true;

        var error = await Assert.ThrowsAsync<AuthenticationException>(() => Later().ClearAsync());

        AssertSaysWhatIsLeft(error);
        Assert.Contains("delete every entry named 'https://ppds.credentials'", error.Message);
    }

    private void AssertSaysWhatIsLeft(AuthenticationException error)
    {
        Assert.Equal("Auth.CredentialStoreFailure", error.ErrorCode);
        Assert.Contains("plain-text file was deleted", error.Message);
        Assert.Contains("a secret may still be in it", error.Message);
        Assert.Contains("If you never saved a secret in the keyring on this computer, there is nothing left to do.", error.Message);
        Assert.Contains("The keyring is locked", error.Message);
        Assert.Empty(SecretFiles());
        Assert.NotEmpty(_keyring.Entries);
    }

    [Fact]
    public async Task RemoveAndClear_TakeTheSecretFromBothPlaces()
    {
        await Later().StoreAsync(Secret("keyring"));
        await Create().StoreAsync(Secret("chosen"));
        Assert.True(await Later().RemoveAsync(App));
        Assert.Empty(SecretFiles());
        Assert.Empty(_keyring.Entries);

        await Later().StoreAsync(Secret("keyring"));
        await Create().StoreAsync(Secret("chosen", "other-app"));
        await Later().ClearAsync();
        Assert.Empty(SecretFiles());
        Assert.Empty(_keyring.Entries);
    }

    [Fact]
    public async Task StoringWithoutTheChoice_MovesTheSecretToTheKeyring()
    {
        await Create().StoreAsync(Secret("old"));

        await Later().StoreAsync(Secret("new"));

        Assert.Equal("new", (await Later().GetAsync(App))?.ClientSecret);
        Assert.Empty(SecretFiles());
    }

    [Fact]
    public async Task TakingBackAPlaintextSecret_KeepsTheEarlierOneInTheKeyring()
    {
        await Later().StoreAsync(Secret("working"));
        var create = Create();
        await create.StoreAsync(Secret("mistyped"));

        Assert.True(await create.RemoveAsync(App));

        Assert.Equal("working", (await Later().GetAsync(App))?.ClientSecret);
    }

    [Fact]
    public async Task WithoutTheChoice_AMissingKeyringIsAnErrorAndNothingIsWrittenInPlaintext()
    {
        _keyring.Missing = true;

        AssertSaysWhatToInstall(await Assert.ThrowsAsync<AuthenticationException>(() => Later().StoreAsync(Secret("secret"))));
        AssertSaysWhatToInstall(await Assert.ThrowsAsync<AuthenticationException>(() => Later().GetAsync(App)));
        AssertSaysWhatToInstall(await Assert.ThrowsAsync<AuthenticationException>(() => Later().ExistsAsync(App)));
        var notRemoved = await Assert.ThrowsAsync<AuthenticationException>(() => Later().RemoveAsync(App));
        AssertSaysWhatToInstall(notRemoved, offersPlaintext: false);
        Assert.Contains($"may still be there. If you never saved one there, there is nothing left to do. ", notRemoved.Message);
        Assert.Contains($"delete the entry for the account '{App}'", notRemoved.Message);
        Assert.False(Directory.Exists(_root));
    }

    /// <summary>The runtime's message is ten lines of paths and never says what to install (#2547).</summary>
    private static void AssertSaysWhatToInstall(AuthenticationException error, bool offersPlaintext = true)
    {
        Assert.Equal("Auth.CredentialStoreFailure", error.ErrorCode);
        Assert.Contains("libsecret-1-0 (Debian, Ubuntu)", error.Message);
        Assert.Contains("libsecret (Fedora)", error.Message);
        // Not after a removal: the profile is gone by then, so nobody wants to create it.
        Assert.Equal(offersPlaintext, error.Message.Contains("--accept-cleartext-caching"));
        Assert.DoesNotContain("Unable to load", error.Message);
        Assert.IsType<DllNotFoundException>(error.InnerException);
        Assert.True(PPDS.Internal.InteractiveSignInGuard.IsFinalSignInFailure(error), "trying again does not install it");
    }

    /// <summary>Without libsecret nothing can be in a keyring, so there is nothing to report.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Clear_WithoutAKeyring_Succeeds_WithOrWithoutAPlaintextSecret(bool hasPlaintextSecret)
    {
        _keyring.Missing = true;
        if (hasPlaintextSecret)
            await Create().StoreAsync(Secret("chosen"));

        await Later().ClearAsync();

        Assert.Empty(SecretFiles());
    }

    [Fact]
    public async Task Clear_WhereNoPlaintextStoreExists_ReportsAMissingLibrary()
    {
        _keyring.Missing = true;

        await Assert.ThrowsAsync<DllNotFoundException>(() => new NativeCredentialStore(false, _keyring).ClearAsync());
    }

    private NativeCredentialStore Create() => new(true, _keyring, new PlaintextCredentialStore("test", _root));

    private NativeCredentialStore Later() => new(false, _keyring, new PlaintextCredentialStore("test", _root));

    private static StoredCredential Secret(string value, string app = App) => new() { ApplicationId = app, ClientSecret = value };

    private string[] SecretFiles()
        => Directory.Exists(_root) ? Directory.GetFiles(_root, "*", SearchOption.AllDirectories) : [];

    /// <summary>
    /// A keyring in memory. When <see cref="Missing"/>, every call fails as it does without libsecret. When
    /// <see cref="Locked"/>, it is there and refuses.
    /// </summary>
    private sealed class Keyring : ICredentialStore
    {
        public Dictionary<string, string> Entries { get; } = [];

        public bool Missing { get; set; }

        public bool Locked { get; set; }

        private Dictionary<string, string> Open()
            => Missing ? throw new DllNotFoundException("Unable to load shared library 'libsecret-1.so.0'")
                : Locked ? throw new InteropException("The keyring is locked", 2)
                : Entries;

        public ICredential? Get(string service, string account)
            => Open().TryGetValue(account, out var secret) ? new Entry(account, secret) : null;

        public void AddOrUpdate(string service, string account, string secret) => Open()[account] = secret;

        public bool Remove(string service, string account) => Open().Remove(account);

        public IList<string> GetAccounts(string service) => Open().Keys.ToList();

        private sealed record Entry(string Account, string Password) : ICredential;
    }
}
