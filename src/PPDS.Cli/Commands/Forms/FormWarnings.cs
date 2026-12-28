using PPDS.Cli.Infrastructure.Progress;

namespace PPDS.Cli.Commands.Forms;

/// <summary>
/// Writes the warnings of a form command to stderr and keeps them for its JSON result. Progress is not shown.
/// </summary>
internal sealed class FormWarnings : IProgressReporter
{
    private readonly List<string> _warnings = [];

    /// <summary>The warnings, or null when there are none, which leaves the field out of the JSON.</summary>
    internal IReadOnlyList<string>? ForJson => _warnings.Count > 0 ? _warnings : null;

    public void ReportWarning(string message)
    {
        _warnings.Add(message);
        Console.Error.WriteLine($"Warning: {message}");
    }

    public void ReportProgress(ProgressSnapshot snapshot) { }

    public void ReportPhase(string phase, string? detail = null) { }

    public void ReportInfo(string message) { }
}
