using System.CommandLine;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Extensions.DependencyInjection;
using PPDS.Auth;
using PPDS.Auth.Cloud;
using PPDS.Auth.Credentials;
using PPDS.Auth.Discovery;
using PPDS.Auth.Profiles;
using PPDS.Cli.Commands;
using PPDS.Cli.Infrastructure;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Infrastructure.Output;
using PPDS.Cli.Services.Environment;
using PPDS.Cli.Services.Profile;
using PPDS.Dataverse.Pooling;

namespace PPDS.Cli.Commands.Env;

/// <summary>
/// Environment management commands.
/// </summary>
public static class EnvCommandGroup
{
    /// <summary>
    /// Creates the 'env' command group with all subcommands.
    /// </summary>
    public static Command Create()
    {
        var command = new Command("env", "Manage environment selection");

        command.Subcommands.Add(CreateListCommand());
        command.Subcommands.Add(CreateSelectCommand());
        command.Subcommands.Add(CreateWhoCommand());
        command.Subcommands.Add(CreateConfigCommand());
        command.Subcommands.Add(CreateTypeCommand());

        return command;
    }

    /// <summary>
    /// Creates the 'org' command group as an alias for 'env'.
    /// </summary>
    public static Command CreateOrgAlias()
    {
        var command = new Command("org", "Manage environment selection (alias for 'env')");

        command.Subcommands.Add(CreateListCommand());
        command.Subcommands.Add(CreateSelectCommand());
        command.Subcommands.Add(CreateWhoCommand());
        command.Subcommands.Add(CreateConfigCommand());
        command.Subcommands.Add(CreateTypeCommand());

        return command;
    }

    #region List Command

    private static Command CreateListCommand()
    {
        var outputFormatOption = GlobalOptions.CreateOutputFormatOption();

        var filterOption = new Option<string?>("--filter", "-fl")
        {
            Description = "Filter environments by name, URL, or ID (case-insensitive)"
        };

        var command = new Command("list", "List available environments")
        {
            outputFormatOption,
            filterOption
        };

        command.SetAction(async (parseResult, cancellationToken) =>
        {
            var outputFormat = parseResult.GetValue(outputFormatOption);
            var filter = parseResult.GetValue(filterOption);
            return await ExecuteListAsync(outputFormat, filter, cancellationToken);
        });

        return command;
    }

    private static async Task<int> ExecuteListAsync(
        OutputFormat outputFormat,
        string? filter,
        CancellationToken cancellationToken)
    {
        try
        {
            await using var localProvider = ProfileServiceFactory.CreateLocalProvider();
            var store = localProvider.GetRequiredService<ProfileStore>();
            var collection = await store.LoadAsync(cancellationToken);

            var profile = collection.ActiveProfile;
            if (profile == null)
            {
                ServiceFactory.CreateOutputWriter(outputFormat).WriteError(StructuredError.Create(ErrorCodes.Profile.NoActiveProfile, "No active profile. Use 'ppds auth create' first."));
                return ErrorExitCodes.Of(ErrorCodes.Profile.NoActiveProfile);
            }

            ConsoleHeader.WriteConnectedAs(profile);
            Console.Error.WriteLine("Discovering environments...");
            Console.Error.WriteLine();

            using var gds = GlobalDiscoveryService.FromProfile(profile);
            var environments = await gds.DiscoverEnvironmentsAsync(cancellationToken);

            // Apply filter if provided
            IReadOnlyList<DiscoveredEnvironment> filtered = environments;
            if (!string.IsNullOrWhiteSpace(filter))
            {
                filtered = environments.Where(e =>
                    e.FriendlyName.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                    e.UniqueName.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                    e.ApiUrl.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                    (e.EnvironmentId?.Contains(filter, StringComparison.OrdinalIgnoreCase) ?? false)
                ).ToList();
            }

            if (outputFormat == OutputFormat.Json)
            {
                WriteEnvironmentsAsJson(filtered, profile, filter);
            }
            else
            {
                WriteEnvironmentsAsText(filtered, profile, filter);
            }

            return ExitCodes.Success;
        }
        catch (Exception ex)
        {
            ServiceFactory.CreateOutputWriter(outputFormat).WriteError(ExceptionMapper.Map(ex));
            return ExceptionMapper.ToExitCode(ex);
        }
    }

    private static void WriteEnvironmentsAsText(
        IReadOnlyList<DiscoveredEnvironment> environments,
        AuthProfile profile,
        string? filter)
    {
        if (environments.Count == 0)
        {
            if (!string.IsNullOrWhiteSpace(filter))
            {
                Console.WriteLine($"No environments matching '{filter}'.");
            }
            else
            {
                Console.WriteLine("No environments found.");
                Console.Error.WriteLine();
                Console.Error.WriteLine("This may indicate the user has no access to any environments.");
            }
            return;
        }

        Console.WriteLine("[Environments]");
        Console.WriteLine();

        var selectedUrl = profile.Environment?.Url?.TrimEnd('/').ToLowerInvariant();

        foreach (var env in environments)
        {
            var isActive = selectedUrl != null &&
                env.ApiUrl.TrimEnd('/').ToLowerInvariant() == selectedUrl;
            var activeMarker = isActive ? " *" : "";

            Console.ForegroundColor = isActive ? ConsoleColor.Green : ConsoleColor.Gray;
            Console.Write($"  {env.FriendlyName}");
            Console.ResetColor();
            Console.WriteLine(activeMarker);

            Console.WriteLine($"      Type: {env.EnvironmentType}");
            Console.WriteLine($"      URL: {env.ApiUrl}");
            Console.WriteLine($"      Unique Name: {env.UniqueName}");
            if (!string.IsNullOrEmpty(env.Region))
            {
                Console.WriteLine($"      Region: {env.Region}");
            }
            Console.WriteLine();
        }

        var filterNote = !string.IsNullOrWhiteSpace(filter) ? $" matching '{filter}'" : "";
        Console.WriteLine($"Total: {environments.Count} environment(s){filterNote}");
        if (selectedUrl != null)
        {
            Console.WriteLine("* = active environment");
        }
    }

    private static void WriteEnvironmentsAsJson(
        IReadOnlyList<DiscoveredEnvironment> environments,
        AuthProfile profile,
        string? filter)
    {
        var selectedUrl = profile.Environment?.Url?.TrimEnd('/').ToLowerInvariant();

        var output = new
        {
            filter,
            environments = environments.Select(e => new
            {
                id = e.Id,
                environmentId = e.EnvironmentId,
                friendlyName = e.FriendlyName,
                uniqueName = e.UniqueName,
                apiUrl = e.ApiUrl,
                url = e.Url,
                type = e.EnvironmentType,
                state = e.IsEnabled ? "Enabled" : "Disabled",
                region = e.Region,
                version = e.Version,
                isActive = selectedUrl != null &&
                    e.ApiUrl.TrimEnd('/').ToLowerInvariant() == selectedUrl
            })
        };

        new JsonOutputWriter().WriteSuccess(output);
    }

    #endregion

    #region Select Command

    private static Command CreateSelectCommand()
    {
        var envOption = new Option<string>("--environment", "-e", "-env")
        {
            Description = "Default environment, named exactly: URL, unique name, display name or ID",
            Required = true
        };

        var command = new Command("select", "Select the active environment for the current profile")
        {
            envOption
        };

        command.SetAction(async (parseResult, cancellationToken) =>
        {
            var environment = parseResult.GetValue(envOption)!;
            return await ExecuteSelectAsync(environment, cancellationToken);
        });

        return command;
    }

    private static async Task<int> ExecuteSelectAsync(string environmentIdentifier, CancellationToken cancellationToken)
    {
        try
        {
            await using var localProvider = ProfileServiceFactory.CreateLocalProvider();
            var store = localProvider.GetRequiredService<ProfileStore>();
            var collection = await store.LoadAsync(cancellationToken);

            var profile = collection.ActiveProfile;
            if (profile == null)
            {
                Console.Error.WriteLine("Error: No active profile. Use 'ppds auth create' first.");
                return ErrorExitCodes.Of(ErrorCodes.Profile.NoActiveProfile);
            }

            ConsoleHeader.WriteConnectedAs(profile);
            Console.Error.WriteLine($"Resolving environment '{environmentIdentifier}'...");

            // Use multi-layer resolution: direct connection first for URLs, Global Discovery for names
            var credentialStore = localProvider.GetRequiredService<ISecureCredentialStore>();
            using var resolver = new EnvironmentResolutionService(profile, credentialStore: credentialStore);
            var result = await resolver.ResolveAsync(environmentIdentifier, cancellationToken);

            if (!result.Success)
            {
                Console.Error.WriteLine($"Error: {result.ErrorMessage}");
                return ExceptionMapper.ToExitCode(ProfileService.ResolutionFailure(result));
            }

            var resolved = result.Environment!;

            // Validate connection before saving - ensures user has actual access to the environment
            Console.Error.WriteLine("Validating connection...");

            await using var serviceProvider = await ProfileServiceFactory.CreateFromProfileAsync(
                profile.Name, resolved.Url,
                deviceCodeCallback: ProfileServiceFactory.DefaultDeviceCodeCallback,
                cancellationToken: cancellationToken);

            var pool = serviceProvider.GetRequiredService<IDataverseConnectionPool>();
            await using var client = await pool.GetClientAsync(cancellationToken: cancellationToken);
            await client.ExecuteAsync(new WhoAmIRequest(), cancellationToken);

            // Connection validated - now safe to save
            profile.Environment = resolved;
            await store.SaveAsync(collection, cancellationToken);

            var methodNote = result.Method == ResolutionMethod.DirectConnection
                ? " (via direct connection)"
                : " (via Global Discovery)";

            Console.ForegroundColor = ConsoleColor.Green;
            Console.Error.WriteLine($"Connected to {resolved.DisplayName}{methodNote}");
            Console.ResetColor();

            return ExitCodes.Success;
        }
        catch (ProfileBindingException ex)
        {
            return ex.WriteTo(ServiceFactory.CreateOutputWriter(OutputFormat.Text));
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Error: {ex.Message}");
            return ExceptionMapper.ToExitCode(ex);
        }
    }

    #endregion

    #region Who Command

    private static Command CreateWhoCommand()
    {
        var outputFormatOption = GlobalOptions.CreateOutputFormatOption();

        var envOption = new Option<string?>("--environment", "-e", "-env")
        {
            Description = "Environment to query, named exactly: URL, unique name, display name or ID. Uses profile default if not specified."
        };

        var profileOption = new Option<string?>("--profile", "-p")
        {
            Description = "Authentication profile name. Uses the active profile if not specified."
        };

        var command = new Command("who", "Verify connection and show current user info from Dataverse")
        {
            outputFormatOption,
            profileOption,
            envOption
        };

        command.SetAction(async (parseResult, cancellationToken) =>
        {
            var outputFormat = parseResult.GetValue(outputFormatOption);
            var environmentOverride = parseResult.GetValue(envOption);
            return await ExecuteWhoAsync(
                outputFormat, parseResult.GetValue(profileOption), environmentOverride, cancellationToken);
        });

        return command;
    }

    private static async Task<int> ExecuteWhoAsync(
        OutputFormat outputFormat,
        string? profileSelector,
        string? environmentOverride,
        CancellationToken cancellationToken)
    {
        try
        {
            await using var localProvider = ProfileServiceFactory.CreateLocalProvider();

            // As for every connecting command: without --profile, the sign-in variables win over the active profile.
            var profile = profileSelector is null ? EnvironmentVariableAuth.TryCreateProfile()?.Profile : null;
            var fromVariables = profile != null;
            if (profile == null)
            {
                var store = localProvider.GetRequiredService<ProfileStore>();
                var collection = await store.LoadAsync(cancellationToken);
                profile = ProfileServiceFactory.SelectProfileOrActive(collection, profileSelector);
            }

            if (profile == null)
            {
                if (outputFormat == OutputFormat.Json)
                {
                    ServiceFactory.CreateOutputWriter(outputFormat).WriteError(StructuredError.Create(ErrorCodes.Profile.NoActiveProfile, "No active profile. Use 'ppds auth create' to create one."));
                }
                else
                {
                    Console.Error.WriteLine("No active profile.");
                    Console.Error.WriteLine();
                    Console.Error.WriteLine("Use 'ppds auth create' to create a profile.");
                }
                return ErrorExitCodes.Of(ErrorCodes.Profile.NoActiveProfile);
            }

            // Resolve environment: use override if provided, otherwise profile default
            string environmentUrl;
            string environmentName;
            string? environmentId = null;

            if (fromVariables)
            {
                // The variables name the environment. The connection below refuses an --environment that differs from it.
                environmentUrl = string.IsNullOrWhiteSpace(environmentOverride) ? profile.Environment!.Url : environmentOverride;
                environmentName = profile.Environment!.Url;
                if (outputFormat != OutputFormat.Json)
                {
                    ConsoleHeader.WriteConnectedAs(profile, environmentName);
                }
            }
            else if (!string.IsNullOrWhiteSpace(environmentOverride))
            {
                // Resolve the override environment using multi-layer resolution
                if (outputFormat != OutputFormat.Json)
                {
                    ConsoleHeader.WriteConnectedAs(profile);
                    Console.Error.WriteLine($"Resolving environment '{environmentOverride}'...");
                }

                var credentialStore = localProvider.GetRequiredService<ISecureCredentialStore>();
                using var resolver = new EnvironmentResolutionService(profile, credentialStore: credentialStore);
                var result = await resolver.ResolveAsync(environmentOverride, cancellationToken);

                if (!result.Success)
                {
                    if (outputFormat == OutputFormat.Json)
                    {
                        ServiceFactory.CreateOutputWriter(outputFormat).WriteError(ExceptionMapper.Map(ProfileService.ResolutionFailure(result)));
                    }
                    else
                    {
                        Console.Error.WriteLine($"Error: {result.ErrorMessage}");
                    }
                    return ExceptionMapper.ToExitCode(ProfileService.ResolutionFailure(result));
                }

                var resolved = result.Environment!;
                environmentUrl = resolved.Url;
                environmentName = resolved.DisplayName;
                environmentId = resolved.EnvironmentId;
            }
            else
            {
                // Use profile's default environment
                var env = profile.Environment;
                if (env == null)
                {
                    if (outputFormat == OutputFormat.Json)
                    {
                        ServiceFactory.CreateOutputWriter(outputFormat).WriteError(StructuredError.Create(ErrorCodes.Validation.RequiredField, "No environment selected. Use --environment, or 'ppds env select' to save one.", target: "--environment"));
                    }
                    else
                    {
                        Console.Error.WriteLine($"Profile: {profile.DisplayIdentifier}");
                        Console.Error.WriteLine();
                        Console.ForegroundColor = ConsoleColor.Yellow;
                        Console.Error.WriteLine("No environment selected.");
                        Console.ResetColor();
                        Console.Error.WriteLine();
                        Console.Error.WriteLine("Use 'ppds env select <environment>' to select one.");
                    }
                    return ErrorExitCodes.Of(ErrorCodes.Validation.RequiredField);
                }

                // The connection below gets the https address, so it can't tell that the saved one said http.
                EnvironmentAddress.AnnounceSaved(env, profile.DisplayIdentifier);
                environmentUrl = env.Url;
                environmentName = env.DisplayName;
                environmentId = env.EnvironmentId;

                if (outputFormat != OutputFormat.Json)
                {
                    ConsoleHeader.WriteConnectedAs(profile, environmentName);
                }
            }

            await using var serviceProvider = await ProfileServiceFactory.CreateFromProfileAsync(
                profileSelector, // Null uses the active profile
                environmentUrl, // Use resolved environment URL
                deviceCodeCallback: ProfileServiceFactory.DefaultDeviceCodeCallback,
                cancellationToken: cancellationToken);

            var pool = serviceProvider.GetRequiredService<IDataverseConnectionPool>();
            await using var client = await pool.GetClientAsync(cancellationToken: cancellationToken);

            // WhoAmI verifies the connection and returns user/org IDs
            var whoAmIResponse = (WhoAmIResponse)await client.ExecuteAsync(
                new WhoAmIRequest(), cancellationToken);

            // Org info is available directly on the client - no extra query needed
            var orgName = client.ConnectedOrgFriendlyName;
            var orgUniqueName = client.ConnectedOrgUniqueName;
            var orgId = client.ConnectedOrgId;

            if (outputFormat == OutputFormat.Json)
            {
                var output = new
                {
                    userId = whoAmIResponse.UserId,
                    userEmail = profile.Username,
                    businessUnitId = whoAmIResponse.BusinessUnitId,
                    organizationId = orgId,
                    organizationName = orgName,
                    organizationUniqueName = orgUniqueName,
                    environmentId,
                    environmentUrl,
                    environmentName
                };

                new JsonOutputWriter().WriteSuccess(output);
            }
            else
            {
                Console.WriteLine();
                Console.WriteLine("Organization Information");
                Console.WriteLine($"  Org ID:         {orgId}");
                Console.WriteLine($"  Unique Name:    {orgUniqueName}");
                Console.WriteLine($"  Friendly Name:  {orgName}");
                Console.WriteLine($"  Org URL:        {environmentUrl}");
                if (!string.IsNullOrEmpty(profile.Username))
                {
                    Console.WriteLine($"  User Email:     {profile.Username}");
                }
                Console.WriteLine($"  User ID:        {whoAmIResponse.UserId}");
                if (!string.IsNullOrEmpty(environmentId))
                {
                    Console.WriteLine($"  Environment ID: {environmentId}");
                }
            }

            return ExitCodes.Success;
        }
        catch (ProfileBindingException ex)
        {
            return ex.WriteTo(ServiceFactory.CreateOutputWriter(outputFormat));
        }
        catch (Exception ex)
        {
            ServiceFactory.CreateOutputWriter(outputFormat).WriteError(ExceptionMapper.Map(ex));
            return ExceptionMapper.ToExitCode(ex);
        }
    }

    #endregion

    #region Config Command

    private static Command CreateConfigCommand()
    {
        var urlArgument = new Argument<string?>("url")
        {
            Description = "Environment URL to configure"
        };
        urlArgument.Arity = ArgumentArity.ZeroOrOne;

        var labelOption = new Option<string?>("--label", "-l")
        {
            Description = "Short display label for status bar and tabs"
        };

        // Text, read by name only (EnvironmentTypeNames) as the daemon reads it: binding to the enum would accept
        // "1" or "Production,Sandbox" and save another type (#1829).
        var typeOption = new Option<string?>("--type", "-t")
        {
            Description = "Environment type (Production, Sandbox, Development, Test, Trial)",
            HelpName = "Production|Sandbox|Development|Test|Trial"
        };
        typeOption.CompletionSources.Add(_ => EnvironmentTypeCompletions());

        var colorOption = new Option<EnvironmentColor?>("--color")
        {
            Description = "Status bar color. Valid values: Red, Green, Yellow, Cyan, Blue, Gray, Brown, BrightRed, BrightGreen, BrightYellow, BrightCyan, BrightBlue, White"
        };

        var showOption = new Option<bool>("--show")
        {
            Description = "Show current configuration for the environment"
        };

        var listOption = new Option<bool>("--list")
        {
            Description = "List all configured environments"
        };

        var removeOption = new Option<bool>("--remove")
        {
            Description = "Remove configuration for the environment"
        };

        var confirmLowerProtectionOption = new Option<string?>(ConfirmLowerProtectionOptionName)
        {
            Description = "Acknowledge, for a non-interactive run, a --type change or a --remove that lowers this environment's write protection " +
                "(for example Production to Development). The value must be the environment URL being configured."
        };

        var command = new Command("config", "Configure environment display settings (label, type, color)")
        {
            urlArgument, labelOption, typeOption, colorOption, showOption, listOption, removeOption,
            confirmLowerProtectionOption
        };

        command.SetAction((parseResult, cancellationToken) => ReportingFailuresAsync(async () =>
        {
            // Refused with Validation.InvalidArguments before anything is read or written.
            var type = EnvironmentTypeNames.ParseOptional(parseResult.GetValue(typeOption));
            var url = parseResult.GetValue(urlArgument);
            var label = parseResult.GetValue(labelOption);
            var color = parseResult.GetValue(colorOption);
            var show = parseResult.GetValue(showOption);
            var list = parseResult.GetValue(listOption);
            var remove = parseResult.GetValue(removeOption);
            var confirmLowerProtection = parseResult.GetValue(confirmLowerProtectionOption);

            await using var localProvider = ProfileServiceFactory.CreateLocalProvider();
            var service = localProvider.GetRequiredService<IEnvironmentConfigService>();

            if (list)
                return await ExecuteConfigListAsync(service, cancellationToken);

            if (string.IsNullOrWhiteSpace(url))
            {
                // No-arg invocation — show the active profile's current environment config.
                var store = localProvider.GetRequiredService<ProfileStore>();
                var collection = await store.LoadAsync(cancellationToken);
                var profile = collection.ActiveProfile;

                if (profile == null)
                {
                    Console.Error.WriteLine("Error: No active profile. Use 'ppds auth create' first.");
                    return ErrorExitCodes.Of(ErrorCodes.Profile.NoActiveProfile);
                }

                var envUrl = profile.Environment?.Url;
                if (string.IsNullOrWhiteSpace(envUrl))
                {
                    Console.Error.WriteLine($"Profile '{profile.DisplayIdentifier}' has no environment selected.");
                    Console.Error.WriteLine("Use 'ppds env select <environment>' to select one, or");
                    Console.Error.WriteLine("use 'ppds env config <url> --label <label> --type <type> --color <color>' to configure.");
                    return ErrorExitCodes.Of(ErrorCodes.Validation.RequiredField);
                }

                return await ExecuteConfigShowAsync(service, envUrl, cancellationToken);
            }

            if (show)
                return await ExecuteConfigShowAsync(service, url, cancellationToken);

            if (remove)
                return await ExecuteConfigRemoveAsync(service, url, confirmLowerProtection,
                    interactive: !IsInputRedirected(), Console.In, Console.Error, cancellationToken);

            if (label == null && type == null && color == null)
                return await ExecuteConfigShowAsync(service, url, cancellationToken);

            return await ExecuteConfigSetAsync(
                service, url, label, type, color, confirmLowerProtection,
                interactive: !IsInputRedirected(), Console.In, Console.Error, cancellationToken);
        }));

        return command;
    }

    /// <summary>
    /// Reports a refusal (<see cref="PpdsException"/>) or an environments file PPDS cannot read as one line on stderr
    /// with its exit code (an invalid type is 3), instead of System.CommandLine's "Unhandled exception" with a stack
    /// frame and exit code 1 (#1829). The same for a profiles file PPDS cannot read, or a refused profile save (#2001,
    /// #1828).
    /// </summary>
    internal static async Task<int> ReportingFailuresAsync(Func<Task<int>> action)
    {
        try
        {
            return await action();
        }
        catch (Exception ex) when (ex is PpdsException or EnvironmentConfigFileException or ProfileStoreException)
        {
            var (error, exitCode) = ExceptionMapper.MapWithExitCode(ex);
            Console.Error.WriteLine($"Error: {error.Message}");
            return exitCode;
        }
    }

    /// <summary>Option that acknowledges a type change lowering write protection (#1829).</summary>
    internal const string ConfirmLowerProtectionOptionName = "--confirm-lower-protection";

    /// <summary>
    /// Whether standard input is redirected. <c>env config</c> prompts for a confirmation only when it is
    /// not: piped or empty input is a non-interactive run, which needs the acknowledgement option.
    /// Replaceable in tests.
    /// </summary>
    internal static Func<bool> IsInputRedirected { get; set; } = () => Console.IsInputRedirected;

    /// <summary>
    /// Saves the configuration. A change that lowers write protection is saved only after the user types
    /// the environment URL (interactive run) or with <c>--confirm-lower-protection &lt;url&gt;</c>; the
    /// service enforces this, the command only asks.
    /// </summary>
    internal static async Task<int> ExecuteConfigSetAsync(
        IEnvironmentConfigService service, string url,
        string? label, EnvironmentType? type, EnvironmentColor? color,
        string? confirmLowerProtection, bool interactive, TextReader input, TextWriter error,
        CancellationToken ct)
    {
        var confirmation = confirmLowerProtection;
        ProtectionChangeAssessment? assessment = null;
        if (type is not null)
        {
            assessment = await service.AssessConfigChangeAsync(url, type, ct);
            if (assessment.LowersProtection && confirmation is null && interactive
                && (confirmation = AskToLower(assessment, url, input, error)) is null)
                return ExitCodes.ConfirmationRequired;
        }

        EnvironmentConfig config;
        try
        {
            config = await service.SaveConfigAsync(url, label, type, color, confirmLowerProtection: confirmation, ct: ct);
        }
        catch (PpdsException ex) when (IsLoweringRefusal(ex))
        {
            return ReportLoweringRefusal(ex, error);
        }

        Console.ForegroundColor = ConsoleColor.Green;
        error.WriteLine("Environment configuration saved.");
        Console.ResetColor();
        if (assessment?.DiscoveredTypeWarning is { } warning)
            error.WriteLine($"Warning: {warning}");

        WriteConfigDetails(config);
        return ExitCodes.Success;
    }

    /// <summary>Asks for the environment's address before a change that lowers its protection; null when cancelled.</summary>
    private static string? AskToLower(ProtectionChangeAssessment assessment, string url, TextReader input, TextWriter error)
    {
        error.WriteLine($"WARNING: {assessment.Describe()}");
        if (!assessment.RemovesEntry)
            error.WriteLine("Writes to this environment would then run without the confirmation they need now.");
        error.Write($"Type the environment URL ({url}) to confirm, or press Enter to cancel: ");
        var answer = input.ReadLine()?.Trim();
        // The service compares the typed URL with the environment and refuses a mismatch.
        if (!string.IsNullOrEmpty(answer))
            return answer;

        // The caller exits as for an unconfirmed lowering: the requested change was not made.
        error.WriteLine("Cancelled. No change was saved.");
        return null;
    }

    /// <summary>
    /// Every refusal of a lowering exits 11 (ConfirmationRequired), like a cancel at the prompt: a missing
    /// acknowledgement, one naming another environment, one that is not an address, and a mistyped address at the
    /// prompt. Only the lowering check raises these codes in <c>env config</c>.
    /// </summary>
    private static bool IsLoweringRefusal(PpdsException ex)
        => ex.ErrorCode is EnvironmentConfirmationErrorCodes.ProtectionLoweringConfirmationRequired
            or EnvironmentConfirmationErrorCodes.ProtectionLoweringRefused
            or EnvironmentConfirmationErrorCodes.TargetMismatch
            or EnvironmentConfirmationErrorCodes.InvalidUrl;

    private static int ReportLoweringRefusal(PpdsException ex, TextWriter error)
    {
        error.WriteLine($"Error: {ex.UserMessage}");
        // Names the option but not a ready-made command with the address filled in: whoever acknowledges
        // the change should have read why it was refused (#1829).
        if (ex.ErrorCode == EnvironmentConfirmationErrorCodes.ProtectionLoweringConfirmationRequired)
            error.WriteLine($"Run the command in an interactive terminal to confirm, or acknowledge the change with {ConfirmLowerProtectionOptionName} followed by the environment URL.");
        return ExitCodes.ConfirmationRequired;
    }

    private static async Task<int> ExecuteConfigShowAsync(
        IEnvironmentConfigService service, string url, CancellationToken ct)
    {
        var config = await service.GetConfigAsync(url, ct);
        if (config == null)
        {
            Console.WriteLine($"No configuration found for: {url}");
            Console.Error.WriteLine("Use 'ppds env config <url> --label <label> --type <type> --color <color>' to configure.");
            return ExitCodes.Success;
        }

        WriteConfigDetails(config);
        return ExitCodes.Success;
    }

    /// <summary>Removes the configuration. Like <see cref="ExecuteConfigSetAsync"/>, it asks when that lowers write protection.</summary>
    internal static async Task<int> ExecuteConfigRemoveAsync(
        IEnvironmentConfigService service, string url, string? confirmLowerProtection,
        bool interactive, TextReader input, TextWriter error, CancellationToken ct)
    {
        var confirmation = confirmLowerProtection;
        var assessment = await service.AssessConfigRemovalAsync(url, ct);
        if (assessment.LowersProtection && confirmation is null && interactive
            && (confirmation = AskToLower(assessment, url, input, error)) is null)
            return ExitCodes.ConfirmationRequired;

        bool removed;
        try
        {
            removed = await service.RemoveConfigAsync(url, confirmation, ct);
        }
        catch (PpdsException ex) when (IsLoweringRefusal(ex))
        {
            return ReportLoweringRefusal(ex, error);
        }

        if (removed)
        {
            Console.ForegroundColor = ConsoleColor.Green;
            error.WriteLine($"Configuration removed for: {url}");
            Console.ResetColor();
        }
        else
        {
            error.WriteLine($"No configuration found for: {url}");
        }
        return ExitCodes.Success;
    }

    private static async Task<int> ExecuteConfigListAsync(
        IEnvironmentConfigService service, CancellationToken ct)
    {
        var configs = await service.GetAllConfigsAsync(ct);
        if (configs.Count == 0)
        {
            Console.Error.WriteLine("No environments configured.");
            Console.Error.WriteLine("Use 'ppds env config <url> --label <label> --type <type> --color <color>' to add one.");
            return ExitCodes.Success;
        }

        Console.WriteLine("[Configured Environments]");
        Console.WriteLine();
        foreach (var config in configs)
        {
            WriteConfigDetails(config);
            Console.WriteLine();
        }
        Console.WriteLine($"Total: {configs.Count} environment(s)");
        return ExitCodes.Success;
    }

    private static void WriteConfigDetails(EnvironmentConfig config)
    {
        Console.WriteLine($"  URL:   {config.Url}");
        if (config.Label != null)
            Console.WriteLine($"  Label: {config.Label}");
        if (config.Type != null)
            Console.WriteLine($"  Type:  {config.Type}");
        if (config.Color != null)
            Console.WriteLine($"  Color: {config.Color}");
    }

    #endregion

    #region Type Command

    private static IEnumerable<System.CommandLine.Completions.CompletionItem> EnvironmentTypeCompletions()
        => Enum.GetNames<EnvironmentType>().Select(name => new System.CommandLine.Completions.CompletionItem(name));

    private static Command CreateTypeCommand()
    {
        // Text, read by name only, like the config command's --type (#1829).
        var nameArgument = new Argument<string?>("name")
        {
            Description = "Type name (Production, Sandbox, Development, Test, Trial)"
        };
        nameArgument.CompletionSources.Add(_ => EnvironmentTypeCompletions());
        nameArgument.Arity = ArgumentArity.ZeroOrOne;

        var colorOption = new Option<EnvironmentColor?>("--color")
        {
            Description = "Default color for this type"
        };

        var removeOption = new Option<bool>("--remove")
        {
            Description = "Remove this custom type definition"
        };

        var listOption = new Option<bool>("--list")
        {
            Description = "List all type definitions (built-in + custom)"
        };

        var command = new Command("type", "Manage custom environment type definitions")
        {
            nameArgument, colorOption, removeOption, listOption
        };

        command.SetAction((parseResult, cancellationToken) => ReportingFailuresAsync(async () =>
        {
            var name = EnvironmentTypeNames.ParseOptional(parseResult.GetValue(nameArgument));
            var color = parseResult.GetValue(colorOption);
            var remove = parseResult.GetValue(removeOption);
            var list = parseResult.GetValue(listOption);

            await using var localProvider = ProfileServiceFactory.CreateLocalProvider();
            var service = localProvider.GetRequiredService<IEnvironmentConfigService>();

            if (list)
            {
                var defaults = await service.GetAllTypeDefaultsAsync(cancellationToken);
                Console.WriteLine("[Environment Types]");
                Console.WriteLine();
                foreach (var (typeName, typeColor) in defaults.OrderBy(d => d.Key))
                {
                    Console.WriteLine($"  {typeName,-15} {typeColor}");
                }
                return ExitCodes.Success;
            }

            if (name == null)
            {
                Console.Error.WriteLine("Error: Type name is required. Use --list to see all types.");
                return ErrorExitCodes.Of(ErrorCodes.Validation.RequiredField);
            }

            if (remove)
            {
                var removed = await service.RemoveTypeDefaultAsync(name.Value, cancellationToken);
                Console.Error.WriteLine(removed
                    ? $"Removed type override '{name}'."
                    : $"'{name}' is not a custom override (may be built-in).");
                return ExitCodes.Success;
            }

            if (color == null)
            {
                Console.Error.WriteLine("Error: --color is required when defining a type.");
                return ErrorExitCodes.Of(ErrorCodes.Validation.RequiredField);
            }

            await service.SaveTypeDefaultAsync(name.Value, color.Value, cancellationToken);
            Console.ForegroundColor = ConsoleColor.Green;
            Console.Error.WriteLine($"Type '{name}' set to {color.Value}.");
            Console.ResetColor();
            return ExitCodes.Success;
        }));

        return command;
    }

    #endregion
}
