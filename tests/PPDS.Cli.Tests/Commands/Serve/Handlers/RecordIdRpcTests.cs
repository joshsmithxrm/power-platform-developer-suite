using System.Reflection;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using PPDS.Auth.DependencyInjection;
using PPDS.Cli.Commands.Serve.Handlers;
using PPDS.Cli.Infrastructure;
using PPDS.Cli.Infrastructure.Errors;
using StreamJsonRpc;
using Xunit;

namespace PPDS.Cli.Tests.Commands.Serve.Handlers;

/// <summary>
/// #1949: .NET's GUID parser reads some damaged ids as the id of another record. Every request of the daemon that takes
/// a record id refuses them before it reads or writes anything. The parameters are found by name, so a new request is
/// covered, or fails here until it is.
/// </summary>
[Trait("Category", "Unit")]
public sealed class RecordIdRpcTests
{
    private const string Good = "0ccccccc-0000-0000-0000-000000000001";

    private static readonly string[] Damaged =
    [
        "+ccccccc-0000-0000-0000-000000000001",     // read as Good
        "0ccccccc-0x00-0000-0000-000000000001",     // read as Good
        "0ccccccc000000000000000000000001",
        " " + Good,
        "00000000-0000-0000-0000-000000000000",
    ];

    // Text that is no record id: Entra ids, connector and connection names, an entry of the query history, and the
    // solution that may be a unique name (SolutionReference reads it, see SolutionFilterRpcTests).
    private static readonly HashSet<string> NoRecordId =
    [
        "profiles/create applicationId", "profiles/create tenantId",
        "connections/list connectorId", "connectionReferences/bind connectionId",
        "connectionReferences/list solutionId", "environmentVariables/list solutionId",
        "environmentVariables/syncDeploymentSettings solutionId",
        "query/history/delete id",
        // Refused whatever the id is: a data source has nothing to update.
        "dataSources/update id",
    ];

    private static readonly Regex TakesAnId = new("^(id|ids|runAsUser|.*(Id|Ids|OrId)|(retrieve|retrieveMultiple|create|update|delete)Plugin)$");

    public static TheoryData<string, string> Parameters()
    {
        var data = new TheoryData<string, string>();
        foreach (var (name, method) in Methods())
        {
            foreach (var parameter in method.GetParameters())
            {
                if ((parameter.ParameterType == typeof(string) || parameter.ParameterType == typeof(string[]))
                    && TakesAnId.IsMatch(parameter.Name!) && !NoRecordId.Contains($"{name} {parameter.Name}"))
                    data.Add(name, parameter.Name!);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Parameters))]
    public async Task ADamagedId_IsRefusedNamingTheParameter_BeforeAnyConnection(string request, string parameter)
    {
        foreach (var damaged in Damaged)
        {
            var refusal = await Assert.ThrowsAsync<RpcException>(() => CallAsync(request, parameter, damaged));

            Assert.Contains(refusal.StructuredErrorCode, new[] { ErrorCodes.Validation.RequiredField, ErrorCodes.Validation.InvalidValue });
            Assert.True(refusal.Message.Contains($"'{parameter}'") || (parameter == "ids" && refusal.Message.Contains($"'{damaged}'")), refusal.Message);
            Assert.Contains("36 characters", refusal.Message);
        }
    }

    [Theory]
    [MemberData(nameof(Parameters))]
    public async Task AnExactId_IsAccepted(string request, string parameter)
    {
        foreach (var good in new[] { Good, Good.ToUpperInvariant(), "{" + Good + "}" })
        {
            var reached = await Assert.ThrowsAnyAsync<Exception>(() => CallAsync(request, parameter, good));
            Assert.DoesNotContain("36 characters", reached.Message);
        }
    }

    [Fact]
    public async Task PluginTracesList_ADamagedCorrelationId_IsRefused_NotDropped()
    {
        using var handler = CreateHandler();

        // It used to be left out of the filter, so the answer held every trace.
        var refusal = await Assert.ThrowsAsync<RpcException>(() => handler.PluginTracesListAsync(new TraceFilterDto { CorrelationId = "nope" }));

        Assert.Contains("'filter.correlationId'", refusal.Message);
    }

    private static IEnumerable<(string Name, MethodInfo Method)> Methods()
        => typeof(RpcMethodHandler).GetMethods()
            .Select(m => (m.GetCustomAttribute<JsonRpcMethodAttribute>()?.Name, m))
            .Where(m => m.Name is not null)!;

    private static async Task CallAsync(string request, string parameter, string value)
    {
        using var handler = CreateHandler();
        var method = Methods().Single(m => m.Name == request).Method;
        var arguments = method.GetParameters().Select(p =>
            p.Name == parameter ? (p.ParameterType == typeof(string[]) ? new[] { value } : value)
            : p.HasDefaultValue ? (p.ParameterType == typeof(CancellationToken) ? CancellationToken.None : p.DefaultValue)
            : p.ParameterType == typeof(string) ? (TakesAnId.IsMatch(p.Name!) ? Good : p.Name == "type" ? "step" : "x")
            : p.ParameterType == typeof(string[]) ? new[] { Good }
            : p.ParameterType.IsValueType ? Activator.CreateInstance(p.ParameterType) : null).ToArray();
        await (Task)method.Invoke(handler, arguments)!;
    }

    private static RpcMethodHandler CreateHandler()
        => new(new Mock<IDaemonConnectionPoolManager>(MockBehavior.Strict).Object, new ServiceCollection().AddAuthServices().BuildServiceProvider());
}
