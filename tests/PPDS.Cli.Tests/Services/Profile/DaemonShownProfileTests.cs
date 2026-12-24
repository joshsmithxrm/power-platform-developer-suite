using System.Reflection;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using PPDS.Auth.Credentials;
using PPDS.Auth.Profiles;
using PPDS.Cli.Commands.Serve.Handlers;
using PPDS.Cli.Infrastructure;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Services.Profile;
using PPDS.Cli.Tests.TestHelpers;
using StreamJsonRpc;
using Xunit;
using EnvironmentInfo = PPDS.Auth.Profiles.EnvironmentInfo;

namespace PPDS.Cli.Tests.Services.Profile;

/// <summary>
/// #2156: a request for a profile the user was shown, named as <c>&lt;name or [N]&gt;#&lt;identity&gt;</c>, never acts on
/// the profile that has its name or index by then. Real profile store and profile service on a file of their own; only the
/// credential store and the connection pools are fakes.
/// </summary>
[Trait("Category", "Unit")]
public sealed class DaemonShownProfileTests : IDisposable
{
    private const string Url = "https://dev.crm.dynamics.com";
    private static readonly DateTimeOffset Created = DateTimeOffset.Parse("2026-01-01T00:00:00Z");

    private readonly string _dir = Directory.CreateTempSubdirectory("ppds-2156-").FullName;
    private readonly ProfileStore _store;
    private readonly Mock<ISecureCredentialStore> _credentials = new();
    private readonly Mock<IDaemonConnectionPoolManager> _pools = new();
    private readonly ServiceProvider _services;
    private readonly RpcMethodHandler _daemon;

    public DaemonShownProfileTests()
    {
        _store = new ProfileStore(ProfilesPath);
        _services = new ServiceCollection()
            .AddSingleton(_store)
            .AddSingleton<IProfileService>(new ProfileService(_store, NullLogger<ProfileService>.Instance, () => _credentials.Object))
            .AddUnprotectedEnvironments()
            .BuildServiceProvider();
        _daemon = new RpcMethodHandler(_pools.Object, _services);
    }

    private string ProfilesPath => Path.Combine(_dir, "profiles.json");

    public void Dispose()
    {
        _daemon.Dispose();
        _services.Dispose();
        _store.Dispose();
        Directory.Delete(_dir, recursive: true);
    }

    private static AuthProfile App(string? name, string application, int minutes) => new()
    {
        Name = name, AuthMethod = AuthMethod.ClientSecret, TenantId = "tenant", ApplicationId = application,
        CreatedAt = Created.AddMinutes(minutes), Environment = EnvironmentInfo.Create(Url, "Dev")
    };

    /// <summary>Another PPDS process changes the file.</summary>
    private async Task ElsewhereAsync(Action<ProfileCollection> change)
    {
        using var other = new ProfileStore(ProfilesPath);
        var profiles = await other.LoadAsync();
        change(profiles);
        await other.SaveAsync(profiles);
    }

    /// <summary>Saves "keep" and the second profile, and returns the second one as the extension names it.</summary>
    private async Task<string> ShowSecondAsync(string? name)
    {
        await ElsewhereAsync(profiles =>
        {
            profiles.Add(App("keep", "app-keep", 0));
            profiles.Add(App(name, "app-shown", 1));
        });
        var shown = (await _daemon.AuthListAsync(CancellationToken.None)).Profiles.Single(p => p.Index == 2);
        return $"{shown.Name ?? "[2]"}#{shown.ProfileIdentity}";
    }

    private static void Replace(ProfileCollection profiles, string? name)
    {
        profiles.RemoveByIndex(2);
        profiles.Add(App(name, "app-new", 5));
        profiles.GetByIndex(2)!.ApplicationId.Should().Be("app-new", "the new account takes over the number");
    }

    [Fact]
    public async Task ACreatedProfile_IsNamedByTheIdentityThatTheListShows()
    {
        await ElsewhereAsync(profiles => profiles.Add(App("new", "app-new", 1)));
        var saved = (await _store.LoadAsync(CancellationToken.None)).GetByIndex(1)!;
        var service = new Mock<IProfileService>();
        service.Setup(s => s.CreateProfileAsync(It.IsAny<ProfileCreateRequest>(), It.IsAny<Action<DeviceCodeInfo>?>(),
                It.IsAny<Func<Action<DeviceCodeInfo>?, PreAuthDialogResult>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ProfileSummary.FromAuthProfile(saved, isActive: true));
        await using var services = new ServiceCollection().AddSingleton(_store).AddSingleton(service.Object).BuildServiceProvider();
        using var daemon = new RpcMethodHandler(_pools.Object, services);

        var created = await daemon.ProfilesCreateAsync("ClientSecret", name: "new");

        var listed = (await daemon.AuthListAsync(CancellationToken.None)).Profiles.Single();
        created.ProfileIdentity.Should().NotBeNullOrEmpty().And.Be(listed.ProfileIdentity);
    }

    [Fact]
    public async Task AFailedSignInForANewProfile_ReachesTheClientWithACodeAndWithoutAStackTrace()
    {
        var service = new Mock<IProfileService>();
        service.Setup(s => s.CreateProfileAsync(It.IsAny<ProfileCreateRequest>(), It.IsAny<Action<DeviceCodeInfo>?>(),
                It.IsAny<Func<Action<DeviceCodeInfo>?, PreAuthDialogResult>?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new Microsoft.Identity.Client.MsalServiceException("invalid_grant", "AADSTS50105: Not assigned.", 400));
        await using var services = new ServiceCollection().AddSingleton(_store).AddSingleton(service.Object).BuildServiceProvider();
        using var daemon = new RpcMethodHandler(_pools.Object, services);

        var failed = await FluentActions.Awaiting(() => daemon.ProfilesCreateAsync("DeviceCode")).Should().ThrowAsync<RpcException>();

        failed.Which.StructuredErrorCode.Should().Be(ErrorCodes.Auth.InvalidCredentials);
        failed.Which.Message.Should().Be("AADSTS50105: Not assigned.");
        failed.Which.InnerException.Should().BeNull();
    }

    [Fact]
    public async Task TwoProfilesWithOneIdentity_AreNotTakenForARemovedOne()
    {
        var shown = await ShowSecondAsync("dev");
        await ElsewhereAsync(profiles => profiles.Add(App("copy", "app-shown", 1)));

        var refused = await FluentActions.Awaiting(() => Send("profiles/delete", shown)).Should().ThrowAsync<RpcException>();

        refused.Which.Message.Should().StartWith("Two saved profiles are the same as 'dev'");
        (await _store.LoadAsync(CancellationToken.None)).All.Should().HaveCount(3);
    }

    private Task Send(string method, string profile) => method switch
    {
        "profiles/delete" => _daemon.ProfilesDeleteAsync(name: profile),
        "profiles/rename" => _daemon.ProfilesRenameAsync(profile, "renamed"),
        "profiles/invalidate" => _daemon.ProfilesInvalidateAsync(profile),
        "auth/select" => _daemon.AuthSelectAsync(name: profile),
        "env/list" => _daemon.EnvListAsync(profileName: profile),
        "env/select" => _daemon.EnvSelectAsync(Url, profile),
        "environmentVariables/set" => _daemon.EnvironmentVariablesSetAsync("ppds_setting", "value", Url, profile),
        _ => throw new ArgumentOutOfRangeException(nameof(method)),
    };

    public static TheoryData<string, string?> MethodsAndNames()
    {
        var data = new TheoryData<string, string?>();
        foreach (var method in new[]
                 {
                     "profiles/delete", "profiles/rename", "profiles/invalidate", "auth/select", "env/list", "env/select",
                     "environmentVariables/set"
                 })
        {
            data.Add(method, "dev");
            data.Add(method, null);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(MethodsAndNames))]
    public async Task AProfileReplacedElsewhere_IsNotActedOn(string method, string? name)
    {
        var shown = await ShowSecondAsync(name);
        await ElsewhereAsync(profiles => Replace(profiles, name));
        var file = await File.ReadAllBytesAsync(ProfilesPath);

        var refusal = (await FluentActions.Awaiting(() => Send(method, shown)).Should().ThrowAsync<RpcException>()).Which;

        refusal.StructuredErrorCode.Should().Be(ErrorCodes.Profile.ChangedElsewhere, "an authentication error would offer to sign in again");
        refusal.Message.Should().Contain($"'{name ?? "[2]"}'").And.NotContain("#", "the identity is no text for a user");
        (await File.ReadAllBytesAsync(ProfilesPath)).Should().Equal(file);
        _credentials.VerifyNoOtherCalls();
        _pools.Verify(p => p.GetOrCreateCurrentServiceProviderAsync(It.IsAny<AuthProfile>(), It.IsAny<string>(),
            It.IsAny<Action<PPDS.Auth.Credentials.DeviceCodeInfo>?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    /// <summary>
    /// Every daemon method that takes a profile. New ones are found by themselves. `query/validate` only parses text.
    /// </summary>
    public static TheoryData<string, string?> EveryMethodWithAProfile()
    {
        var data = new TheoryData<string, string?>();
        foreach (var method in typeof(RpcMethodHandler).GetMethods()
                     .Where(m => m.GetParameters().Any(p => p.Name == "profileName" || p.ParameterType.GetProperty("ProfileName") != null))
                     .Select(m => m.GetCustomAttribute<JsonRpcMethodAttribute>()?.Name)
                     .Where(name => name is not null and not "query/validate")
                     .Order())
        {
            data.Add(method!, "dev");
            data.Add(method!, null);
        }

        return data;
    }

    /// <summary>
    /// #2036: a panel that is still open on a replaced profile. Each call is valid, so only the profile can end it: another
    /// refusal has another code.
    /// </summary>
    [Theory]
    [MemberData(nameof(EveryMethodWithAProfile))]
    public async Task AProfileReplacedElsewhere_IsRefusedByEveryMethod(string method, string? name)
    {
        var shown = await ShowSecondAsync(name);
        await ElsewhereAsync(profiles => Replace(profiles, name));
        var target = typeof(RpcMethodHandler).GetMethods().Single(m => m.GetCustomAttribute<JsonRpcMethodAttribute>()?.Name == method);
        var arguments = target.GetParameters().Select(p => p.Name == "name" && p.HasDefaultValue ? null : Argument(p.ParameterType, p.Name!, shown)).ToArray();

        var refusal = (await FluentActions.Awaiting(() => (Task)target.Invoke(_daemon, arguments)!).Should().ThrowAsync<RpcException>()).Which;

        refusal.StructuredErrorCode.Should().Be(ErrorCodes.Profile.ChangedElsewhere, refusal.Message);
        _pools.Verify(p => p.GetOrCreateCurrentServiceProviderAsync(It.IsAny<AuthProfile>(), It.IsAny<string>(),
            It.IsAny<Action<PPDS.Auth.Credentials.DeviceCodeInfo>?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    /// <summary>Every daemon method and each parameter of it that names a profile or an environment.</summary>
    public static TheoryData<string, string> EveryTargetParameter()
    {
        var data = new TheoryData<string, string>();
        foreach (var method in typeof(RpcMethodHandler).GetMethods())
        {
            // It only parses text.
            if (method.GetCustomAttribute<JsonRpcMethodAttribute>()?.Name is not { } name || name is "query/validate")
                continue;
            foreach (var parameter in new[] { "profileName", "environmentUrl" })
            {
                if (method.GetParameters().Any(p => p.Name == parameter || IsRequest(p.ParameterType) && p.ParameterType.GetProperty(ToPascal(parameter)) != null))
                    data.Add(name, parameter);
            }
        }

        return data;
    }

    /// <summary>#2062: a blank value is one whose name got lost. It must not mean the active profile or the saved environment.</summary>
    [Theory]
    [MemberData(nameof(EveryTargetParameter))]
    public async Task ABlankTarget_IsRefusedByEveryMethod(string method, string parameter)
    {
        await ShowSecondAsync("dev");
        var file = await File.ReadAllBytesAsync(ProfilesPath);
        var target = typeof(RpcMethodHandler).GetMethods().Single(m => m.GetCustomAttribute<JsonRpcMethodAttribute>()?.Name == method);

        foreach (var blank in new[] { "", "  " })
        {
            var arguments = target.GetParameters()
                .Select(p => p.Name == parameter ? blank
                    : p.Name == "name" && p.HasDefaultValue ? null
                    : Argument(p.ParameterType, p.Name!, "dev")).ToArray();
            foreach (var request in arguments.Where(a => a is not null && IsRequest(a.GetType())))
                request!.GetType().GetProperty(ToPascal(parameter))?.SetValue(request, blank);

            var refusal = (await FluentActions.Awaiting(() => (Task)target.Invoke(_daemon, arguments)!).Should().ThrowAsync<RpcException>()).Which;

            refusal.StructuredErrorCode.Should().BeOneOf([ErrorCodes.Validation.InvalidArguments, ErrorCodes.Validation.RequiredField], refusal.Message);
            refusal.Message.Should().StartWith($"The '{parameter}' parameter ");
        }

        (await File.ReadAllBytesAsync(ProfilesPath)).Should().Equal(file);
        _credentials.VerifyNoOtherCalls();
        _pools.VerifyNoOtherCalls();
    }

    /// <summary>Leaving both out still means the active profile and its saved environment.</summary>
    [Fact]
    public async Task AMissingTarget_IsTheActiveProfileAndItsEnvironment()
    {
        await ShowSecondAsync("dev");
        await ElsewhereAsync(profiles => profiles.SetActiveByIndex(2));

        await FluentActions.Awaiting(() => _daemon.EnvironmentVariablesSetAsync("ppds_setting", "value"))
            .Should().ThrowAsync<RpcException>("the fake pool gives no services");

        _pools.Verify(p => p.GetOrCreateCurrentServiceProviderAsync(It.Is<AuthProfile>(used => used.ApplicationId == "app-shown"), It.Is<string>(url => url.TrimEnd('/') == Url),
            It.IsAny<Action<PPDS.Auth.Credentials.DeviceCodeInfo>?>(), It.IsAny<CancellationToken>()), Times.Once);
        _pools.VerifyNoOtherCalls();
    }

    private static bool IsRequest(Type type) => type.Name.EndsWith("Request", StringComparison.Ordinal);

    private static string ToPascal(string parameter) => char.ToUpperInvariant(parameter[0]) + parameter[1..];

    /// <summary>A value that passes the checks a method makes before it looks for its profile.</summary>
    private static object? Argument(Type type, string name, string profile)
    {
        type = Nullable.GetUnderlyingType(type) ?? type;
        if (name.Equals("profileName", StringComparison.OrdinalIgnoreCase)) return profile;
        if (name.Equals("environmentUrl", StringComparison.OrdinalIgnoreCase)) return Url;
        switch (name.ToLowerInvariant())
        {
            case "authmethod": return "DeviceCode";
            case "columntype": return "String";
            case "datetimebehavior": return "DateOnly";
            case "level": return "Off";
            case "content": return "AAAA";
            // Optional, and refused beside another argument or with a value of another form.
            case "profileidentity" or "format" or "olderthandays" or "filter": return null;
        }

        if (type == typeof(string)) return "00000000-0000-0000-0000-000000000001";
        if (type == typeof(CancellationToken)) return CancellationToken.None;
        if (type == typeof(int)) return 1;
        if (type == typeof(bool)) return false;
        if (type.IsArray)
        {
            var array = Array.CreateInstance(type.GetElementType()!, 1);
            array.SetValue(Argument(type.GetElementType()!, name, profile), 0);
            return array;
        }

        if (type.IsValueType) return Activator.CreateInstance(type);
        if (type.IsAbstract || type.IsGenericType || type.GetConstructor(Type.EmptyTypes) is null) return null;
        var value = Activator.CreateInstance(type)!;
        foreach (var property in type.GetProperties().Where(p => p.CanWrite))
        {
            if (Argument(property.PropertyType, property.Name, profile) is { } filled) property.SetValue(value, filled);
        }

        return value;
    }

    [Theory]
    [InlineData("dev")]
    [InlineData(null)]
    public async Task AProfileRenamedElsewhere_IsStillTheOneThatIsDeleted(string? name)
    {
        var shown = await ShowSecondAsync(name);
        await ElsewhereAsync(profiles =>
        {
            profiles.GetByIndex(2)!.Name = "production";
            profiles.Add(App(name ?? "other", "app-new", 5));
        });

        var response = await _daemon.ProfilesDeleteAsync(name: shown);

        response.Deleted.Should().BeTrue();
        response.ProfileName.Should().Be(name ?? "[2]");
        using var file = new ProfileStore(ProfilesPath);
        (await file.LoadAsync()).All.Select(p => p.ApplicationId).Should().BeEquivalentTo("app-keep", "app-new");
        _pools.Verify(p => p.InvalidateProfile("production"), Times.Once);
        _pools.Verify(p => p.InvalidateProfile("2"), Times.Once);
    }

    [Fact]
    public async Task ARename_DropsThePoolsOfTheOldNameAndTheIndex()
    {
        var shown = await ShowSecondAsync("dev");

        var response = await _daemon.ProfilesRenameAsync(shown, "production");

        response.PreviousName.Should().Be("dev");
        response.NewName.Should().Be("production");
        _pools.Verify(p => p.InvalidateProfile("dev"), Times.Once);
        _pools.Verify(p => p.InvalidateProfile("2"), Times.Once);
    }

    [Fact]
    public async Task AWrite_RunsAsTheProfileThatWasShown_WhateverItsNameIsNow()
    {
        var shown = await ShowSecondAsync("dev");
        await ElsewhereAsync(profiles =>
        {
            profiles.GetByIndex(2)!.Name = "production";
            profiles.Add(App("dev", "app-new", 5));
        });

        // The fake pool gives no services, so the request ends after it has chosen its profile.
        await FluentActions.Awaiting(() => Send("environmentVariables/set", shown)).Should().ThrowAsync<RpcException>();

        _pools.Verify(p => p.GetOrCreateCurrentServiceProviderAsync(It.Is<AuthProfile>(used => used.ApplicationId == "app-shown"), Url,
            It.IsAny<Action<PPDS.Auth.Credentials.DeviceCodeInfo>?>(), It.IsAny<CancellationToken>()), Times.Once);
        _pools.VerifyNoOtherCalls();
    }

    /// <summary>#2042: a profile named "2" connects as itself, not as profile 2.</summary>
    [Theory]
    [InlineData("[3]")]
    [InlineData(null)]
    public async Task AProfileNamedLikeAnotherIndex_ConnectsAsItself(string? request)
    {
        await ShowSecondAsync("dev");
        await ElsewhereAsync(profiles =>
        {
            profiles.Add(App("2", "app-number", 5));
            profiles.SetActiveByIndex(3);
        });

        await FluentActions.Awaiting(() => _daemon.EnvironmentVariablesSetAsync("ppds_setting", "value", Url, request))
            .Should().ThrowAsync<RpcException>("the fake pool gives no services");

        _pools.Verify(p => p.GetOrCreateCurrentServiceProviderAsync(It.Is<AuthProfile>(used => used.ApplicationId == "app-number"), Url,
            It.IsAny<Action<PPDS.Auth.Credentials.DeviceCodeInfo>?>(), It.IsAny<CancellationToken>()), Times.Once);
        _pools.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData("2")]
    [InlineData("[2]")]
    [InlineData("[2] dev")]
    [InlineData("dev")]
    public async Task ANameOrIndexAlone_StillSelectsItsProfile(string name)
    {
        await ShowSecondAsync("dev");

        (await _daemon.AuthSelectAsync(name: name)).Index.Should().Be(2);
    }

    [Theory]
    [InlineData("[2] alice")]
    [InlineData("dev#0123")]
    public async Task ANameThatFitsNoProfile_IsNotFound(string name)
    {
        await ShowSecondAsync("dev");

        (await FluentActions.Awaiting(() => _daemon.AuthSelectAsync(name: name)).Should().ThrowAsync<RpcException>())
            .Which.StructuredErrorCode.Should().Be(ErrorCodes.Auth.ProfileNotFound);
    }
}
