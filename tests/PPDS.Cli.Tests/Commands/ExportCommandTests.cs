using System.CommandLine;
using System.CommandLine.Parsing;
using PPDS.Cli.Commands.Data;
using PPDS.Cli.Tests.TestHelpers;
using Xunit;

namespace PPDS.Cli.Tests.Commands;

[Collection(nameof(CurrentDirectoryMutatingCollection))]
public class ExportCommandTests : IDisposable
{
    private readonly Command _command;
    private readonly string _tempSchemaFile;
    private readonly string _tempOutputFile;
    private readonly string _originalDir;

    public ExportCommandTests()
    {
        _command = ExportCommand.Create();

        // Create temp schema file for parsing tests
        _tempSchemaFile = Path.Combine(Path.GetTempPath(), $"test-schema-{Guid.NewGuid()}.xml");
        File.WriteAllText(_tempSchemaFile, "<entities></entities>");

        // Use relative path for output to avoid Windows path issues with AcceptLegalFileNamesOnly
        // Change to temp directory so relative path works
        _originalDir = Directory.GetCurrentDirectory();
        Directory.SetCurrentDirectory(Path.GetTempPath());
        _tempOutputFile = $"test-output-{Guid.NewGuid()}.zip";
    }

    public void Dispose()
    {
        Directory.SetCurrentDirectory(_originalDir);
        if (File.Exists(_tempSchemaFile))
            File.Delete(_tempSchemaFile);
        var fullOutputPath = Path.Combine(Path.GetTempPath(), _tempOutputFile);
        if (File.Exists(fullOutputPath))
            File.Delete(fullOutputPath);
    }

    #region Command Structure Tests

    [Fact]
    public void Create_ReturnsCommandWithCorrectName()
    {
        Assert.Equal("export", _command.Name);
    }

    [Fact]
    public void Create_ReturnsCommandWithDescription()
    {
        Assert.StartsWith("Export data from Dataverse to a ZIP file", _command.Description);
    }

    [Fact]
    public void Create_HasRequiredSchemaOption()
    {
        var option = _command.Options.FirstOrDefault(o => o.Name == "--schema");
        Assert.NotNull(option);
        Assert.True(option.Required);
    }

    [Fact]
    public void Create_HasRequiredOutputOption()
    {
        var option = _command.Options.FirstOrDefault(o => o.Name == "--output");
        Assert.NotNull(option);
        Assert.True(option.Required);
        Assert.Contains("-o", option.Aliases);
    }

    [Fact]
    public void Create_HasOptionalParallelOption()
    {
        var option = _command.Options.FirstOrDefault(o => o.Name == "--parallel");
        Assert.NotNull(option);
        Assert.False(option.Required);
    }

    [Fact]
    public void Create_HasOptionalBatchSizeOption()
    {
        var option = _command.Options.FirstOrDefault(o => o.Name == "--batch-size");
        Assert.NotNull(option);
        Assert.False(option.Required);
    }

    [Fact]
    public void Create_HasOptionalPageParallelOption()
    {
        var option = _command.Options.FirstOrDefault(o => o.Name == "--page-parallel");
        Assert.NotNull(option);
        Assert.False(option.Required);
    }

    [Fact]
    public void Create_HasOptionalPageParallelThresholdOption()
    {
        var option = _command.Options.FirstOrDefault(o => o.Name == "--page-parallel-threshold");
        Assert.NotNull(option);
        Assert.False(option.Required);
    }

    [Fact]
    public void Create_HasOptionalOutputFormatOption()
    {
        var option = _command.Options.FirstOrDefault(o => o.Name == "--output-format");
        Assert.NotNull(option);
        Assert.False(option.Required);
    }

    [Fact]
    public void Create_HasOptionalDebugOption()
    {
        var option = _command.Options.FirstOrDefault(o => o.Name == "--debug");
        Assert.NotNull(option);
        Assert.False(option.Required);
    }

    #endregion

    #region Argument Parsing Tests

    [Theory]
    [InlineData(null, true)]
    [InlineData("1", true)]
    [InlineData("3", true)]
    [InlineData("0", false)]
    [InlineData("-1", false)]
    [InlineData("invalid", false)]
    public void Parse_MaxRecordsPerEntity_ValidatesPositiveNullableCap(string? value, bool valid)
    {
        var args = new List<string> { "--schema", _tempSchemaFile, "--output", _tempOutputFile };
        if (value != null) args.AddRange(["--max-records-per-entity", value]);
        var result = _command.Parse(args.ToArray());
        Assert.Equal(valid, result.Errors.Count == 0);
        if (valid)
        {
            var option = (Option<int?>)_command.Options.Single(option => option.Name == "--max-records-per-entity");
            int? expected = value == null ? null : int.Parse(value);
            Assert.Equal(expected, result.GetValue(option));
        }
    }

    [Fact]
    public void MaxRecordsPerEntityHelp_SaysUnsupportedSchemasAreRefusedNotSilentlyReduced()
    {
        var description = _command.Options.Single(option => option.Name == "--max-records-per-entity").Description!;
        Assert.Contains("refused before export starts", description);
        Assert.Contains("relationships", description);
        Assert.DoesNotContain("disables", description);
    }

    [Fact]
    public void Parse_WithAllRequiredOptions_Succeeds()
    {
        var result = _command.Parse($"--schema \"{_tempSchemaFile}\" --output \"{_tempOutputFile}\"");
        Assert.Empty(result.Errors);
    }

    [Fact]
    public void Parse_WithShortAliases_Succeeds()
    {
        var result = _command.Parse($"--schema \"{_tempSchemaFile}\" -o \"{_tempOutputFile}\"");
        Assert.Empty(result.Errors);
    }

    [Fact]
    public void Parse_MissingSchema_HasError()
    {
        var result = _command.Parse($"--output \"{_tempOutputFile}\"");
        Assert.NotEmpty(result.Errors);
    }

    [Fact]
    public void Parse_MissingOutput_HasError()
    {
        var result = _command.Parse($"--schema \"{_tempSchemaFile}\"");
        Assert.NotEmpty(result.Errors);
    }

    [Fact]
    public void Parse_WithOptionalParallel_Succeeds()
    {
        var result = _command.Parse($"--schema \"{_tempSchemaFile}\" -o \"{_tempOutputFile}\" --parallel 4");
        Assert.Empty(result.Errors);
    }

    [Fact]
    public void Parse_WithOptionalBatchSize_Succeeds()
    {
        var result = _command.Parse($"--schema \"{_tempSchemaFile}\" -o \"{_tempOutputFile}\" --batch-size 1000");
        Assert.Empty(result.Errors);
    }

    [Fact]
    public void Parse_WithOptionalJson_Succeeds()
    {
        var result = _command.Parse($"--schema \"{_tempSchemaFile}\" -o \"{_tempOutputFile}\" --output-format Json");
        Assert.Empty(result.Errors);
    }

    [Fact]
    public void Parse_WithOptionalDebug_Succeeds()
    {
        var result = _command.Parse($"--schema \"{_tempSchemaFile}\" -o \"{_tempOutputFile}\" --debug");
        Assert.Empty(result.Errors);
    }

    [Fact]
    public void Parse_WithPageParallel_Succeeds()
    {
        var result = _command.Parse($"--schema \"{_tempSchemaFile}\" -o \"{_tempOutputFile}\" --page-parallel 8");
        Assert.Empty(result.Errors);
    }

    [Fact]
    public void Parse_WithPageParallelThreshold_Succeeds()
    {
        var result = _command.Parse($"--schema \"{_tempSchemaFile}\" -o \"{_tempOutputFile}\" --page-parallel-threshold 10000");
        Assert.Empty(result.Errors);
    }

    [Fact]
    public void Parse_WithPageParallelThresholdZero_HasError()
    {
        var result = _command.Parse($"--schema \"{_tempSchemaFile}\" -o \"{_tempOutputFile}\" --page-parallel-threshold 0");
        Assert.NotEmpty(result.Errors);
    }

    #endregion
}
