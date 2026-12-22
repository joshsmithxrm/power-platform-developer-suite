using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Xrm.Sdk;
using PPDS.Cli.Infrastructure.Errors;

namespace PPDS.Cli.Services.Data;

/// <summary>
/// The code a preview gives and <c>--reviewed</c> takes (#1705). Nothing is stored between the two runs, so the code
/// carries what is needed to tell whether they are about the same change of the same records:
/// <c>kind-change-version-records</c>.
/// <list type="bullet">
/// <item><c>change</c>: a hash of the environment, the table, the record ids and the values to write.</item>
/// <item><c>version</c>: the highest row version of the records. Row versions only go up, across the whole environment,
/// so a record with a higher one was written after the preview.</item>
/// <item><c>records</c>: a hash of each record's id and row version. It decides; <c>version</c> only helps to name the
/// records that differ.</item>
/// </list>
/// It guards against mistakes, not against someone who makes up a code: it is no permission.
/// </summary>
internal static partial class ReviewCode
{
    [GeneratedRegex(@"\A(?<change>(update|delete)-[0-9a-f]{16})-(?<version>[0-9a-f]{1,16})-(?<records>[0-9a-f]{16})\z", RegexOptions.CultureInvariant)]
    private static partial Regex Form();

    /// <summary>The code for <paramref name="change"/> of records that all exist and have a row version.</summary>
    internal static string Create(string organization, DataChange change, IReadOnlyList<RecordState> states) =>
        $"{ChangePart(organization, change)}-{states.Max(s => s.Version!.Value):x}-{RecordsPart(states)}";

    /// <summary>Refuses unless <paramref name="code"/> is for this change and for the records as they are now.</summary>
    /// <exception cref="PpdsException"><c>Validation.InvalidValue</c>: the code is for something else.</exception>
    /// <exception cref="RecordsChangedException">The records differ.</exception>
    internal static void Ensure(string code, string organization, DataChange change, IReadOnlyList<RecordState> states)
    {
        var parts = Form().Match(code);
        if (!parts.Success)
        {
            throw new PpdsException(ErrorCodes.Validation.InvalidValue,
                "The value of --reviewed is not a review code. Nothing was changed. Run the command with --dry-run to get one.");
        }

        if (parts.Groups["change"].Value != ChangePart(organization, change))
        {
            throw new PpdsException(ErrorCodes.Validation.InvalidValue,
                "The review code is for another change: the environment, the table, the operation, the records or the new " +
                "values are not the ones of that preview. Nothing was changed. Run the command again with --dry-run and check the new preview.");
        }

        if (states.All(s => s.Found && s.Version != null) && parts.Groups["records"].Value == RecordsPart(states))
        {
            return;
        }

        // A code is only given when every record exists.
        var highest = long.Parse(parts.Groups["version"].Value, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture);
        throw new RecordsChangedException(change, states.Where(s => !s.Found || s.Version > highest).ToList());
    }

    private static string ChangePart(string organization, DataChange change)
    {
        var kind = change.Kind == DataChangeKind.Delete ? "delete" : "update";
        return $"{kind}-{Hash(writer =>
        {
            writer.Write(kind);
            writer.Write(organization.ToLowerInvariant());
            writer.Write(change.Entity.ToLowerInvariant());
            foreach (var record in change.Records.OrderBy(r => r.Id))
            {
                writer.Write(record.Id.ToByteArray());
                writer.Write(record.Attributes.Count);
                foreach (var (column, value) in record.Attributes.OrderBy(a => a.Key, StringComparer.Ordinal))
                {
                    writer.Write(column);
                    writer.Write(Text(value));
                }
            }
        })}";
    }

    private static string RecordsPart(IReadOnlyList<RecordState> states) => Hash(writer =>
    {
        foreach (var state in states.OrderBy(s => s.Id))
        {
            writer.Write(state.Id.ToByteArray());
            writer.Write(state.Version!.Value);
        }
    });

    private static string Hash(Action<BinaryWriter> write)
    {
        using var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
        {
            write(writer); // strings are written with their length, so no two inputs run into each other
        }

        stream.Position = 0;
        return Convert.ToHexStringLower(SHA256.HashData(stream))[..16];
    }

    /// <summary>A value that <see cref="ColumnValueConverter"/> admits, as text that differs whenever the value does.</summary>
    private static string Text(object? value) => value switch
    {
        null => "null",
        string text => "text:" + text,
        OptionSetValue choice => "choice:" + choice.Value.ToString(CultureInfo.InvariantCulture),
        EntityReference lookup => $"lookup:{lookup.LogicalName}:{lookup.Id:D}",
        Money money => "money:" + money.Value.ToString(CultureInfo.InvariantCulture),
        double number => "double:" + number.ToString("R", CultureInfo.InvariantCulture),
        DateTime date => "date:" + date.ToString("O", CultureInfo.InvariantCulture),
        bool or int or long or decimal or Guid => $"{value.GetType().Name}:{Convert.ToString(value, CultureInfo.InvariantCulture)}",
        _ => throw new InvalidOperationException($"A value of type {value.GetType().Name} has no place in a review code.")
    };
}
