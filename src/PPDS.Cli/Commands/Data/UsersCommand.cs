using System.CommandLine;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PPDS.Cli.Infrastructure;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Infrastructure.Output;
using PPDS.Dataverse.Pooling;
using PPDS.Migration.UserMapping;

namespace PPDS.Cli.Commands.Data;

/// <summary>
/// User mapping command for cross-environment data migration.
/// </summary>
public static class UsersCommand
{
    public static Command Create()
    {
        var sourceProfileOption = new Option<string?>("--source-profile", "-sp")
        {
            Description = "Authentication profile for source environment (defaults to active profile)"
        };

        var targetProfileOption = new Option<string?>("--target-profile", "-tp")
        {
            Description = "Authentication profile for target environment (defaults to active profile)"
        };

        var sourceEnvOption = new Option<string>("--source-env", "-se")
        {
            Description = "Source environment - accepts URL, friendly name, unique name, or ID",
            Required = true
        };

        var targetEnvOption = new Option<string>("--target-env", "-te")
        {
            Description = "Target environment - accepts URL, friendly name, unique name, or ID",
            Required = true
        };

        var outputOption = new Option<FileInfo>("--output", "-o")
        {
            Description = "Output user mapping XML file path",
            Required = true
        };
        outputOption.Validators.Add(result =>
        {
            var file = result.GetValue(outputOption);
            if (file?.Directory is { Exists: false })
                result.AddError($"Output directory does not exist: {file.Directory.FullName}");
        });

        var analyzeOption = new Option<bool>("--analyze")
        {
            Description = "Analyze user differences without generating mapping file",
            DefaultValueFactory = _ => false
        };

        var outputFormatOption = GlobalOptions.CreateOutputFormatOption();

        var verboseOption = new Option<bool>("--verbose", "-v")
        {
            Description = "Enable verbose logging output",
            DefaultValueFactory = _ => false
        };

        var debugOption = new Option<bool>("--debug")
        {
            Description = "Enable diagnostic logging output",
            DefaultValueFactory = _ => false
        };

        var command = new Command("users", "Generate user mapping file from source to target environment")
        {
            sourceProfileOption,
            targetProfileOption,
            sourceEnvOption,
            targetEnvOption,
            outputOption,
            analyzeOption,
            outputFormatOption,
            verboseOption,
            debugOption
        };

        command.SetAction(async (parseResult, cancellationToken) =>
        {
            var sourceProfile = parseResult.GetValue(sourceProfileOption);
            var targetProfile = parseResult.GetValue(targetProfileOption);
            var sourceEnv = parseResult.GetValue(sourceEnvOption)!;
            var targetEnv = parseResult.GetValue(targetEnvOption)!;
            var output = parseResult.GetValue(outputOption)!;
            var analyze = parseResult.GetValue(analyzeOption);
            var outputFormat = parseResult.GetValue(outputFormatOption);
            var verbose = parseResult.GetValue(verboseOption);
            var debug = parseResult.GetValue(debugOption);

            return await ExecuteAsync(
                sourceProfile, targetProfile,
                sourceEnv, targetEnv, output, analyze,
                outputFormat, verbose, debug, cancellationToken);
        });

        return command;
    }

    private static async Task<int> ExecuteAsync(
        string? sourceProfileName,
        string? targetProfileName,
        string sourceEnv,
        string targetEnv,
        FileInfo output,
        bool analyzeOnly,
        OutputFormat outputFormat,
        bool verbose,
        bool debug,
        CancellationToken cancellationToken)
    {
        var writer = ServiceFactory.CreateOutputWriter(outputFormat, debug);

        try
        {
            // Create service providers - factory handles environment resolution automatically
            await using var sourceProvider = await ProfileServiceFactory.CreateFromProfileAsync(
                sourceProfileName,
                sourceEnv,
                verbose,
                debug,
                ProfileServiceFactory.DefaultDeviceCodeCallback,
                cancellationToken: cancellationToken);

            await using var targetProvider = await ProfileServiceFactory.CreateFromProfileAsync(
                targetProfileName,
                targetEnv,
                verbose,
                debug,
                ProfileServiceFactory.DefaultDeviceCodeCallback,
                cancellationToken: cancellationToken);

            if (outputFormat != OutputFormat.Json)
            {
                var sourceConnectionInfo = sourceProvider.GetRequiredService<ResolvedConnectionInfo>();
                var targetConnectionInfo = targetProvider.GetRequiredService<ResolvedConnectionInfo>();

                ConsoleHeader.WriteConnectedAsLabeled("Source", sourceConnectionInfo);
                ConsoleHeader.WriteConnectedAsLabeled("Target", targetConnectionInfo);
                Console.Error.WriteLine();
            }

            var sourcePool = sourceProvider.GetRequiredService<IDataverseConnectionPool>();
            var targetPool = targetProvider.GetRequiredService<IDataverseConnectionPool>();

            var logger = debug ? sourceProvider.GetService<ILogger<UserMappingGenerator>>() : null;
            var generator = logger != null
                ? new UserMappingGenerator(logger)
                : new UserMappingGenerator();

            if (outputFormat != OutputFormat.Json)
            {
                Console.Error.WriteLine("  Querying users from both environments...");
            }

            var result = await generator.GenerateAsync(sourcePool, targetPool, cancellationToken: cancellationToken);

            return await ReportResultAsync(
                generator, result, analyzeOnly, output.FullName, outputFormat, writer, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            writer.WriteError(new StructuredError(
                ErrorCodes.Operation.Cancelled,
                "Operation cancelled by user."));
            return ExitCodes.Failure;
        }
        catch (Exception ex)
        {
            var error = ExceptionMapper.Map(ex, context: "generating user mapping", debug: debug);
            writer.WriteError(error);
            return ExceptionMapper.ToExitCode(ex);
        }
    }

    /// <summary>
    /// Prints the result, writes the mapping file (unless <c>--analyze</c>) and returns the exit code:
    /// <see cref="ExitCodes.PartialSuccess"/> when any source user matched more than one target user (#2019), the
    /// mapping file still holding the users that matched exactly once; otherwise <see cref="ExitCodes.Success"/>.
    /// </summary>
    internal static async Task<int> ReportResultAsync(
        IUserMappingGenerator generator,
        UserMappingResult result,
        bool analyzeOnly,
        string outputPath,
        OutputFormat outputFormat,
        IOutputWriter writer,
        CancellationToken cancellationToken)
    {
        var ambiguity = CreateAmbiguityError(result);

        if (outputFormat == OutputFormat.Json)
        {
            // The JSON output names outputPath as written; before #2019 the file was only written for text output.
            if (!analyzeOnly)
            {
                await generator.WriteAsync(result, outputPath, cancellationToken);
            }
            OutputJson(result, analyzeOnly, outputPath, ambiguity);
        }
        else
        {
            OutputConsole(result, analyzeOnly, outputPath);

            if (!analyzeOnly)
            {
                Console.Error.WriteLine($"  Writing mapping file: {outputPath}");
                await generator.WriteAsync(result, outputPath, cancellationToken);
                Console.Error.WriteLine();
                if (ambiguity == null)
                {
                    Console.ForegroundColor = ConsoleColor.Green;
                    Console.Error.WriteLine($"  Success: Generated {result.Mappings.Count} user mappings");
                }
                else
                {
                    Console.ForegroundColor = ConsoleColor.Yellow;
                    Console.Error.WriteLine(
                        $"  Generated {result.Mappings.Count} user mappings; {result.AmbiguousUsers.Count} ambiguous user(s) not mapped");
                }
                Console.ResetColor();
                Console.Error.WriteLine();
                Console.Error.WriteLine(ambiguity == null
                    ? "  Usage:"
                    : "  Usage, once the ambiguous users are mapped in the file (until then their records go to the user who runs the import):");
                Console.Error.WriteLine($"    ppds data import --data <file> --user-mapping \"{outputPath}\"");
            }
            else
            {
                Console.Error.WriteLine();
                Console.ForegroundColor = ConsoleColor.Yellow;
                Console.Error.WriteLine("  [ANALYZE ONLY] No mapping file generated.");
                Console.ResetColor();
            }

            if (ambiguity != null)
            {
                Console.Error.WriteLine();
                writer.WriteError(ExceptionMapper.Map(ambiguity));
            }
        }

        return ambiguity == null ? ExitCodes.Success : ExitCodes.PartialSuccess;
    }

    /// <summary>
    /// The error reported when source users match more than one enabled target user: <see cref="ErrorCodes.Operation.Duplicate"/>,
    /// naming each such source user (names and domain names only; the ids are in <see cref="PpdsException.Context"/>
    /// and in the JSON output). Null when there is none.
    /// </summary>
    internal static PpdsException? CreateAmbiguityError(UserMappingResult result)
    {
        if (result.AmbiguousUsers.Count == 0)
        {
            return null;
        }

        const int maxNamed = 10;
        var named = string.Join(", ", result.AmbiguousUsers.Take(maxNamed).Select(a => DescribeUser(a.Source)));
        var more = result.AmbiguousUsers.Count > maxNamed
            ? $" and {result.AmbiguousUsers.Count - maxNamed} more"
            : "";

        var message =
            $"{result.AmbiguousUsers.Count} source user(s) match more than one enabled target user and were left unmapped: " +
            $"{named}{more}. If you import with this mapping file as it is, their records are assigned to the user " +
            "who runs the import. Add a mapping for each to the mapping file by hand, or leave only one matching " +
            "target user enabled and run the command again.";

        var context = new Dictionary<string, object>
        {
            ["ambiguousUsers"] = result.AmbiguousUsers
                .Select(a => new
                {
                    sourceId = a.Source.SystemUserId,
                    matchedBy = a.MatchedBy,
                    candidateIds = a.Candidates.Select(c => c.SystemUserId).ToList()
                })
                .ToList()
        };

        return new PpdsException(ErrorCodes.Operation.Duplicate, message, context);
    }

    private static string DescribeUser(UserInfo user)
        => $"{user.FullName} ({user.DomainName ?? "no domain"})";

    private static string DescribeCandidate(UserInfo user)
        => $"{user.FullName} ({user.DomainName ?? "no domain"}, business unit: {user.BusinessUnitName ?? "unknown"})";

    private static string DescribeMatchedBy(string matchedBy)
        => matchedBy == "AadObjectId" ? "Entra object id" : "domain name";

    /// <summary>
    /// What became of each disabled source user (#2035): <c>mapped</c> (with its target user), <c>ambiguous</c> or
    /// <c>unmapped</c>, in the order of <see cref="UserMappingResult.DisabledSourceUsers"/>.
    /// </summary>
    private static List<(UserInfo Source, string Status, UserInfo? Target)> DisabledOutcomes(UserMappingResult result)
    {
        var targets = new Dictionary<Guid, UserInfo>();
        foreach (var m in result.Mappings)
        {
            targets[m.Source.SystemUserId] = m.Target;
        }
        var ambiguous = new HashSet<Guid>(result.AmbiguousUsers.Select(a => a.Source.SystemUserId));

        return result.DisabledSourceUsers
            .Select<UserInfo, (UserInfo Source, string Status, UserInfo? Target)>(u => targets.TryGetValue(u.SystemUserId, out var target)
                ? (u, "mapped", target)
                : (u, ambiguous.Contains(u.SystemUserId) ? "ambiguous" : "unmapped", null))
            .ToList();
    }

    private static int CountDisabled(IEnumerable<UserInfo> users) => users.Count(u => u.IsDisabled);

    private static void OutputConsole(UserMappingResult result, bool analyzeOnly, string outputPath)
    {
        Console.Error.WriteLine();
        Console.Error.WriteLine("  Results:");
        Console.Error.WriteLine($"    Source users: {result.SourceUserCount} ({result.DisabledSourceUsers.Count} disabled)");
        Console.Error.WriteLine($"    Target users: {result.TargetUserCount} (enabled only)");
        Console.Error.WriteLine();

        Console.Error.Write("    Matched: ");
        Console.ForegroundColor = ConsoleColor.Green;
        Console.Error.WriteLine(result.Mappings.Count);
        Console.ResetColor();
        Console.Error.WriteLine($"      By AAD Object ID: {result.MatchedByAadId}");
        Console.Error.WriteLine($"      By Domain Name:   {result.MatchedByDomain}");
        Console.Error.WriteLine($"      Disabled in source: {CountDisabled(result.Mappings.Select(m => m.Source))}");

        if (result.UnmappedUsers.Count > 0)
        {
            Console.Error.Write("    Unmapped: ");
            Console.ForegroundColor = ConsoleColor.Yellow;
            Console.Error.WriteLine(result.UnmappedUsers.Count);
            Console.ResetColor();
            Console.Error.WriteLine($"      Disabled in source: {CountDisabled(result.UnmappedUsers)}");
        }

        if (result.AmbiguousUsers.Count > 0)
        {
            Console.Error.Write("    Ambiguous (not mapped): ");
            Console.ForegroundColor = ConsoleColor.Red;
            Console.Error.WriteLine(result.AmbiguousUsers.Count);
            Console.ResetColor();
            Console.Error.WriteLine($"      Disabled in source: {CountDisabled(result.AmbiguousUsers.Select(a => a.Source))}");
        }
        Console.Error.WriteLine();

        // Say what data import does with the users this mapping leaves out (#2035).
        var notMapped = result.UnmappedUsers.Count + result.AmbiguousUsers.Count;
        if (notMapped > 0)
        {
            Console.ForegroundColor = ConsoleColor.Yellow;
            Console.Error.WriteLine(
                $"  {notMapped} source user(s) have no mapping ({result.UnmappedUsers.Count} unmapped, {result.AmbiguousUsers.Count} ambiguous).");
            Console.ResetColor();
            Console.Error.WriteLine(
                "  The mapping file sets useCurrentUserAsDefault=\"true\", so data import --user-mapping assigns their");
            Console.Error.WriteLine(
                "  references in imported records (owner and other user lookups) to the user who runs the import.");
            Console.Error.WriteLine();
        }

        // Show sample mappings
        if (result.Mappings.Count > 0)
        {
            Console.Error.WriteLine("  Sample Mappings (first 5):");
            foreach (var mapping in result.Mappings.Take(5))
            {
                Console.Error.WriteLine($"    {mapping.Source.FullName}");
                Console.Error.WriteLine($"      Source: {mapping.Source.SystemUserId}");
                Console.Error.WriteLine($"      Target: {mapping.Target.SystemUserId} (matched by {mapping.MatchedBy})");
            }
            Console.Error.WriteLine();
        }

        // Show unmapped users
        if (result.UnmappedUsers.Count > 0)
        {
            Console.Error.WriteLine("  Unmapped Users (first 10):");
            foreach (var user in result.UnmappedUsers.Take(10))
            {
                Console.ForegroundColor = ConsoleColor.Yellow;
                Console.Error.WriteLine($"    {DescribeUser(user)}{(user.IsDisabled ? " [disabled in source]" : "")}");
                Console.ResetColor();
            }
            Console.Error.WriteLine();
        }

        // Show every disabled source user and what became of it (#2035)
        if (result.DisabledSourceUsers.Count > 0)
        {
            Console.Error.WriteLine("  Disabled Source Users (matched against enabled target users like any other source user):");
            foreach (var (user, status, target) in DisabledOutcomes(result))
            {
                var outcome = status switch
                {
                    "mapped" => $"mapped to {DescribeUser(target!)}",
                    "ambiguous" => "not mapped (matches more than one target user)",
                    _ => "not mapped (no enabled target user matches)"
                };
                Console.Error.WriteLine($"    {DescribeUser(user)}: {outcome}");
            }
            Console.Error.WriteLine();
        }

        // Show every ambiguous user with its candidates (#2019)
        if (result.AmbiguousUsers.Count > 0)
        {
            Console.Error.WriteLine("  Ambiguous Users (not mapped; each matches more than one enabled target user):");
            foreach (var ambiguous in result.AmbiguousUsers)
            {
                Console.ForegroundColor = ConsoleColor.Red;
                Console.Error.WriteLine(
                    $"    {DescribeUser(ambiguous.Source)} matches {ambiguous.Candidates.Count} target users by {DescribeMatchedBy(ambiguous.MatchedBy)}:");
                Console.ResetColor();
                foreach (var candidate in ambiguous.Candidates)
                {
                    Console.Error.WriteLine($"      - {DescribeCandidate(candidate)}");
                }
            }
            Console.Error.WriteLine();
        }
    }

    private static void OutputJson(UserMappingResult result, bool analyzeOnly, string outputPath, PpdsException? ambiguity)
    {
        var output = new
        {
            sourceUserCount = result.SourceUserCount,
            targetUserCount = result.TargetUserCount,
            matchedCount = result.Mappings.Count,
            matchedByAadId = result.MatchedByAadId,
            matchedByDomain = result.MatchedByDomain,
            unmappedCount = result.UnmappedUsers.Count,
            // #2035: source users with no mapping (unmapped plus ambiguous); data import --user-mapping with the
            // generated file assigns their references to the user who runs the import.
            notMappedCount = result.UnmappedUsers.Count + result.AmbiguousUsers.Count,
            disabledSourceUserCount = result.DisabledSourceUsers.Count,
            disabledSourceUsers = DisabledOutcomes(result).Select(o => new
            {
                id = o.Source.SystemUserId,
                name = o.Source.FullName,
                domain = o.Source.DomainName,
                status = o.Status,
                targetId = o.Target?.SystemUserId,
                targetName = o.Target?.FullName
            }),
            analyzeOnly,
            outputPath = analyzeOnly ? null : outputPath,
            mappings = result.Mappings.Select(m => new
            {
                sourceId = m.Source.SystemUserId,
                sourceName = m.Source.FullName,
                targetId = m.Target.SystemUserId,
                targetName = m.Target.FullName,
                matchedBy = m.MatchedBy
            }),
            unmappedUsers = result.UnmappedUsers.Select(u => new
            {
                id = u.SystemUserId,
                name = u.FullName,
                domain = u.DomainName,
                isDisabled = u.IsDisabled
            }),
            ambiguousCount = result.AmbiguousUsers.Count,
            ambiguousUsers = result.AmbiguousUsers.Select(a => new
            {
                id = a.Source.SystemUserId,
                name = a.Source.FullName,
                domain = a.Source.DomainName,
                matchedBy = a.MatchedBy,
                candidates = a.Candidates.Select(c => new
                {
                    id = c.SystemUserId,
                    name = c.FullName,
                    domain = c.DomainName,
                    businessUnitId = c.BusinessUnitId,
                    businessUnit = c.BusinessUnitName
                })
            }),
            error = ambiguity == null
                ? null
                : new { code = ambiguity.ErrorCode, message = ambiguity.UserMessage }
        };

        var jsonOutput = System.Text.Json.JsonSerializer.Serialize(output, new System.Text.Json.JsonSerializerOptions
        {
            WriteIndented = true
        });
        Console.WriteLine(jsonOutput);
    }
}
