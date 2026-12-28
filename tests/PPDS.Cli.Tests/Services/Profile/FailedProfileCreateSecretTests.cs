using System.CommandLine;
using Microsoft.Extensions.Logging.Abstractions;
using PPDS.Auth.Credentials;
using PPDS.Auth.Internal.CredentialStore.Linux;
using PPDS.Auth.Profiles;
using PPDS.Cli.Commands.Auth;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Services.Profile;
using PPDS.Cli.Tests.TestHelpers;
using Xunit;

namespace PPDS.Cli.Tests.Services.Profile;

/// <summary>
/// Secrets are stored under the application ID, so several profiles can share one. A create that fails, for its
/// arguments or at the sign-in, must leave the secret of the other profiles as it was. No case reaches a network.
/// </summary>
/// <remarks>
/// <c>HOME</c> points at a temporary folder, because the plain-text store is in the home folder. Only Linux has that
/// store, so elsewhere there is nothing to run: these tests must not touch a real keyring.
/// </remarks>
[Trait("Category", "Unit")]
[Collection(EnvironmentVariableMutatingCollection.Name)]
public sealed class FailedProfileCreateSecretTests : IDisposable
{
    private const string App = "22222222-2222-2222-2222-222222222222";
    private const string Tenant = "11111111-1111-1111-1111-111111111111";
    private const string FullUrl = "https://test.invalid";

    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("ppds-failed-create-");
    private readonly Dictionary<string, string?> _original = new();

    public FailedProfileCreateSecretTests()
    {
        Set("HOME", _directory.FullName);
        Set(ProfilePaths.ConfigDirEnvVar, Path.Combine(_directory.FullName, "config"));
        // With either of these set, nothing is stored at all.
        Set(CredentialProviderFactory.SpnSecretEnvVar, null);
        Set("PPDS_TEST_CLIENT_SECRET", null);

        void Set(string name, string? value)
        {
            _original[name] = System.Environment.GetEnvironmentVariable(name);
            System.Environment.SetEnvironmentVariable(name, value);
        }
    }

    public void Dispose()
    {
        foreach (var (name, value) in _original)
            System.Environment.SetEnvironmentVariable(name, value);
        _directory.Delete(recursive: true);
    }

    public static TheoryData<string?, bool> Failures => new()
    {
        { null, false },
        { "test.crm.dynamics.com", false },
        { FullUrl, true } // the sign-in fails: the certificate file is unreadable
    };

    [Theory]
    [MemberData(nameof(Failures))]
    public async Task CreateProfileAsync_ThatFails_KeepsTheSecretOfAnotherProfile(string? environment, bool certificate)
    {
        if (!OperatingSystem.IsLinux()) return;
        await StoreSecretAsync();
        using var profiles = new ProfileStore();
        var service = new ProfileService(profiles, NullLogger<ProfileService>.Instance);

        var refusal = await Assert.ThrowsAnyAsync<PpdsException>(() => service.CreateProfileAsync(new ProfileCreateRequest
        {
            Name = "Test", ApplicationId = App, TenantId = Tenant, Environment = environment, AcceptCleartextCaching = true,
            ClientSecret = certificate ? null : "mistyped",
            CertificatePath = certificate ? UnreadableCertificate() : null
        }));

        AssertReason(certificate, refusal.Message);
        await AssertSecretKeptAsync();
    }

    [Theory]
    [MemberData(nameof(Failures))]
    public async Task AuthCreate_ThatFails_KeepsTheSecretOfAnotherProfile(string? environment, bool certificate)
    {
        if (!OperatingSystem.IsLinux()) return;
        await StoreSecretAsync();
        List<string> args = ["auth", "create", "--name", "Test", "--applicationId", App, "--tenant", Tenant, "--accept-cleartext-caching"];
        args.AddRange(certificate ? ["--certificateDiskPath", UnreadableCertificate()] : ["--clientSecret", "mistyped"]);
        if (environment is not null) args.AddRange(["--environment", environment]);

        using var error = new StringWriter();
        var previous = Console.Error;
        Console.SetError(error);
        int exit;
        try
        {
            exit = await new RootCommand { AuthCommandGroup.Create() }.Parse(args).InvokeAsync();
        }
        finally
        {
            Console.SetError(previous);
        }

        Assert.NotEqual(ExitCodes.Success, exit);
        AssertReason(certificate, error.ToString());
        await AssertSecretKeptAsync();
    }

    // The create must get past every earlier check, or the secret would be kept for another reason.
    private static void AssertReason(bool certificate, string message)
        => Assert.Contains(certificate ? "Failed to load certificate" : "environment", message);

    private string UnreadableCertificate()
    {
        var path = Path.Combine(_directory.FullName, "unreadable.pfx");
        File.WriteAllText(path, "not a certificate");
        return path;
    }

    private NativeCredentialStore OpenStore()
    {
        var plaintext = new PlaintextCredentialStore("https://ppds.credentials", Path.Combine(_directory.FullName, ".gcm", "store"));
        return new NativeCredentialStore(allowCleartextFallback: true, plaintext, plaintext);
    }

    private async Task StoreSecretAsync()
    {
        using var store = OpenStore();
        await store.StoreAsync(new StoredCredential { ApplicationId = App, ClientSecret = "in-use" });
    }

    private async Task AssertSecretKeptAsync()
    {
        using var store = OpenStore();
        Assert.Equal("in-use", (await store.GetAsync(App))?.ClientSecret);
        using var profiles = new ProfileStore();
        Assert.Empty((await profiles.LoadAsync()).All);
    }
}
