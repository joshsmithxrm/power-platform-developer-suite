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
/// <item><c>change</c>: a hash of the environment, the table and the values to write, without the records, so that a
/// filter that no longer selects the same records is told apart from another change.</item>
/// <item><c>version</c>: the highest row version of the records. Row versions only go up, across the whole environment,
/// so a record with a higher one was written after the preview.</item>
/// <item><c>records</c>: a hash of each record's id, row version, current values and values to write. It decides;
/// <c>version</c> only helps to name the records that differ.</item>
/// </list>
/// It guards against mistakes, not against someone who makes up a code: it is no permission.
/// </summary>
internal static partial class ReviewCode
{
    [GeneratedRegex(@"\A(?<change>(update|delete)-[0-9a-f]{16})-(?<version>[0-9a-f]{1,16})-(?<records>[0-9a-f]{16})\z", RegexOptions.CultureInvariant)]
    private static partial Regex Form();

    /// <summary>The code for <paramref name="change"/> of records that all exist and have a row version.</summary>
    internal static string Create(string organization, DataChange change, IReadOnlyList<RecordState> states) =>
        $"{ChangePart(organization, change)}-{states.Max(s => s.Version!.Value):x}-{RecordsPart(change, states)}";

    /// <summary>Refuses unless <paramref name="code"/> is for this change and for the records as they are now.</summary>
    /// <exception cref="PpdsException"><c>Validation.InvalidValue</c>: the code is for something else.</exception>
    /// <exception cref="RecordsChangedException">The records differ, or there are none.</exception>
    internal static void Ensure(string code, string organization, DataChange change, IReadOnlyList<RecordState> states)
    {
        var parts = Form().Match(code);
        if (!parts.Success)
        {
            throw new PpdsException(ErrorCodes.Validation.InvalidValue,
                "The value of --reviewed is not a review code. Nothing was changed. Run the command with --dry-run to get one.");
        }

        if (change.Records.Count == 0)
        {
            // A preview without records gives no code.
            throw new RecordsChangedException(change, [], complete: false);
        }

        if (parts.Groups["change"].Value != ChangePart(organization, change))
        {
            throw new PpdsException(ErrorCodes.Validation.InvalidValue,
                "The review code is for another change: the environment, the table, the operation or the new " +
                "values are not the ones of that preview. Nothing was changed. Run the command again with --dry-run and check the new preview.");
        }

        if (states.All(s => s.Found && s.Version != null) && parts.Groups["records"].Value == RecordsPart(change, states))
        {
            return;
        }

        // A code is only given when every record exists. A value kept in another table can differ without a higher
        // version, so these need not be all.
        var highest = long.Parse(parts.Groups["version"].Value, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture);
        throw new RecordsChangedException(change, states.Where(s => !s.Found || s.Version > highest).ToList(), complete: false);
    }

    /// <summary>A hash of the current values of <paramref name="columns"/> in <paramref name="record"/>.</summary>
    internal static string HashValues(Entity record, IEnumerable<string> columns) => Hash(writer =>
    {
        foreach (var column in columns.Order(StringComparer.Ordinal))
        {
            writer.Write(column);
            writer.Write(Text(record.Contains(column) ? record[column] : null));
        }
    });

    private static string ChangePart(string organization, DataChange change)
    {
        var kind = change.Kind == DataChangeKind.Delete ? "delete" : "update";
        var values = change.Records.Select(NewValues).Distinct().Order(StringComparer.Ordinal).ToList();
        return $"{kind}-{Hash(writer =>
        {
            writer.Write(kind);
            writer.Write(organization.ToLowerInvariant());
            writer.Write(change.Entity.ToLowerInvariant());
            values.ForEach(writer.Write);
        })}";
    }

    private static string RecordsPart(DataChange change, IReadOnlyList<RecordState> states) => Hash(writer =>
    {
        foreach (var (record, state) in change.Records.Zip(states).OrderBy(pair => pair.First.Id))
        {
            writer.Write(state.Id.ToByteArray());
            writer.Write(state.Version!.Value);
            writer.Write(state.Values);
            writer.Write(NewValues(record));
        }
    });

    private static string NewValues(Entity record) => HashValues(record, record.Attributes.Keys);

    private static string Hash(Action<BinaryWriter> write)
    {
        using var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
        {
            write(writer); // strings are written with their length, so no two inputs run into each other
        }

        stream.Position = 0;
        return Convert.ToHexString(SHA256.HashData(stream))[..16].ToLowerInvariant();
    }

    /// <summary>A value as text that differs whenever the value does.</summary>
    private static string Text(object? value) => value switch
    {
        null or "" => "null", // Dataverse stores empty text as no value
        string text => "text:" + text,
        OptionSetValue choice => "choice:" + choice.Value.ToString(CultureInfo.InvariantCulture),
        OptionSetValueCollection choices => "choices:" + string.Join(',', choices.Select(c => c.Value).Order()),
        EntityReference lookup => $"lookup:{lookup.LogicalName}:{lookup.Id:D}",
        EntityCollection list => "list:" + string.Join(',', list.Entities.Select(e => HashValues(e, e.Attributes.Keys))),
        Money money => "number:" + UpdatePreviewValue.Number(money.Value),
        decimal number => "number:" + UpdatePreviewValue.Number(number),
        double number => "double:" + number.ToString("R", CultureInfo.InvariantCulture),
        DateTime date => "date:" + date.ToString("O", CultureInfo.InvariantCulture),
        byte[] bytes => "bytes:" + Convert.ToBase64String(bytes),
        _ => $"{value.GetType().Name}:{Convert.ToString(value, CultureInfo.InvariantCulture)}"
    };
}
