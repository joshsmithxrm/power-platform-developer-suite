using System.CommandLine;
using Microsoft.Extensions.DependencyInjection;
using PPDS.Cli.Infrastructure;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Infrastructure.Output;
using PPDS.Cli.Services.Query;
using PPDS.Dataverse.Query;

namespace PPDS.Cli.Commands.Query;

/// <summary>
/// Executes FetchXML queries against Dataverse.
/// </summary>
public static class FetchCommand
{
    /// <summary>
    /// Creates the 'fetch' command.
    /// </summary>
    public static Command Create() => Create(connect: null);

    /// <summary>Creates the command. <paramref name="connect"/> replaces the profile connection in tests.</summary>
    internal static Command Create(Func<CancellationToken, Task<ServiceProvider>>? connect)
    {
        var fetchXmlArgument = new Argument<string?>("fetchxml")
        {
            Description = "FetchXML query string. Can be omitted if using --file or --stdin.",
            Arity = ArgumentArity.ZeroOrOne
        };

        var fileOption = new Option<FileInfo?>("--file")
        {
            Description = "Read FetchXML from a file"
        };

        var stdinOption = new Option<bool>("--stdin")
        {
            Description = "Read FetchXML from standard input"
        };

        var command = new Command("fetch", "Execute a FetchXML query against Dataverse")
        {
            fetchXmlArgument,
            fileOption,
            stdinOption,
            QueryCommandGroup.ProfileOption,
            QueryCommandGroup.EnvironmentOption,
            QueryCommandGroup.TopOption,
            QueryCommandGroup.PageOption,
            QueryCommandGroup.PagingCookieOption,
            QueryCommandGroup.CountOption
        };

        GlobalOptions.AddToCommand(command, supportsCsv: true);
        var outputOption = OutputFile.AddTo(command, "CSV", "--output-format Csv", result => result.GetValue(GlobalOptions.CsvCapableOutputFormat) == OutputFormat.Csv);

        // Validate that exactly one input source is provided
        command.Validators.Add(result =>
        {
            var fetchXml = result.GetValue(fetchXmlArgument);
            var file = result.GetValue(fileOption);
            var stdin = result.GetValue(stdinOption);

            var sourceCount = (string.IsNullOrEmpty(fetchXml) ? 0 : 1) +
                             (file != null ? 1 : 0) +
                             (stdin ? 1 : 0);

            if (sourceCount == 0)
            {
                result.AddError("A FetchXML source is required. Provide a query argument, --file, or --stdin.");
            }
            else if (sourceCount > 1)
            {
                result.AddError("Only one FetchXML source allowed. Use query argument, --file, or --stdin.");
            }
        });

        command.SetAction(async (parseResult, cancellationToken) =>
        {
            var fetchXml = parseResult.GetValue(fetchXmlArgument);
            var file = parseResult.GetValue(fileOption);
            var stdin = parseResult.GetValue(stdinOption);
            var profile = parseResult.GetValue(QueryCommandGroup.ProfileOption);
            var environment = parseResult.GetValue(QueryCommandGroup.EnvironmentOption);
            var top = parseResult.GetValue(QueryCommandGroup.TopOption);
            var page = parseResult.GetValue(QueryCommandGroup.PageOption);
            var pagingCookie = parseResult.GetValue(QueryCommandGroup.PagingCookieOption);
            var count = parseResult.GetValue(QueryCommandGroup.CountOption);
            var output = parseResult.GetValue(outputOption);
            var globalOptions = GlobalOptions.GetValues(parseResult);

            return await ExecuteAsync(
                fetchXml, file, stdin,
                profile, environment,
                top, page, pagingCookie, count,
                output, globalOptions, cancellationToken, connect);
        });

        return command;
    }

    private static async Task<int> ExecuteAsync(
        string? fetchXml,
        FileInfo? file,
        bool stdin,
        string? profile,
        string? environment,
        int? top,
        int? page,
        string? pagingCookie,
        bool count,
        string? output,
        GlobalOptionValues globalOptions,
        CancellationToken cancellationToken,
        Func<CancellationToken, Task<ServiceProvider>>? connect)
    {
        var writer = ServiceFactory.CreateOutputWriter(globalOptions);

        try
        {
            OutputFile.EnsureNew(output);

            // A cookie alone is sent as page 1, and Dataverse then returns the first page again without a word.
            if (!string.IsNullOrEmpty(pagingCookie) && page is null)
            {
                throw new PpdsException(
                    ErrorCodes.Validation.RequiredField,
                    "--paging-cookie needs --page: give the number of the page that the cookie leads to, which is the page it came with plus one. Without it the first page would come again.");
            }

            // Get the FetchXML from the appropriate source
            var query = await GetFetchXmlAsync(fetchXml, file, stdin, cancellationToken);

            // --top replaces the query's own top or count
            if (top.HasValue)
            {
                query = FetchXmlPageSize.WithTop(query, top.Value);
            }

            await using var serviceProvider = connect is not null
                ? await connect(cancellationToken)
                : await ProfileServiceFactory.CreateFromProfileAsync(
                    profile,
                    environment,
                    globalOptions.Verbose,
                    globalOptions.Debug,
                    ProfileServiceFactory.DefaultDeviceCodeCallback,
                    cancellationToken: cancellationToken);

            var queryExecutor = serviceProvider.GetRequiredService<IQueryExecutor>();

            if (globalOptions.OutputFormat == OutputFormat.Text)
            {
                var connectionInfo = serviceProvider.GetRequiredService<ResolvedConnectionInfo>();
                ConsoleHeader.WriteConnectedAs(connectionInfo);
                Console.Error.WriteLine();
                Console.Error.WriteLine("Executing FetchXML query...");
            }

            var result = await queryExecutor.ExecuteFetchXmlAsync(
                query,
                page,
                pagingCookie,
                count,
                cancellationToken);

            switch (globalOptions.OutputFormat)
            {
                case OutputFormat.Json:
                    writer.WriteSuccess(result);
                    break;
                case OutputFormat.Csv:
                    await QueryResultFormatter.WriteCsvOutputAsync(
                        result, IsTheRequestedPart(result, query, page, pagingCookie), pagingHint: null, output, writer, cancellationToken);
                    break;
                default:
                    QueryResultFormatter.WriteTableOutput(result, globalOptions.Verbose);
                    break;
            }

            return ExitCodes.Success;
        }
        catch (Exception ex)
        {
            ex = Explain(ex);
            var error = ExceptionMapper.Map(ex, context: "executing FetchXML query", debug: globalOptions.Debug);
            writer.WriteError(error);
            return ExceptionMapper.ToExitCode(ex);
        }
    }

    /// <summary>
    /// Gives text that is not FetchXML, and a query that Dataverse refused, the code and message that the daemon and the
    /// MCP server give for it. A failure that already has a code of its own, such as a refused sign-in, keeps it.
    /// </summary>
    private static Exception Explain(Exception ex)
    {
        if (DataverseRefusal.OfFetchXml(ex) is { } query)
            return query;

        return DataverseRefusal.Find(ex) is { } fault && ExceptionMapper.Map(ex).Code is ErrorCodes.Operation.Internal or ErrorCodes.External.DataverseRefused or ErrorCodes.External.MissingPrivilege
            ? new PpdsException(ErrorCodes.Query.ExecutionFailed, DataverseRefusal.Reason(fault), ex)
            : ex;
    }

    private static async Task<string> GetFetchXmlAsync(
        string? fetchXml,
        FileInfo? file,
        bool stdin,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrEmpty(fetchXml))
        {
            return fetchXml;
        }

        if (file != null)
        {
            return await TextFile.ReadAsync(file.FullName, cancellationToken);
        }

        if (stdin)
        {
            return await TextFile.ReadStandardInputAsync(cancellationToken);
        }

        throw new PpdsException(ErrorCodes.Validation.RequiredField, "No FetchXML source provided.");
    }

    /// <summary>
    /// Whether the user asked for one page, or for a number of rows and got that many. Dataverse sends at most 5,000 rows
    /// per request, so a query that asks for 10,000 can come back with fewer although there are more.
    /// </summary>
    internal static bool IsTheRequestedPart(QueryResult result, string fetchXml, int? page, string? pagingCookie) =>
        page.HasValue
        || !string.IsNullOrEmpty(pagingCookie)
        || FetchXmlPageSize.NamesItsOwnPage(fetchXml)
        || result.Count >= FetchXmlPageSize.RequestedRows(fetchXml);
}
