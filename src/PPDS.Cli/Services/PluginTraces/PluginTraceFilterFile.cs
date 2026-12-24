using System.Text.Json;
using System.Text.Json.Serialization;
using PPDS.Cli.Infrastructure.Errors;

namespace PPDS.Cli.Services.PluginTraces;

/// <summary>
/// Reads the JSON filter file of <c>plugin-traces list</c>. Text that the filter would not apply is refused by name:
/// otherwise the list would hold more than was asked for, and nothing would say so (#2524).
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
            new NameOrNumber<PluginTraceMode>("mode", PluginTraceDeleteFilter.ReadMode, "Sync or Async"),
            new NameOrNumber<PluginTraceOperationType>("operationType", ReadOperationType, "Plugin, WorkflowActivity or Unknown"),
        }
    };

    /// <summary>Reads the filter, or null when the file holds only <c>null</c>.</summary>
    /// <exception cref="PpdsValidationException">Names a property the filter does not have, or one whose value names nothing.</exception>
    /// <exception cref="JsonException">The text is not JSON, or a value has the wrong type.</exception>
    internal static PluginTraceFilter? Parse(string json)
    {
        using (var document = JsonDocument.Parse(json))
        {
            if (document.RootElement.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in document.RootElement.EnumerateObject())
                {
                    if (!Properties.Contains(property.Name, StringComparer.OrdinalIgnoreCase))
                        throw new PpdsValidationException(property.Name,
                            $"The filter file has the property '{property.Name}', which the filter does not have. " +
                            $"It takes {string.Join(", ", Properties[..^1])} and {Properties[^1]}. Nothing was listed.");
                }
            }
        }

        return JsonSerializer.Deserialize<PluginTraceFilter>(json, Options);
    }

    private static PluginTraceOperationType? ReadOperationType(string text) => text.ToLowerInvariant() switch
    {
        "unknown" => PluginTraceOperationType.Unknown,
        "plugin" => PluginTraceOperationType.Plugin,
        "workflowactivity" => PluginTraceOperationType.WorkflowActivity,
        _ => null,
    };

    /// <summary>Takes a name, or the number Dataverse uses for it, which was the only form the file took before.</summary>
    private sealed class NameOrNumber<T>(string property, Func<string, T?> read, string names) : JsonConverter<T>
        where T : struct, Enum
    {
        public override T Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            T? value = null;
            if (reader.TokenType == JsonTokenType.String)
                value = read(reader.GetString()!);
            else if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out var number)
                     && Enum.IsDefined(typeof(T), number))
                value = (T)Enum.ToObject(typeof(T), number);

            return value ?? throw new PpdsValidationException(property,
                $"The filter file's '{property}' is not one the filter knows; use {names}. Nothing was listed.");
        }

        public override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options)
            => throw new NotSupportedException();
    }
}
