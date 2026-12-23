using System.CommandLine;
using Microsoft.Extensions.DependencyInjection;
using PPDS.Cli.Infrastructure;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Infrastructure.Output;
using PPDS.Cli.Services.Query;

namespace PPDS.Cli.Commands.Query;

/// <summary>
/// Runs one read-only SQL SELECT, which Dataverse executes itself.
/// </summary>
public static class SqlCommand
{
    internal const string RowLimitHint =
        "The row limit cut this result. Raise it with --top, or use ORDER BY with OFFSET and FETCH to read further.";

    /// <summary>
    /// Creates the 'sql' command.
    /// </summary>
    public static Command Create()
    {
        var sqlArgument = new Argument<string?>("sql")
        {
            Description = "One SQL SELECT statement. Can be omitted if using --file or --stdin.",
            Arity = ArgumentArity.ZeroOrOne
        };

        var fileOption = new Option<FileInfo?>("--file")
        {
            Description = "Read SQL from a file"
        };

        var stdinOption = new Option<bool>("--stdin")
        {
            Description = "Read SQL from standard input"
        };

        var topOption = new Option<int?>("--top")
        {
            Description = $"Limit the number of results returned (default {SqlQueryRequest.DefaultRowLimit}, " +
                "unless the statement has its own TOP or FETCH)"
        };

        var command = new Command("sql", "Run one read-only SQL SELECT, which Dataverse executes itself")
        {
            sqlArgument,
            fileOption,
            stdinOption,
            QueryCommandGroup.ProfileOption,
            QueryCommandGroup.EnvironmentOption,
            topOption,
            QueryCommandGroup.CountOption
        };

        GlobalOptions.AddToCommand(command, supportsCsv: true);
        var outputOption = OutputFile.AddTo(command, "CSV", "--output-format Csv", result => result.GetValue(GlobalOptions.CsvCapableOutputFormat) == OutputFormat.Csv);

        // Validate that exactly one input source is provided
        command.Validators.Add(result =>
        {
            var sql = result.GetValue(sqlArgument);
            var file = result.GetValue(fileOption);
            var stdin = result.GetValue(stdinOption);

            var sourceCount = (string.IsNullOrEmpty(sql) ? 0 : 1) +
                             (file != null ? 1 : 0) +
                             (stdin ? 1 : 0);

            if (sourceCount == 0)
            {
                result.AddError("A SQL source is required. Provide a query argument, --file, or --stdin.");
            }
            else if (sourceCount > 1)
            {
                result.AddError("Only one SQL source allowed. Use query argument, --file, or --stdin.");
            }
        });

        command.SetAction(async (parseResult, cancellationToken) =>
        {
            var sql = parseResult.GetValue(sqlArgument);
            var file = parseResult.GetValue(fileOption);
            var stdin = parseResult.GetValue(stdinOption);
            var profile = parseResult.GetValue(QueryCommandGroup.ProfileOption);
            var environment = parseResult.GetValue(QueryCommandGroup.EnvironmentOption);
            var top = parseResult.GetValue(topOption);
            var count = parseResult.GetValue(QueryCommandGroup.CountOption);
            var output = parseResult.GetValue(outputOption);
            var globalOptions = GlobalOptions.GetValues(parseResult);

            return await ExecuteAsync(
                sql, file, stdin, profile, environment, top, count, output, globalOptions, cancellationToken);
        });

        return command;
    }

    private static async Task<int> ExecuteAsync(
        string? sql,
        FileInfo? file,
        bool stdin,
        string? profile,
        string? environment,
        int? top,
        bool count,
        string? output,
        GlobalOptionValues globalOptions,
        CancellationToken cancellationToken)
    {
        var writer = ServiceFactory.CreateOutputWriter(globalOptions);

        try
        {
            OutputFile.EnsureNew(output);

            // Get the SQL from the appropriate source
            var query = await GetSqlAsync(sql, file, stdin, cancellationToken);

            await using var serviceProvider = await ProfileServiceFactory.CreateFromProfileAsync(
                profile,
                environment,
                globalOptions.Verbose,
                globalOptions.Debug,
                ProfileServiceFactory.DefaultDeviceCodeCallback,
                cancellationToken: cancellationToken);

            var sqlQueryService = serviceProvider.GetRequiredService<ISqlQueryService>();

            if (globalOptions.OutputFormat == OutputFormat.Text)
            {
                var connectionInfo = serviceProvider.GetRequiredService<ResolvedConnectionInfo>();
                ConsoleHeader.WriteConnectedAs(connectionInfo);
                Console.Error.WriteLine();
                Console.Error.WriteLine("Executing query...");
            }

            var queryResult = await sqlQueryService.ExecuteAsync(
                new SqlQueryRequest { Sql = query, TopOverride = top, IncludeCount = count },
                cancellationToken);

            switch (globalOptions.OutputFormat)
            {
                case OutputFormat.Json:
                    writer.WriteSuccess(queryResult.Result);
                    break;
                case OutputFormat.Csv:
                    await QueryResultFormatter.WriteCsvOutputAsync(queryResult.Result, partRequested: top.HasValue, RowLimitHint, output, writer, cancellationToken);
                    break;
                default:
                    QueryResultFormatter.WriteTableOutput(
                        queryResult.Result,
                        globalOptions.Verbose,
                        fetchXml: null,
                        pagingHint: RowLimitHint);
                    break;
            }

            return ExitCodes.Success;
        }
        catch (Exception ex)
        {
            var error = ExceptionMapper.Map(ex, context: "executing SQL query", debug: globalOptions.Debug);
            writer.WriteError(error);
            return ExceptionMapper.ToExitCode(ex);
        }
    }

    private static async Task<string> GetSqlAsync(
        string? sql,
        FileInfo? file,
        bool stdin,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrEmpty(sql))
        {
            return sql;
        }

        if (file != null)
        {
            return await TextFile.ReadAsync(file.FullName, cancellationToken);
        }

        if (stdin)
        {
            return await TextFile.ReadStandardInputAsync(cancellationToken);
        }

        throw new PpdsException(ErrorCodes.Validation.RequiredField, "No SQL source provided.");
    }
}
