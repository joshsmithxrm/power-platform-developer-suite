using System.Diagnostics;
using System.Text;
using PPDS.Auth.Credentials;
using PPDS.Auth.Profiles;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Tests.Shared;
using Xunit;

namespace PPDS.Cli.Tests.Infrastructure.Output;

/// <summary>
/// The bytes that ppds writes to a file or another program are UTF-8 (#2527). ppds runs as a process of its own, because
/// inside a test the console is replaced. On Windows it gets a console with the default code page, which has no € and
/// writes ö as another byte. Elsewhere the output was UTF-8 before too.
/// </summary>
[Trait("Category", "Unit")]
public sealed class RedirectedOutputTests : IDisposable
{
    private const string Text = "Größe € 漢字";
    private static readonly UTF8Encoding StrictUtf8 = new(false, throwOnInvalidBytes: true);

    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("ppds-output-");

    public void Dispose() => _folder.Delete(recursive: true);

    [Fact]
    public async Task StandardOutputIsUtf8WithoutAMark()
    {
        var profiles = new ProfileCollection();
        profiles.Add(new AuthProfile
        {
            Name = "p", Index = 1, AuthMethod = AuthMethod.DeviceCode,
            Environment = EnvironmentInfo.Create("https://ppds-test.invalid", Text)
        }, setAsActive: true);
        using (var store = new ProfileStore(Path.Combine(_folder.FullName, "profiles.json")))
            await store.SaveAsync(profiles);

        var (exit, output, _) = await RunAsync("auth", "list");

        Assert.Equal(ExitCodes.Success, exit);
        Assert.NotEqual(0xEF, output[0]); // the first byte of a UTF-8 byte order mark
        Assert.Contains(Text, StrictUtf8.GetString(output));
    }

    [Fact]
    public async Task StandardErrorIsUtf8WithoutAMark()
    {
        var (exit, output, error) = await RunAsync("forms", "set-xml", "--form", "sample", "--entity", "account", "--xml", $"{Text}.xml");

        Assert.Equal(ExitCodes.NotFoundError, exit);
        Assert.Empty(output);
        Assert.NotEqual(0xEF, error[0]);
        Assert.Contains($"File not found: {Text}.xml", StrictUtf8.GetString(error));
    }

    private async Task<(int Exit, byte[] Output, byte[] Error)> RunAsync(params string[] arguments)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = _folder.FullName, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        start.ArgumentList.Add(typeof(Program).Assembly.Location);
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        start.Environment["PPDS_CONFIG_DIR"] = _folder.FullName;

        using var process = Process.Start(start)!;
        using var output = new MemoryStream();
        using var error = new MemoryStream();
        using var bound = new CancellationTokenSource(HangBackstop.Bound);
        try
        {
            await Task.WhenAll(
                process.StandardOutput.BaseStream.CopyToAsync(output, bound.Token),
                process.StandardError.BaseStream.CopyToAsync(error, bound.Token),
                process.WaitForExitAsync(bound.Token));
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            throw;
        }

        return (process.ExitCode, output.ToArray(), error.ToArray());
    }
}
