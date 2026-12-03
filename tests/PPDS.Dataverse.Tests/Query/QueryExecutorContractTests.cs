using System.Threading;
using PPDS.Dataverse.Query;
using Xunit;

namespace PPDS.Dataverse.Tests.Query;

/// <summary>
/// The shape of <see cref="IQueryExecutor"/> that implementers rely on.
/// </summary>
[Trait("Category", "PlanUnit")]
public class QueryExecutorContractTests
{
    [Fact]
    public void ExecuteFetchXmlAsync_WithExecutionOptions_HasNoDefaultImplementation()
    {
        // A default body here used to call the overload without options, so an implementer that
        // did not override it silently dropped BypassPlugins and BypassFlows. Without a body the
        // compiler makes every implementer declare the overload and decide what to do with the options.
        var method = typeof(IQueryExecutor).GetMethod(
            nameof(IQueryExecutor.ExecuteFetchXmlAsync),
            new[] { typeof(string), typeof(int?), typeof(string), typeof(bool), typeof(QueryExecutionOptions), typeof(CancellationToken) });

        Assert.NotNull(method);
        Assert.True(method!.IsAbstract, "The options overload must be abstract so no default implementation drops the options.");
    }
}
