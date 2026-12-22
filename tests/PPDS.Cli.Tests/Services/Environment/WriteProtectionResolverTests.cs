using System;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using PPDS.Auth.Profiles;
using PPDS.Cli.Services.Environment;
using Xunit;

namespace PPDS.Cli.Tests.Services.Environment;

/// <summary>
/// Unit tests for <see cref="WriteProtectionResolver"/> — the shared protection-level resolution used by
/// <c>api request</c> and the model-driven-app write commands (issue #1195).
/// </summary>
public class WriteProtectionResolverTests
{
    [Theory]
    [Trait("Category", "Unit")]
    [InlineData(EnvironmentType.Production, ProtectionLevel.Production)]
    [InlineData(EnvironmentType.Unknown, ProtectionLevel.Production)]   // fail-safe
    [InlineData(EnvironmentType.Sandbox, ProtectionLevel.Development)]
    [InlineData(EnvironmentType.Development, ProtectionLevel.Development)]
    [InlineData(EnvironmentType.Trial, ProtectionLevel.Development)]
    public void Resolve_MapsEnvironmentType_WhenNoOverride(EnvironmentType type, ProtectionLevel expected)
    {
        WriteProtectionResolver.Resolve(type, configuredProtection: null).Should().Be(expected);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Resolve_ExplicitOverride_AlwaysWins()
    {
        // A configured override beats the type-derived level (even Production → Development).
        WriteProtectionResolver.Resolve(EnvironmentType.Production, ProtectionLevel.Development)
            .Should().Be(ProtectionLevel.Development);
    }

    [Theory]
    [Trait("Category", "Unit")]
    // hasEntry, type, protection, expected
    [InlineData(false, null, null, ProtectionLevel.Production)]
    [InlineData(true, null, null, ProtectionLevel.Production)]
    [InlineData(true, EnvironmentType.Unknown, null, ProtectionLevel.Production)]
    [InlineData(true, EnvironmentType.Production, null, ProtectionLevel.Production)]
    [InlineData(true, EnvironmentType.Development, null, ProtectionLevel.Development)]
    [InlineData(true, EnvironmentType.Test, null, ProtectionLevel.Development)]
    [InlineData(true, EnvironmentType.Development, ProtectionLevel.Test, ProtectionLevel.Test)]
    public void ResolveForConfirmation_AnEnvironmentWithoutASavedTypeIsProduction(
        bool hasEntry, EnvironmentType? type, ProtectionLevel? protection,
        ProtectionLevel expected)
    {
        var config = hasEntry ? new EnvironmentConfig { Url = "https://org.crm.dynamics.com/", Type = type, Protection = protection } : null;

        WriteProtectionResolver.ResolveForConfirmation(config).Should().Be(expected);
    }
}
