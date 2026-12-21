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
    /// <c>data export</c>, <c>data import</c> and <c>data copy</c> read the schema (for import, only the archive's
    /// schema) before they sign in, so the real commands refuse here, with the code and exit code 3, without resolving
    /// a profile. Each row fails if its command loses its <c>SchemaAttributeException</c> catch (exit 1) or its check
    /// before connecting (it would then try to sign in).
    /// </summary>
    [Theory]
    [InlineData("data export --schema {schema} --output {dir}/out.zip", "schema.xml", "text")]
    [InlineData("data export --schema {schema} --output {dir}/out.zip --output-format json", "schema.xml", "json")]
    [InlineData("data import --data {archive}", "data.zip", "text")]
    [InlineData("data import --data {archive} --output-format json", "data.zip", "json")]
    [InlineData("data copy --schema {schema} --source-env https://source.example.test --target-env https://target.example.test", "schema.xml", "text")]
    [InlineData("data copy --schema {schema} --source-env https://source.example.test --target-env https://target.example.test --output-format json", "schema.xml", "json")]
    public async Task ConnectingCommands_ThroughTheRealParser_RefuseBeforeSigningIn(string commandLine, string fileNamed, string format)
    {
        var schema = WriteSchema(@"importMode=""skipp""");
        var archive = WritePackage(@"importMode=""skipp""", "data.zip");
        var args = commandLine
            .Replace("{schema}", schema)
            .Replace("{archive}", archive)
            .Replace("{dir}", _dir)
            .Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var parsed = PPDS.Cli.Program.CreateRootCommand(includeInternal: true).Parse(args);
        Assert.Empty(parsed.Errors);

        var (exit, stdout, stderr) = await InvokeCaptured(parsed);

        Assert.Equal(ExitCodes.InvalidArguments, exit);
        // JSON output escapes the apostrophe
        var output = (stdout + stderr).Replace("\\u0027", "'");
        Assert.Contains("table 'account'", output);
        Assert.Contains("skipp", output);
        Assert.Contains("Set importMode to 'skip'", output);
        Assert.Contains("Upsert unless overridden", output);
        Assert.DoesNotContain("Correct or remove", output);
        Assert.Contains(fileNamed, output);
        if (format == "json")
        {
            Assert.Contains("Validation.SchemaAttributeInvalid", output);
        }

        Assert.DoesNotContain("Connected", output);
        Assert.False(File.Exists(Path.Combine(_dir, "out.zip")));
    }

    [Fact]
    public async Task DataImport_ArchiveMessage_NamesTheEntryAndTheArchive()
    {
        var archive = WritePackage(@"ImportMode=""skip""", "data.zip");
        var parsed = PPDS.Cli.Program.CreateRootCommand(includeInternal: true).Parse(["data", "import", "--data", archive]);

        var (exit, _, stderr) = await InvokeCaptured(parsed);

        Assert.Equal(ExitCodes.InvalidArguments, exit);
        Assert.Contains($"data_schema.xml inside the data archive '{archive}'", stderr);
        Assert.Contains("export again", stderr);
    }

    [Theory]
    [InlineData("import")]
    [InlineData("export")]
    public async Task DuplicateTables_AreRefusedBeforeSignIn(string command)
    {
        const string xml = """<entities><entity name="account"/><entity name="Account" importMode="skip"/></entities>""";
        var schema = Path.Combine(_dir, "schema.xml");
        var output = Path.Combine(_dir, "output.zip");
        await File.WriteAllTextAsync(schema, xml);
        string[] args = command == "import"
            ? ["data", "import", "--data", WritePackageXml(xml, "data.zip"), "--output-format", "json"]
            : ["data", "export", "--schema", schema, "--output", output, "--output-format", "json"];
        var parsed = PPDS.Cli.Program.CreateRootCommand(includeInternal: true).Parse(args);
        Assert.Empty(parsed.Errors);

        var (exit, stdout, stderr) = await InvokeCaptured(parsed);

        Assert.Equal(ExitCodes.InvalidArguments, exit);
        var message = stdout + stderr;
        Assert.Contains("Validation.SchemaAttributeInvalid", message);
        Assert.Contains("Account", message);
        Assert.Contains(command == "import" ? "data_schema.xml" : "schema.xml", message);
        Assert.DoesNotContain("Connected", message);
        Assert.False(File.Exists(output));
    }

    [Theory]
    [InlineData("import", "json")]
    [InlineData("copy", "json")]
    [InlineData("analyze", "json")]
    [InlineData("import", "text")]
    [InlineData("copy", "text")]
    [InlineData("analyze", "text")]
    public async Task EffectiveSharedDisable_RefusesWholePlanBeforeConnection(string command, string format)
    {
        const string xml = """
            <entities>
              <entity name="ordinary" />
              <entity name="skippedtable" importMode="skip" disableplugins="true" />
              <entity name="account" disableplugins="true" />
              <entity name="contact" etc="1" disableplugins="true" />
            </entities>
            """;
        var schema = Path.Combine(_dir, "schema.xml");
        await File.WriteAllTextAsync(schema, xml);
        var report = Path.Combine(_dir, "report");
        string[] args = command switch
        {
            "import" => ["--data", WritePackageXml(xml, "package.zip"), "--error-report", report, "--bypass-plugins", "all"],
            "copy" => ["--schema", schema, "--source-env", "https://source.example.test",
                "--target-env", "https://target.example.test", "--temp-dir", _dir],
            _ => ["--schema", schema]
        };
        var parsed = PPDS.Cli.Program.CreateRootCommand(includeInternal: true)
            .Parse(["data", command, .. args, "--output-format", format]);
        Assert.Empty(parsed.Errors);

        var (exit, stdout, stderr) = await InvokeCaptured(parsed);

        Assert.Equal(ExitCodes.InvalidArguments, exit);
        var message = stdout + stderr;
        Assert.Contains("disableplugins=true", message);
        Assert.Contains("account", message);
        Assert.Contains("contact", message);
        Assert.DoesNotContain("skippedtable", message);
        Assert.DoesNotContain("Connected", message);
        Assert.DoesNotContain("Import Tiers", message);
        if (format == "json") Assert.Contains("Validation.SchemaInvalid", message);
        Assert.Empty(Directory.GetFiles(_dir, "report*"));
        Assert.Empty(Directory.GetFiles(_dir, "ppds-copy-*.zip"));
    }

    [Fact]
    public async Task Analyze_DisableOnOnlySkippedTable_AllowsPreview()
    {
        var schema = WriteSchema("""importMode="skip" disableplugins="true" """);
        var parsed = PPDS.Cli.Program.CreateRootCommand(includeInternal: true)
            .Parse(["data", "analyze", "--schema", schema]);
        Assert.Empty(parsed.Errors);

        var (exit, stdout, _) = await InvokeCaptured(parsed);

        Assert.Equal(ExitCodes.Success, exit);
        Assert.Contains("Import Tiers", stdout);
    }

    private string WritePackage(string entityAttributes, string fileName = "package.zip") =>
        WritePackageXml(Schema(entityAttributes), fileName);

    private string WritePackageXml(string xml, string fileName)
    {
        var package = Path.Combine(_dir, fileName);
        using var zip = ZipFile.Open(package, ZipArchiveMode.Create);
        using var writer = new StreamWriter(zip.CreateEntry("data_schema.xml").Open());
        writer.Write(xml);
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
