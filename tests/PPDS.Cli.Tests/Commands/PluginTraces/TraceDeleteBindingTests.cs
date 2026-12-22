using PPDS.Cli.Tests.TestHelpers;
using System.CommandLine;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using PPDS.Cli.Commands;
using PPDS.Cli.Commands.PluginTraces;
using PPDS.Cli.Infrastructure;
using PPDS.Cli.Services.PluginTraces;
using Xunit;

namespace PPDS.Cli.Tests.Commands.PluginTraces;

public class TraceDeleteBindingTests
{
    private const string First = "aaaaaaaa-0000-0000-0000-000000000001";
    private const string Second = "bbbbbbbb-0000-0000-0000-000000000002";

    [Theory]
    [InlineData(false, First)]
    [InlineData(false, "{AAAAAAAA-0000-0000-0000-000000000001}")]
    [InlineData(true, First)]
    [InlineData(true, "{BBBBBBBB-0000-0000-0000-000000000002}," + First + "," + Second)]
    public async Task ValidSelectorKeepsServiceMethodAndOrderedIds(bool list, string value)
    {
        string[] args = list ? ["plugin-traces", "delete", "--ids", value, "--force"] : ["plugin-traces", "delete", value, "--force"];
        var result = Program.CreateRootCommand(includeInternal: false).Parse(args);
        Assert.Empty(result.Errors);
        var command = result.CommandResult.Command;
        var traceId = result.GetValue((Argument<Guid?>)Assert.Single(command.Arguments));
        var ids = result.GetValue((Option<string?>)command.Options.Single(o => o.Name == "--ids"));
        if (list) Assert.Equal(value, ids);
        else Assert.Equal(Guid.Parse(First), traceId);

        var expected = value.Contains(',') ? new[] { Guid.Parse(Second), Guid.Parse(First), Guid.Parse(Second) } : new[] { Guid.Parse(First) };
        var service = new Mock<IPluginTraceService>(MockBehavior.Strict);
        if (list)
            service.Setup(s => s.DeleteByIdsAsync(It.Is<IEnumerable<Guid>>(actual => actual.SequenceEqual(expected)),
                It.IsAny<IProgress<int>?>(), It.IsAny<CancellationToken>())).ReturnsAsync(expected.Length);
        else
            service.Setup(s => s.DeleteAsync(expected[0], It.IsAny<CancellationToken>())).ReturnsAsync(true);

        var exit = await DeleteCommand.ExecuteAsync(traceId, ids, null, false, false, true, null, null,
            new GlobalOptionValues { OutputFormat = OutputFormat.Json }, CancellationToken.None,
            connect: _ => Task.FromResult(new ServiceCollection().AddEnvironmentConfirmation().AddSingleton(service.Object).BuildServiceProvider()));
        Assert.Equal(0, exit);
        service.VerifyAll();
        Assert.Single(service.Invocations);
    }
}
