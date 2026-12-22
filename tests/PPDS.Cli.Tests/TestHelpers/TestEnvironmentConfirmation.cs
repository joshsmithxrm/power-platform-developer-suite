using Microsoft.Extensions.DependencyInjection;
using Moq;
using PPDS.Auth.Profiles;
using PPDS.Cli.Infrastructure.Safety;
using PPDS.Cli.Services.Environment;
using PPDS.Cli.Tests.Services.Shared;

namespace PPDS.Cli.Tests.TestHelpers;

/// <summary>The real confirmation service over an environment with a given saved type.</summary>
internal static class TestEnvironmentConfirmation
{
    public const string Url = "https://contoso.crm.dynamics.com";

    /// <param name="type">The saved type; null when the environment has no saved entry.</param>
    /// <param name="shakedown">The shakedown guard; inactive when left out.</param>
    public static IEnvironmentConfirmationService Create(
        EnvironmentType? type = EnvironmentType.Development, IShakedownGuard? shakedown = null)
    {
        var config = new Mock<IEnvironmentConfigService>();
        config.Setup(c => c.GetConfigAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(type is null ? null : new EnvironmentConfig { Url = Url, Type = type });
        return new EnvironmentConfirmationService(
            shakedown ?? new InactiveFakeShakedownGuard(), new EnvironmentConfirmationContext("session", "identity", Url),
            config.Object, new EnvironmentAcknowledgementStore());
    }

    /// <summary>Uses the registered shakedown guard, if there is one.</summary>
    public static IServiceCollection AddEnvironmentConfirmation(
        this IServiceCollection services, EnvironmentType? type = EnvironmentType.Development)
        => services.AddSingleton(provider => Create(type, provider.GetService<IShakedownGuard>()));
}
