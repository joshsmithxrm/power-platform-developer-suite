using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Plugins.Models;

namespace PPDS.Cli.Services.Plugins;

/// <summary>What a deployment does with one Custom API of its file.</summary>
/// <param name="Registration">The Custom API as the file describes it; its plug-in type is not known yet.</param>
/// <param name="Existing">The registered Custom API, or null when the deployment creates it.</param>
/// <param name="Update">The changed values, without the plug-in type.</param>
/// <param name="ParameterUpdates">Registered parameters with changed values.</param>
/// <param name="NewParameters">Parameters that an existing Custom API does not have yet.</param>
/// <param name="Warnings">Registered values that the file does not have and the deployment leaves in place.</param>
internal sealed record CustomApiDeploymentPlan(
    CustomApiRegistration Registration,
    CustomApiInfo? Existing,
    CustomApiUpdateRequest Update,
    IReadOnlyList<(Guid Id, CustomApiParameterUpdateRequest Request)> ParameterUpdates,
    IReadOnlyList<CustomApiParameterRegistration> NewParameters,
    IReadOnlyList<string> Warnings)
{
    /// <summary>True when the deployment writes something other than the plug-in type to an existing Custom API.</summary>
    public bool HasChanges => Update != new CustomApiUpdateRequest() || ParameterUpdates.Count > 0 || NewParameters.Count > 0;
}

/// <summary>
/// Compares the Custom APIs of a registration file with Dataverse before a deployment writes anything, so a
/// value that Dataverse refuses to change stops it first (GH #2313).
/// </summary>
internal static class CustomApiDeploymentPlanner
{
    private static readonly string[] BindingTypes = ["Global", "Entity", "EntityCollection"];
    private static readonly string[] ProcessingStepTypes = ["None", "AsyncOnly", "SyncAndAsync"];
    private static readonly string[] EntityParameterTypes = ["Entity", "EntityCollection", "EntityReference"];
    private static readonly string[] ParameterTypes = ["Boolean", "DateTime", "Decimal", .. EntityParameterTypes,
        "Float", "Integer", "Money", "Picklist", "String", "StringArray", "Guid"];

    /// <summary>A Custom API that a file has more than once, with the assembly of each entry; null is the root of the file.</summary>
    internal sealed record RepeatedCustomApi(string UniqueName, IReadOnlyList<string?> Assemblies)
    {
        /// <summary>"Custom API 'x' is in the file 2 times: at the root and under Contoso.Plugins."</summary>
        public string Describe() =>
            $"Custom API '{UniqueName}' is in the file {Assemblies.Count} times: {string.Join(" and ", Assemblies.Select(Place))}.";

        public static string Place(string? assembly) => assembly is null ? "at the root" : $"under {assembly}";
    }

    /// <summary>The Custom APIs that the file has more than once, which a deployment refuses.</summary>
    internal static IReadOnlyList<RepeatedCustomApi> FindRepeated(PluginRegistrationConfig config)
        => [.. (config.CustomApis ?? []).Select(api => (api.UniqueName, Assembly: (string?)null))
            .Concat((config.Assemblies ?? []).SelectMany(a => (a.CustomApis ?? []).Select(api => (api.UniqueName, Assembly: (string?)a.Name))))
            .Where(entry => !string.IsNullOrWhiteSpace(entry.UniqueName))
            .GroupBy(entry => entry.UniqueName, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1)
            .Select(group => new RepeatedCustomApi(group.Key, [.. group.Select(entry => entry.Assembly)]))];

    /// <summary>Plans every Custom API, or refuses the file and names every value that stops it.</summary>
    internal static async Task<IReadOnlyDictionary<CustomApiConfig, CustomApiDeploymentPlan>> PlanAsync(
        ICustomApiService service, IReadOnlyList<CustomApiConfig> customApis, CancellationToken cancellationToken)
    {
        var problems = new List<string>();
        var plans = new Dictionary<CustomApiConfig, CustomApiDeploymentPlan>(ReferenceEqualityComparer.Instance);
        foreach (var api in customApis)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(api.UniqueName))
            {
                problems.Add("A Custom API in the file has no uniqueName.");
                continue;
            }
            var registration = ToRegistration(api, problems);
            var existing = await service.GetAsync(api.UniqueName, cancellationToken);
            plans[api] = existing is null
                ? new(registration, null, new(), [], [], [])
                : Compare(registration, existing, problems);
        }

        return problems.Count == 0 ? plans : throw new PpdsException(ErrorCodes.CustomApi.ValidationFailed,
            $"{string.Join(" ", problems)} Nothing was deployed.");
    }

    private static CustomApiRegistration ToRegistration(CustomApiConfig api, List<string> problems)
    {
        var owner = $"Custom API '{api.UniqueName}'";
        var bindingType = Known(api.BindingType, "Global", BindingTypes, $"{owner}: bindingType", problems);
        if (bindingType != "Global" && string.IsNullOrWhiteSpace(api.BoundEntity))
            problems.Add($"{owner}: boundEntity is required when bindingType is '{bindingType}'.");

        var parameters = new List<CustomApiParameterRegistration>();
        foreach (var parameter in api.Parameters ?? [])
        {
            var uniqueName = parameter.UniqueName ?? parameter.Name;
            if (string.IsNullOrWhiteSpace(uniqueName))
            {
                problems.Add($"{owner} has a parameter without a name.");
                continue;
            }
            // The file says Input or Output; the service says Request or Response (GH #2315).
            var direction = Known(parameter.Direction, "Input", ["Input", "Output"], $"{owner}, parameter '{uniqueName}': direction", problems);
            parameters.Add(new CustomApiParameterRegistration(
                UniqueName: uniqueName,
                DisplayName: parameter.DisplayName,
                Name: parameter.Name,
                Description: parameter.Description,
                // A file can hold the type's number, for example 10 for String.
                Type: Known(int.TryParse(parameter.Type, out var number) ? CustomApiService.MapParameterTypeFromValue(number) : parameter.Type,
                    "String", ParameterTypes, $"{owner}, parameter '{uniqueName}': type", problems),
                LogicalEntityName: parameter.LogicalEntityName,
                IsOptional: parameter.IsOptional,
                Direction: direction == "Output" ? "Response" : "Request"));
        }
        foreach (var name in Repeated(parameters.Select(p => $"{FileDirection(p)} parameter '{p.UniqueName}'")))
            problems.Add($"{owner} has {name} more than once.");

        return new CustomApiRegistration(
            UniqueName: api.UniqueName,
            DisplayName: api.DisplayName,
            Name: api.Name,
            Description: api.Description,
            PluginTypeId: Guid.Empty,
            BindingType: bindingType,
            BoundEntity: api.BoundEntity,
            IsFunction: api.IsFunction,
            IsPrivate: api.IsPrivate,
            ExecutePrivilegeName: api.ExecutePrivilegeName,
            AllowedProcessingStepType: Known(api.AllowedProcessingStepType, "None", ProcessingStepTypes,
                $"{owner}: allowedProcessingStepType", problems),
            Parameters: parameters.Count == 0 ? null : parameters);
    }

    private static CustomApiDeploymentPlan Compare(CustomApiRegistration file, CustomApiInfo stored, List<string> problems)
    {
        var owner = $"Custom API '{file.UniqueName}'";
        Fixed(owner, "uniqueName", file.UniqueName, stored.UniqueName, problems);
        Fixed(owner, "bindingType", file.BindingType, stored.BindingType, problems);
        Fixed(owner, "boundEntity", file.BoundEntity, stored.BoundEntity, problems);
        Fixed(owner, "isFunction", file.IsFunction.ToString(), stored.IsFunction.ToString(), problems);
        Fixed(owner, "allowedProcessingStepType", file.AllowedProcessingStepType, stored.AllowedProcessingStepType, problems);

        var warnings = new List<string>();
        if (string.IsNullOrWhiteSpace(file.ExecutePrivilegeName) && !string.IsNullOrWhiteSpace(stored.ExecutePrivilegeName))
            warnings.Add($"{owner} keeps the privilege '{stored.ExecutePrivilegeName}', which the file does not set.");

        var updates = new List<(Guid, CustomApiParameterUpdateRequest)>();
        var added = new List<CustomApiParameterRegistration>();
        var unlisted = stored.RequestParameters.Select(p => (Direction: "Request", Info: p))
            .Concat(stored.ResponseProperties.Select(p => (Direction: "Response", Info: p))).ToList();
        foreach (var parameter in file.Parameters ?? [])
        {
            var path = $"{owner}, {FileDirection(parameter)} parameter '{parameter.UniqueName}'";
            var index = unlisted.FindIndex(p => p.Direction == parameter.Direction &&
                string.Equals(p.Info.UniqueName, parameter.UniqueName, StringComparison.OrdinalIgnoreCase));
            if (index < 0)
            {
                if (EntityParameterTypes.Contains(parameter.Type) && string.IsNullOrWhiteSpace(parameter.LogicalEntityName))
                    problems.Add($"{path}: logicalEntityName is required when type is '{parameter.Type}'.");
                added.Add(parameter);
                continue;
            }

            var info = unlisted[index].Info;
            unlisted.RemoveAt(index);
            Fixed(path, "uniqueName", parameter.UniqueName, info.UniqueName, problems);
            Fixed(path, "type", parameter.Type, info.Type, problems);
            Fixed(path, "logicalEntityName", parameter.LogicalEntityName, info.LogicalEntityName, problems);
            if (parameter.Direction == "Request")
                Fixed(path, "isOptional", parameter.IsOptional.ToString(), info.IsOptional.ToString(), problems);

            var update = new CustomApiParameterUpdateRequest(
                DisplayName: Changed(parameter.DisplayName, info.DisplayName),
                Description: Changed(parameter.Description, info.Description),
                Name: Changed(parameter.Name, info.Name));
            if (update != new CustomApiParameterUpdateRequest())
                updates.Add((info.Id, update));
        }
        foreach (var (direction, info) in unlisted)
        {
            var kind = direction == "Request" ? "input" : "output";
            // Versions before 2.0 stored every input as an output (GH #2315).
            var misplaced = direction == "Response" && (file.Parameters ?? []).Any(p => p.Direction == "Request" &&
                string.Equals(p.UniqueName, info.UniqueName, StringComparison.OrdinalIgnoreCase));
            warnings.Add($"{owner} keeps {kind} parameter '{info.UniqueName}', " +
                (misplaced ? "which the file has as an input; an older PPDS version registered inputs as outputs. " : "which is not in the file. ") +
                $"To remove it, run: ppds custom-apis remove-parameter {file.UniqueName} {info.UniqueName} --direction {kind}");
        }

        return new(file, stored,
            new CustomApiUpdateRequest(
                DisplayName: Changed(file.DisplayName, stored.DisplayName),
                Description: Changed(file.Description, stored.Description),
                IsPrivate: file.IsPrivate == stored.IsPrivate ? null : file.IsPrivate,
                ExecutePrivilegeName: Changed(file.ExecutePrivilegeName, stored.ExecutePrivilegeName),
                Name: Changed(file.Name, stored.Name)),
            updates, added, warnings);
    }

    /// <summary>A value to write, or null when the file omits it or it is already stored.</summary>
    private static string? Changed(string? file, string? stored)
        => string.IsNullOrWhiteSpace(file) || string.Equals(file, stored, StringComparison.Ordinal) ? null : file;

    /// <summary>Dataverse sets these values only when the row is created.</summary>
    private static void Fixed(string path, string field, string? file, string? stored, List<string> problems)
    {
        if (!string.Equals(file ?? "", stored ?? "", StringComparison.Ordinal))
            problems.Add($"{path}: Dataverse cannot change {field} after registration (registered '{stored}', file '{file}').");
    }

    private static string Known(string? value, string defaultValue, string[] names, string path, List<string> problems)
    {
        if (string.IsNullOrWhiteSpace(value))
            return defaultValue;
        var known = names.FirstOrDefault(name => string.Equals(name, value, StringComparison.OrdinalIgnoreCase));
        if (known is null)
            problems.Add($"{path} '{value}' is not one of {string.Join(", ", names)}.");
        return known ?? defaultValue;
    }

    private static string FileDirection(CustomApiParameterRegistration parameter) => parameter.Direction == "Request" ? "input" : "output";

    private static IEnumerable<string> Repeated(IEnumerable<string> names)
        => names.Where(name => !string.IsNullOrWhiteSpace(name)).GroupBy(name => name, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1).Select(group => group.Key);
}
