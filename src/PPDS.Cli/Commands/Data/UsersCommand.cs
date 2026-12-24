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
    /// <see cref="ExitCodes.PartialSuccess"/> for ambiguous matches or conflicting identities,
    /// otherwise <see cref="ExitCodes.Success"/>. The file contains only accepted matches.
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
        var error = CreateMappingError(result);

        if (outputFormat == OutputFormat.Json)
        {
            // The JSON output names outputPath as written; before #2019 the file was only written for text output.
            if (!analyzeOnly)
            {
                await generator.WriteAsync(result, outputPath, cancellationToken);
            }
            OutputJson(result, analyzeOnly, outputPath, error);
        }
        else
        {
            OutputConsole(result, analyzeOnly, outputPath);

            if (!analyzeOnly)
            {
                Console.Error.WriteLine($"  Writing mapping file: {outputPath}");
                await generator.WriteAsync(result, outputPath, cancellationToken);
                Console.Error.WriteLine();
                if (error == null)
                {
                    Console.ForegroundColor = ConsoleColor.Green;
                    Console.Error.WriteLine($"  Success: Generated {result.Mappings.Count} user mappings");
                }
                else
                {
                    Console.ForegroundColor = ConsoleColor.Yellow;
                    Console.Error.WriteLine(
                        $"  Generated {result.Mappings.Count} user mappings. {result.NotMappedCount} source user(s) have no mapping.");
                }
                Console.ResetColor();
                Console.Error.WriteLine();
                Console.Error.WriteLine(result.IdentityConflicts.Count > 0
                    ? "  Usage after resolving the identity conflicts and reviewing any other missing mappings:"
                    : error == null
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

            if (error != null)
            {
                Console.Error.WriteLine();
                writer.WriteError(ExceptionMapper.Map(error));
            }
        }

        return error == null ? ExitCodes.Success : ExitCodes.PartialSuccess;
    }

    private static PpdsException? CreateMappingError(UserMappingResult result)
    {
        var ambiguity = CreateAmbiguityError(result);
        if (result.IdentityConflicts.Count == 0)
        {
            return ambiguity;
        }

        var message = $"Identity conflicts: {result.IdentityConflicts.Count} ({result.AmbiguousIdentityConflictCount} also ambiguous, counted once in the total without mappings). " +
            "The domain names match but the users have different Entra object IDs. " +
            "For each conflict, add an explicit mapping <mapping sourceId=\"…\" targetId=\"…\" /> for the intended target " +
            "or set useCurrentUser=\"true\" on that source's <identityConflict> entry to acknowledge fallback to the importing user. " +
            "Older importers ignore conflict markers. Use this version or later. Regenerate older mapping files.";
        // Preserve the duplicate code and candidate context when both conditions occur.
        return ambiguity == null
            ? new PpdsException(ErrorCodes.Operation.PartialFailure, message)
            : new PpdsException(ambiguity.ErrorCode, $"{ambiguity.UserMessage} {message}", ambiguity.Context!);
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

        var guidance = result.IdentityConflicts.Count == 0
            ? "If you import with this mapping file as it is, their records are assigned to the user who runs the import. " +
              "Add a mapping for each to the mapping file by hand, or leave only one matching target user enabled and run the command again."
            : result.AmbiguousIdentityConflictCount == result.AmbiguousUsers.Count
                ? "Each of these sources also has an identity conflict. Resolve it before importing."
                : "After identity conflicts are resolved, ambiguous users without a conflict default to the importing user unless explicitly mapped.";
        var message =
            $"{result.AmbiguousUsers.Count} source user(s) match more than one enabled target user and were left unmapped: " +
            $"{named}{more}. {guidance}";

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

    private static string DescribeDomain(UserInfo user)
        => string.IsNullOrWhiteSpace(user.DomainName) ? "no domain" : user.DomainName;

    private static string DescribeUser(UserInfo user)
        => $"{user.FullName} ({DescribeDomain(user)})";

    private static string DescribeCandidate(UserInfo user)
        => $"{user.FullName} ({DescribeDomain(user)}, business unit: {user.BusinessUnitName ?? "unknown"})";

    private static string DescribeMatchedBy(string matchedBy)
        => matchedBy == "AadObjectId" ? "Entra object id" : "domain name";

    /// <summary>
    /// Reports the outcome of each disabled source user. Only a mapped user has a target.
    /// </summary>
    private static List<(UserInfo Source, string Status, UserInfo? Target)> DisabledOutcomes(UserMappingResult result)
    {
        var outcomes = new Dictionary<Guid, (string Status, UserInfo? Target)>();
        foreach (var match in result.Mappings)
        {
            outcomes[match.Source.SystemUserId] = ("mapped", match.Target);
        }
        foreach (var ambiguity in result.AmbiguousUsers)
        {
            outcomes[ambiguity.Source.SystemUserId] = ("ambiguous", null);
        }
        foreach (var conflict in result.IdentityConflicts)
        {
            // Keep the ambiguous status when both apply. Report the conflict separately.
            outcomes.TryAdd(conflict.Source.SystemUserId, ("identityConflict", null));
        }

        return result.DisabledSourceUsers.Select(user =>
        {
            var (status, target) = outcomes.GetValueOrDefault(user.SystemUserId, ("unmapped", null));
            return (user, status, target);
        }).ToList();
    }

    private static int CountDisabled(IEnumerable<UserInfo> users) => users.Count(u => u.IsDisabled);

    // Conflicts need an explicit decision, even when they also appear among ambiguous matches.
    private static int DefaultToImporterCount(UserMappingResult result)
        => result.NotMappedCount - result.IdentityConflicts.Count;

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

        if (result.IdentityConflicts.Count > 0)
        {
            Console.Error.WriteLine($"    Identity conflicts (not mapped): {result.IdentityConflicts.Count}");
            Console.Error.WriteLine($"      Disabled in source: {CountDisabled(result.IdentityConflicts.Select(c => c.Source))}");
            Console.Error.WriteLine("  These users share a domain name but have different Entra object IDs:");
            foreach (var conflict in result.IdentityConflicts)
            {
                Console.Error.WriteLine($"    Source: {DescribeUser(conflict.Source)}");
                foreach (var candidate in conflict.ConflictingCandidates)
                {
                    Console.Error.WriteLine($"    Conflicting candidate: {DescribeUser(candidate)}");
                }
            }
            Console.Error.WriteLine();
        }

        if (result.NotMappedCount > 0)
        {
            var conflicts = result.IdentityConflicts.Count == 0
                ? ""
                : $", {result.IdentityConflicts.Count} identity conflicts, {result.AmbiguousIdentityConflictCount} also ambiguous";
            Console.ForegroundColor = ConsoleColor.Yellow;
            Console.Error.WriteLine(
                $"  {result.NotMappedCount} source user(s) have no mapping ({result.UnmappedUsers.Count} unmapped, {result.AmbiguousUsers.Count} ambiguous{conflicts}).");
            Console.ResetColor();
            var defaultCount = DefaultToImporterCount(result);
            Console.Error.WriteLine($"  With data import --user-mapping and the generated defaults, {defaultCount} source user(s) default to the importing user.");
            if (defaultCount > 0)
            {
                Console.Error.WriteLine(
                    "  For unmapped users with no identity conflict, the file sets useCurrentUserAsDefault=\"true\". A new record that such a user owns");
                Console.Error.WriteLine(
                    "  then belongs to the user who runs data import or data copy, and a record that already exists keeps its owner.");
                Console.Error.WriteLine(
                    "  In other user columns, data import sends no value, so a record that already exists keeps its own. data copy sends the source user.");
            }
            Console.Error.WriteLine();
        }

        if (result.MatchedByDomain > 0)
        {
            Console.Error.WriteLine("  Domain-only matches (an Entra object ID is missing on one or both sides). Verify these identities before import:");
            foreach (var match in result.Mappings.Where(m => m.MatchedBy == "DomainName"))
            {
                Console.Error.WriteLine($"    {DescribeUser(match.Source)} -> {DescribeUser(match.Target)}");
            }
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
                    "identityConflict" => "not mapped (different Entra object IDs)",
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

    private static void OutputJson(UserMappingResult result, bool analyzeOnly, string outputPath, PpdsException? error)
    {
        var ambiguousIds = result.AmbiguousUsers.Select(a => a.Source.SystemUserId).ToHashSet();
        var conflictIds = result.IdentityConflicts.Select(c => c.Source.SystemUserId).ToHashSet();
        static object Candidate(UserInfo user) => new { id = user.SystemUserId, name = user.FullName, domain = user.DomainName };

        var output = new
        {
            sourceUserCount = result.SourceUserCount,
            targetUserCount = result.TargetUserCount,
            matchedCount = result.Mappings.Count,
            matchedByAadId = result.MatchedByAadId,
            matchedByDomain = result.MatchedByDomain,
            unmappedCount = result.UnmappedUsers.Count,
            notMappedCount = result.NotMappedCount,
            defaultToImporterCount = DefaultToImporterCount(result),
            identityConflictCount = result.IdentityConflicts.Count,
            ambiguousIdentityConflictCount = result.AmbiguousIdentityConflictCount,
            identityConflicts = result.IdentityConflicts.Select(c => new
            {
                id = c.Source.SystemUserId,
                name = c.Source.FullName,
                domain = c.Source.DomainName,
                isDisabled = c.Source.IsDisabled,
                isAmbiguous = ambiguousIds.Contains(c.Source.SystemUserId),
                candidate = !ambiguousIds.Contains(c.Source.SystemUserId) && c.ConflictingCandidates.Count == 1
                    ? Candidate(c.ConflictingCandidates[0])
                    : null,
                conflictingCandidates = c.ConflictingCandidates.Select(Candidate)
            }),
            useCurrentUserAsDefault = true,
            identityConflictsRequireAcknowledgementForFallback = result.IdentityConflicts.Count > 0,
            disabledSourceUserCount = result.DisabledSourceUsers.Count,
            disabledSourceUsers = DisabledOutcomes(result).Select(o => new
            {
                id = o.Source.SystemUserId,
                name = o.Source.FullName,
                domain = o.Source.DomainName,
                status = o.Status,
                identityConflict = conflictIds.Contains(o.Source.SystemUserId),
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
                matchedBy = m.MatchedBy,
                domainOnly = m.MatchedBy == "DomainName"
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
                identityConflict = conflictIds.Contains(a.Source.SystemUserId),
                candidates = a.Candidates.Select(c => new
                {
                    id = c.SystemUserId,
                    name = c.FullName,
                    domain = c.DomainName,
                    businessUnitId = c.BusinessUnitId,
                    businessUnit = c.BusinessUnitName
                })
            })
        };

        new JsonOutputWriter().WriteResult(new CommandResult<object>
        {
            Success = error is null,
            Data = output,
            Error = error is null ? null : StructuredError.Create(error.ErrorCode, error.UserMessage)
        });
    }
}
