using System;
using System.Globalization;
using System.Linq;
using System.Xml;
using System.Xml.Linq;

namespace PPDS.Cli.Services.ImportJobs;

/// <summary>
/// The outcome that a finished import job states in its own record.
/// </summary>
/// <param name="Succeeded">True only when the record says "success" or "warning". A record that says anything else, or cannot be read, is not a success.</param>
/// <param name="HasWarnings">True when the record says "warning".</param>
/// <param name="Reason">Why the job is not a success, or null when it is.</param>
/// <param name="StatesReason">True when <paramref name="Reason"/> is Dataverse's own, false when the record gives none and it only says that.</param>
public sealed record ImportJobOutcome(bool Succeeded, bool HasWarnings, string? Reason, bool StatesReason = false)
{
    private const int MaxReasons = 3;

    /// <summary>True when the record says "failure". Without this and <see cref="Succeeded"/>, the outcome is not known.</summary>
    public bool StatesFailure { get; private init; }

    /// <summary>
    /// How an import ended, from its own result, and why it did not succeed: Succeeded, Failed, or Unknown when the
    /// result does not say. A job that has not ended is In Progress.
    /// </summary>
    /// <param name="job">The import job.</param>
    /// <param name="data">The job's data XML, or null when it has none.</param>
    public static (string Status, string? Reason) ReadStatus(ImportJobInfo job, string? data)
    {
        if (!job.IsComplete)
        {
            return (job.Status, null);
        }

        var outcome = Read(data);
        return (outcome.Succeeded ? "Succeeded" : outcome.StatesFailure ? "Failed" : "Unknown", outcome.Reason);
    }

    /// <summary>
    /// Reads the outcome from an import job's data XML.
    /// </summary>
    /// <remarks>
    /// Only the outcome on the root element decides. Dataverse also records failures of single
    /// components, such as a ribbon rule, in jobs that it reports as successful.
    /// </remarks>
    /// <param name="data">The job's data XML, or null when it has none.</param>
    public static ImportJobOutcome Read(string? data)
    {
        XElement? root = null;
        if (!string.IsNullOrWhiteSpace(data))
        {
            try
            {
                root = XDocument.Parse(data).Root;
            }
            catch (XmlException)
            {
                // Not readable, so it does not state a success.
            }
        }

        if (root == null)
        {
            return new ImportJobOutcome(false, false, "The job has no readable result.");
        }

        var stated = (string?)root.Attribute("succeeded");
        if (string.Equals(stated, "success", StringComparison.OrdinalIgnoreCase))
        {
            return new ImportJobOutcome(true, false, null);
        }

        if (string.Equals(stated, "warning", StringComparison.OrdinalIgnoreCase))
        {
            return new ImportJobOutcome(true, true, null);
        }

        var outcome = ReadReason(root) is { } reason
            ? new ImportJobOutcome(false, false, reason, StatesReason: true)
            : new ImportJobOutcome(false, false, string.IsNullOrWhiteSpace(stated)
                ? "The job's result does not say whether it succeeded."
                : $"The job's result is '{stated}', without a reason.");
        return outcome with { StatesFailure = string.Equals(stated, "failure", StringComparison.OrdinalIgnoreCase) };
    }

    private static string? ReadReason(XElement root)
    {
        // The job's own message can be general, such as a component that is "not in the target system", while the
        // failure of a component says why. Both are given, the job's first.
        var reasons = root.Descendants("result")
            .Where(r => string.Equals((string?)r.Attribute("result"), "failure", StringComparison.OrdinalIgnoreCase))
            .Select(r => (Text: (string?)r.Attribute("errortext"), Code: (string?)r.Attribute("errorcode")))
            .Prepend((Text: (string?)root.Attribute("status"), Code: (string?)root.Attribute("errorcode")))
            .Where(r => !string.IsNullOrWhiteSpace(r.Text))
            .DistinctBy(r => r.Text!.Trim(), StringComparer.Ordinal)
            .Select(r => WithCode(r.Text!, r.Code))
            .ToList();

        if (reasons.Count == 0)
        {
            return null;
        }

        var text = string.Join(" ", reasons.Take(MaxReasons));
        return reasons.Count > MaxReasons ? $"{text} {reasons.Count - MaxReasons} more." : text;
    }

    private static string WithCode(string text, string? code)
    {
        text = text.Trim();
        if (!text.EndsWith('.'))
        {
            text += ".";
        }

        if (string.IsNullOrWhiteSpace(code) || code == "0")
        {
            return text;
        }

        // The job's code is a signed number, a component's is written as 0x8004801F.
        return int.TryParse(code, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number)
            ? $"{text} (0x{number:X8})"
            : $"{text} ({code})";
    }
}
