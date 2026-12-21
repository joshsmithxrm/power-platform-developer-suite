using Microsoft.Extensions.DependencyInjection;
using PPDS.Auth;
using PPDS.Auth.Profiles;
using PPDS.Cli.Commands;
using PPDS.Cli.Infrastructure;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Services.Environment;
using PPDS.Cli.Tests.TestHelpers;
using Xunit;

namespace PPDS.Cli.Tests.Infrastructure;

[Collection(EnvironmentVariableMutatingCollection.Name)]
public sealed class ProfileServiceFactoryBindingTests : IDisposable
{
    private const string A = "https://a.invalid";
    private const string B = "https://b.invalid";
    private const string Tenant = "00000000-0000-0000-0000-000000000111";
    private const string AppP = "00000000-0000-0000-0000-000000000001";
    private const string AppQ = "00000000-0000-0000-0000-000000000002";
    private const string SecretMarker = "synthetic-secret-for-1822";

    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("ppds-1822-");
    private readonly Dictionary<string, string?> _original = new();

    public ProfileServiceFactoryBindingTests()
    {
        foreach (var key in new[] { ProfilePaths.ConfigDirEnvVar, EnvironmentVariableAuth.ClientIdVar,
            EnvironmentVariableAuth.ClientSecretVar, EnvironmentVariableAuth.TenantIdVar,
            EnvironmentVariableAuth.EnvironmentUrlVar, EnvironmentVariableAuth.CloudVar })
        {
            _original.Add(key, Environment.GetEnvironmentVariable(key));
            Environment.SetEnvironmentVariable(key, null);
        }
        Environment.SetEnvironmentVariable(ProfilePaths.ConfigDirEnvVar, _directory.FullName);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EmptyStore_UnattendedTargetIsDisplayedAndConfirmed(bool singleEntryPoint)
    {
        SetAmbient(AppQ, B);
        await using var provider = singleEntryPoint
            ? await ProfileServiceFactory.CreateFromProfileAsync(null, null)
            : await ProfileServiceFactory.CreateFromProfilesAsync(null, null);
        await AssertBindingAsync(provider, B, AppQ);
    }

    [Theory]
    [InlineData("p", B, AppP, "PPDS_ENVIRONMENT_URL", "--environment")]
    [InlineData("p,q", A, AppP, "PPDS_CLIENT_ID", "--profile")]
    [InlineData("p,q", B, AppQ, "PPDS_", "--profile")]
    public async Task ConflictingAmbientInputs_RefuseFactoryCreation(
        string names, string ambientUrl, string ambientApp, string ambientSource, string explicitSource)
    {
        await SaveProfilesAsync(A);
        SetAmbient(ambientApp, ambientUrl);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => ProfileServiceFactory.CreateFromProfilesAsync(names, A));
        Assert.Contains(ambientSource, error.Message);
        Assert.Contains(explicitSource, error.Message);
        Assert.DoesNotContain(SecretMarker, error.Message);
    }

    [Fact]
    public async Task MissingLaterMember_IsRejectedEvenWithCompleteAmbientCredentials()
    {
        await SaveProfilesAsync(A);
        SetAmbient(AppP, A);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => ProfileServiceFactory.CreateFromProfilesAsync("p,absent", A));
        Assert.Contains("absent", error.Message);
    }

    [Theory]
    [InlineData("p,q")]
    [InlineData("q,p")]
    public async Task MixedSavedTargets_RequireAnExplicitCommonTarget(string names)
    {
        await SaveProfilesAsync(B);
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => ProfileServiceFactory.CreateFromProfilesAsync(names, null));
        await using var provider = await ProfileServiceFactory.CreateFromProfilesAsync(names, A);
        await AssertBindingAsync(provider, A, AppP, AppQ);
    }

    [Fact]
    public async Task NamedPool_RetainsItsBindingWhenTheAmbientTargetChanges()
    {
        await SaveProfilesAsync(A);
        await using var provider = await ProfileServiceFactory.CreateFromProfilesAsync("p,q", null);
        SetAmbient(AppQ, B);
        await AssertBindingAsync(provider, A, AppP, AppQ);
    }

    [Theory]
    [InlineData("", false)]
    [InlineData("  ", true)]
    [InlineData(",", false)]
    [InlineData(",", true)]
    [InlineData("p,", false)]
    [InlineData(",p", false)]
    [InlineData("p, ,q", false)]
    [InlineData("[1] q", false)]
    public async Task ExplicitMalformedSelector_CannotFallBack(string names, bool singleEntryPoint)
    {
        await SaveProfilesAsync(A);
        SetAmbient(AppP, A);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => singleEntryPoint
            ? ProfileServiceFactory.CreateFromProfileAsync(names, A)
            : ProfileServiceFactory.CreateFromProfilesAsync(names, A));
        Assert.Contains("--profile", error.Message);
    }

    [Fact]
    public async Task SameHostDifferentOrganizationPath_IsAConflict()
    {
        await SaveProfilesAsync(A);
        SetAmbient(AppP, A + ":8443/org-b");
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ProfileServiceFactory.CreateFromProfilesAsync("p", A + ":8443/org-a"));
    }

    private static async Task AssertBindingAsync(ServiceProvider provider, string target, params string[] actors)
    {
        var info = provider.GetRequiredService<ResolvedConnectionInfo>();
        var confirmation = provider.GetRequiredService<IEnvironmentConfirmationService>();
        Assert.Equal(target, info.EnvironmentUrl);
        Assert.Equal(target, confirmation.Context.EnvironmentUrl);

        // Exercise the command header and real DI guard. Pool activation opens SDK connections.
        using var output = new StringWriter();
        var previous = Console.Error;
        try
        {
            Console.SetError(output);
            ConsoleHeader.WriteConnectedAs(info);
        }
        finally
        {
            Console.SetError(previous);
        }
        var header = output.ToString();
        Assert.Contains(target, header);
        Assert.DoesNotContain(SecretMarker, header);
        foreach (var actor in actors)
        {
            Assert.Contains(actor, header);
            Assert.Contains(actor, confirmation.Context.ProfileIdentity);
        }
        await confirmation.EnsureConfirmedAsync("fixture", target);
        var error = await Assert.ThrowsAsync<PpdsException>(
            () => confirmation.EnsureConfirmedAsync("fixture", target == A ? B : A));
        Assert.Equal(EnvironmentConfirmationErrorCodes.TargetMismatch, error.ErrorCode);
    }

    private static async Task SaveProfilesAsync(string secondUrl)
    {
        var collection = new ProfileCollection();
        void Add(string name, int index, string app, string url) =>
            collection.Add(new AuthProfile
            {
                Name = name, Index = index, ApplicationId = app, TenantId = Tenant,
                AuthMethod = AuthMethod.ClientSecret, Environment = EnvironmentInfo.Create(url, "Sandbox")
            }, setAsActive: index == 1);

        Add("p", 1, AppP, A);
        Add("q", 2, AppQ, secondUrl);
        using var store = new ProfileStore();
        await store.SaveAsync(collection);
    }

    private static void SetAmbient(string app, string url)
    {
        Environment.SetEnvironmentVariable(EnvironmentVariableAuth.ClientIdVar, app);
        Environment.SetEnvironmentVariable(EnvironmentVariableAuth.ClientSecretVar, SecretMarker);
        Environment.SetEnvironmentVariable(EnvironmentVariableAuth.TenantIdVar, Tenant);
        Environment.SetEnvironmentVariable(EnvironmentVariableAuth.EnvironmentUrlVar, url);
    }

    public void Dispose()
    {
        foreach (var (key, value) in _original)
            Environment.SetEnvironmentVariable(key, value);
        _directory.Delete(recursive: true);
    }
}
