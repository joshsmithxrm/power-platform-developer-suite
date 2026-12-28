using System;
using System.IO;
using FluentAssertions;
using PPDS.Auth.Credentials;
using Xunit;

namespace PPDS.Auth.Tests.Credentials;

/// <summary>
/// The real Keychain and keyring are covered by TokenCacheInteropTests, which run on GitHub runners.
/// </summary>
public sealed class TokenCacheManagerTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("ppds-token-cache-");
    private int _systemStoreClears;

    private string DefaultPath => Path.Combine(_dir.FullName, "default.bin");

    public void Dispose() => _dir.Delete(recursive: true);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Clear_OfTheDefaultCache_AlsoClearsTheSystemStore_WithOrWithoutAFile(bool fileExists)
    {
        if (fileExists)
            File.WriteAllText(DefaultPath, "placeholder");

        TokenCacheManager.Clear(null, DefaultPath, () => _systemStoreClears++);
        TokenCacheManager.Clear(DefaultPath, DefaultPath, () => _systemStoreClears++);

        File.Exists(DefaultPath).Should().BeFalse();
        _systemStoreClears.Should().Be(2);
    }

    [Fact]
    public void Clear_OfAnotherCacheFile_LeavesTheSystemStoreAlone()
    {
        var other = Path.Combine(_dir.FullName, "other.bin");
        File.WriteAllText(other, "placeholder");
        File.WriteAllText(DefaultPath, "placeholder");

        TokenCacheManager.Clear(other, DefaultPath, () => _systemStoreClears++);

        File.Exists(other).Should().BeFalse();
        File.Exists(DefaultPath).Should().BeTrue();
        _systemStoreClears.Should().Be(0);
    }
}
