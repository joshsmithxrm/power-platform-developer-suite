using System.CommandLine;
using PPDS.Cli.Infrastructure;
using Xunit;

namespace PPDS.Cli.Tests.Infrastructure;

/// <summary>One name, one option (#2565), over the real command tree.</summary>
[Trait("Category", "Unit")]
public sealed class OptionNamesTests
{
    private const string Id = "0b8a7a4e-6f0e-4c1c-9a55-0d5c2f1f7a11";

    private static readonly Lazy<RootCommand> Root = new(() => Program.CreateRootCommand(includeInternal: true));

    [Fact]
    public void NoCommandHasTwoOptionsWithOneName()
    {
        var commands = 0;
        var twice = new List<string>();
        void Visit(Command command, string path)
        {
            commands++;
            twice.AddRange(command.Options.SelectMany(o => o.Aliases.Append(o.Name).Distinct())
                .GroupBy(name => name).Where(g => g.Count() > 1).Select(g => $"{path} {g.Key}"));
            foreach (var child in command.Subcommands)
                Visit(child, $"{path} {child.Name}");
        }

        Visit(Root.Value, "ppds");

        Assert.True(commands > 100, $"Only {commands} commands were visited.");
        Assert.Empty(twice);
    }

    [Theory]
    [InlineData("list")]
    [InlineData("related")]
    [InlineData("timeline")]
    public void TraceFilter_GetsTheValue_AndIsNotTheTracingId(string verb)
    {
        var parsed = Root.Value.Parse(["plugin-traces", verb, "--correlation-id", Id]);

        Assert.Empty(parsed.Errors);
        var option = Assert.Single(parsed.CommandResult.Command.Options, o => o.Name == "--correlation-id");
        Assert.NotSame(GlobalOptions.CorrelationId, option);
        Assert.Equal(Id, parsed.GetValue((Option<string?>)option));
        Assert.Null(GlobalOptions.GetValues(parsed).CorrelationId);
    }

    [Theory]
    [InlineData("get", Id)]
    [InlineData("delete", Id)]
    public void OtherTraceCommands_TakeTheTracingId(string verb, string traceId)
    {
        var parsed = Root.Value.Parse(["plugin-traces", verb, traceId, "--correlation-id", "run-1"]);

        Assert.Empty(parsed.Errors);
        Assert.Equal("run-1", GlobalOptions.GetValues(parsed).CorrelationId);
    }

    [Fact]
    public void TraceDelete_SaysThatTheTracingIdDoesNotFilter()
    {
        var delete = Root.Value.Parse(["plugin-traces", "delete"]).CommandResult.Command;

        Assert.Contains("does not choose which traces are deleted",
            Assert.Single(delete.Options, o => o.Name == "--correlation-id").Description);
    }
}
