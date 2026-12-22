using System;
using System.Collections.Generic;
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
public sealed record ImportJobOutcome(bool Succeeded, bool HasWarnings, string? Reason)
{
    private const int MaxReasons = 3;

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

        return new ImportJobOutcome(false, false, ReadReason(root, stated));
    }

    private static string ReadReason(XElement root, string? stated)
    {
        var status = (string?)root.Attribute("status");
        if (!string.IsNullOrWhiteSpace(status))
        {
            return WithCode(status, (string?)root.Attribute("errorcode"));
        }

        var failures = root.Descendants("result")
            .Where(r => string.Equals((string?)r.Attribute("result"), "failure", StringComparison.OrdinalIgnoreCase))
            .Select(r => (Text: (string?)r.Attribute("errortext"), Code: (string?)r.Attribute("errorcode")))
            .Where(r => !string.IsNullOrWhiteSpace(r.Text))
            .Select(r => WithCode(r.Text!, r.Code))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        if (failures.Count > 0)
        {
            IEnumerable<string> shown = failures.Take(MaxReasons);
            if (failures.Count > MaxReasons)
            {
                shown = shown.Append($"{failures.Count - MaxReasons} more.");
            }

            return string.Join(" ", shown);
        }

        return string.IsNullOrWhiteSpace(stated)
            ? "The job's result does not say whether it succeeded."
            : $"The job's result is '{stated}', without a reason.";
    }

    private static string WithCode(string text, string? code)
    {
        text = text.Trim();
        if (!text.EndsWith('.'))
        {
            text += ".";
        }

        return string.IsNullOrWhiteSpace(code) || code == "0" ? text : $"{text} ({code})";
    }
}
