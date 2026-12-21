using System.Security.Cryptography;
using System.Text;
using FluentAssertions;
using PPDS.Cli.Services.WebResources;
using Xunit;

namespace PPDS.Cli.Tests.Services.WebResources;

public class WebResourceTrackingFileTests : IDisposable
{
    private readonly string _folder;

    public WebResourceTrackingFileTests()
    {
        _folder = Path.Combine(Path.GetTempPath(), "ppds-trackingfile-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_folder);
    }

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); } catch { /* best effort */ }
    }

    [Fact]
    public async Task WriteThenRead_RoundTripsAllFields()
    {
        var trackingFile = new WebResourceTrackingFile(
            Version: 1,
            EnvironmentUrl: "https://org.crm.dynamics.com",
            Solution: "core_solution",
            StripPrefix: true,
            PulledAt: new DateTime(2026, 4, 25, 10, 30, 0, DateTimeKind.Utc),
            Resources: new Dictionary<string, TrackedResource>
            {
                ["new_/scripts/app.js"] = new TrackedResource(
                    Id: Guid.Parse("11111111-1111-1111-1111-111111111111"),
                    ModifiedOn: new DateTime(2026, 4, 20, 14, 22, 0, DateTimeKind.Utc),
                    Hash: "sha256:abc123",
                    LocalPath: "scripts/app.js",
                    WebResourceType: 3),
            });

        await WebResourceTrackingFile.WriteAsync(_folder, trackingFile);

        var roundTripped = await WebResourceTrackingFile.ReadAsync(_folder);

        roundTripped.Should().NotBeNull();
        roundTripped!.Version.Should().Be(1);
        roundTripped.EnvironmentUrl.Should().Be("https://org.crm.dynamics.com");
        roundTripped.Solution.Should().Be("core_solution");
        roundTripped.StripPrefix.Should().BeTrue();
        roundTripped.PulledAt.Should().Be(new DateTime(2026, 4, 25, 10, 30, 0, DateTimeKind.Utc));
        roundTripped.Resources.Should().ContainKey("new_/scripts/app.js");
        var resource = roundTripped.Resources["new_/scripts/app.js"];
        resource.Id.Should().Be(Guid.Parse("11111111-1111-1111-1111-111111111111"));
        resource.ModifiedOn.Should().Be(new DateTime(2026, 4, 20, 14, 22, 0, DateTimeKind.Utc));
        resource.Hash.Should().Be("sha256:abc123");
        resource.LocalPath.Should().Be("scripts/app.js");
        resource.WebResourceType.Should().Be(3);
    }

    [Fact]
    public async Task ReadAsync_ReturnsNull_WhenFileMissing()
    {
        var result = await WebResourceTrackingFile.ReadAsync(_folder);
        result.Should().BeNull();
    }

    [Fact]
    public async Task WriteAsync_CreatesPpdsSubdirectory()
    {
        var tracking = new WebResourceTrackingFile(
            Version: 1,
            EnvironmentUrl: "https://x",
            Solution: null,
            StripPrefix: false,
            PulledAt: DateTime.UtcNow,
            Resources: new Dictionary<string, TrackedResource>());

        await WebResourceTrackingFile.WriteAsync(_folder, tracking);

        File.Exists(Path.Combine(_folder, ".ppds", "webresources.json")).Should().BeTrue();
    }

    /// <summary>
    /// AC-WR-36: tracking file records SHA256 hash. Verify hash format and content match.
    /// </summary>
    [Fact]
    public async Task TrackingFileContainsHashAndTimestamp()
    {
        var sourcePath = Path.Combine(_folder, "sample.js");
        await File.WriteAllTextAsync(sourcePath, "alert('hello');");
        var hash = await WebResourceTrackingFile.ComputeHashAsync(sourcePath);

        hash.Should().StartWith("sha256:");
        hash.Length.Should().Be("sha256:".Length + 64);

        var modifiedOn = new DateTime(2026, 4, 20, 14, 22, 0, DateTimeKind.Utc);
        var pulledAt = new DateTime(2026, 4, 25, 10, 30, 0, DateTimeKind.Utc);
        var trackingFile = new WebResourceTrackingFile(
            Version: 1,
            EnvironmentUrl: "https://x",
            Solution: null,
            StripPrefix: false,
            PulledAt: pulledAt,
            Resources: new Dictionary<string, TrackedResource>
            {
                ["new_/sample.js"] = new TrackedResource(
                    Id: Guid.NewGuid(),
                    ModifiedOn: modifiedOn,
                    Hash: hash,
                    LocalPath: "sample.js",
                    WebResourceType: 3),
            });

        await WebResourceTrackingFile.WriteAsync(_folder, trackingFile);
        var roundTripped = await WebResourceTrackingFile.ReadAsync(_folder);
        roundTripped!.Resources["new_/sample.js"].Hash.Should().Be(hash);
        roundTripped.Resources["new_/sample.js"].ModifiedOn.Should().Be(modifiedOn);
    }

    [Fact]
    public async Task ComputeHashAsync_MatchesKnownSha256()
    {
        var path = Path.Combine(_folder, "known.txt");
        var content = "abc";
        await File.WriteAllBytesAsync(path, Encoding.UTF8.GetBytes(content));

        var hash = await WebResourceTrackingFile.ComputeHashAsync(path);

        // Known SHA256 of "abc" (raw bytes)
        var expected = "sha256:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content))).ToLowerInvariant();
        hash.Should().Be(expected);
    }

    [Fact]
    public async Task ComputeHashAsync_NegativeCase_DifferentContentProducesDifferentHash()
    {
        var path1 = Path.Combine(_folder, "a.txt");
        var path2 = Path.Combine(_folder, "b.txt");
        await File.WriteAllTextAsync(path1, "alert('a');");
        await File.WriteAllTextAsync(path2, "alert('b');");

        var hash1 = await WebResourceTrackingFile.ComputeHashAsync(path1);
        var hash2 = await WebResourceTrackingFile.ComputeHashAsync(path2);

        hash1.Should().NotBe(hash2);
    }

    private static WebResourceTrackingFile WithEntry(TrackedResource entry) => new(
        Version: WebResourceTrackingFile.CurrentVersion,
        EnvironmentUrl: "https://x",
        Solution: null,
        StripPrefix: false,
        PulledAt: new DateTime(2026, 4, 25, 10, 30, 0, DateTimeKind.Utc),
        Resources: new Dictionary<string, TrackedResource> { ["new_/a.js"] = entry });

    private static TrackedResource Entry() => new(
        Guid.Parse("11111111-1111-1111-1111-111111111111"),
        new DateTime(2026, 4, 20, 14, 22, 0, DateTimeKind.Utc),
        "sha256:baseline",
        "a.js",
        3);

    /// <summary>A pending write round-trips, and the file is written as version 2 so a version-1 CLI refuses it.</summary>
    [Fact]
    public async Task WriteAsync_WithPendingWrite_WritesVersion2_AndRoundTripsIt()
    {
        var entry = Entry() with { Pending = new PendingWrite("sha256:file", "sha256:content") };

        await WebResourceTrackingFile.WriteAsync(_folder, WithEntry(entry));

        var json = await File.ReadAllTextAsync(Path.Combine(_folder, ".ppds", "webresources.json"));
        json.Should().Contain("\"version\": 2").And.Contain("\"pending\"");
        var read = await WebResourceTrackingFile.ReadAsync(_folder);
        read!.Version.Should().Be(WebResourceTrackingFile.PendingWriteVersion);
        read.Resources["new_/a.js"].Should().Be(entry);
    }

    /// <summary>Without a pending write the file is unchanged from version 1: same version, no pending property.</summary>
    [Fact]
    public async Task WriteAsync_WithoutPendingWrite_WritesVersion1_WithoutAPendingProperty()
    {
        await WebResourceTrackingFile.WriteAsync(_folder, WithEntry(Entry()) with { Version = WebResourceTrackingFile.PendingWriteVersion });

        var json = await File.ReadAllTextAsync(Path.Combine(_folder, ".ppds", "webresources.json"));
        json.Should().Contain("\"version\": 1").And.NotContain("pending");
        (await WebResourceTrackingFile.ReadAsync(_folder))!.Resources["new_/a.js"].Pending.Should().BeNull();
    }

    /// <summary>The baseline text hash round-trips; an entry without one (an older file) reads back as unknown (null).</summary>
    [Fact]
    public async Task WriteAsync_BaselineContentHash_RoundTrips_AndIsAbsentWhenUnknown()
    {
        var entry = Entry() with { ContentHash = "sha256:baselinetext" };

        await WebResourceTrackingFile.WriteAsync(_folder, WithEntry(entry));

        var json = await File.ReadAllTextAsync(Path.Combine(_folder, ".ppds", "webresources.json"));
        json.Should().Contain("\"contentHash\": \"sha256:baselinetext\"").And.Contain("\"version\": 1");
        (await WebResourceTrackingFile.ReadAsync(_folder))!.Resources["new_/a.js"].Should().Be(entry);

        await WebResourceTrackingFile.WriteAsync(_folder, WithEntry(Entry()));

        (await File.ReadAllTextAsync(Path.Combine(_folder, ".ppds", "webresources.json"))).Should().NotContain("contentHash");
        (await WebResourceTrackingFile.ReadAsync(_folder))!.Resources["new_/a.js"].ContentHash.Should().BeNull();
    }

    [Fact]
    public async Task ReadAsync_RefusesAVersionNewerThan2()
    {
        Directory.CreateDirectory(Path.Combine(_folder, ".ppds"));
        await File.WriteAllTextAsync(Path.Combine(_folder, ".ppds", "webresources.json"),
            "{\"version\":3,\"environmentUrl\":\"https://x\",\"stripPrefix\":false,\"pulledAt\":\"2026-04-25T10:30:00Z\",\"resources\":{}}");

        var act = async () => await WebResourceTrackingFile.ReadAsync(_folder);

        await act.Should().ThrowAsync<PPDS.Cli.Infrastructure.Errors.PpdsException>()
            .Where(ex => ex.Message.Contains("newer than supported version 2"));
    }

    [Fact]
    public void ComputeHash_MatchesComputeHashAsyncFormat()
    {
        var expected = "sha256:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("abc"))).ToLowerInvariant();

        WebResourceTrackingFile.ComputeHash(Encoding.UTF8.GetBytes("abc")).Should().Be(expected);
    }

    [Fact]
    public async Task WriteAsync_RespectsCancellationToken()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var tracking = new WebResourceTrackingFile(
            Version: 1,
            EnvironmentUrl: "https://x",
            Solution: null,
            StripPrefix: false,
            PulledAt: DateTime.UtcNow,
            Resources: new Dictionary<string, TrackedResource>());

        var act = async () => await WebResourceTrackingFile.WriteAsync(_folder, tracking, cts.Token);
        await act.Should().ThrowAsync<OperationCanceledException>();
    }
}
