using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using PPDS.Cli.Services.UpdateCheck;
using Xunit;

namespace PPDS.Cli.Tests.Services.UpdateCheck;

/// <summary>Reads warnings from registration data shaped like that of nuget.org. No network.</summary>
public sealed class VersionWarningServiceTests : IDisposable
{
    private const string IndexUrl = "https://api.nuget.org/v3/registration5-gz-semver2/ppds.cli/index.json";

    private readonly string _folder = Path.Combine(Path.GetTempPath(), $"ppds-warning-test-{Guid.NewGuid():N}");
    private readonly FakeRegistration _nuget = new();

    public void Dispose()
    {
        _nuget.Dispose();
        if (Directory.Exists(_folder))
            Directory.Delete(_folder, recursive: true);
    }

    private VersionWarningService Service(string version, TimeProvider? clock = null, string package = "PPDS.Cli") =>
        new(package, version, _nuget, _folder) { Clock = clock ?? TimeProvider.System };

    private static object Entry(string version, string? message = null, string[]? reasons = null,
        object[]? vulnerabilities = null, bool listed = true)
    {
        var entry = new Dictionary<string, object> { ["version"] = version, ["listed"] = listed };
        if (message is not null || reasons is not null)
            entry["deprecation"] = new { message, reasons = reasons ?? ["CriticalBugs"] };
        if (vulnerabilities is not null)
            entry["vulnerabilities"] = vulnerabilities;
        return new { catalogEntry = entry };
    }

    private void Publish(params object[] entries) =>
        _nuget.Answers[IndexUrl] = JsonSerializer.Serialize(new { items = new[] { new { lower = "0.0.1", upper = "99.0.0", items = entries } } });

    [Fact]
    public async Task DeprecatedVersion_WarningHasReasonMessageAndTheUpdate()
    {
        Publish(Entry("7.1.0", "Import can fail."), Entry("7.1.1"), Entry("7.2.0"));

        var (isChecked, warning) = await Service("7.1.0+abc1234").CheckAsync();

        isChecked.Should().BeTrue();
        warning!.Version.Should().Be("7.1.0");
        warning.Message.Should().Be("Import can fail.");
        warning.Kind.Should().Be(VersionWarningKind.SeriousProblem);
        warning.UpdateTo.Should().Be("7.2.0");
        warning.UpdateOption.Should().BeNull();
    }

    [Fact]
    public async Task VersionWithoutWarning_HasNone_AlthoughOthersHave()
    {
        Publish(Entry("7.1.0", "Import can fail."), Entry("7.1.1"));

        (await Service("7.1.1").CheckAsync()).Should().Be((true, (VersionWarning?)null));
        Service("7.1.1").GetLastKnown().Should().BeNull();
    }

    [Fact]
    public async Task Vulnerability_IsASecurityWarning()
    {
        Publish(
            Entry("7.1.0", vulnerabilities: [new { severity = "2", advisoryUrl = "https://github.com/advisories/GHSA-test" }]),
            Entry("7.1.1"));

        var (_, warning) = await Service("7.1.0").CheckAsync();

        warning!.Kind.Should().Be(VersionWarningKind.Security);
        warning.Vulnerabilities.Should().Equal(new VersionVulnerability("2", "https://github.com/advisories/GHSA-test"));
    }

    [Theory]
    [InlineData("Security: a file can be read.", "CriticalBugs", VersionWarningKind.Security)]
    [InlineData("security: a file can be read.", "Other", VersionWarningKind.Security)]
    [InlineData("No security problem is known.", "CriticalBugs", VersionWarningKind.SeriousProblem)]
    [InlineData("No longer maintained.", "Legacy", VersionWarningKind.Deprecated)]
    [InlineData(null, "SomethingNew", VersionWarningKind.Deprecated)]
    public async Task Kind_ComesFromTheReasonAndTheStartOfTheMessage(string? message, string reason, VersionWarningKind expected)
    {
        Publish(Entry("7.1.0", message, [reason]));

        (await Service("7.1.0").CheckAsync()).Warning!.Kind.Should().Be(expected);
    }

    [Theory]
    // The newest version has a warning too, so the newest one without is named exactly.
    [InlineData("7.1.0", "7.1.0!,7.1.1,7.2.0!", "7.1.1", "--version 7.1.1")]
    // Every newer version has a warning.
    [InlineData("7.1.0", "7.1.0!,7.2.0!", null, null)]
    // An older version without a warning is no update.
    [InlineData("7.1.0", "7.0.0,7.1.0!", null, null)]
    // An unlisted version cannot be installed by an update.
    [InlineData("7.1.0", "7.1.0!,7.1.1,7.2.0-", "7.1.1", null)]
    // A pre-release is not offered to a stable version.
    [InlineData("7.1.0", "7.1.0!,7.2.0-rc.1", null, null)]
    [InlineData("7.2.0-rc.1", "7.2.0-rc.1!,7.2.0-rc.2", "7.2.0-rc.2", "--prerelease")]
    [InlineData("7.2.0-rc.1", "7.2.0-rc.1!,7.2.0-rc.2,7.2.0", "7.2.0", null)]
    [InlineData("7.2.0-rc.1", "7.2.0-rc.1!,7.2.0-rc.2,7.2.0-rc.3!", "7.2.0-rc.2", "--version 7.2.0-rc.2")]
    public async Task UpdateTo_IsTheNewestVersionWithoutAWarning(string running, string feed, string? expected, string? option)
    {
        // "!" marks a version with a warning, a final "-" an unlisted one.
        Publish([.. feed.Split(',').Select(v => Entry(v.TrimEnd('!', '-'), v.EndsWith('!') ? "Problem." : null, listed: !v.EndsWith('-')))]);

        var (_, warning) = await Service(running).CheckAsync();

        (warning!.UpdateTo, warning.UpdateOption).Should().Be((expected, option));
    }

    [Fact]
    public async Task IndexInPages_ReadsThePageOfTheVersionAndTheNewerOnes()
    {
        const string pages = "https://api.nuget.org/v3/registration5-gz-semver2/ppds.cli/page/";
        _nuget.Answers[IndexUrl] = JsonSerializer.Serialize(new
        {
            items = new[]
            {
                new Dictionary<string, object> { ["@id"] = pages + "old.json", ["lower"] = "1.0.0", ["upper"] = "6.9.0" },
                new Dictionary<string, object> { ["@id"] = pages + "current.json", ["lower"] = "7.0.0", ["upper"] = "7.1.0" },
                new Dictionary<string, object> { ["@id"] = pages + "new.json", ["lower"] = "7.1.1", ["upper"] = "7.2.0" }
            }
        });
        _nuget.Answers[pages + "current.json"] = JsonSerializer.Serialize(new { items = new[] { Entry("7.0.0"), Entry("7.1.0", "Problem.") } });
        _nuget.Answers[pages + "new.json"] = JsonSerializer.Serialize(new { items = new[] { Entry("7.1.1"), Entry("7.2.0") } });

        var (_, warning) = await Service("7.1.0").CheckAsync();

        warning!.UpdateTo.Should().Be("7.2.0");
        _nuget.Requests.Should().Equal(IndexUrl, pages + "current.json", pages + "new.json");
    }

    [Theory]
    [InlineData("https://example.com/page.json")]
    [InlineData("http://api.nuget.org/page.json")]
    [InlineData("file:///etc/hostname")]
    public async Task PageOutsideNuGet_IsNotRead(string page)
    {
        _nuget.Answers[IndexUrl] = JsonSerializer.Serialize(new
        {
            items = new[] { new Dictionary<string, object> { ["@id"] = page, ["upper"] = "7.2.0" } }
        });

        (await Service("7.1.0").CheckAsync()).Checked.Should().BeFalse();
        _nuget.Requests.Should().Equal(IndexUrl);
    }

    [Fact]
    public async Task VersionThatIsNoVersion_IsNeverOffered()
    {
        Publish(Entry("7.1.0", "Problem."), Entry("7.1.1"), Entry("7.2.0-x; rm -rf ~"), Entry("7.3.0-\u001b[2J"));

        (await Service("7.1.0").CheckAsync()).Warning!.UpdateTo.Should().Be("7.1.1");
    }

    [Fact]
    public async Task LastKnownWarning_StaysWhenItIsOldAndNuGetCannotBeReached()
    {
        Publish(Entry("7.1.0", "Problem."), Entry("7.1.1"));
        var clock = new TestClock();
        await Service("7.1.0", clock).CheckAsync();

        clock.Advance(TimeSpan.FromDays(90));
        _nuget.Answers.Clear();

        Service("7.1.0", clock).GetLastKnown()!.Message.Should().Be("Problem.");
        (await Service("7.1.0", clock).RefreshIfStaleAsync()).Should().BeNull();
        _nuget.Requests.Should().HaveCount(2, "the old answer was refreshed");
        Service("7.1.0", clock).GetLastKnown()!.Message.Should().Be("Problem.");
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("{}")]
    [InlineData("""{"items":[{"upper":"99.0.0","items":[{}]}]}""")]
    public async Task UnreadableAnswer_KeepsTheLastKnownWarning(string answer)
    {
        Publish(Entry("7.1.0", "Problem."));
        await Service("7.1.0").CheckAsync();
        _nuget.Answers[IndexUrl] = answer;

        (await Service("7.1.0").CheckAsync()).Checked.Should().BeFalse();

        Service("7.1.0").GetLastKnown().Should().NotBeNull();
    }

    [Fact]
    public async Task WithdrawnWarning_IsForgottenAtTheNextCheck()
    {
        Publish(Entry("7.1.0", "Problem."));
        await Service("7.1.0").CheckAsync();
        Publish(Entry("7.1.0"));

        (await Service("7.1.0").CheckAsync()).Should().Be((true, (VersionWarning?)null));

        Service("7.1.0").GetLastKnown().Should().BeNull();
    }

    [Fact]
    public async Task Refresh_AsksOnceADay_AlsoWhenThereIsNoWarning()
    {
        Publish(Entry("7.1.0"));
        var clock = new TestClock();

        await Service("7.1.0", clock).RefreshIfStaleAsync();
        clock.Advance(TimeSpan.FromHours(23));
        await Service("7.1.0", clock).RefreshIfStaleAsync();
        _nuget.Requests.Should().HaveCount(1);

        clock.Advance(TimeSpan.FromHours(2));
        await Service("7.1.0", clock).RefreshIfStaleAsync();
        _nuget.Requests.Should().HaveCount(2);
    }

    [Fact]
    public async Task Refresh_AsksAgain_WhenTheStoredCheckIsInTheFuture()
    {
        Publish(Entry("7.1.0"));
        var clock = new TestClock();
        await Service("7.1.0", clock).CheckAsync();

        clock.Advance(TimeSpan.FromDays(-30));
        await Service("7.1.0", clock).RefreshIfStaleAsync();

        _nuget.Requests.Should().HaveCount(2);
    }

    [Fact]
    public async Task OtherVersionsAndPackages_KeepTheirOwnAnswer()
    {
        Publish(Entry("7.1.0", "Problem."), Entry("7.1.1"));
        await Service("7.1.0").CheckAsync();
        await Service("7.1.1").CheckAsync();

        Service("7.1.0").GetLastKnown().Should().NotBeNull();
        Service("7.1.1").GetLastKnown().Should().BeNull("the user has updated");
        Service("7.1.0", package: "PPDS.Mcp").GetLastKnown().Should().BeNull();
    }

    [Fact]
    public async Task DamagedFile_IsNoWarning_AndIsReplaced()
    {
        Publish(Entry("7.1.0", "Problem."));
        Directory.CreateDirectory(_folder);
        await File.WriteAllTextAsync(Path.Combine(_folder, "ppds.cli.7.1.0.json"), "{ damaged");

        Service("7.1.0").GetLastKnown().Should().BeNull();
        await Service("7.1.0").RefreshIfStaleAsync();

        Service("7.1.0").GetLastKnown().Should().NotBeNull();
    }

    [Theory]
    [InlineData(""" "version":"7.1.0","vulnerabilities":null """)]
    [InlineData(""" "version":"7.1.0","vulnerabilities":[null] """)]
    [InlineData(""" "version":"7.1.0","reasons":null """)]
    [InlineData(""" "version":"7.1.0","reasons":[null] """)]
    [InlineData(""" "version":null """)]
    [InlineData(""" "version":"7.0.0","message":"Problem of another version." """)]
    [InlineData(""" "message":"No version." """)]
    public async Task StoredAnswerWithWrongContent_IsNoAnswer_AndIsReplacedAtOnce(string warning)
    {
        Publish(Entry("7.1.0", "Problem."));
        Directory.CreateDirectory(_folder);
        var now = JsonSerializer.Serialize(DateTimeOffset.UtcNow);
        await File.WriteAllTextAsync(
            Path.Combine(_folder, "ppds.cli.7.1.0.json"), $"{{\"checkedAt\":{now},\"warning\":{{{warning}}}}}");

        Service("7.1.0").GetLastKnown().Should().BeNull();
        await Service("7.1.0").RefreshIfStaleAsync();

        Service("7.1.0").GetLastKnown()!.Message.Should().Be("Problem.");
    }

    [Fact]
    public async Task StoredAnswerThatIsRight_IsUsed()
    {
        Directory.CreateDirectory(_folder);
        await File.WriteAllTextAsync(Path.Combine(_folder, "ppds.cli.7.1.0.json"),
            """{"checkedAt":"2031-05-01T12:00:00+00:00","warning":{"version":"7.1.0","message":"Problem.","reasons":["Other"]}}""");

        Service("7.1.0").GetLastKnown()!.Message.Should().Be("Problem.");
    }

    [Fact]
    public async Task UnreadableRunningVersion_NeverAsks()
    {
        (await Service("unknown").RefreshIfStaleAsync()).Should().BeNull();
        Service("unknown").GetLastKnown().Should().BeNull();
        _nuget.Requests.Should().BeEmpty();
    }

    private sealed class TestClock : TimeProvider
    {
        private DateTimeOffset _now = new(2031, 5, 1, 12, 0, 0, TimeSpan.Zero);

        public void Advance(TimeSpan time) => _now += time;

        public override DateTimeOffset GetUtcNow() => _now;
    }

    private sealed class FakeRegistration : HttpMessageHandler
    {
        public Dictionary<string, string> Answers { get; } = [];

        public List<string> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.ToString();
            Requests.Add(url);
            return Answers.TryGetValue(url, out var json)
                ? Task.FromResult(Response(json))
                : throw new HttpRequestException("No network in this test.");
        }

        // HttpClient passes it to the service, which disposes it.
        private static HttpResponseMessage Response(string json) =>
            new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    }
}
