using System.CommandLine;
using System.CommandLine.Parsing;
using Moq;
using PPDS.Cli.Commands.Data;
using PPDS.Migration.Export;
using PPDS.Migration.Progress;
using Xunit;

namespace PPDS.Cli.Tests.Commands;

public class CopyCommandTests : IDisposable
{
    private readonly Command _command;
    private readonly string _tempSchemaFile;
    private readonly string _tempUserMappingFile;

    public CopyCommandTests()
    {
        _command = CopyCommand.Create();

        // Create temp schema file for parsing tests
        _tempSchemaFile = Path.Combine(Path.GetTempPath(), $"test-schema-{Guid.NewGuid()}.xml");
        File.WriteAllText(_tempSchemaFile, "<entities></entities>");

        // Create temp user mapping file for parsing tests
        _tempUserMappingFile = Path.Combine(Path.GetTempPath(), $"test-usermapping-{Guid.NewGuid()}.xml");
        File.WriteAllText(_tempUserMappingFile, "<usermappings></usermappings>");
    }

    public void Dispose()
    {
        if (File.Exists(_tempSchemaFile))
            File.Delete(_tempSchemaFile);
        if (File.Exists(_tempUserMappingFile))
            File.Delete(_tempUserMappingFile);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FailedExport_StopsBeforeImportPhaseEvenWithPartialRecords(bool cancelled)
    {
        using var stop = new CancellationTokenSource();
        if (cancelled) stop.Cancel();
        var reporter = new Mock<IProgressReporter>(MockBehavior.Strict);
        var result = new ExportResult { Success = false, RecordsExported = 1 };

        Assert.False(CopyCommand.PrepareImportPhase(result, reporter.Object, stop.Token));
        reporter.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SuccessfulExport_CancellationBeforeTargetResolutionStopsCopy(bool cancelDuringReset)
    {
        using var stop = new CancellationTokenSource();
        var reporter = new Mock<IProgressReporter>();
        reporter.SetupProperty(p => p.OperationName, "Export");
        if (cancelDuringReset)
            reporter.Setup(p => p.Reset()).Callback(() => stop.Cancel());
        else
            stop.Cancel();
        var result = new ExportResult { Success = true, OutputPath = "copy.zip" };

        var cancelled = Assert.Throws<OperationCanceledException>(() =>
            CopyCommand.PrepareImportPhase(result, reporter.Object, stop.Token));
        Assert.Equal(stop.Token, cancelled.CancellationToken);
        reporter.Verify(p => p.Reset(), cancelDuringReset ? Times.Once() : Times.Never());
        if (!cancelDuringReset) Assert.Equal("Export", reporter.Object.OperationName);
    }

    [Fact]
    public void SuccessfulExport_TransitionsToCopyOnce()
    {
        var reporter = new Mock<IProgressReporter>();
        reporter.SetupProperty(p => p.OperationName, "Export");
        var result = new ExportResult { Success = true, OutputPath = "copy.zip" };

        Assert.True(CopyCommand.PrepareImportPhase(result, reporter.Object, CancellationToken.None));
        reporter.Verify(p => p.Reset(), Times.Once());
        Assert.Equal("Copy", reporter.Object.OperationName);
    }

    #region Command Structure Tests

    [Fact]
    public void Create_ReturnsCommandWithCorrectName()
    {
        Assert.Equal("copy", _command.Name);
    }

    [Fact]
    public void Create_ReturnsCommandWithDescription()
    {
        Assert.StartsWith("Copy data from source to target Dataverse environment", _command.Description);
    }

    [Fact]
    public void Create_HasRequiredSchemaOption()
    {
        var option = _command.Options.FirstOrDefault(o => o.Name == "--schema");
        Assert.NotNull(option);
        Assert.True(option.Required);
    }

    [Fact]
    public void Create_HasRequiredSourceEnvOption()
    {
        var option = _command.Options.FirstOrDefault(o => o.Name == "--source-env");
        Assert.NotNull(option);
        Assert.True(option.Required);
    }

    [Fact]
    public void Create_HasRequiredTargetEnvOption()
    {
        var option = _command.Options.FirstOrDefault(o => o.Name == "--target-env");
        Assert.NotNull(option);
        Assert.True(option.Required);
    }

    [Fact]
    public void Create_HasOptionalTempDirOption()
    {
        var option = _command.Options.FirstOrDefault(o => o.Name == "--temp-dir");
        Assert.NotNull(option);
        Assert.False(option.Required);
    }

    [Fact]
    public void Create_HasOptionalVerboseOption()
    {
        var option = _command.Options.FirstOrDefault(o => o.Name == "--verbose");
        Assert.NotNull(option);
        Assert.False(option.Required);
        Assert.Contains("-v", option.Aliases);
    }

    [Fact]
    public void Create_HasOptionalBypassPluginsOption()
    {
        var option = _command.Options.FirstOrDefault(o => o.Name == "--bypass-plugins");
        Assert.NotNull(option);
        Assert.False(option.Required);
    }

    [Fact]
    public void Create_HasOptionalBypassFlowsOption()
    {
        var option = _command.Options.FirstOrDefault(o => o.Name == "--bypass-flows");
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

    [Fact]
    public void Create_HasOptionalStripOwnerFieldsOption()
    {
        var option = _command.Options.FirstOrDefault(o => o.Name == "--strip-owner-fields");
        Assert.NotNull(option);
        Assert.False(option.Required);
    }

    [Fact]
    public void Create_HasOptionalUserMappingOption()
    {
        var option = _command.Options.FirstOrDefault(o => o.Name == "--user-mapping");
        Assert.NotNull(option);
        Assert.False(option.Required);
    }

    [Fact]
    public void Create_HasOptionalContinueOnErrorOption()
    {
        var option = _command.Options.FirstOrDefault(o => o.Name == "--continue-on-error");
        Assert.NotNull(option);
        Assert.False(option.Required);
    }

    [Fact]
    public void Create_HasOptionalSkipMissingColumnsOption()
    {
        var option = _command.Options.FirstOrDefault(o => o.Name == "--skip-missing-columns");
        Assert.NotNull(option);
        Assert.False(option.Required);
    }

    [Fact]
    public void SkipUnresolvedLookups_IsOffByDefault_AndCanBeTurnedOn()
    {
        // #1709: an unresolved lookup fails the record unless --skip-unresolved-lookups is passed.
        var option = Assert.IsType<Option<bool>>(
            _command.Options.FirstOrDefault(o => o.Name == "--skip-unresolved-lookups"));
        const string required = "--source-env https://dev.crm.dynamics.com --target-env https://qa.crm.dynamics.com";

        var withoutFlag = _command.Parse($"--schema \"{_tempSchemaFile}\" {required}");
        Assert.Empty(withoutFlag.Errors);
        Assert.False(withoutFlag.GetValue(option));

        var withFlag = _command.Parse($"--schema \"{_tempSchemaFile}\" {required} --skip-unresolved-lookups");
        Assert.Empty(withFlag.Errors);
        Assert.True(withFlag.GetValue(option));
    }

    #endregion

    #region Argument Parsing Tests

    [Fact]
    public void Parse_WithAllRequiredOptions_Succeeds()
    {
        var result = _command.Parse($"--schema \"{_tempSchemaFile}\" --source-env https://dev.crm.dynamics.com --target-env https://qa.crm.dynamics.com");
        Assert.Empty(result.Errors);
    }

    [Fact]
    public void Parse_WithShortAliases_Succeeds()
    {
        var result = _command.Parse($"--schema \"{_tempSchemaFile}\" --source-env https://dev.crm.dynamics.com --target-env https://qa.crm.dynamics.com");
        Assert.Empty(result.Errors);
    }

    [Fact]
    public void Parse_MissingSchema_HasError()
    {
        var result = _command.Parse("--source-env https://dev.crm.dynamics.com --target-env https://qa.crm.dynamics.com");
        Assert.NotEmpty(result.Errors);
    }

    [Fact]
    public void Parse_MissingSourceEnv_HasError()
    {
        var result = _command.Parse($"--schema \"{_tempSchemaFile}\" --target-env https://qa.crm.dynamics.com");
        Assert.NotEmpty(result.Errors);
    }

    [Fact]
    public void Parse_MissingTargetEnv_HasError()
    {
        var result = _command.Parse($"--schema \"{_tempSchemaFile}\" --source-env https://dev.crm.dynamics.com");
        Assert.NotEmpty(result.Errors);
    }

    [Fact]
    public void Parse_WithOptionalTempDir_Succeeds()
    {
        var result = _command.Parse($"--schema \"{_tempSchemaFile}\" --source-env https://dev.crm.dynamics.com --target-env https://qa.crm.dynamics.com --temp-dir \"{Path.GetTempPath()}\"");
        Assert.Empty(result.Errors);
    }

    [Fact]
    public void Parse_WithOptionalVerbose_Succeeds()
    {
        var result = _command.Parse($"--schema \"{_tempSchemaFile}\" --source-env https://dev.crm.dynamics.com --target-env https://qa.crm.dynamics.com --verbose");
        Assert.Empty(result.Errors);
    }

    [Fact]
    public void Parse_WithOptionalVerboseShortAlias_Succeeds()
    {
        var result = _command.Parse($"--schema \"{_tempSchemaFile}\" --source-env https://dev.crm.dynamics.com --target-env https://qa.crm.dynamics.com -v");
        Assert.Empty(result.Errors);
    }

    [Theory]
    [InlineData("sync")]
    [InlineData("async")]
    [InlineData("all")]
    public void Parse_WithBypassPlugins_ValidValues_Succeeds(string value)
    {
        var result = _command.Parse($"--schema \"{_tempSchemaFile}\" --source-env https://dev.crm.dynamics.com --target-env https://qa.crm.dynamics.com --bypass-plugins {value}");
        Assert.Empty(result.Errors);
    }

    [Fact]
    public void Parse_WithBypassPlugins_InvalidValue_HasError()
    {
        var result = _command.Parse($"--schema \"{_tempSchemaFile}\" --source-env https://dev.crm.dynamics.com --target-env https://qa.crm.dynamics.com --bypass-plugins invalid");
        Assert.NotEmpty(result.Errors);
    }

    [Fact]
    public void Parse_WithOptionalBypassFlows_Succeeds()
    {
        var result = _command.Parse($"--schema \"{_tempSchemaFile}\" --source-env https://dev.crm.dynamics.com --target-env https://qa.crm.dynamics.com --bypass-flows");
        Assert.Empty(result.Errors);
    }

    [Fact]
    public void Parse_WithAllBypassOptions_Succeeds()
    {
        var result = _command.Parse($"--schema \"{_tempSchemaFile}\" --source-env https://dev.crm.dynamics.com --target-env https://qa.crm.dynamics.com --bypass-plugins all --bypass-flows");
        Assert.Empty(result.Errors);
    }

    [Fact]
    public void Parse_WithOptionalJson_Succeeds()
    {
        var result = _command.Parse($"--schema \"{_tempSchemaFile}\" --source-env https://dev.crm.dynamics.com --target-env https://qa.crm.dynamics.com --output-format Json");
        Assert.Empty(result.Errors);
    }

    [Fact]
    public void Parse_WithOptionalDebug_Succeeds()
    {
        var result = _command.Parse($"--schema \"{_tempSchemaFile}\" --source-env https://dev.crm.dynamics.com --target-env https://qa.crm.dynamics.com --debug");
        Assert.Empty(result.Errors);
    }

    [Fact]
    public void Parse_WithOptionalStripOwnerFields_Succeeds()
    {
        var result = _command.Parse($"--schema \"{_tempSchemaFile}\" --source-env https://dev.crm.dynamics.com --target-env https://qa.crm.dynamics.com --strip-owner-fields");
        Assert.Empty(result.Errors);
    }

    [Fact]
    public void Parse_WithOptionalContinueOnError_Succeeds()
    {
        var result = _command.Parse($"--schema \"{_tempSchemaFile}\" --source-env https://dev.crm.dynamics.com --target-env https://qa.crm.dynamics.com --continue-on-error");
        Assert.Empty(result.Errors);
    }

    [Fact]
    public void Parse_WithOptionalContinueOnErrorFalse_Succeeds()
    {
        var result = _command.Parse($"--schema \"{_tempSchemaFile}\" --source-env https://dev.crm.dynamics.com --target-env https://qa.crm.dynamics.com --continue-on-error false");
        Assert.Empty(result.Errors);
    }

    [Fact]
    public void Parse_WithOptionalSkipMissingColumns_Succeeds()
    {
        var result = _command.Parse($"--schema \"{_tempSchemaFile}\" --source-env https://dev.crm.dynamics.com --target-env https://qa.crm.dynamics.com --skip-missing-columns");
        Assert.Empty(result.Errors);
    }

    [Fact]
    public void Parse_WithUserMappingValidFile_Succeeds()
    {
        var result = _command.Parse($"--schema \"{_tempSchemaFile}\" --source-env https://dev.crm.dynamics.com --target-env https://qa.crm.dynamics.com --user-mapping \"{_tempUserMappingFile}\"");
        Assert.Empty(result.Errors);
    }

    [Fact]
    public void Parse_WithUserMappingShortAlias_Succeeds()
    {
        var result = _command.Parse($"--schema \"{_tempSchemaFile}\" --source-env https://dev.crm.dynamics.com --target-env https://qa.crm.dynamics.com --user-mapping \"{_tempUserMappingFile}\"");
        Assert.Empty(result.Errors);
    }

    [Fact]
    public void Parse_WithUserMappingNonExistentFile_HasError()
    {
        var result = _command.Parse($"--schema \"{_tempSchemaFile}\" --source-env https://dev.crm.dynamics.com --target-env https://qa.crm.dynamics.com --user-mapping \"C:\\nonexistent\\mapping.xml\"");
        Assert.NotEmpty(result.Errors);
    }

    [Fact]
    public void Parse_WithAllOwnershipOptions_Succeeds()
    {
        // Test combining strip-owner-fields with other options
        var result = _command.Parse($"--schema \"{_tempSchemaFile}\" --source-env https://dev.crm.dynamics.com --target-env https://qa.crm.dynamics.com --strip-owner-fields --continue-on-error --skip-missing-columns");
        Assert.Empty(result.Errors);
    }

    #endregion
}
