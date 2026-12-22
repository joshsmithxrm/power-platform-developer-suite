using System.CommandLine;
using System.CommandLine.Parsing;
using System.Text.Json;
using PPDS.Cli.Commands;
using PPDS.Cli.Commands.Query;
using PPDS.Cli.Infrastructure;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Infrastructure.Output;
using PPDS.Cli.Services.Query;
using PPDS.Cli.Tests.TestHelpers;
using PPDS.Dataverse.Query;
using PPDS.Dataverse.Query.Execution;
using PPDS.Dataverse.Query.Planning;
using PPDS.Cli.Services.Query.Parsing;
using Xunit;

namespace PPDS.Cli.Tests.Commands.Query;

/// <summary>
/// CLI unit tests for the SQL command structure and argument parsing.
/// Tests command metadata, option definitions, input source validation,
/// and flag parsing. Does not execute real queries.
/// </summary>
[Trait("Category", "Unit")]
public class SqlCommandStructureTests
{
    private readonly Command _command;

    public SqlCommandStructureTests()
    {
        _command = SqlCommand.Create();
    }

    #region Command Structure

    [Fact]
    public void Create_ReturnsCommandWithCorrectName()
    {
        Assert.Equal("sql", _command.Name);
    }

    [Fact]
    public void Create_ReturnsCommandWithCorrectDescription()
    {
        Assert.Equal("Run one read-only SQL SELECT, which Dataverse executes itself", _command.Description);
    }

    [Fact]
    public void Create_HasSqlArgument()
    {
        var argument = _command.Arguments.FirstOrDefault(a => a.Name == "sql");
        Assert.NotNull(argument);
    }

    [Fact]
    public void Create_SqlArgumentHasZeroOrOneArity()
    {
        var argument = _command.Arguments.First(a => a.Name == "sql");
        Assert.Equal(ArgumentArity.ZeroOrOne, argument.Arity);
    }

    [Fact]
    public void Create_HasFileOption()
    {
        var option = _command.Options.FirstOrDefault(o => o.Name == "--file");
        Assert.NotNull(option);
    }

    [Fact]
    public void Create_HasStdinOption()
    {
        var option = _command.Options.FirstOrDefault(o => o.Name == "--stdin");
        Assert.NotNull(option);
    }

    [Fact]
    public void Create_HasProfileOption()
    {
        var option = _command.Options.FirstOrDefault(o => o.Name == "--profile");
        Assert.NotNull(option);
        Assert.Contains("-p", option!.Aliases);
    }

    [Fact]
    public void Create_HasEnvironmentOption()
    {
        var option = _command.Options.FirstOrDefault(o => o.Name == "--environment");
        Assert.NotNull(option);
        Assert.Contains("-env", option!.Aliases);
    }

    [Fact]
    public void Create_HasTopOption()
    {
        var option = _command.Options.FirstOrDefault(o => o.Name == "--top");
        Assert.NotNull(option);
        Assert.Contains("-t", option!.Aliases);
    }

    [Fact]
    public void Create_HasCountOption()
    {
        var option = _command.Options.FirstOrDefault(o => o.Name == "--count");
        Assert.NotNull(option);
        Assert.Contains("-c", option!.Aliases);
    }

    [Fact]
    public void Create_HasOutputFormatOption()
    {
        var option = _command.Options.FirstOrDefault(o => o.Name == "--output-format");
        Assert.NotNull(option);
        Assert.False(option!.Required);
    }

    [Fact]
    public void Create_HasVerboseOption()
    {
        var option = _command.Options.FirstOrDefault(o => o.Name == "--verbose");
        Assert.NotNull(option);
    }

    [Fact]
    public void Create_HasDebugOption()
    {
        var option = _command.Options.FirstOrDefault(o => o.Name == "--debug");
        Assert.NotNull(option);
        Assert.False(option!.Required);
    }

    #endregion

    #region Argument Parsing

    [Fact]
    public void Parse_WithSqlArgument_Succeeds()
    {
        var result = _command.Parse("\"SELECT name FROM account\"");
        Assert.Empty(result.Errors);
    }

    [Fact]
    public void Parse_WithoutAnyInputSource_HasValidationError()
    {
        var result = _command.Parse("");
        Assert.NotEmpty(result.Errors);
    }

    [Fact]
    public void Parse_WithFileOption_Succeeds()
    {
        var result = _command.Parse("--file query.sql");
        Assert.Empty(result.Errors);
    }

    [Fact]
    public void Parse_WithStdinOption_Succeeds()
    {
        var result = _command.Parse("--stdin");
        Assert.Empty(result.Errors);
    }

    [Fact]
    public void Parse_WithMultipleInputSources_SqlAndFile_HasValidationError()
    {
        var result = _command.Parse("\"SELECT name FROM account\" --file query.sql");
        Assert.NotEmpty(result.Errors);
    }

    [Fact]
    public void Parse_WithMultipleInputSources_SqlAndStdin_HasValidationError()
    {
        var result = _command.Parse("\"SELECT name FROM account\" --stdin");
        Assert.NotEmpty(result.Errors);
    }

    [Fact]
    public void Parse_WithMultipleInputSources_FileAndStdin_HasValidationError()
    {
        var result = _command.Parse("--file query.sql --stdin");
        Assert.NotEmpty(result.Errors);
    }

    [Fact]
    public void Parse_WithOutputFormatJson_Succeeds()
    {
        var result = _command.Parse("\"SELECT name FROM account\" --output-format Json");
        Assert.Empty(result.Errors);
    }

    [Fact]
    public void Parse_WithMutuallyExclusiveVerbosity_HasError()
    {
        var result = _command.Parse("\"SELECT name FROM account\" --verbose --debug");
        Assert.NotEmpty(result.Errors);
    }

    [Fact]
    public void Parse_WithProfileOption_Succeeds()
    {
        var result = _command.Parse("\"SELECT name FROM account\" --profile dev");
        Assert.Empty(result.Errors);
    }

    [Fact]
    public void Parse_WithEnvironmentOption_Succeeds()
    {
        var result = _command.Parse("\"SELECT name FROM account\" --environment https://org.crm.dynamics.com");
        Assert.Empty(result.Errors);
    }

    [Fact]
    public void Parse_WithTopOption_Succeeds()
    {
        var result = _command.Parse("\"SELECT name FROM account\" --top 10");
        Assert.Empty(result.Errors);
    }

    [Theory]
    [InlineData("--tds")]
    [InlineData("--show-fetchxml")]
    [InlineData("--explain")]
    [InlineData("--confirm")]
    [InlineData("--dry-run")]
    [InlineData("--no-limit")]
    [InlineData("--page 2")]
    [InlineData("--paging-cookie x")]
    public void Parse_WithAnOptionOfTheRemovedEngine_HasError(string option)
    {
        Assert.NotEmpty(_command.Parse("\"SELECT name FROM account\" " + option).Errors);
    }

    [Fact]
    public void Parse_WithCountOption_Succeeds()
    {
        var result = _command.Parse("\"SELECT name FROM account\" --count");
        Assert.Empty(result.Errors);
    }

    #endregion
}

/// <summary>
/// Tests for SQL command error mapping.
/// </summary>
[Trait("Category", "Unit")]
[Collection(nameof(ConsoleCaptureCollection))]
public class SqlCommandTests
{
    #region Error Handling

    [Fact]
    public void ErrorHandling_QueryParseException_ProducesStructuredError()
    {
        var ex = new QueryParseException("Unexpected token 'INVALID'");
        var error = StructuredError.Create(
            "SQL_PARSE_ERROR",
            ex.Message,
            target: null,
            debug: false);

        Assert.Equal("SQL_PARSE_ERROR", error.Code);
        Assert.Contains("Unexpected token", error.Message);
    }

    [Fact]
    public void ErrorHandling_GenericException_MapsViaExceptionMapper()
    {
        var ex = new InvalidOperationException("Something went wrong");
        var error = ExceptionMapper.Map(ex, context: "executing SQL query", debug: true);

        Assert.Equal(ErrorCodes.Operation.Internal, error.Code);
        Assert.Contains("Something went wrong", error.Message);
        Assert.NotNull(error.Details);
    }

    [Fact]
    public void ErrorHandling_QueryExecutionException_MapsToFailureExitCode()
    {
        var ex = new QueryExecutionException(QueryErrorCode.ParseError, "Parse failed");
        var exitCode = ExceptionMapper.ToExitCode(ex);

        Assert.Equal(ExitCodes.Failure, exitCode);
    }

    [Fact]
    public void ErrorHandling_QueryExecutionException_MapsToStructuredError()
    {
        var ex = new QueryExecutionException(QueryErrorCode.ExecutionFailed, "Execution failed");
        var error = ExceptionMapper.Map(ex, context: "executing SQL query");

        Assert.Equal(QueryErrorCode.ExecutionFailed, error.Code);
        Assert.Contains("Execution failed", error.Message);
    }

    #endregion
}
