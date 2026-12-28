using System.Globalization;
using System.Text;
using PPDS.Cli.Commands;
using PPDS.Cli.Services.UpdateCheck;

namespace PPDS.Cli.Infrastructure;

/// <summary>
/// The text that tells a user that nuget.org has a warning for the installed version. No I/O except <see cref="Write"/>.
/// </summary>
public static class VersionWarningNotice
{
    /// <summary>A message on nuget.org that is longer than this is cut, and the notice says so.</summary>
    internal const int MaxMessageLength = 1000;

    private const int MaxVulnerabilities = 3;
    private const int MaxLinkLength = 200;

    /// <summary>
    /// Whether this CLI command shows the warning and looks for a new one. All do, also with <c>--quiet</c>, except those
    /// that only print the help or the version, and <c>version --check</c>, which asks nuget.org itself.
    /// </summary>
    internal static bool AppliesTo(string[] args)
    {
        if (args.Length == 0 || args[0].Equals("--version", StringComparison.OrdinalIgnoreCase)
            || args.Any(a => a is "--help" or "-h" or "-?"))
        {
            return false;
        }

        return !(args[0].Equals("version", StringComparison.OrdinalIgnoreCase)
            && args.Contains("--check", StringComparer.OrdinalIgnoreCase));
    }

    /// <summary>Writes the warning to stderr, its first line in red where the terminal shows colors.</summary>
    public static void Write(VersionWarning warning, InstallLocation install, string? afterUpdate = null)
    {
        var lines = Format(warning, install, afterUpdate);
        ErrorOutput.WriteLine(lines[0]);
        foreach (var line in lines.Skip(1))
            Console.Error.WriteLine(line);
    }

    /// <summary>The lines of the warning: what is wrong, the text from nuget.org, how to update, and where it is published.</summary>
    internal static IReadOnlyList<string> Format(VersionWarning warning, InstallLocation install, string? afterUpdate = null)
    {
        var headline = warning.Kind == VersionWarningKind.Security ? "SECURITY WARNING" : "WARNING";
        var lines = new List<string> { $"{headline}: {install.PackageId} {Clean(warning.Version)} {Problem(warning.Kind)}." };

        var message = Clean(warning.Message);
        if (message.StartsWith(VersionWarning.SecurityPrefix, StringComparison.OrdinalIgnoreCase))
            message = message[VersionWarning.SecurityPrefix.Length..].TrimStart();
        if (message.Length > MaxMessageLength)
            message = $"{Cut(message)} ... (cut here; the whole text is on the page below)";
        if (message.Length > 0)
            lines.Add($"  {message}");

        // The most severe first. The severity is a single digit.
        var worst = warning.Vulnerabilities.OrderByDescending(v => v.Severity, StringComparer.Ordinal).Take(MaxVulnerabilities);
        foreach (var vulnerability in worst)
        {
            var severity = vulnerability.Severity switch
            {
                "0" => "low", "1" => "moderate", "2" => "high", "3" => "critical", _ => "not given"
            };
            var page = Uri.TryCreate(Clean(vulnerability.AdvisoryUrl), UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps
                    && uri.AbsoluteUri.Length <= MaxLinkLength
                ? $" {uri.AbsoluteUri}"
                : "";
            lines.Add($"  Known vulnerability, severity {severity}.{page}");
        }

        if (warning.Vulnerabilities.Count > MaxVulnerabilities)
            lines.Add($"  {MaxVulnerabilities} of {warning.Vulnerabilities.Count} known vulnerabilities shown. All are on the page below.");

        lines.Add($"  {WhatToDo(warning, install, afterUpdate)}");
        lines.Add($"  Published on {PackagePage(warning, install)}");
        return lines;
    }

    /// <summary>
    /// The warning for an AI agent that uses the MCP server. It has none of the text from nuget.org, because an agent
    /// can take text for instructions.
    /// </summary>
    public static string ForAgent(VersionWarning warning, InstallLocation install, string? afterUpdate = null) =>
        $"The installed {install.PackageId} {Clean(warning.Version)} {Problem(warning.Kind)}, according to a warning on nuget.org. "
        + "Tell the user this once, before you use the tools of this server, and say what to do. "
        + $"{WhatToDo(warning, install, afterUpdate)} Details: {PackagePage(warning, install)}";

    private static string Problem(VersionWarningKind kind) => kind switch
    {
        VersionWarningKind.Security => "has a known security problem",
        VersionWarningKind.SeriousProblem => "has a known serious problem",
        _ => "is marked as deprecated"
    };

    private static string WhatToDo(VersionWarning warning, InstallLocation install, string? afterUpdate)
    {
        if (warning.UpdateTo is null)
            return $"No newer version without a warning is published yet. Look for one on https://www.nuget.org/packages/{install.PackageId}";

        var version = Clean(warning.UpdateTo);
        var option = warning.UpdateOption is null ? null : Clean(warning.UpdateOption);
        var update = $"Update now to {version}, {install.HowToUpdate(version, option)}";
        return afterUpdate is null ? update : $"{update} ({afterUpdate})";
    }

    private static string PackagePage(VersionWarning warning, InstallLocation install) =>
        $"https://www.nuget.org/packages/{install.PackageId}/{Clean(warning.Version)}";

    /// <summary>
    /// Makes text from outside safe to print: one line, without control characters (which can move the cursor or recolor
    /// the terminal) and without invisible ones (which can reorder what is read).
    /// </summary>
    internal static string Clean(string? text)
    {
        var clean = new StringBuilder();
        foreach (var rune in (text ?? "").EnumerateRunes())
        {
            var printable = Rune.GetUnicodeCategory(rune) is not (UnicodeCategory.Control or UnicodeCategory.Format
                or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator or UnicodeCategory.SpaceSeparator
                or UnicodeCategory.PrivateUse or UnicodeCategory.OtherNotAssigned);
            if (printable)
                clean.Append(rune);
            else if (clean.Length > 0 && clean[^1] != ' ')
                clean.Append(' ');
        }

        return clean.ToString().TrimEnd();
    }

    /// <summary>Cuts between words where possible, so that no half link is left.</summary>
    private static string Cut(string text)
    {
        var space = text.LastIndexOf(' ', MaxMessageLength);
        if (space > 0)
            return text[..space];
        return text[..(char.IsHighSurrogate(text[MaxMessageLength - 1]) ? MaxMessageLength - 1 : MaxMessageLength)];
    }
}
