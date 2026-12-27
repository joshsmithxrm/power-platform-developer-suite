using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Plugins.Models;
using PPDS.Cli.Plugins.Registration;

namespace PPDS.Cli.Services.Plugins;

/// <summary>Shared nonsecret managed-field plan for registration writes and comparison.</summary>
internal static class PluginRegistrationNormalizer
{
    private static readonly HashSet<string> StepResets = new(StringComparer.Ordinal)
    {
        "filteringAttributes", "unsecureConfiguration", "description", "runAsUser",
        "asyncAutoDelete", "canBeBypassed", "canUseReadOnlyConnection"
    };
    private static readonly HashSet<string> ImageResets = new(StringComparer.Ordinal) { "attributes", "description" };

    /// <summary>Optional step fields version 2.0 resets on omission (and that resetFields may name).</summary>
    internal static IReadOnlyCollection<string> ResettableStepFields => StepResets;

    /// <summary>Optional image fields version 2.0 resets on omission (and that resetFields may name).</summary>
    internal static IReadOnlyCollection<string> ResettableImageFields => ImageResets;

    // Fields PPDS CLI 1.4.2 compared for every matched step/image, set or not. Diff keeps comparing
    // them against "none" when a missing/1.0 file omits them, so upgrading never turns that drift gate green.
    private static readonly string[] LegacyComparedStepFields = ["filteringAttributes"];
    private static readonly string[] LegacyComparedImageFields = ["attributes"];

    internal static IReadOnlyDictionary<string, object?> NormalizeStep(PluginStepConfig config, RegistrationOperationIntent intent) =>
        NormalizeStepCore(config, intent, rejectUnknownFields: true);

    /// <summary>
    /// For a missing/1.0 step, the 1.4.2-compared fields the legacy plan leaves unmanaged (omitted, null or
    /// empty, and not in resetFields). Diff compares each against "none"; deploy still preserves them.
    /// Empty for version 2.0, which manages every resettable field.
    /// </summary>
    internal static IReadOnlyList<string> LegacyComparedOmissions(PluginStepConfig config)
    {
        if (config.OperationIntent == RegistrationOperationIntent.Reconcile) return [];
        var legacy = NormalizeStep(config, RegistrationOperationIntent.Deploy);
        return LegacyComparedStepFields.Where(f => !legacy.ContainsKey(f)).ToList();
    }

    /// <summary>
    /// Image counterpart of <see cref="LegacyComparedOmissions(PluginStepConfig)"/>. Like diff, the
    /// step's file contract selects the image plan.
    /// </summary>
    internal static IReadOnlyList<string> LegacyComparedOmissions(PluginStepConfig step, PluginImageConfig config)
    {
        if (step.OperationIntent == RegistrationOperationIntent.Reconcile) return [];
        var legacy = NormalizeImage(config, step.Message, RegistrationOperationIntent.Deploy);
        return LegacyComparedImageFields.Where(f => !legacy.ContainsKey(f)).ToList();
    }

    // The messages for which Microsoft's Plug-in Registration Tool offers filtering attributes. Dataverse stores a filter
    // on other messages too, but ignores it there and runs the step every time (seen with Delete and Assign, GH #2687).
    private static readonly HashSet<string> FilterableMessages = new(StringComparer.OrdinalIgnoreCase)
    {
        "Create", "CreateMultiple", "Update", "UpdateMultiple", "OnExternalUpdated"
    };

    /// <summary>The messages <see cref="SupportsFilteringAttributes"/> accepts, for messages to the user.</summary>
    internal const string FilterableMessageList = "Create, CreateMultiple, Update, UpdateMultiple or OnExternalUpdated";

    /// <summary>Whether a supplied non-empty filteringAttributes is accepted for this step message.</summary>
    internal static bool SupportsFilteringAttributes(string? message) =>
        message != null && FilterableMessages.Contains(message);

    /// <summary>Whether diff compares this omitted legacy field (and so reports it as drift, not advisory).</summary>
    internal static bool IsLegacyComparedField(string field, bool onImage) =>
        (onImage ? LegacyComparedImageFields : LegacyComparedStepFields).Contains(field, StringComparer.Ordinal);

    /// <summary>
    /// For a legacy (missing/1.0) step, the optional nonsecret fields the legacy contract leaves
    /// unmanaged (and therefore preserves on update) that registration version 2.0 would write,
    /// with the value 2.0 would write. Read-only advisory input; it never changes the legacy plan.
    /// </summary>
    internal static IReadOnlyDictionary<string, object?> Version2ValuesForLegacyOmissions(PluginStepConfig config)
    {
        var legacy = NormalizeStep(config, RegistrationOperationIntent.Deploy);
        // Unknown fields are preserved under 1.0; this advisory must not reject them.
        var version2 = NormalizeStepCore(config, RegistrationOperationIntent.Reconcile, rejectUnknownFields: false);
        return version2.Where(p => StepResets.Contains(p.Key) && !legacy.ContainsKey(p.Key))
            .ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal);
    }

    /// <summary>Image counterpart of <see cref="Version2ValuesForLegacyOmissions(PluginStepConfig)"/>.</summary>
    internal static IReadOnlyDictionary<string, object?> Version2ValuesForLegacyOmissions(PluginImageConfig config, string message)
    {
        var legacy = NormalizeImage(config, message, RegistrationOperationIntent.Deploy);
        var version2 = NormalizeImageCore(config, message, RegistrationOperationIntent.Reconcile, rejectUnknownFields: false);
        return version2.Where(p => ImageResets.Contains(p.Key) && !legacy.ContainsKey(p.Key))
            .ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal);
    }

    private static IReadOnlyDictionary<string, object?> NormalizeStepCore(PluginStepConfig config, RegistrationOperationIntent intent,
        bool rejectUnknownFields)
    {
        if (rejectUnknownFields) RejectUnknownFields(config.ExtensionData?.Count ?? 0, "step", intent);
        ValidateResets(config, StepResets);
        if (config.Images == null) throw Invalid("images must be an array; use an empty array to configure no images.");
        if (config.Name != null && string.IsNullOrWhiteSpace(config.Name)) throw Invalid("A supplied step name must not be empty.");
        if (config.ExecutionOrder is < PluginStepConfig.MinExecutionOrder or > PluginStepConfig.MaxExecutionOrder)
            throw Invalid("executionOrder must be between 1 and 999999.");
        if (config.IsSpecified("stage") && string.IsNullOrWhiteSpace(config.Stage)) throw Invalid("A supplied stage must not be null or empty.");
        if (config.IsSpecified("mode") && string.IsNullOrWhiteSpace(config.Mode)) throw Invalid("A supplied mode must not be null or empty.");
        var mode = NormalizeMode(!IsFull(intent) && !config.IsSpecified("mode") ? null : config.Mode);
        var fields = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["name"] = config.Name, ["message"] = config.Message,
            ["entity"] = NormalizeEntity(config.Entity), ["secondaryEntity"] = NormalizeEntity(config.SecondaryEntity),
            ["stage"] = NormalizeStage(!config.IsSpecified("stage") && string.IsNullOrEmpty(config.Stage) ? null : config.Stage)
        };
        if (IsFull(intent) || config.IsSpecified("mode")) fields["mode"] = mode;
        if (IsFull(intent) || config.IsSpecified("executionOrder")) fields["executionOrder"] = config.ExecutionOrder;
        if (IsFull(intent) || config.IsSpecified("enabled")) fields["enabled"] = config.Enabled;
        if (IsFull(intent) || config.IsSpecified("deployment"))
            fields["deployment"] = NormalizeDeployment(config.Deployment);
        // Managed only when the file sets it: Dataverse stores its own value on a new step whatever is sent,
        // so a default here would be reported as drift after every deployment (GH #1519).
        if (config.InvocationSource != null)
            fields["invocationSource"] = NormalizeInvocationSource(config.InvocationSource);
        AddText(fields, config, intent, "filteringAttributes", config.FilteringAttributes, attributes: true);
        AddText(fields, config, intent, "unsecureConfiguration", config.UnsecureConfiguration);
        AddText(fields, config, intent, "description", config.Description);
        if (Manage(config, intent, "runAsUser", config.RunAsUser))
            fields["runAsUser"] = NormalizeRunAsUser(config.ResetFields.Contains("runAsUser") ? null : config.RunAsUser);
        // As Dataverse stores it on a new step, and as version 1.0 leaves it (observed in a live environment, #1666).
        AddBoolean(fields, config, intent, "canBeBypassed", config.CanBeBypassed, false);
        AddBoolean(fields, config, intent, "canUseReadOnlyConnection", config.CanUseReadOnlyConnection, false);
        AddBoolean(fields, config, intent, "asyncAutoDelete", config.AsyncAutoDelete, false);
        if (fields.TryGetValue("asyncAutoDelete", out var autoDelete) && fields.ContainsKey("mode") && mode != "Asynchronous")
        {
            if (autoDelete is true) throw Invalid("asyncAutoDelete=true requires Asynchronous mode.");
            fields.Remove("asyncAutoDelete"); // false/default is not applicable to synchronous steps
        }
        if (fields.TryGetValue("filteringAttributes", out var attributes) && !string.IsNullOrWhiteSpace(attributes as string) &&
            !SupportsFilteringAttributes(config.Message))
            throw Invalid($"filteringAttributes requires {FilterableMessageList}.");
        return fields;
    }

    internal static IReadOnlyDictionary<string, object?> NormalizeImage(PluginImageConfig config, string message, RegistrationOperationIntent intent) =>
        NormalizeImageCore(config, message, intent, rejectUnknownFields: true);

    private static IReadOnlyDictionary<string, object?> NormalizeImageCore(PluginImageConfig config, string message,
        RegistrationOperationIntent intent, bool rejectUnknownFields)
    {
        if (rejectUnknownFields) RejectUnknownFields(config.ExtensionData?.Count ?? 0, "image", intent);
        ValidateResets(config, ImageResets);
        if (string.IsNullOrWhiteSpace(config.Name)) throw Invalid("Image name is required.");
        var messageProperty = PluginRegistrationService.GetDefaultImagePropertyName(message)
            ?? throw new PpdsException(ErrorCodes.Plugin.ImageNotSupported, $"Message '{message}' does not support plugin images.");
        if ((IsFull(intent) || config.IsSpecified("entityAlias")) && config.EntityAlias != null && string.IsNullOrWhiteSpace(config.EntityAlias)) throw Invalid("Image entityAlias must not be empty.");
        if ((IsFull(intent) || config.IsSpecified("messagePropertyName")) && config.MessagePropertyName != null && string.IsNullOrWhiteSpace(config.MessagePropertyName)) throw Invalid("Image messagePropertyName must not be empty.");
        var fields = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["name"] = config.Name, ["imageType"] = NormalizeImageType(config.ImageType),
            ["entityAlias"] = config.EntityAlias ?? config.Name,
            ["messagePropertyName"] = config.MessagePropertyName ?? messageProperty
        };
        // Legacy partial image calls cannot author a message-property override. Preserve it on update.
        if (!IsFull(intent) && !config.IsSpecified("messagePropertyName")) fields.Remove("messagePropertyName");
        if (!IsFull(intent) && !config.IsSpecified("entityAlias")) fields.Remove("entityAlias");
        AddText(fields, config, intent, "attributes", config.Attributes, attributes: true);
        AddText(fields, config, intent, "description", config.Description);
        return fields;
    }

    internal static IReadOnlyDictionary<string, object?> NormalizeImagePatch(PluginImageConfig config, RegistrationOperationIntent intent = RegistrationOperationIntent.Patch)
    {
        ValidateResets(config, ImageResets);
        var fields = new Dictionary<string, object?>(StringComparer.Ordinal);
        AddText(fields, config, intent, "attributes", config.Attributes, attributes: true);
        AddText(fields, config, intent, "description", config.Description);
        if (config.IsSpecified("entityAlias") && config.EntityAlias != null)
        {
            if (string.IsNullOrWhiteSpace(config.EntityAlias)) throw Invalid("Image entityAlias must not be empty.");
            fields["entityAlias"] = config.EntityAlias;
        }
        if (config.IsSpecified("messagePropertyName") && config.MessagePropertyName != null)
        {
            if (string.IsNullOrWhiteSpace(config.MessagePropertyName)) throw Invalid("Image messagePropertyName must not be empty.");
            fields["messagePropertyName"] = config.MessagePropertyName;
        }
        return fields;
    }

    private static void AddText(Dictionary<string, object?> fields, PluginConfigurationPresence config, RegistrationOperationIntent intent, string key, string? value, bool attributes = false)
    {
        if (!Manage(config, intent, key, value)) return;
        fields[key] = config.ResetFields.Contains(key) ? null
            : intent == RegistrationOperationIntent.Update && value == string.Empty ? string.Empty
            : attributes ? NormalizeAttributes(value) : string.IsNullOrEmpty(value) ? null : value;
    }

    private static void AddBoolean(Dictionary<string, object?> fields, PluginConfigurationPresence config, RegistrationOperationIntent intent, string key, bool? value, bool defaultValue)
    {
        if (config.ResetFields.Contains(key) || intent == RegistrationOperationIntent.Reconcile || config.IsSpecified(key) && value.HasValue)
            fields[key] = value ?? defaultValue;
    }

    private static bool Manage(PluginConfigurationPresence config, RegistrationOperationIntent intent, string key, string? value) =>
        config.ResetFields.Contains(key) || intent == RegistrationOperationIntent.Reconcile || config.IsSpecified(key) && (intent == RegistrationOperationIntent.Update ? value != null : !string.IsNullOrEmpty(value));

    private static bool IsFull(RegistrationOperationIntent intent) => intent is RegistrationOperationIntent.Deploy or RegistrationOperationIntent.Reconcile;

    private static void RejectUnknownFields(int count, string scope, RegistrationOperationIntent intent)
    {
        if (intent == RegistrationOperationIntent.Reconcile && count > 0)
            throw Invalid($"Registration version 2.0 does not support unknown fields at {scope} scope ({count} field(s)). Remove unsupported fields before reconciliation.");
    }

    private static void ValidateResets(PluginConfigurationPresence config, HashSet<string> allowed)
    {
        if (config.ResetFields == null) throw Invalid("resetFields must be an array.");
        foreach (var key in config.ResetFields)
        {
            if (key == null || !allowed.Contains(key)) throw Invalid("resetFields contains an unsupported field; secureConfiguration cannot be reset.");
            if (config.IsSpecified(key)) throw Invalid($"'{key}' cannot specify both a value and resetFields intent.");
        }
    }

    internal static string? NormalizeAttributes(string? attributes)
    {
        if (string.IsNullOrWhiteSpace(attributes)) return null;
        var names = attributes.Split(',').Select(a => a.Trim().ToLowerInvariant()).Where(a => a.Length > 0).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        return names.Length == 0 ? null : string.Join(',', names);
    }

    internal static string? NormalizeRunAsUser(string? selector)
    {
        var normalized = selector?.Trim();
        if (string.IsNullOrEmpty(normalized) || normalized.Equals("CallingUser", StringComparison.OrdinalIgnoreCase)) return null;
        if (normalized.Equals("System", StringComparison.OrdinalIgnoreCase)) throw Invalid("runAsUser 'System' is unsupported; use CallingUser or an explicit systemuser GUID.");
        return normalized;
    }

    private static string NormalizeEntity(string? entity) => string.IsNullOrWhiteSpace(entity) ? "none" : entity.Trim().ToLowerInvariant();
    internal static string NormalizeStage(string? value) => EnumValue(value, "stage", "PostOperation", ("PreValidation", "10"), ("PreOperation", "20"), ("MainOperation", "30"), ("PostOperation", "40"));
    internal static string NormalizeMode(string? value) => EnumValue(value, "mode", "Synchronous", ("Synchronous", "0", "sync"), ("Asynchronous", "1", "async"));
    internal static string NormalizeDeployment(string? value) => EnumValue(value, "deployment", "ServerOnly", ("ServerOnly", "0"), ("Offline", "1"), ("Both", "2"));
    internal static string NormalizeInvocationSource(string? value) => EnumValue(value, "invocationSource", "Parent", ("Parent", "0"), ("Child", "1"), ("Internal", "-1"));
    internal static string NormalizeImageType(string? value) => EnumValue(value, "imageType", null, ("PreImage", "0", "pre"), ("PostImage", "1", "post"), ("Both", "2", null));

    private static string EnumValue(string? value, string field, string? defaultValue, params (string Name, string Number, string? Alias)[] values)
    {
        if (value == null && defaultValue != null) return defaultValue;
        var token = value?.Trim();
        foreach (var entry in values)
            if (string.Equals(token, entry.Name, StringComparison.OrdinalIgnoreCase) || token == entry.Number || entry.Alias != null && string.Equals(token, entry.Alias, StringComparison.OrdinalIgnoreCase)) return entry.Name;
        throw Invalid($"Invalid {field}; supply a supported named or numeric value.");
    }
    private static string EnumValue(string? value, string field, string? defaultValue, params (string Name, string Number)[] values) =>
        EnumValue(value, field, defaultValue, values.Select(v =>
        {
            (string Name, string Number, string? Alias) entry = (v.Name, v.Number, null);
            return entry;
        }).ToArray());
    private static PpdsException Invalid(string message) => new(ErrorCodes.Validation.InvalidValue, message);
}
