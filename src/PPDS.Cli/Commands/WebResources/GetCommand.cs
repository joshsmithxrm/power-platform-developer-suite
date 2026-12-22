using System.CommandLine;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using PPDS.Cli.Infrastructure;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Infrastructure.InputRules;
using PPDS.Cli.Infrastructure.Output;
using PPDS.Cli.Services.WebResources;
using PPDS.Dataverse.Models;

namespace PPDS.Cli.Commands.WebResources;

/// <summary>
/// Get web resource content by name or ID.
/// </summary>
public static class GetCommand
{
    /// <summary>
    /// Test seam: when set, replaces the profile connection so the command can be run offline through the real
    /// parser against fake services. Async-local, so a value set by one test does not reach another.
    /// </summary>
    internal static readonly AsyncLocal<Func<CancellationToken, Task<ServiceProvider>>?> ConnectOverride = new();

    public static Command Create()
    {
        var nameArgument = RecordIdValues.IdOrName(new Argument<string>("name")
        {
            Description = "Web resource name, partial name, or GUID"
        });

        var unpublishedOption = new Option<bool>("--unpublished")
        {
            Description = "Get the unpublished (latest draft) version instead of published"
        };

        var outputOption = new Option<string?>("--output", "-o")
        {
            Description = "Write content to file instead of stdout. With JSON output the result then has the path, not the content"
        };

        var command = new Command("get", "Get web resource content")
        {
            nameArgument,
            WebResourcesCommandGroup.ProfileOption,
            WebResourcesCommandGroup.EnvironmentOption,
            unpublishedOption,
            outputOption
        };

        GlobalOptions.AddToCommand(command);

        command.SetAction(async (parseResult, cancellationToken) =>
        {
            var name = parseResult.GetValue(nameArgument)!;
            var profile = parseResult.GetValue(WebResourcesCommandGroup.ProfileOption);
            var environment = parseResult.GetValue(WebResourcesCommandGroup.EnvironmentOption);
            var unpublished = parseResult.GetValue(unpublishedOption);
            var output = parseResult.GetValue(outputOption);
            var globalOptions = GlobalOptions.GetValues(parseResult);

            return await ExecuteAsync(name, profile, environment, unpublished, output, globalOptions, cancellationToken);
        });

        return command;
    }

    private static async Task<int> ExecuteAsync(
        string name,
        string? profile,
        string? environment,
        bool unpublished,
        string? outputPath,
        GlobalOptionValues globalOptions,
        CancellationToken cancellationToken)
    {
        var writer = ServiceFactory.CreateOutputWriter(globalOptions);

        try
        {
            await using var serviceProvider = ConnectOverride.Value is { } connect
                ? await connect(cancellationToken)
                : await ProfileServiceFactory.CreateFromProfilesAsync(
                    profile,
                    environment,
                    globalOptions.Verbose,
                    globalOptions.Debug,
                    ProfileServiceFactory.DefaultDeviceCodeCallback,
                    cancellationToken);

            var webResourceService = serviceProvider.GetRequiredService<IWebResourceService>();

            if (!globalOptions.IsJsonMode)
            {
                var connectionInfo = serviceProvider.GetRequiredService<ResolvedConnectionInfo>();
                ConsoleHeader.WriteConnectedAs(connectionInfo);
                Console.Error.WriteLine();
            }

            // Resolve name to ID. A failed lookup is reported with its own code, like a failed content read (#2010).
            ListResult<WebResourceInfo> lookup;
            try
            {
                lookup = await webResourceService.ListAsync(cancellationToken: cancellationToken);
            }
            catch (Exception ex) when (WebResourceReadFailure.Translate(ex, "the list of web resources", cancellationToken) is { } failure)
            {
                throw failure;
            }

            var resolveResult = WebResourceNameResolver.Resolve(name, lookup.Items);

            if (!resolveResult.IsSuccess)
            {
                if (resolveResult.Matches.Count == 0)
                {
                    var error = new StructuredError(
                        ErrorCodes.WebResource.NotFound,
                        $"Web resource '{name}' not found.",
                        null,
                        name);
                    writer.WriteError(error);
                    return ExitCodes.NotFoundError;
                }
                else
                {
                    // Ambiguous
                    var matchNames = string.Join("\n  ", resolveResult.Matches.Select(m => m.Name));
                    var error = new StructuredError(
                        ErrorCodes.WebResource.Ambiguous,
                        $"Multiple web resources match '{name}':\n  {matchNames}\n\nSpecify a more complete name to narrow the match.",
                        null,
                        name);
                    writer.WriteError(error);
                    return ExitCodes.InvalidArguments;
                }
            }

            var resource = resolveResult.Matches[0];

            // Block binary types — service decodes content as UTF-8 text, binary would be garbled
            if (!resource.IsTextType)
            {
                var error = new StructuredError(
                    ErrorCodes.WebResource.NotEditable,
                    $"Web resource '{resource.Name}' is a {resource.TypeName} file (binary). Only text-based web resources can be retrieved.",
                    null,
                    resource.Name);
                writer.WriteError(error);
                return ExitCodes.InvalidArguments;
            }

            // Fetch content — published by default, unpublished if requested
            var content = await webResourceService.GetContentAsync(
                resource.Id,
                published: !unpublished,
                cancellationToken: cancellationToken);

            // Only an absent resource is not found. A resource that exists but came back without its text is a
            // failed read, whichever service implementation answered (#2084): nothing is printed or written.
            if (content is null)
            {
                var error = new StructuredError(
                    ErrorCodes.WebResource.NotFound,
                    $"Web resource '{resource.Name}' not found.",
                    null,
                    resource.Name);
                writer.WriteError(error);
                return ExitCodes.NotFoundError;
            }

            if (content.Content is null)
            {
                throw new PpdsException(
                    ErrorCodes.External.ServiceUnavailable,
                    $"Dataverse returned web resource '{resource.Name}' without its content. Retry the read.");
            }

            if (outputPath != null)
            {
                await File.WriteAllTextAsync(outputPath, content.Content, cancellationToken);
            }

            if (globalOptions.IsJsonMode)
            {
                var output = new GetOutput
                {
                    Id = resource.Id,
                    Name = resource.Name,
                    Type = resource.TypeName,
                    Content = outputPath == null ? content.Content : null,
                    Path = outputPath == null ? null : Path.GetFullPath(outputPath),
                    ModifiedOn = content.ModifiedOn
                };
                writer.WriteSuccess(output);
            }
            else if (outputPath != null)
            {
                Console.Error.WriteLine($"Written to {outputPath} ({content.Content.Length} characters)");
            }
            else
            {
                // Text content to stdout (pipeable)
                Console.WriteLine(content.Content);
            }

            return ExitCodes.Success;
        }
        catch (Exception ex)
        {
            var error = ExceptionMapper.Map(ex, context: $"getting web resource '{name}'", debug: globalOptions.Debug);
            writer.WriteError(error);
            return ExceptionMapper.ToExitCode(ex);
        }
    }

    #region Output Models

    private sealed class GetOutput
    {
        [JsonPropertyName("id")]
        public Guid Id { get; set; }

        [JsonPropertyName("name")]
        public string Name { get; set; } = string.Empty;

        [JsonPropertyName("type")]
        public string Type { get; set; } = string.Empty;

        [JsonPropertyName("content")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Content { get; set; }

        [JsonPropertyName("path")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Path { get; set; }

        [JsonPropertyName("modifiedOn")]
        public DateTime? ModifiedOn { get; set; }
    }

    #endregion
}
