using System.CommandLine;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using PPDS.Auth;
using PPDS.Auth.Profiles;
using PPDS.Cli.Commands;
using PPDS.Cli.Commands.Data;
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
            EnvironmentVariableAuth.EnvironmentUrlVar, EnvironmentVariableAuth.CloudVar,
            PPDS.Auth.Credentials.CredentialProviderFactory.SpnSecretEnvVar, "PPDS_TEST_CLIENT_SECRET" })
        {
            _original.Add(key, Environment.GetEnvironmentVariable(key));
            Environment.SetEnvironmentVariable(key, null);
        }
        Environment.SetEnvironmentVariable(ProfilePaths.ConfigDirEnvVar, _directory.FullName);
    }

    /// <summary>SQL and API requests get their own token, so the secret of the sign-in variables must reach them too (#2363).</summary>
    [Fact]
    public async Task UnattendedVariables_SignInSqlAndApiRequests()
    {
        SetAmbient(AppQ, B);
        await using var provider = await ProfileServiceFactory.CreateFromProfileAsync(null, null);

        Assert.NotNull(provider.GetRequiredService<PPDS.Dataverse.Query.ITdsQueryExecutor>());
        Assert.NotNull(provider.GetRequiredService<PPDS.Cli.Services.WebApi.IRawWebApiService>());
    }

    /// <summary>The connections commands also need an environment ID, which the variables do not give, so this sets one.</summary>
    [Fact]
    public async Task TheSecretOfTheSignInVariables_ReachesTheConnectionsCommands()
    {
        await using var with = Services(SecretMarker);
        await using var without = Services(null);

        Assert.NotNull(with.GetRequiredService<PPDS.Cli.Services.IConnectionService>());
        Assert.Throws<PPDS.Auth.Credentials.AuthenticationException>(() => without.GetRequiredService<PPDS.Cli.Services.IConnectionService>());

        static ServiceProvider Services(string? secret) => PPDS.Cli.Services.ServiceRegistration.AddCliApplicationServices(new ServiceCollection().AddLogging())
            .AddSingleton(Moq.Mock.Of<PPDS.Auth.Credentials.ISecureCredentialStore>())
            .AddSingleton(new ResolvedConnectionInfo
            {
                Profile = new AuthProfile { Name = "q", AuthMethod = AuthMethod.ClientSecret, ApplicationId = AppQ, TenantId = Tenant },
                ClientSecret = secret,
                EnvironmentUrl = B,
                EnvironmentId = "env-id"
            })
            .BuildServiceProvider();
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

    [Fact]
    public async Task SingleActiveProfile_UnattendedVariablesBindTheOtherEnvironment()
    {
        await SaveProfilesAsync();
        SetAmbient(AppQ, B);

        await using var provider = await ProfileServiceFactory.CreateFromProfileAsync(null, null);
        await AssertBindingAsync(provider, B, AppQ);
    }

    [Theory]
    [InlineData("p", B, AppP, "PPDS_ENVIRONMENT_URL", "--environment")]
    [InlineData("p,q", A, AppP, "PPDS_CLIENT_ID", "--profile")]
    [InlineData("p,q", B, AppQ, "PPDS_CLIENT_ID", "--profile")]
    public async Task ConflictingAmbientInputs_RefuseFactoryCreation(
        string names, string ambientUrl, string ambientApp, string ambientSource, string explicitSource)
    {
        await SaveProfilesAsync(A);
        SetAmbient(ambientApp, ambientUrl);
        var error = await AssertRefusalAsync(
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
        await AssertRefusalAsync(
            () => ProfileServiceFactory.CreateFromProfilesAsync("p,absent", A), ErrorCodes.Auth.ProfileNotFound, ExitCodes.NotFoundError);
    }

    [Theory]
    [InlineData("p,q")]
    [InlineData("q,p")]
    public async Task MixedSavedTargets_RequireAnExplicitCommonTarget(string names)
    {
        await SaveProfilesAsync(B);
        await AssertRefusalAsync(
            () => ProfileServiceFactory.CreateFromProfilesAsync(names, null));
        await using var provider = await ProfileServiceFactory.CreateFromProfilesAsync(names, A);
        await AssertBindingAsync(provider, A, AppP, AppQ);
    }

    /// <summary>A typed or saved http address is used as https, and the user is told on stderr.</summary>
    [Theory]
    [InlineData("typed")]
    [InlineData("saved")]
    public async Task AnHttpAddress_IsUsedAsHttps_WithANotice(string where)
    {
        await SaveProfilesAsync();
        if (where == "saved")
        {
            var file = Path.Combine(_directory.FullName, "profiles.json");
            await File.WriteAllTextAsync(file, (await File.ReadAllTextAsync(file)).Replace(A, "http://a.invalid"));
        }
        EnvironmentAddress.ResetAnnounced();
        using var output = new StringWriter();
        var previous = Console.Error;
        Console.SetError(output);
        try
        {
            await using var provider = await ProfileServiceFactory.CreateFromProfileAsync("p", where == "typed" ? "http://a.invalid/" : null);
            Assert.Equal(A, provider.GetRequiredService<ResolvedConnectionInfo>().EnvironmentUrl);
            Assert.Equal(A, provider.GetRequiredService<IEnvironmentConfirmationService>().Context.EnvironmentUrl);
        }
        finally
        {
            Console.SetError(previous);
        }

        Assert.Contains($"PPDS uses {A} instead", output.ToString());
        Assert.Contains(where == "saved" ? "The environment of profile '[1] p' is saved" : "instead of the http address", output.ToString());
    }

    /// <summary>The connections commands need the environment ID, which the profile has for its own saved environment.</summary>
    [Theory]
    [InlineData(A, "env-id")]
    [InlineData("https://A.invalid/", "env-id")]
    [InlineData("http://a.invalid", "env-id")]
    [InlineData(null, "env-id")]
    [InlineData(B, null)]
    [InlineData(A + "/other", null)]
    public async Task TheUrlOfTheSavedEnvironment_KeepsItsEnvironmentId(string? typed, string? expected)
    {
        await SaveProfilesAsync(savedEnvironmentId: "env-id");

        await using var provider = await ProfileServiceFactory.CreateFromProfileAsync("p", typed);

        Assert.Equal(expected, provider.GetRequiredService<ResolvedConnectionInfo>().EnvironmentId);
    }

    /// <summary>A service principal cannot use Global Discovery, but a complete host needs no lookup.</summary>
    [Theory]
    [InlineData("dev.crm.dynamics.com", "https://dev.crm.dynamics.com")]
    [InlineData("Dev.api.crm4.dynamics.com/", "https://dev.api.crm4.dynamics.com")]
    [InlineData("dev.crm.microsoftdynamics.us", "https://dev.crm.microsoftdynamics.us")]
    public async Task ServicePrincipal_TheHostWithoutAScheme_ConnectsToItsHttpsAddress(string typed, string expected)
    {
        await SaveProfilesAsync();

        await using var provider = await ProfileServiceFactory.CreateFromProfileAsync("p", typed);

        await AssertBindingAsync(provider, expected, AppP);
    }

    [Theory]
    [InlineData("Dev")]
    [InlineData("dev.crm.dynamics.com.example.test")]
    [InlineData("example.test/dev.crm.dynamics.com")]
    public async Task ServicePrincipal_AnythingElse_IsStillRefused(string typed)
    {
        await SaveProfilesAsync();

        await Assert.ThrowsAnyAsync<NotSupportedException>(() => ProfileServiceFactory.CreateFromProfileAsync("p", typed));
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
    [InlineData("[1] q", true)]
    public async Task ExplicitMalformedSelector_CannotFallBack(string names, bool singleEntryPoint)
    {
        await SaveProfilesAsync(A);
        SetAmbient(AppP, A);
        await AssertRefusalAsync(() => singleEntryPoint
            ? ProfileServiceFactory.CreateFromProfileAsync(names, A)
            : ProfileServiceFactory.CreateFromProfilesAsync(names, A));
    }

    [Fact]
    public async Task IndexWithAnotherName_SaysThatTheyDoNotMatch()
    {
        await SaveProfilesAsync(A);
        SetAmbient(AppP, A);
        var error = await AssertRefusalAsync(() => ProfileServiceFactory.CreateFromProfileAsync("[1] q", A));
        Assert.Equal("--profile index and display name do not match.", error.Message);
    }

    [Fact]
    public async Task SameHostDifferentOrganizationPath_IsAConflict()
    {
        await SaveProfilesAsync(A);
        SetAmbient(AppP, A + ":8443/org-b");
        await AssertRefusalAsync(() =>
            ProfileServiceFactory.CreateFromProfilesAsync("p", A + ":8443/org-a"));
    }

    private static async Task<PpdsException> AssertRefusalAsync(Func<Task> bind,
        string code = ErrorCodes.Validation.InvalidArguments, int exit = ExitCodes.InvalidArguments)
    {
        var error = await Assert.ThrowsAnyAsync<PpdsException>(bind);
        Assert.Equal(code, ExceptionMapper.Map(error).Code);
        Assert.Equal(exit, ExceptionMapper.ToExitCode(error));
        Assert.DoesNotContain(SecretMarker, error.Message);
        return error;
    }

    [Fact]
    public async Task SavedTargetConflict_IdentifiesProfileAndBothUrls()
    {
        await SaveProfilesAsync(A);
        SetAmbient(AppP, B);
        var error = await AssertRefusalAsync(() => ProfileServiceFactory.CreateFromProfileAsync("p", null));
        Assert.Contains("PPDS_ENVIRONMENT_URL", error.Message);
        Assert.Contains("--profile", error.Message);
        Assert.Contains(A, error.Message);
        Assert.Contains(B, error.Message);
    }

    /// <summary>A script with an unset variable must not end up in the profile's saved environment (#2062).</summary>
    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task BlankEnvironment_IsRefused_AndNeverTheSavedOne(string blank)
    {
        await SaveProfilesAsync(A);
        var error = await AssertRefusalAsync(() => ProfileServiceFactory.CreateFromProfileAsync("p", blank));
        Assert.StartsWith("--environment was given without a value.", error.Message, StringComparison.Ordinal);

        await using var saved = await ProfileServiceFactory.CreateFromProfileAsync("p", null);
        Assert.Equal(A, saved.GetRequiredService<ResolvedConnectionInfo>().EnvironmentUrl);
    }

    [Fact]
    public async Task FriendlyNameWithUnattendedVariables_RequestsFullUrl()
    {
        SetAmbient(AppP, A);
        var error = await AssertRefusalAsync(() => ProfileServiceFactory.CreateFromProfileAsync(null, "Sandbox"));
        Assert.Contains("--environment", error.Message);
        Assert.Contains("PPDS_ENVIRONMENT_URL", error.Message);
        Assert.Contains(A, error.Message);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("p")]
    [InlineData("p,q")]
    public async Task PartialVariables_RefuseSavedProfileFallback(string? selectors)
    {
        await SaveProfilesAsync(A);
        Environment.SetEnvironmentVariable(EnvironmentVariableAuth.ClientSecretVar, SecretMarker);
        await AssertRefusalAsync(() => ProfileServiceFactory.CreateFromProfilesAsync(selectors, A),
            "Auth.IncompleteEnvironmentConfig", ExitCodes.AuthError);
    }

    [Fact]
    public async Task ActiveProfileAndExplicitSelector_BindTheirOwnTargets()
    {
        await SaveProfilesAsync(B);
        await using var active = await ProfileServiceFactory.CreateFromProfileAsync(null, null);
        await AssertBindingAsync(active, A, AppP);
        await using var named = await ProfileServiceFactory.CreateFromProfileAsync("q", null);
        await AssertBindingAsync(named, B, AppQ);

        SetAmbient(AppQ, B);
        await using var unattended = await ProfileServiceFactory.CreateFromProfileAsync(null, null);
        await AssertBindingAsync(unattended, B, AppQ);
        await using var matching = await ProfileServiceFactory.CreateFromProfileAsync("q", null);
        Assert.Equal("q", matching.GetRequiredService<ResolvedConnectionInfo>().Profile.Name);
        await AssertBindingAsync(matching, B, AppQ);
    }

    [Fact]
    public async Task DuplicatePoolIdentity_IsRejected()
    {
        await SaveProfilesAsync(A);
        await AssertRefusalAsync(() => ProfileServiceFactory.CreateFromProfilesAsync("p,[1]", A));
    }

    [Theory]
    [InlineData("text")]
    [InlineData("json")]
    public async Task Copy_TargetConflictStopsBeforeExport(string format)
    {
        SetAmbient(AppP, A);
        var schema = Path.Combine(_directory.FullName, "schema.xml");
        await File.WriteAllTextAsync(schema, "<entities/>");
        var exporterRequests = 0;
        var command = CopyCommand.Create(null, null, _ =>
        {
            exporterRequests++;
            throw new InvalidOperationException("Unexpected export");
        });
        var parsed = command.Parse(["--schema", schema, "--source-env", A, "--target-env", B,
            "--temp-dir", _directory.FullName, "--output-format", format]);
        Assert.Empty(parsed.Errors);

        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var previousOut = Console.Out;
        var previousError = Console.Error;
        try
        {
            Console.SetOut(stdout);
            Console.SetError(stderr);
            Assert.Equal(ExitCodes.InvalidArguments, await parsed.InvokeAsync());
        }
        finally
        {
            Console.SetOut(previousOut);
            Console.SetError(previousError);
        }

        Assert.Equal(0, exporterRequests);
        var message = stderr.ToString();
        if (format == "json")
        {
            using var result = JsonDocument.Parse(stdout.ToString());
            var error = result.RootElement.GetProperty("error");
            Assert.Equal(ErrorCodes.Validation.InvalidArguments, error.GetProperty("code").GetString());
            message = error.GetProperty("message").GetString()!;
        }
        Assert.Contains("--target-env", message);
        Assert.Contains("PPDS_ENVIRONMENT_URL", message);
        Assert.Contains(A, message);
        Assert.Contains(B, message);
        Assert.DoesNotContain(SecretMarker, $"{stdout}{stderr}");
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

    private static async Task SaveProfilesAsync(string? secondUrl = null, string? savedEnvironmentId = null)
    {
        var collection = new ProfileCollection();
        void Add(string name, int index, string app, string url) =>
            collection.Add(new AuthProfile
            {
                Name = name, Index = index, ApplicationId = app, TenantId = Tenant,
                AuthMethod = AuthMethod.ClientSecret, Environment = EnvironmentInfo.Create(url, "Sandbox")
            }, setAsActive: index == 1);

        Add("p", 1, AppP, A);
        collection.All.Single().Environment!.EnvironmentId = savedEnvironmentId;
        if (secondUrl != null)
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
