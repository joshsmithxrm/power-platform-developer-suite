using FluentAssertions;
using PPDS.Auth.Profiles;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Services.Environment;
using PPDS.Cli.Tests.Services.Shared;
using Xunit;

namespace PPDS.Cli.Tests.Services.Environment;

/// <summary>
/// A protected environment stays protected whichever way its address is written, in the command or in environments.json.
/// These tests use the real file, the real configuration service and the real confirmation service.
/// </summary>
[Trait("Category", "Unit")]
public sealed class ProtectionByAddressTests : IDisposable
{
    private const string Https = "https://org.crm.dynamics.com";
    private const string Http = "http://org.crm.dynamics.com";

    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("ppds-address-");
    private readonly EnvironmentConfigStore _store;

    public ProtectionByAddressTests() => _store = new EnvironmentConfigStore(Path.Combine(_directory.FullName, "environments.json"));

    public void Dispose()
    {
        _store.Dispose();
        _directory.Delete(recursive: true);
    }

    private void Save(params string[] entries)
        => File.WriteAllText(_store.FilePath, $$"""{ "version": 1, "environments": [ {{string.Join(", ", entries)}} ] }""");

    private static string Entry(string url, string choice) => $$"""{ "url": "{{url}}", {{choice}} }""";

    private async Task<string?> WriteAsync(string target, string? confirmed = null)
    {
        // The environment itself reports a sandbox: only the saved choice protects it.
        var service = new EnvironmentConfirmationService(
            new InactiveFakeShakedownGuard(), new EnvironmentConfirmationContext("session", "identity", target),
            new EnvironmentConfigService(_store), new EnvironmentAcknowledgementStore(), new Sandbox());
        try
        {
            await service.EnsureConfirmedAsync("write", confirmed);
            return null;
        }
        catch (PpdsException ex)
        {
            return ex.ErrorCode;
        }
    }

    private sealed class Sandbox : IEnvironmentTypeReader
    {
        public Task<ReportedEnvironment?> ReadAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<ReportedEnvironment?>(new ReportedEnvironment("Sandbox", []));
    }

    [Theory]
    [InlineData(Http + "/", Https)]
    [InlineData(Https + "/", Http)]
    [InlineData(Http + "/", Http)]
    [InlineData(Http + ":80/", Https)]
    [InlineData(Https + ":443/", Https)]
    [InlineData("HTTP://ORG.CRM.DYNAMICS.COM", Https)]
    [InlineData(Https + "/", Http + ":80")]
    public async Task OneEntry_ProtectsEveryWayToWriteTheAddress(string saved, string target)
    {
        Save(Entry(saved, "\"type\": \"Production\""));

        (await WriteAsync(target)).Should().Be(EnvironmentConfirmationErrorCodes.Required);
        (await WriteAsync(target, Https)).Should().BeNull();
        (await WriteAsync(target, Http)).Should().BeNull();
        (await WriteAsync(target, "http://other.crm.dynamics.com")).Should().Be(EnvironmentConfirmationErrorCodes.TargetMismatch);
    }

    /// <summary><c>env config org.crm.dynamics.com --type Production</c> was reported as saved, but no lookup found the entry.</summary>
    [Theory]
    [InlineData("org.crm.dynamics.com")]
    [InlineData(" org.crm.dynamics.com/ ")]
    [InlineData("ORG.crm.dynamics.com:443")]
    public async Task AHostWithoutAScheme_IsSavedAsItsHttpsAddress(string typed)
    {
        var configuration = new EnvironmentConfigService(_store);

        (await configuration.SaveConfigAsync(typed, type: EnvironmentType.Production)).Url.Should().Be(Https + "/");

        (await WriteAsync(Https)).Should().Be(EnvironmentConfirmationErrorCodes.Required);
        (await configuration.GetConfigAsync(typed))!.Type.Should().Be(EnvironmentType.Production);
        (await configuration.AssessConfigChangeAsync(typed, EnvironmentType.Sandbox)).LowersProtection.Should().BeTrue();
        (await configuration.RemoveConfigAsync(typed, confirmLowerProtection: typed)).Should().BeTrue();
        (await configuration.GetAllConfigsAsync()).Should().BeEmpty();
    }

    [Theory]
    [InlineData("Contoso Prod")]
    [InlineData("contoso")]
    [InlineData("ftp://org.crm.dynamics.com")]
    public async Task AValueThatIsNoAddress_IsRefusedAndNotSaved(string typed)
    {
        var configuration = new EnvironmentConfigService(_store);

        var save = () => configuration.SaveConfigAsync(typed, type: EnvironmentType.Production);

        (await save.Should().ThrowAsync<PpdsException>()).Which.ErrorCode.Should().Be(ErrorCodes.Validation.InvalidArguments);
        (await configuration.GetAllConfigsAsync()).Should().BeEmpty();
    }

    /// <summary>Earlier versions saved a host or a name as typed. Such an entry can be listed and removed, and protects no more than before.</summary>
    [Theory]
    [InlineData("org.crm.dynamics.com")]
    [InlineData("contoso prod")]
    public async Task AnEntrySavedWithoutAScheme_IsListedAndRemovable(string saved)
    {
        Save(Entry(saved + "/", "\"type\": \"Production\""), Entry("https://other.crm.dynamics.com/", "\"type\": \"Production\""));
        var configuration = new EnvironmentConfigService(_store);

        (await configuration.GetAllConfigsAsync()).Should().HaveCount(2).And.Contain(e => e.Url == saved + "/");
        (await configuration.GetConfigAsync(saved))!.Type.Should().Be(EnvironmentType.Production);
        (await WriteAsync(Https)).Should().BeNull();

        var wrong = () => configuration.RemoveConfigAsync(saved, confirmLowerProtection: "https://other.crm.dynamics.com");
        (await wrong.Should().ThrowAsync<PpdsException>()).Which.ErrorCode.Should().Be(EnvironmentConfirmationErrorCodes.TargetMismatch);
        (await configuration.RemoveConfigAsync(saved, confirmLowerProtection: saved)).Should().BeTrue();
        (await configuration.GetAllConfigsAsync()).Should().ContainSingle().Which.Url.Should().Be("https://other.crm.dynamics.com/");
    }

    public static TheoryData<string, string> TwoChoices => new()
    {
        { "\"type\": \"Production\"", "\"type\": \"Sandbox\"" },
        { "\"type\": \"Unknown\"", "\"type\": \"Development\"" },
        { "\"protection\": \"Test\"", "\"type\": \"Development\"" },
        { "\"type\": \"Production\"", "\"type\": \"Production\", \"protection\": \"Development\"" },
        { "\"type\": \"Development\", \"protection\": \"Production\"", "\"type\": \"Development\"" },
        { "\"type\": \"Production\"", "\"label\": \"no choice\"" },
    };

    /// <summary>
    /// Entries for the http and the https address become one. The stricter choice stays, in either order, and the file says
    /// so from then on. Nothing else that was saved is lost.
    /// </summary>
    [Theory]
    [MemberData(nameof(TwoChoices))]
    public async Task TwoEntries_BecomeOneWithTheStricterChoice(string strict, string weak)
    {
        foreach (var (first, second) in new[] { (Http, Https), (Https, Http) })
        {
            foreach (var strictFirst in new[] { true, false })
            {
                Save(
                    Entry(first, (strictFirst ? strict : weak) + ", \"profiles\": [\"one\"]"),
                    Entry(second, (strictFirst ? weak : strict) + ", \"color\": \"Blue\", \"profiles\": [\"two\"]"));

                foreach (var target in new[] { Https, Http })
                    (await WriteAsync(target)).Should().Be(EnvironmentConfirmationErrorCodes.Required, $"{first} first, strict first: {strictFirst}, target {target}");

                using var other = new EnvironmentConfigStore(_store.FilePath);
                var entry = (await other.LoadAsync()).Environments.Should().ContainSingle().Which;
                entry.Url.Should().Be(Https + "/");
                entry.Color.Should().Be(EnvironmentColor.Blue);
                entry.Profiles.Should().Equal("one", "two");
                WriteProtectionResolver.ResolveForConfirmation(entry).Should().NotBe(ProtectionLevel.Development);
                (await File.ReadAllTextAsync(_store.FilePath)).Should().NotContain("http://");
            }
        }
    }

    /// <summary>Lowering or removing the protection needs the confirmation too when the address is written with http.</summary>
    [Fact]
    public async Task LoweringUnderTheHttpAddress_NeedsTheConfirmation()
    {
        Save(Entry(Https + "/", "\"type\": \"Production\""));
        var service = new EnvironmentConfigService(_store);

        var lower = () => service.SaveConfigAsync(Http, type: EnvironmentType.Development);
        var remove = () => service.RemoveConfigAsync(Http);

        (await lower.Should().ThrowAsync<PpdsException>()).Which.ErrorCode.Should().Be(EnvironmentConfirmationErrorCodes.ProtectionLoweringConfirmationRequired);
        (await remove.Should().ThrowAsync<PpdsException>()).Which.ErrorCode.Should().Be(EnvironmentConfirmationErrorCodes.ProtectionLoweringConfirmationRequired);
        (await WriteAsync(Https)).Should().Be(EnvironmentConfirmationErrorCodes.Required);
    }

    /// <summary>A loopback address keeps its scheme, so http and https stay two targets there.</summary>
    [Fact]
    public async Task ALoopbackAddress_KeepsItsScheme()
    {
        Save(Entry("http://localhost:5555/", "\"type\": \"Development\""));

        EnvironmentConfirmationService.NormalizeUrl("http://localhost:5555").Should().Be("http://localhost:5555");
        (await WriteAsync("http://localhost:5555")).Should().BeNull();
        (await WriteAsync("http://localhost:5555", "https://localhost:5555")).Should().Be(EnvironmentConfirmationErrorCodes.TargetMismatch);
    }
}
