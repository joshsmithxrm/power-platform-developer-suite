using System.Text.Json;
using System.Text.Json.Serialization;
using PPDS.Cli.Infrastructure.Errors;

namespace PPDS.Cli.Services.PluginTraces;

/// <summary>
/// Reads the JSON filter file of <c>plugin-traces list</c>. What the filter would not apply is named in a warning:
/// otherwise the list could hold more than was asked for, and nothing would say so (#2524).
/// </summary>
internal static class PluginTraceFilterFile
{
    private static readonly string[] Properties =
        typeof(PluginTraceFilter).GetProperties().Select(p => JsonNamingPolicy.CamelCase.ConvertName(p.Name)).ToArray();

    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true,
        Converters =
        {
            new NameOrNumber<PluginTraceMode>("mode", PluginTraceDeleteFilter.ReadMode, ModeNames),
            new NameOrNumber<PluginTraceOperationType>("operationType", ReadOperationType, OperationTypeNames),
        }
    };

    private const string ModeNames = "Sync or Async";
    private const string OperationTypeNames = "Plugin, WorkflowActivity or Unknown";

    /// <summary>Reads the filter, or null when the file holds only <c>null</c>, and what to warn about.</summary>
    /// <exception cref="PpdsValidationException">Text for the mode or the operation type names none.</exception>
    /// <exception cref="JsonException">The text is not JSON, or a value has the wrong type.</exception>
    internal static (PluginTraceFilter? Filter, IReadOnlyList<string> Warnings) Parse(string json)
    {
        var filter = JsonSerializer.Deserialize<PluginTraceFilter>(json, Options);
        var warnings = new List<string>();
        if (filter == null)
            return (null, warnings);

        using var document = JsonDocument.Parse(json);
        var ignored = document.RootElement.EnumerateObject().Select(p => p.Name)
            .Where(name => !Properties.Contains(name, StringComparer.OrdinalIgnoreCase)).Distinct().ToArray();
        if (ignored.Length > 0)
            warnings.Add($"Ignored in the filter file, because the filter has no such property: {string.Join(", ", ignored.Select(name => $"'{name}'"))}. " +
                $"The filter takes {string.Join(", ", Properties[..^1])} and {Properties[^1]}.");
        if (filter.Mode is { } mode && !Enum.IsDefined(mode))
            warnings.Add(UnknownNumber("mode", (int)mode, ModeNames));
        if (filter.OperationType is { } type && !Enum.IsDefined(type))
            warnings.Add(UnknownNumber("operationType", (int)type, OperationTypeNames));
        return (filter, warnings);
    }

    private static string UnknownNumber(string property, int value, string names)
        => $"The filter file's '{property}' is {value}, which PPDS does not know. Only traces with that value are listed. Use {names}.";

    private static PluginTraceOperationType? ReadOperationType(string text) => text.ToLowerInvariant() switch
    {
        "unknown" => PluginTraceOperationType.Unknown,
        "plugin" => PluginTraceOperationType.Plugin,
        "workflowactivity" => PluginTraceOperationType.WorkflowActivity,
        _ => null,
    };

    /// <summary>Takes a name, or a number, which was the only form the file took before.</summary>
    private sealed class NameOrNumber<T>(string property, Func<string, T?> read, string names) : JsonConverter<T>
        where T : struct, Enum
    {
        public override T Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            T? value = null;
            if (reader.TokenType == JsonTokenType.String)
                value = read(reader.GetString()!);
            else if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out var number))
                value = (T)Enum.ToObject(typeof(T), number);

            return value ?? throw new PpdsValidationException(property,
                $"The filter file's '{property}' is not one the filter knows; use {names}. Nothing was listed.");
        }

        public override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options)
            => throw new NotSupportedException();
    }
}
