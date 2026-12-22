using System.CommandLine;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Services;

namespace PPDS.Cli.Commands.CustomApis;

/// <summary>Finds the parameter a command names. An input and an output of one Custom API can share a name.</summary>
internal static class CustomApiParameterSelector
{
    internal static Option<string?> CreateDirectionOption()
    {
        var option = new Option<string?>("--direction")
        {
            Description = "Direction: input or output (required when an input and an output share the name)"
        };
        option.AcceptOnlyFromAmong("input", "output");
        return option;
    }

    /// <summary>Returns the parameter, or null when there is none; refuses a name that matches both directions.</summary>
    internal static CustomApiParameterInfo? Find(CustomApiInfo api, string name, string? direction)
    {
        CustomApiParameterInfo? Match(IEnumerable<CustomApiParameterInfo> parameters)
            => parameters.FirstOrDefault(p => string.Equals(p.UniqueName, name, StringComparison.OrdinalIgnoreCase));

        var input = direction == "output" ? null : Match(api.RequestParameters);
        var output = direction == "input" ? null : Match(api.ResponseProperties);
        if (input is not null && output is not null)
            throw new PpdsException(ErrorCodes.Validation.InvalidArguments,
                $"Custom API '{api.UniqueName}' has an input and an output named '{name}'. Add --direction input or --direction output.");
        return input ?? output;
    }
}
