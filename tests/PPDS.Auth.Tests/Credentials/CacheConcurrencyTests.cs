using System.Diagnostics;
using PPDS.Auth.Credentials;
using Xunit;

namespace PPDS.Auth.Tests.Credentials;

// dotnet can launch this assembly directly to probe the same path from two independent processes.
internal static class CacheProbe
{
    public static int Main(string[] args)
    {
        string path = args[0];
        Console.WriteLine("ready");
        MsalClientBuilder.VerifyPersistence(path, () =>
        {
            // Model MSAL's fixed .test file. Overlap causes a sharing violation.
            using var probe = new FileStream(path + ".test", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            Console.WriteLine("verifying");
            Console.ReadLine();
        }, lockTimeout: TimeSpan.FromMinutes(2)); // Far longer than a stalled test host, so a waiter only leaves when it gets the lock.
        return 0;
    }
}

public class CacheConcurrencyTests
{
    private static Process Start(string path) => Process.Start(new ProcessStartInfo("dotnet")
    {
        UseShellExecute = false,
        RedirectStandardOutput = true,
        RedirectStandardInput = true,
        ArgumentList = { typeof(CacheProbe).Assembly.Location, path }
    })!;

    [Fact]
    public async Task PersistenceProbeRunsWhenAnotherProcessStillOwnsTheLock()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        using var owner = Start(path);
        try
        {
            Assert.Equal("ready", await Line(owner));
            Assert.Equal("verifying", await Line(owner));
            bool verified = false;
            MsalClientBuilder.VerifyPersistence(path, () => verified = true, lockTimeout: TimeSpan.FromMilliseconds(10));
            Assert.True(verified);
        }
        finally
        {
            owner.StandardInput.Close();
            await owner.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            File.Delete(path + ".test");
        }
        Assert.Equal(0, owner.ExitCode);
    }

    [Fact]
    public void PersistenceProbeRetriesLegacyContention()
    {
        int calls = 0;
        MsalClientBuilder.VerifyPersistence(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")), () =>
        {
            if (++calls < 3)
                throw new Microsoft.Identity.Client.Extensions.Msal.MsalCachePersistenceException("Probe was removed");
        });
        Assert.Equal(3, calls);
    }

    [Fact]
    public async Task ChildInheritsInteractiveSignInBlock()
    {
        var info = OperatingSystem.IsWindows()
            ? new ProcessStartInfo("cmd.exe", "/d /c set PPDS_NO_INTERACTIVE_SIGN_IN")
            : new ProcessStartInfo("printenv", "PPDS_NO_INTERACTIVE_SIGN_IN");
        info.UseShellExecute = false;
        info.RedirectStandardOutput = true;
        using var child = Process.Start(info)!;
        var value = await child.StandardOutput.ReadToEndAsync();
        await child.WaitForExitAsync();
        Assert.Equal(0, child.ExitCode);
        Assert.Equal(OperatingSystem.IsWindows() ? "PPDS_NO_INTERACTIVE_SIGN_IN=1" : "1", value.Trim());
    }

    [Fact]
    public async Task ConcurrentProcessesSerializePersistenceProbe()
    {
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        try
        {
            using var first = Start(path);
            try
            {
                Assert.Equal("ready", await Line(first));
                Assert.Equal("verifying", await Line(first));
                using var second = Start(path);
                try
                {
                    Assert.Equal("ready", await Line(second));
                    var entered = Line(second);
                    // A process that does not wait for the lock ends at once on the first one's open file.
                    await Task.Delay(500);
                    Assert.False(entered.IsCompleted);
                    first.StandardInput.Close();
                    Assert.Equal("verifying", await entered);
                }
                finally
                {
                    second.StandardInput.Close();
                    await second.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(1));
                }
                Assert.Equal(0, second.ExitCode);
            }
            finally
            {
                first.StandardInput.Close();
                await first.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(1));
            }
            Assert.Equal(0, first.ExitCode);
        }
        finally { File.Delete(path + ".test"); }
    }

    private static Task<string?> Line(Process process) =>
        process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromMinutes(1));
}
