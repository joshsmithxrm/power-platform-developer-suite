using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using PPDS.Cli.Commands.Serve.Handlers;
using PPDS.Cli.Tests.TestHelpers;
using StreamJsonRpc;
using Xunit;

namespace PPDS.Cli.Tests.Commands.Serve.Handlers;

/// <summary>
/// #2284: <c>daemonContract.json</c> lists the parameters each daemon method accepts. The extension's
/// <c>daemonContract.test.ts</c> compares its requests with that file, and this test keeps the file true. A change
/// here must update the file, which is in the extension's folder, so the extension's tests run for it too.
/// </summary>
[Trait("Category", "Unit")]
public sealed class DaemonContractFileTests
{
    private const string ContractFile = "src/PPDS.Extension/src/__tests__/daemonContract.json";

    [Fact]
    public void TheCheckedInContract_ListsExactlyWhatTheDaemonAccepts()
    {
        var lines = typeof(RpcMethodHandler)
            .GetMethods(BindingFlags.Public | BindingFlags.Instance)
            .SelectMany(m => m.GetCustomAttributes<JsonRpcMethodAttribute>().Select(a => (Name: a.Name!, Method: m)))
            .OrderBy(x => x.Name, StringComparer.Ordinal)
            .Select(x => $"  {JsonSerializer.Serialize(x.Name)}: {Describe(x.Method)}");
        var expected = "{\n" + string.Join(",\n", lines) + "\n}\n";

        var path = Path.Combine(PathHelpers.RepoRoot(), ContractFile);
        var actual = File.Exists(path) ? File.ReadAllText(path).ReplaceLineEndings("\n") : "";
        var missing = expected.Split('\n').Except(actual.Split('\n')).ToList();

        Assert.True(expected == actual,
            $"{ContractFile} does not match the daemon. Methods are in ordinal order, one a line. " +
            $"Lines to add or correct:\n{string.Join("\n", missing)}");
    }

    private static string Describe(MethodInfo method)
    {
        var parameters = method.GetParameters().Where(p => p.ParameterType != typeof(CancellationToken)).ToList();

        // The query methods take one request object, sent by position. The binder ignores a property it does not
        // know and requires none, so all of them are optional here.
        if (parameters.Count == 1 && parameters[0].ParameterType.Name.EndsWith("Request", StringComparison.Ordinal))
        {
            var properties = parameters[0].ParameterType.GetProperties()
                .Select(p => p.GetCustomAttribute<JsonPropertyNameAttribute>()?.Name ?? JsonNamingPolicy.CamelCase.ConvertName(p.Name));
            return Line(oneObject: true, [], properties);
        }

        return Line(oneObject: false,
            parameters.Where(p => !p.HasDefaultValue).Select(p => p.Name!),
            parameters.Where(p => p.HasDefaultValue).Select(p => p.Name!));
    }

    private static string Line(bool oneObject, IEnumerable<string> required, IEnumerable<string> optional)
        => $"{{ \"oneObject\": {(oneObject ? "true" : "false")}, \"required\": {List(required)}, \"optional\": {List(optional)} }}";

    private static string List(IEnumerable<string> names)
        => "[" + string.Join(", ", names.Order(StringComparer.Ordinal).Select(n => JsonSerializer.Serialize(n))) + "]";
}
