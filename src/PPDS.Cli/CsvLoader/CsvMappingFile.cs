using System.Text.Json;
using PPDS.Cli.Services.Data;

namespace PPDS.Cli.CsvLoader;

/// <summary>
/// Reads a mapping file for <c>data load --mapping</c> and <c>data update --mapping</c> (#1916, #1917). The JSON is read
/// as a document first, so that what the serializer would drop silently is refused: two <c>columns</c> entries with the
/// same name or names equal ignoring case, or any property given twice (the serializer keeps the last), a property of the
/// file, of an entry or of its <c>lookup</c> whose name is not one of the mapping's (such as <c>"Columns"</c> for
/// <c>"columns"</c>, or a typo; names that start with <c>_</c> are annotations and are allowed), a file without
/// <c>columns</c>, <c>defaults</c> that hold a value (neither command applies them), and a <c>field</c> or <c>skip</c> of
/// the wrong type. JSON that is not valid is refused too. Every refusal is a <see cref="DataValuesRefusedException"/> that
/// names the entry and repeats nothing of the file, except that a file of another major version is a
/// <see cref="SchemaVersionException"/>, before its content is judged by this version's rules.
/// </summary>
internal static class CsvMappingFile
{
    private static readonly JsonSerializerOptions Options = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private static readonly string[] FileProperties = ["$schema", "version", "entity", "generatedAt", "columns", "defaults"];

    private static readonly string[] EntryProperties = ["field", "skip", "lookup", "dateFormat", "optionsetMap"];

    private static readonly string[] LookupProperties = ["entity", "matchBy", "keyField"];

    /// <summary>Reads <paramref name="json"/> into a mapping, or refuses it.</summary>
    /// <exception cref="DataValuesRefusedException">The file is not a mapping both commands can follow to the letter.</exception>
    /// <exception cref="SchemaVersionException">The file is of another major version.</exception>
    public static CsvMappingConfig Read(string json)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json);
        }
        catch (JsonException)
        {
            // The parser's message can quote the file, so only the fact is kept.
            throw Refused(null, "The mapping file is not valid JSON.");
        }

        using (document)
        {
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                throw Refused(null, "The mapping file is not a JSON object.");
            }

            if (document.RootElement.TryGetProperty("version", out var version) && version.ValueKind == JsonValueKind.String)
            {
                CsvMappingSchema.ValidateVersion(version.GetString());
            }

            var problems = new List<DataValueProblem>();
            NameProblems(document.RootElement, FileProperties, null, "", problems);
            if (document.RootElement.TryGetProperty("defaults", out var defaults)
                && defaults.ValueKind != JsonValueKind.Null
                && !(defaults.ValueKind == JsonValueKind.Object && !defaults.EnumerateObject().Any()))
            {
                problems.Add(new DataValueProblem(null, null,
                    "The mapping file gives 'defaults', which this command does not apply; add the values to the file as a column."));
            }

            if (!document.RootElement.TryGetProperty("columns", out var columns))
            {
                problems.Add(new DataValueProblem(null, null, "The mapping file has no 'columns'."));
            }
            else if (columns.ValueKind != JsonValueKind.Object)
            {
                problems.Add(new DataValueProblem(null, null, "The mapping file's 'columns' is not a JSON object."));
            }
            else
            {
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var column in columns.EnumerateObject())
                {
                    if (!seen.Add(column.Name))
                    {
                        problems.Add(new DataValueProblem(null, column.Name,
                            "The mapping file has more than one entry for this column (the same name, or names equal ignoring case), so which is meant is not certain."));
                        continue;
                    }

                    EntryProblems(column, problems);
                }
            }

            if (problems.Count > 0)
            {
                throw new DataValuesRefusedException(problems);
            }
        }

        try
        {
            return JsonSerializer.Deserialize<CsvMappingConfig>(json, Options)
                ?? throw Refused(null, "The mapping file is empty.");
        }
        catch (JsonException)
        {
            throw Refused(null, "The mapping file does not have a mapping's shape: a property has a value of the wrong type.");
        }
    }

    private static void EntryProblems(JsonProperty column, List<DataValueProblem> problems)
    {
        if (column.Value.ValueKind != JsonValueKind.Object)
        {
            problems.Add(new DataValueProblem(null, column.Name, "The mapping file's entry for this column is not a JSON object."));
            return;
        }

        NameProblems(column.Value, EntryProperties, column.Name, "", problems);

        if (column.Value.TryGetProperty("field", out var field) && field.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))
        {
            problems.Add(new DataValueProblem(null, column.Name, "The mapping file's 'field' for this column is not text."));
        }

        if (column.Value.TryGetProperty("skip", out var skip) && skip.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            problems.Add(new DataValueProblem(null, column.Name, "The mapping file's 'skip' for this column is not true or false."));
        }

        if (column.Value.TryGetProperty("lookup", out var lookup) && lookup.ValueKind == JsonValueKind.Object)
        {
            NameProblems(lookup, LookupProperties, column.Name, "lookup: ", problems);
        }

        if (column.Value.TryGetProperty("optionsetMap", out var labels) && labels.ValueKind == JsonValueKind.Object
            && labels.EnumerateObject().GroupBy(l => l.Name, StringComparer.Ordinal).Any(g => g.Count() > 1))
        {
            problems.Add(new DataValueProblem(null, column.Name, "optionsetMap: a label is given more than once, so which value is meant is not certain."));
        }
    }

    /// <summary>The properties of <paramref name="element"/> that are not known, and the known ones given more than once.</summary>
    private static void NameProblems(JsonElement element, string[] known, string? column, string where, List<DataValueProblem> problems)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in element.EnumerateObject())
        {
            if (UnknownName(property.Name, known) is { } unknown)
            {
                problems.Add(new DataValueProblem(null, column, where + unknown));
            }
            else if (!seen.Add(property.Name) && !property.Name.StartsWith('_'))
            {
                problems.Add(new DataValueProblem(null, column,
                    $"{where}The mapping file gives '{property.Name}' more than once, so which is meant is not certain."));
            }
        }
    }

    private static string? UnknownName(string name, string[] known)
    {
        if (name.StartsWith('_') || known.Contains(name, StringComparer.Ordinal))
        {
            return null;
        }

        var meant = known.FirstOrDefault(k => string.Equals(k, name, StringComparison.OrdinalIgnoreCase));
        return meant != null
            ? $"The mapping file's property '{name}' is not one of the mapping's; names are case-sensitive: '{meant}'."
            : $"The mapping file's property '{name}' is not one of the mapping's ({string.Join(", ", known)}).";
    }

    private static DataValuesRefusedException Refused(string? column, string message) =>
        new([new DataValueProblem(null, column, message)]);
}
