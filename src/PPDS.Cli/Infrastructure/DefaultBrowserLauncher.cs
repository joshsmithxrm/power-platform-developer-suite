using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;

namespace PPDS.Cli.Infrastructure;

/// <summary>
/// Production <see cref="IBrowserLauncher"/> that spawns the OS default browser.
/// </summary>
public sealed class DefaultBrowserLauncher : IBrowserLauncher
{
    /// <inheritdoc />
    public bool OpenUrl(string url)
    {
        BrowserHelper.ValidateUrl(url);

        try
        {
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                // S2: UseShellExecute required to open URL in the user's default browser on Windows.
                Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            }
            else if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
            {
                Process.Start("/usr/bin/open", url);
            }
            else
            {
                Process.Start(
                    SystemPrograms.FindOnPath("xdg-open") ?? throw new FileNotFoundException("xdg-open was not found."), url);
            }
            return true;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Could not open browser: {ex.Message}");
            Console.Error.WriteLine($"Please visit: {url}");
            return false;
        }
    }
}
