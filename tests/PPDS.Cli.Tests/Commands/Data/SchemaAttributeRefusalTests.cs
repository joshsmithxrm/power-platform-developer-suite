using System.IO.Compression;
using System.Text;
using PPDS.Cli.Commands.Data;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Services.Schema.Snapshots;
using PPDS.Cli.Tests.TestHelpers;
using PPDS.Migration.Formats;
using Xunit;

namespace PPDS.Cli.Tests.Commands.Data;

/// <summary>
/// #2081: a schema setting PPDS cannot read reaches the user as one coded error with the invalid-arguments exit code.
/// </summary>
[Trait("Category", "Unit")]
[Collection(nameof(ConsoleCaptureCollection))]
public sealed class SchemaAttributeRefusalTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"ppds-2081-{Guid.NewGuid():N}");

    public SchemaAttributeRefusalTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private static string Schema(string entityAttributes) => $@"<?xml version=""1.0"" encoding=""utf-8""?>
<entities>
  <entity name=""account"" displayname=""Account"" primaryidfield=""accountid"" primarynamefield=""name"" {entityAttributes}>
    <fields>
      <field displayname=""Account"" name=""accountid"" type=""guid"" primaryKey=""true"" />
    </fields>
  </entity>
</entities>";

    private string WriteSchema(string entityAttributes)
    {
        var path = Path.Combine(_dir, "schema.xml");
        File.WriteAllText(path, Schema(entityAttributes));
        return path;
    }

    private static async Task<SchemaAttributeException> RefusalAsync(string entityAttributes)
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(Schema(entityAttributes)));
        return await Assert.ThrowsAsync<SchemaAttributeException>(() => new CmtSchemaReader().ReadAsync(stream));
    }

    [Fact]
    public async Task ExceptionMapper_MapsTheRefusalToItsCodeAndInvalidArguments()
    {
        var ex = await RefusalAsync(@"importMode=""skipp""");

        var (error, exit) = ExceptionMapper.MapWithExitCode(ex);

        Assert.Equal(ErrorCodes.Validation.SchemaAttributeInvalid, error.Code);
        Assert.Equal("Validation.SchemaAttributeInvalid", error.Code);
        Assert.Equal("importMode", error.Target);
        Assert.Contains("table 'account'", error.Message);
        Assert.Equal(ExitCodes.InvalidArguments, exit);
    }

    [Fact]
    public async Task Refusal_IsAPpdsExceptionWithTheCode_AndInvalidArgumentsExit()
    {
        var ex = await RefusalAsync(@"importmode=""skip""");

        var coded = SchemaAttributeRefusal.ToPpdsException(ex);

        Assert.Equal(ErrorCodes.Validation.SchemaAttributeInvalid, coded.ErrorCode);
        Assert.Contains("'importmode'", coded.UserMessage);
        Assert.Contains("'importMode'", coded.UserMessage);
        Assert.Contains("create, update, upsert, skip", coded.UserMessage);
        Assert.Equal(ExitCodes.InvalidArguments, ExceptionMapper.ToExitCode(coded));
    }

    [Theory]
    [InlineData(@"importMode=""skipp""", "skipp")]
    [InlineData(@"importMode=""""", "an empty value")]
    [InlineData(@"ImportMode=""skip""", "'ImportMode'")]
    public async Task DataAnalyze_ThroughTheRealParser_RefusesWithCodeAndExit3(string attribute, string shown)
    {
        var schema = WriteSchema(attribute);
        var parsed = PPDS.Cli.Program.CreateRootCommand(includeInternal: true)
            .Parse(["data", "analyze", "--schema", schema]);
        Assert.Empty(parsed.Errors);

        var (exit, stdout, stderr) = await InvokeCaptured(parsed);

        Assert.Equal(ExitCodes.InvalidArguments, exit);
        Assert.Contains("table 'account'", stderr);
        Assert.Contains(shown, stderr);
        Assert.Contains("create, update, upsert, skip", stderr);
        Assert.DoesNotContain("Import Tiers", stdout);
    }

    [Fact]
    public async Task DataAnalyze_JsonOutput_CarriesTheCode()
    {
        var schema = WriteSchema(@"importMode=""skipp""");
        var parsed = PPDS.Cli.Program.CreateRootCommand(includeInternal: true)
            .Parse(["data", "analyze", "--schema", schema, "--output-format", "json"]);
        Assert.Empty(parsed.Errors);

        var (exit, stdout, stderr) = await InvokeCaptured(parsed);

        Assert.Equal(ExitCodes.InvalidArguments, exit);
        Assert.Contains("Validation.SchemaAttributeInvalid", stdout + stderr);
    }

    [Fact]
    public async Task DataAnalyze_ReadableMode_StillAnalyzes()
    {
        var schema = WriteSchema(@"importMode="" SKIP """);
        var parsed = PPDS.Cli.Program.CreateRootCommand(includeInternal: true)
            .Parse(["data", "analyze", "--schema", schema]);

        var (exit, stdout, _) = await InvokeCaptured(parsed);

        Assert.Equal(ExitCodes.Success, exit);
        Assert.Contains("Import Tiers", stdout);
    }

    /// <summary>
    /// The commands that connect before they read the file parse a schema or archive path cleanly; the refusal comes
    /// from the shared reader (covered in PPDS.Migration.Tests) and is reported by <see cref="SchemaAttributeRefusal"/>.
    /// They are not invoked here because that would resolve a real profile.
    /// </summary>
    [Theory]
    [InlineData("data export --schema {schema} --output {dir}/out.zip")]
    [InlineData("data import --data {archive}")]
    [InlineData("data copy --schema {schema} --source-env https://source.example.test --target-env https://target.example.test")]
    public void ConnectingCommands_ParseThroughTheRealParser(string commandLine)
    {
        var schema = WriteSchema(@"importMode=""skipp""");
        var archive = Path.Combine(_dir, "data.zip");
        File.WriteAllBytes(archive, []);
        var args = commandLine
            .Replace("{schema}", schema)
            .Replace("{archive}", archive)
            .Replace("{dir}", _dir)
            .Split(' ', StringSplitOptions.RemoveEmptyEntries);

        var parsed = PPDS.Cli.Program.CreateRootCommand(includeInternal: true).Parse(args);

        Assert.Empty(parsed.Errors);
    }

    private string WritePackage(string entityAttributes)
    {
        var package = Path.Combine(_dir, "package.zip");
        using var zip = ZipFile.Open(package, ZipArchiveMode.Create);
        using var writer = new StreamWriter(zip.CreateEntry("data_schema.xml").Open());
        writer.Write(Schema(entityAttributes));
        return package;
    }

    /// <summary><c>schema compare --data</c> reads the package before it connects, so the real command refuses it here.</summary>
    [Fact]
    public async Task SchemaCompare_ThroughTheRealParser_RefusesBeforeConnecting()
    {
        var package = WritePackage(@"importmode=""skip""");
        var parsed = PPDS.Cli.Program.CreateRootCommand(includeInternal: true)
            .Parse(["schema", "compare", "--data", package, "--environment", "https://target.example.test"]);
        Assert.Empty(parsed.Errors);

        var (exit, _, stderr) = await InvokeCaptured(parsed);

        Assert.Equal(ExitCodes.InvalidArguments, exit);
        Assert.Contains("'importmode'", stderr);
        Assert.Contains("'importMode'", stderr);
        Assert.DoesNotContain("not a valid zip", stderr);
    }

    [Fact]
    public async Task SchemaCompare_DataPackageWithUnreadableMode_IsTheCodedRefusal_NotADamagedArchive()
    {
        var package = WritePackage(@"importMode=""skipp""");

        var loader = new DataPackageSnapshotLoader(package, new CmtSchemaReader());

        var ex = await Assert.ThrowsAsync<PpdsException>(() => loader.LoadAsync(null, CancellationToken.None));
        Assert.Equal(ErrorCodes.Validation.SchemaAttributeInvalid, ex.ErrorCode);
        Assert.Contains("skipp", ex.UserMessage);
        Assert.Equal(ExitCodes.InvalidArguments, ExceptionMapper.ToExitCode(ex));
    }

    private static async Task<(int Exit, string Stdout, string Stderr)> InvokeCaptured(System.CommandLine.ParseResult parsed)
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var oldOut = Console.Out;
        var oldError = Console.Error;
        try
        {
            Console.SetOut(stdout);
            Console.SetError(stderr);
            var exit = await parsed.InvokeAsync();
            return (exit, stdout.ToString(), stderr.ToString());
        }
        finally
        {
            Console.SetOut(oldOut);
            Console.SetError(oldError);
        }
    }
}
