using FluentAssertions;
using Moq;
using PPDS.Auth.Profiles;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Services.Environment;
using PPDS.Cli.Tests.Services.Shared;
using Xunit;

namespace PPDS.Cli.Tests.Services.Environment;

public sealed class EnvironmentConfirmationServiceTests
{
    private const string Target = "https://org.crm.dynamics.com";

    private static (EnvironmentConfirmationService Service, Mock<IEnvironmentConfigService> Configuration) Create(
        EnvironmentType? type = EnvironmentType.Production, ProtectionLevel? protection = null,
        bool readOnly = false, EnvironmentAcknowledgementStore? store = null,
        string session = "session", string identity = "identity", string target = Target,
        IEnvironmentTypeReader? reader = null)
    {
        var config = new Mock<IEnvironmentConfigService>();
        config.Setup(x => x.GetConfigAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(type is null ? null : new EnvironmentConfig { Url = target, Type = type, Protection = protection });
        return (new EnvironmentConfirmationService(
            new InactiveFakeShakedownGuard(),
            new EnvironmentConfirmationContext(session, identity, target, readOnly), config.Object,
            store ?? new EnvironmentAcknowledgementStore(), reader), config);
    }

    [Fact]
    public async Task DuringAShakedown_EveryWriteIsRefused_EvenWhenTheEnvironmentIsConfirmed()
    {
        var service = new EnvironmentConfirmationService(
            new ActiveFakeShakedownGuard(),
            new EnvironmentConfirmationContext("session", "identity", Target),
            Mock.Of<IEnvironmentConfigService>(),
            new EnvironmentAcknowledgementStore());

        var action = () => service.EnsureConfirmedAsync("write", Target);

        (await action.Should().ThrowAsync<PpdsException>()).Which.ErrorCode.Should().Be(ErrorCodes.Safety.ShakedownActive);
    }

    [Theory]
    [InlineData(EnvironmentType.Production, null, true)]
    [InlineData(EnvironmentType.Unknown, null, true)]
    [InlineData(null, null, true)]
    [InlineData(EnvironmentType.Development, null, false)]
    [InlineData(EnvironmentType.Test, null, false)]
    [InlineData(EnvironmentType.Development, ProtectionLevel.Test, true)]
    [InlineData(EnvironmentType.Production, ProtectionLevel.Development, false)]
    public async Task PolicyMatrix(EnvironmentType? type, ProtectionLevel? protection, bool requiresConfirmation)
    {
        var (service, _) = Create(type, protection);
        var action = () => service.EnsureConfirmedAsync("write");
        if (requiresConfirmation)
        {
            (await action.Should().ThrowAsync<PpdsException>()).Which.ErrorCode.Should().Be(EnvironmentConfirmationErrorCodes.Required);
        }
        else
        {
            await action.Should().NotThrowAsync();
        }
    }

    [Theory]
    [InlineData(null, null, true)]
    [InlineData(EnvironmentType.Unknown, null, true)]
    [InlineData(EnvironmentType.Unknown, ProtectionLevel.Production, false)]
    [InlineData(EnvironmentType.Unknown, ProtectionLevel.Test, false)]
    [InlineData(EnvironmentType.Production, null, false)]
    [InlineData(EnvironmentType.Test, ProtectionLevel.Production, false)]
    public async Task RequiredMessage_GuidesUnconfiguredEnvironmentsOnly(EnvironmentType? type, ProtectionLevel? protection, bool guidance)
    {
        var (service, _) = Create(type, protection);
        var action = () => service.EnsureConfirmedAsync("write");
        var ex = (await action.Should().ThrowAsync<PpdsException>()).Which;
        ex.ErrorCode.Should().Be(EnvironmentConfirmationErrorCodes.Required);
        var shownType = type ?? EnvironmentType.Unknown;
        var shownProtection = protection ?? ProtectionLevel.Production;
        var source = type is null ? "type" : "saved type";
        var original = $"Confirm 'write' against '{Target}' ({source}: {shownType}, protection: {shownProtection}) " +
                       $"with --confirm-env {Target} or confirmEnvironment before writing.";
        ex.Message.Should().StartWith(original);
        if (guidance)
            ex.Message.Should().Be(original + (type is null
                ? " This environment has no saved type, so it is treated as Production."
                : " A saved type Unknown is treated as Production."));
        else ex.Message.Should().Be(original);

        // A caller refused for a missing confirmation is never shown how to lower the protection (#1829).
        ex.Message.Should().NotContain("env config").And.NotContain("--type");
    }

    private static Mock<IEnvironmentTypeReader> Reports(string? type)
    {
        var reader = new Mock<IEnvironmentTypeReader>();
        reader.Setup(r => r.ReadAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(type is null ? null : new ReportedEnvironment(type, [Target + "/"]));
        return reader;
    }

    [Theory]
    [InlineData("Sandbox")]
    [InlineData("Developer")]
    [InlineData("Trial")]
    public async Task WithNoSavedType_AnEnvironmentThatReportsANonProductionType_NeedsNoConfirmation(string reported)
    {
        var (service, _) = Create(type: null, reader: Reports(reported).Object);

        await service.EnsureConfirmedAsync("write");

        var protection = await service.GetProtectionAsync();
        protection.NeedsConfirmation.Should().BeFalse();
        protection.Describe().Should().Be($"(type from Dataverse: {reported}, protection: Development)");
    }

    [Theory]
    [InlineData("Production", "so the type that Dataverse reports counts.")]
    [InlineData("Default", "Dataverse reports Default, which is treated as Production.")]
    [InlineData("Teams", "Dataverse reports Teams, which is treated as Production.")]
    [InlineData("Preview", "Dataverse reports Preview, which is treated as Production.")]
    [InlineData("SomethingNew", "Dataverse reports SomethingNew, which is treated as Production.")]
    public async Task WithNoSavedType_AnyOtherReportedType_StaysProduction_AndTheRefusalSaysWhereItCameFrom(string reported, string reason)
    {
        var (service, _) = Create(type: null, reader: Reports(reported).Object);

        var refusal = (await FluentActions.Awaiting(() => service.EnsureConfirmedAsync("write")).Should().ThrowAsync<PpdsException>()).Which;

        refusal.ErrorCode.Should().Be(EnvironmentConfirmationErrorCodes.Required);
        refusal.Message.Should().Contain($"(type from Dataverse: {reported}, protection: Production)");
        refusal.Message.Should().Contain(" This environment has no saved type").And.EndWith(reason);
    }

    [Fact]
    public async Task WithNoSavedType_ATypeThatCannotBeRead_StaysProduction_AndTheRefusalSaysSo()
    {
        var (service, _) = Create(type: null, reader: Reports(null).Object);

        var refusal = (await FluentActions.Awaiting(() => service.EnsureConfirmedAsync("write")).Should().ThrowAsync<PpdsException>()).Which;

        refusal.ErrorCode.Should().Be(EnvironmentConfirmationErrorCodes.Required);
        refusal.Message.Should().EndWith(
            " This environment has no saved type, so it is treated as Production. Its type could not be read from Dataverse.");
    }

    /// <summary>To confirm an address that cannot be reached leads nowhere (#2551).</summary>
    [Fact]
    public async Task WithNoSavedType_AnEnvironmentThatCannotBeReached_IsAFailedConnection_AndStaysRefused()
    {
        var reader = new Mock<IEnvironmentTypeReader>();
        reader.Setup(r => r.ReadAsync(It.IsAny<CancellationToken>())).ThrowsAsync(
            new PPDS.Dataverse.Security.DataverseConnectionException("profile", "Failed to create seed after 3 attempts", new InvalidOperationException()));
        var (service, _) = Create(type: null, reader: reader.Object);

        var failure = (await FluentActions.Awaiting(() => service.EnsureConfirmedAsync("write")).Should().ThrowAsync<PpdsException>()).Which;

        failure.ErrorCode.Should().Be(ErrorCodes.Connection.Failed);
        ExceptionMapper.ToExitCode(failure).Should().Be(ExitCodes.ConnectionError);
        failure.Message.Should().StartWith($"Could not connect to '{Target}'. Check the address").And.NotContain("--confirm-env");
        await FluentActions.Awaiting(() => service.EnsureConfirmedAsync("write")).Should().ThrowAsync<PpdsException>();
    }

    /// <summary>What the user saved wins, also where Dataverse would say something weaker, and nothing is asked.</summary>
    [Theory]
    [InlineData(EnvironmentType.Production, null, true)]
    [InlineData(EnvironmentType.Unknown, null, true)]
    [InlineData(null, ProtectionLevel.Production, true)]
    [InlineData(null, ProtectionLevel.Test, true)]
    [InlineData(EnvironmentType.Development, null, false)]
    public async Task ASavedTypeOrProtection_Wins_AndTheEnvironmentIsNotAsked(EnvironmentType? type, ProtectionLevel? protection, bool refused)
    {
        var reader = Reports(refused ? "Sandbox" : "Production");
        var (service, configuration) = Create(reader: reader.Object);
        configuration.Setup(x => x.GetConfigAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EnvironmentConfig { Url = Target, Type = type, Protection = protection });

        var write = () => service.EnsureConfirmedAsync("write");

        if (refused)
            (await write.Should().ThrowAsync<PpdsException>()).Which.ErrorCode.Should().Be(EnvironmentConfirmationErrorCodes.Required);
        else
            await write.Should().NotThrowAsync();
        reader.Verify(r => r.ReadAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    /// <summary>Neither the type that discovery left in the file nor a word in the address lowers the protection.</summary>
    [Fact]
    public async Task ADiscoveredTypeAndTheAddress_DoNotLowerTheProtection()
    {
        const string target = "https://contoso-dev-sandbox.crm.dynamics.com";
        var (service, configuration) = Create(target: target, reader: Reports("Production").Object);
        configuration.Setup(x => x.GetConfigAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EnvironmentConfig { Url = target, DiscoveredType = "Sandbox" });

        (await FluentActions.Awaiting(() => service.EnsureConfirmedAsync("write")).Should().ThrowAsync<PpdsException>())
            .Which.ErrorCode.Should().Be(EnvironmentConfirmationErrorCodes.Required);
    }

    private const string Api = "https://org.api.crm.dynamics.com";

    /// <summary>
    /// The same environment answers at several addresses. What the user saved under one of them counts for all, whether
    /// it is a type or a protection.
    /// </summary>
    [Theory]
    [InlineData(Target, Api, EnvironmentType.Production, null)]
    [InlineData(Target, Target + "/main.aspx", EnvironmentType.Production, null)]
    [InlineData(Api, Target, EnvironmentType.Production, null)]
    [InlineData(Target + "/main.aspx", Target, EnvironmentType.Production, null)]
    [InlineData(Target + "/main.aspx", Api, EnvironmentType.Production, null)]
    [InlineData(Target + ":443", Target, EnvironmentType.Production, null)]
    [InlineData(Target, Api, EnvironmentType.Unknown, null)]
    [InlineData(Target, Api, null, ProtectionLevel.Production)]
    [InlineData(Api, Target, null, ProtectionLevel.Test)]
    [InlineData(Target + "/main.aspx", Target, null, ProtectionLevel.Production)]
    public async Task WhatIsSavedUnderAnotherAddress_ProtectsTheEnvironment(
        string saved, string given, EnvironmentType? type, ProtectionLevel? protection)
    {
        await WithStoreAsync(async store =>
        {
            await SaveAsync(store, saved, type, protection);
            var service = CreateWithStore(store, given, "Sandbox");

            var refusal = (await FluentActions.Awaiting(() => service.EnsureConfirmedAsync("write")).Should().ThrowAsync<PpdsException>()).Which;

            refusal.ErrorCode.Should().Be(EnvironmentConfirmationErrorCodes.Required);
            refusal.Message.Should().EndWith($" This is saved for {EnvironmentConfig.NormalizeUrl(saved)}, another address of the same environment.");
            if (type is not null)
                refusal.Message.Should().Contain($"(saved type: {type}, protection: Production)");
            await service.EnsureConfirmedAsync("write", given);
        });
    }

    [Fact]
    public async Task ASavedDevelopmentTypeUnderAnotherAddress_WinsOverAReportedProduction()
        => await WithStoreAsync(async store =>
        {
            await SaveAsync(store, Api, EnvironmentType.Development, null);

            await CreateWithStore(store, Target, "Production").EnsureConfirmedAsync("write");
        });

    [Fact]
    public async Task OfSeveralSavedAddresses_TheOneThatProtectsMostCounts()
        => await WithStoreAsync(async store =>
        {
            await SaveAsync(store, Target, EnvironmentType.Development, null);
            await SaveAsync(store, Target + "/other", EnvironmentType.Production, null);

            await FluentActions.Awaiting(() => CreateWithStore(store, Api, "Sandbox").EnsureConfirmedAsync("write"))
                .Should().ThrowAsync<PpdsException>();
        });

    /// <summary>Neither another environment nor an entry without a choice, such as a label, changes the answer.</summary>
    [Fact]
    public async Task OtherSavedEntries_DoNotCount()
        => await WithStoreAsync(async store =>
        {
            await SaveAsync(store, "https://org2.crm.dynamics.com", EnvironmentType.Production, null);
            await store.SaveConfigAsync(Api, label: "Contoso");

            await CreateWithStore(store, Target, "Sandbox").EnsureConfirmedAsync("write");
        });

    private static EnvironmentConfirmationService CreateWithStore(EnvironmentConfigStore store, string given, string reported)
    {
        var reader = new Mock<IEnvironmentTypeReader>();
        reader.Setup(r => r.ReadAsync(It.IsAny<CancellationToken>())).ReturnsAsync(
            new ReportedEnvironment(reported, [Target + "/", Api + "/XRMServices/2011/Organization.svc"]));
        return new EnvironmentConfirmationService(new InactiveFakeShakedownGuard(),
            new EnvironmentConfirmationContext("session", "identity", given), new EnvironmentConfigService(store),
            new EnvironmentAcknowledgementStore(), reader.Object);
    }

    private static Task SaveAsync(EnvironmentConfigStore store, string url, EnvironmentType? type, ProtectionLevel? protection)
        => store.UpdateAsync(collection =>
        {
            collection.Environments.Add(new EnvironmentConfig { Url = EnvironmentConfig.NormalizeUrl(url), Type = type, Protection = protection });
            return true;
        });

    private static async Task WithStoreAsync(Func<EnvironmentConfigStore, Task> test)
    {
        var folder = Directory.CreateTempSubdirectory("ppds-addresses-");
        try
        {
            using var store = new EnvironmentConfigStore(Path.Combine(folder.FullName, "environments.json"));
            await test(store);
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task AConfirmedEnvironment_IsNotAskedForItsType()
    {
        var reader = Reports("Production");
        var (service, _) = Create(type: null, reader: reader.Object);

        await service.EnsureConfirmedAsync("write", Target);
        await service.EnsureConfirmedAsync("second write");

        reader.Verify(r => r.ReadAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task SeveralChecksOfOneCommand_AskTheEnvironmentOnce()
    {
        var reader = Reports("Sandbox");
        var (service, _) = Create(type: null, reader: reader.Object);

        await service.EnsureConfirmedAsync("write");
        await service.EnsureConfirmedAsync("second write");
        await service.GetProtectionAsync();

        reader.Verify(r => r.ReadAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ExactTarget_AcknowledgementIsReusedAndHarmlessUrlVariationsMatch()
    {
        var (service, _) = Create();
        await service.EnsureConfirmedAsync("write", "HTTPS://ORG.CRM.DYNAMICS.COM/");
        await service.EnsureConfirmedAsync("second write");
    }

    [Theory]
    [InlineData("https://other.crm.dynamics.com")]
    [InlineData("http://org.crm.dynamics.com")]
    public async Task Mismatch_IsRejectedEvenForDevelopment(string supplied)
    {
        var (service, _) = Create(EnvironmentType.Development);
        var action = () => service.EnsureConfirmedAsync("write", supplied);
        (await action.Should().ThrowAsync<PpdsException>()).Which.ErrorCode.Should().Be(EnvironmentConfirmationErrorCodes.TargetMismatch);
    }

    [Theory]
    [InlineData("https://user:password@org.crm.dynamics.com")]
    [InlineData("https://org.crm.dynamics.com?target=other")]
    [InlineData("https://org.crm.dynamics.com#fragment")]
    [InlineData("org")]
    [InlineData("")]
    public async Task InvalidAcknowledgement_IsRejected(string supplied)
    {
        var (service, _) = Create();
        var action = () => service.EnsureConfirmedAsync("write", supplied);
        (await action.Should().ThrowAsync<PpdsException>()).Which.ErrorCode.Should().Be(EnvironmentConfirmationErrorCodes.InvalidUrl);
    }

    [Fact]
    public async Task ReadOnly_CannotBeAcknowledgedAndDoesNotReadPolicy()
    {
        var (service, configuration) = Create(readOnly: true);
        var action = () => service.EnsureConfirmedAsync("write", Target);
        (await action.Should().ThrowAsync<PpdsException>()).Which.ErrorCode.Should().Be(EnvironmentConfirmationErrorCodes.ReadOnly);
        configuration.Verify(x => x.GetConfigAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task MissingContext_FailsClosed()
    {
        var (service, _) = Create(session: "", identity: "", target: "");
        var action = () => service.EnsureConfirmedAsync("write");
        (await action.Should().ThrowAsync<PpdsException>()).Which.ErrorCode.Should().Be(EnvironmentConfirmationErrorCodes.Unresolved);
    }

    [Theory]
    [InlineData("another-session", "identity", Target)]
    [InlineData("session", "another-identity", Target)]
    [InlineData("session", "identity", "https://other.crm.dynamics.com")]
    public async Task Acknowledgement_DoesNotCrossIdentitySessionOrTarget(string session, string identity, string target)
    {
        var store = new EnvironmentAcknowledgementStore();
        var (original, _) = Create(store: store);
        await original.EnsureConfirmedAsync("write", Target);
        var (other, _) = Create(store: store, session: session, identity: identity, target: target);
        var action = () => other.EnsureConfirmedAsync("write");
        (await action.Should().ThrowAsync<PpdsException>()).Which.ErrorCode.Should().Be(EnvironmentConfirmationErrorCodes.Required);
    }

    [Fact]
    public async Task PolicyChange_InvalidatesPriorAcknowledgement()
    {
        var (service, configuration) = Create();
        await service.EnsureConfirmedAsync("write", Target);
        configuration.Setup(x => x.GetConfigAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EnvironmentConfig { Type = EnvironmentType.Test, Protection = ProtectionLevel.Test });
        var action = () => service.EnsureConfirmedAsync("write");
        (await action.Should().ThrowAsync<PpdsException>()).Which.ErrorCode.Should().Be(EnvironmentConfirmationErrorCodes.Required);
        await service.EnsureConfirmedAsync("write", Target);
    }

    [Fact]
    public async Task Cancellation_PassesToPolicyAndIsNotWrapped()
    {
        var (service, configuration) = Create();
        using var source = new CancellationTokenSource();
        configuration.Setup(x => x.GetConfigAsync(Target, source.Token))
            .ThrowsAsync(new OperationCanceledException(source.Token));
        var action = () => service.EnsureConfirmedAsync("write", Target, source.Token);
        await action.Should().ThrowAsync<OperationCanceledException>();
        configuration.Verify(x => x.GetConfigAsync(Target, source.Token), Times.Once);
    }

    [Fact]
    public async Task ConcurrentAcknowledgements_DoNotAuthorizeAnotherTarget()
    {
        var store = new EnvironmentAcknowledgementStore();
        var (a, _) = Create(store: store);
        var (b, _) = Create(store: store, target: "https://other.crm.dynamics.com");
        await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => a.EnsureConfirmedAsync("write", Target)));
        var action = () => b.EnsureConfirmedAsync("write");
        (await action.Should().ThrowAsync<PpdsException>()).Which.ErrorCode.Should().Be(EnvironmentConfirmationErrorCodes.Required);
    }
}

