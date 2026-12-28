using System.Text.Json.Serialization;

namespace PPDS.Cli.Services.UpdateCheck;

/// <summary>What kind of problem a warning is about.</summary>
public enum VersionWarningKind
{
    /// <summary>The version is deprecated for another reason than a problem in it.</summary>
    Deprecated,

    /// <summary>The version has a serious fault (nuget.org: "has critical bugs").</summary>
    SeriousProblem,

    /// <summary>The version has a security problem.</summary>
    Security
}

/// <summary>
/// The warning that nuget.org has for one version of a package. The texts are kept as nuget.org sent them:
/// whoever prints them cleans them first.
/// </summary>
public sealed record VersionWarning
{
    /// <summary>nuget.org has no reason for "security", so a deprecation message says it by starting with this.</summary>
    internal const string SecurityPrefix = "Security:";

    /// <summary>The version that has the warning, without build metadata.</summary>
    public required string Version { get; init; }

    /// <summary>The reasons of the deprecation, such as <c>CriticalBugs</c>; empty without a deprecation.</summary>
    public IReadOnlyList<string> Reasons { get; init; } = [];

    /// <summary>The message of the deprecation.</summary>
    public string? Message { get; init; }

    /// <summary>The known vulnerabilities of the version.</summary>
    public IReadOnlyList<VersionVulnerability> Vulnerabilities { get; init; } = [];

    /// <summary>The newest version to update to that has no warning, or null when there is none.</summary>
    public string? UpdateTo { get; init; }

    /// <summary>What <c>dotnet tool update</c> needs to install <see cref="UpdateTo"/>, such as <c>--prerelease</c>, or null.</summary>
    public string? UpdateOption { get; init; }

    /// <summary>What the warning is about.</summary>
    [JsonIgnore]
    public VersionWarningKind Kind =>
        Vulnerabilities.Count > 0 || Message?.TrimStart().StartsWith(SecurityPrefix, StringComparison.OrdinalIgnoreCase) == true
            ? VersionWarningKind.Security
            : Reasons.Contains("CriticalBugs", StringComparer.OrdinalIgnoreCase)
                ? VersionWarningKind.SeriousProblem
                : VersionWarningKind.Deprecated;
}

/// <summary>One known vulnerability of a version.</summary>
/// <param name="Severity">nuget.org's number for the severity, 0 (low) to 3 (critical).</param>
/// <param name="AdvisoryUrl">The page of the advisory.</param>
public sealed record VersionVulnerability(string? Severity, string? AdvisoryUrl);
