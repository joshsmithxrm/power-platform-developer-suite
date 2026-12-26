using System.CommandLine;
using System.Runtime.InteropServices;
using Microsoft.Extensions.DependencyInjection;
using PPDS.Cli.Infrastructure;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Services.UpdateCheck;

namespace PPDS.Cli.Commands;

/// <summary>
/// Displays version information for the PPDS CLI and optionally checks for updates or self-updates.
/// </summary>
public static class VersionCommand
{
    public static Command Create()
    {
        var command = new Command("version", "Show version information for the PPDS CLI");

        var checkOption = new Option<bool>("--check")
        {
            Description = "Check NuGet for the latest available version"
        };

        var updateOption = new Option<bool>("--update")
        {
            Description = "Update PPDS CLI to the latest version"
        };

        var stableOption = new Option<bool>("--stable")
        {
            Description = "Force update to latest stable version"
        };

        var preReleaseOption = new Option<bool>("--prerelease")
        {
            Description = "Force update to latest pre-release version"
        };

        var yesOption = new Option<bool>("--yes", new[] { "-y" })
        {
            Description = "Skip confirmation prompt"
        };

        command.Options.Add(checkOption);
        command.Options.Add(updateOption);
        command.Options.Add(stableOption);
        command.Options.Add(preReleaseOption);
        command.Options.Add(yesOption);

        command.SetAction(async (parseResult, cancellationToken) =>
        {
            var runtimeVersion = System.Environment.Version.ToString();
            var platform = RuntimeInformation.OSDescription;

            Console.Error.WriteLine($"PPDS CLI v{ErrorOutput.Version}");
            Console.Error.WriteLine($"SDK v{ErrorOutput.SdkVersion}");
            Console.Error.WriteLine($".NET {runtimeVersion}");
            Console.Error.WriteLine($"Platform: {platform}");

            var update = parseResult.GetValue(updateOption);
            var stable = parseResult.GetValue(stableOption);
            var preRelease = parseResult.GetValue(preReleaseOption);
            var yes = parseResult.GetValue(yesOption);
            var check = parseResult.GetValue(checkOption);

            // Validate: --stable and --prerelease require --update
            if ((stable || preRelease) && !update)
            {
                Console.Error.WriteLine("Error: --stable and --prerelease require --update.");
                return ExitCodes.InvalidArguments;
            }

            // Validate mutual exclusivity (AC-49)
            if (stable && preRelease)
            {
                Console.Error.WriteLine("Error: --stable and --prerelease are mutually exclusive.");
                return ExitCodes.InvalidArguments;
            }

            if (update)
            {
                return await HandleUpdateAsync(stable, preRelease, yes, cancellationToken);
            }

            if (check)
            {
                return await HandleCheckAsync(cancellationToken);
            }

            return ExitCodes.Success;
        });

        return command;
    }

    private static async Task<int> HandleCheckAsync(CancellationToken cancellationToken)
    {
        Console.Error.WriteLine();
        Console.Error.WriteLine("Checking for updates...");

        await using var localProvider = ProfileServiceFactory.CreateLocalProvider();
        var service = localProvider.GetRequiredService<IUpdateCheckService>();
        var warningService = localProvider.GetRequiredService<IVersionWarningService>();
        var install = InstallLocation.Current(InstallLocation.CliPackageId);

        var warningCheck = warningService.CheckAsync(cancellationToken);
        var result = await service.CheckAsync(ErrorOutput.Version, cancellationToken)
            .ConfigureAwait(false);
        var (warningsChecked, warning) = await warningCheck.ConfigureAwait(false);

        // Without an answer now, the last known warning still counts
        warning ??= warningsChecked ? null : warningService.GetLastKnown();
        if (warning is not null)
        {
            Console.Error.WriteLine();
            VersionWarningNotice.Write(warning, install);
            Console.Error.WriteLine();
        }
        else if (!warningsChecked)
        {
            Console.Error.WriteLine("Unable to check whether nuget.org has a warning for this version.");
        }

        if (result is null)
        {
            Console.Error.WriteLine("Unable to check for updates (network unavailable or check failed).");
            return ExitCodes.Success;
        }

        if (result.LatestStableVersion is not null)
            Console.Error.WriteLine($"Latest stable:      {result.LatestStableVersion}");

        if (result.LatestPreReleaseVersion is not null)
            Console.Error.WriteLine($"Latest pre-release: {result.LatestPreReleaseVersion}");

        // A warning already says what to update to, and the newest version can have a warning itself.
        if (warning is not null)
            return ExitCodes.Success;

        if (result.UpdateAvailable && result.UpdateCommand is not null)
        {
            Console.Error.WriteLine();
            if (result.StableUpdateAvailable)
                Console.Error.WriteLine($"Update available: {result.LatestStableVersion} ({install.HowToUpdate(result.LatestStableVersion!)})");
            if (result.PreReleaseUpdateAvailable)
                Console.Error.WriteLine($"Pre-release available: {result.LatestPreReleaseVersion} ({install.HowToUpdate(result.LatestPreReleaseVersion!, "--prerelease")})");
        }
        else
        {
            Console.Error.WriteLine();
            Console.Error.WriteLine("You are up to date.");
        }

        return ExitCodes.Success;
    }

    /// <summary>
    /// Builds the <c>--update</c> confirmation from <see cref="UpdateTrack.SelectTarget"/>.
    /// <paramref name="upToDate"/> is <see langword="true"/> when there is nothing to install on
    /// <paramref name="channel"/>; the prompt is <see langword="null"/> then, or when the target version is unknown.
    /// </summary>
    internal static string? GetConfirmationPrompt(
        UpdateCheckResult checkResult,
        UpdateChannel channel,
        out bool upToDate)
    {
        var target = UpdateTrack.SelectTarget(checkResult, channel);
        upToDate = target is null;
        return target?.Version is { } version ? $"Update to {version}? [Y/n] " : null;
    }

    private static async Task<int> HandleUpdateAsync(
        bool forceStable,
        bool forcePreRelease,
        bool skipConfirmation,
        CancellationToken cancellationToken)
    {
        var channel = forceStable ? UpdateChannel.Stable
            : forcePreRelease ? UpdateChannel.PreRelease
            : UpdateChannel.Current;

        Console.Error.WriteLine();
        Console.Error.WriteLine("Checking for updates...");

        try
        {
            await using var localProvider = ProfileServiceFactory.CreateLocalProvider();
            var service = localProvider.GetRequiredService<IUpdateCheckService>();

            // First check what's available (no side effects)
            var checkResult = await service.CheckAsync(ErrorOutput.Version, cancellationToken)
                .ConfigureAwait(false);

            if (checkResult is null)
            {
                Console.Error.WriteLine("Unable to check for updates (network unavailable or check failed).");
                return ErrorExitCodes.Of(ErrorCodes.UpdateCheck.NetworkError);
            }

            // Same channel decision as the startup notice and UpdateAsync
            var confirmationPrompt = GetConfirmationPrompt(checkResult, channel, out var upToDate);
            if (upToDate)
            {
                Console.Error.WriteLine("You are already up to date.");
                return ExitCodes.Success;
            }

            // Confirm BEFORE spawning (the fix)
            if (!skipConfirmation && confirmationPrompt is not null)
            {
                Console.Error.Write(confirmationPrompt);
                var response = Console.ReadLine();
                if (!string.IsNullOrEmpty(response) &&
                    !response.StartsWith("y", StringComparison.OrdinalIgnoreCase))
                {
                    Console.Error.WriteLine("Update cancelled.");
                    return ExitCodes.Success;
                }
            }

            // NOW spawn the update (after confirmation)
            var result = await service.UpdateAsync(channel, cancellationToken)
                .ConfigureAwait(false);

            if (result.IsNonGlobalInstall)
            {
                Console.Error.WriteLine(result.ErrorMessage);
                if (result.ManualCommand is not null)
                    Console.Error.WriteLine($"  Run: {result.ManualCommand}");
                return ExitCodes.Success;
            }

            Console.Error.WriteLine($"Updating to {result.InstalledVersion}...");
            Console.Error.WriteLine("The update will complete in the background.");
            return ExitCodes.Success;
        }
        catch (PpdsException ex)
        {
            Console.Error.WriteLine($"Error: {ex.UserMessage}");
            if (ex.Context?.TryGetValue("manualCommand", out var cmd) == true)
                Console.Error.WriteLine($"  Run manually: {cmd}");
            return ExceptionMapper.ToExitCode(ex);
        }
    }
}
