using FluentAssertions;
using PPDS.Cli.Commands.PluginTraces;
using PPDS.Cli.Services.PluginTraces;
using PPDS.Cli.Tests.TestHelpers;
using Xunit;

namespace PPDS.Cli.Tests.Commands.PluginTraces;

/// <summary>#2139: the text tables show each trace's full ID, which <c>get</c> and <c>delete</c> take.</summary>
[Collection(nameof(ConsoleCaptureCollection))]
public class TraceTableTests
{
    private static readonly PluginTraceInfo Trace = new()
    {
        Id = new Guid("3f2b8c1a-5d64-4c7e-9a10-7be2d4c6f801"),
        TypeName = "Contoso.Plugins.A.Type.Name.That.Is.Longer.Than.Its.Column",
        MessageName = "Update",
        CreatedOn = new DateTime(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc),
    };

    [Theory]
    [InlineData("list")]
    [InlineData("related")]
    public void TextTable_ShowsTheFullIdUnderItsHeading(string command)
    {
        var lines = Capture(() =>
        {
            if (command == "list") ListCommand.WriteTextOutput([Trace]);
            else RelatedCommand.WriteTraceTable([Trace]);
        });

        var row = lines[2];
        row.Should().Contain(Trace.Id.ToString());
        row.IndexOf(Trace.Id.ToString(), StringComparison.Ordinal)
            .Should().Be(lines[0].IndexOf("Id ", StringComparison.Ordinal));
        row.IndexOf("Contoso", StringComparison.Ordinal)
            .Should().Be(lines[0].IndexOf("Type ", StringComparison.Ordinal));
    }

    private static string[] Capture(Action write)
    {
        var original = Console.Out;
        using var captured = new StringWriter();
        Console.SetOut(captured);
        try
        {
            write();
        }
        finally
        {
            Console.SetOut(original);
        }

        return captured.ToString().Split(System.Environment.NewLine);
    }
}
