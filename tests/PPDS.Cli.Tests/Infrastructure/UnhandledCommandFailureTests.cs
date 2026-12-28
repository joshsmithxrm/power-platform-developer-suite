using System.Text.Json;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Tests.TestHelpers;
using Xunit;

namespace PPDS.Cli.Tests.Infrastructure;

/// <summary>
/// #1672: a failure outside a command's own error handling printed a stack trace and exited 1, which means that a part of
/// the work was done. It has a code and that code's exit code, like any other.
/// </summary>
[Trait("Category", "Unit")]
[Collection(EnvironmentVariableMutatingCollection.Name)]
public class UnhandledCommandFailureTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFilterFileThatIsNotJson_IsAnError_NotAStackTrace(bool json)
    {
        var file = Path.GetTempFileName();
        var (previousOut, previousError) = (Console.Out, Console.Error);
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        try
        {
            await File.WriteAllTextAsync(file, "{ not json");
            string[] args = ["plugin-traces", "list", "--filter", file, .. json ? new[] { "--output-format", "json" } : []];
            Console.SetOut(stdout);
            Console.SetError(stderr);

            Assert.Equal(ExitCodes.InvalidArguments, await Program.InvokeAsync(Program.Parse(Program.CreateRootCommand(false), args)));
        }
        finally
        {
            Console.SetOut(previousOut);
            Console.SetError(previousError);
            File.Delete(file);
        }

        Assert.DoesNotContain("   at ", stdout.ToString() + stderr);
        if (json)
        {
            using var document = JsonDocument.Parse(stdout.ToString().Length > 0 ? stdout.ToString() : stderr.ToString());
            Assert.Equal(ErrorCodes.Validation.SchemaInvalid, document.RootElement.GetProperty("error").GetProperty("code").GetString());
        }
        else
        {
            Assert.Contains("Error", stderr.ToString());
        }
    }
}
