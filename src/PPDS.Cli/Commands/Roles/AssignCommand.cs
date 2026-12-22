using System.CommandLine;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using PPDS.Cli.Infrastructure;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Infrastructure.InputRules;
using PPDS.Cli.Infrastructure.Output;
using PPDS.Cli.Services.Roles;
using PPDS.Cli.Services.Users;

namespace PPDS.Cli.Commands.Roles;

/// <summary>
/// Assign a role to a user.
/// </summary>
public static class AssignCommand
{
    public static Command Create() => Create(null);

    /// <summary>Creates the command; tests pass <paramref name="providerFactory"/> to supply the services.</summary>
    internal static Command Create(
        Func<string?, string?, GlobalOptionValues, CancellationToken, Task<ServiceProvider>>? providerFactory)
    {
        var roleArgument = RecordIdValues.IdOrName(new Argument<string>("role")
        {
            Description = "Role ID (GUID) or name. A name must match exactly one role of --business-unit when given; otherwise one role of the user's business unit with no different role of that name elsewhere, or one role of any business unit where the environment allows roles of other business units"
        });

        var userOption = RecordIdValues.IdOrName(new Option<string>("--user", "-u")
        {
            Description = "User ID (GUID) or domain name",
            Required = true
        });

        var command = new Command("assign", "Assign a role to a user")
        {
            roleArgument,
            userOption,
            RolesCommandGroup.BusinessUnitOption,
            RolesCommandGroup.ProfileOption,
            EnvironmentConfirmation.Option,
            RolesCommandGroup.EnvironmentOption
        };

        GlobalOptions.AddToCommand(command);

        command.SetAction(async (parseResult, cancellationToken) =>
        {
            var role = parseResult.GetValue(roleArgument)!;
            var user = parseResult.GetValue(userOption)!;
            var businessUnit = parseResult.GetValue(RolesCommandGroup.BusinessUnitOption);
            var profile = parseResult.GetValue(RolesCommandGroup.ProfileOption);
            var environment = parseResult.GetValue(RolesCommandGroup.EnvironmentOption);
            var globalOptions = GlobalOptions.GetValues(parseResult);

            return await ExecuteAsync(role, user, businessUnit, profile, environment, globalOptions, cancellationToken, providerFactory);
        });

        return command;
    }

    private static async Task<int> ExecuteAsync(
        string role,
        string user,
        string? businessUnit,
        string? profile,
        string? environment,
        GlobalOptionValues globalOptions,
        CancellationToken cancellationToken,
        Func<string?, string?, GlobalOptionValues, CancellationToken, Task<ServiceProvider>>? providerFactory = null)
    {
        var writer = ServiceFactory.CreateOutputWriter(globalOptions);

        try
        {
            await using var serviceProvider = providerFactory is null
                ? await ProfileServiceFactory.CreateFromProfilesAsync(
                    profile,
                    environment,
                    globalOptions.Verbose,
                    globalOptions.Debug,
                    ProfileServiceFactory.DefaultDeviceCodeCallback,
                    cancellationToken)
                : await providerFactory(profile, environment, globalOptions, cancellationToken);
            await EnvironmentConfirmation.EnsureAsync(serviceProvider, "roles.assign", globalOptions, cancellationToken);

            var roleService = serviceProvider.GetRequiredService<IRoleService>();
            var userService = serviceProvider.GetRequiredService<IUserService>();

            if (!globalOptions.IsJsonMode)
            {
                var connectionInfo = serviceProvider.GetRequiredService<ResolvedConnectionInfo>();
                ConsoleHeader.WriteConnectedAs(connectionInfo);
                Console.Error.WriteLine();
            }

            // Resolve user first: a role name may be resolved in the user's business unit (#1937)
            UserInfo? userInfo;
            if (Guid.TryParse(user, out var userId))
            {
                userInfo = await userService.GetByIdAsync(userId, cancellationToken);
            }
            else
            {
                userInfo = await userService.GetByDomainNameAsync(user, cancellationToken);
            }

            if (userInfo == null)
            {
                var error = new StructuredError(
                    ErrorCodes.Operation.NotFound,
                    $"User '{user}' not found.",
                    null,
                    user);
                writer.WriteError(error);
                return ExitCodes.NotFoundError;
            }

            // Resolve role: an id, or a name that matches exactly one role in scope; several matches are refused
            var resolution = await roleService.ResolveForAssignAsync(role, userInfo, businessUnit, cancellationToken);
            var roleInfo = resolution.Role;

            if (roleInfo == null)
            {
                var scope = resolution.ScopeDescription.Length == 0 ? string.Empty : $" {resolution.ScopeDescription}";
                if (resolution.Scope == RoleNameScope.UsersBusinessUnit)
                {
                    scope += ". This environment assigns a user only roles of the user's own business unit " +
                             "(record ownership across business units is off)";
                }

                var error = new StructuredError(
                    ErrorCodes.Operation.NotFound,
                    $"Role '{role}' not found{scope}.",
                    null,
                    role);
                writer.WriteError(error);
                return ExitCodes.NotFoundError;
            }

            // Assign the role
            if (!globalOptions.IsJsonMode)
            {
                Console.Error.WriteLine($"Assigning role '{roleInfo.Name}' of business unit '{roleInfo.BusinessUnitName ?? "(unknown)"}' to user '{userInfo.FullName ?? userInfo.DomainName}'...");
            }

            await roleService.AssignRoleAsync(userInfo.Id, roleInfo.Id, cancellationToken);

            if (globalOptions.IsJsonMode)
            {
                var output = new AssignOutput
                {
                    UserId = userInfo.Id,
                    UserName = userInfo.FullName ?? userInfo.DomainName,
                    RoleId = roleInfo.Id,
                    RoleName = roleInfo.Name,
                    RoleBusinessUnit = roleInfo.BusinessUnitName,
                    Success = true
                };
                writer.WriteSuccess(output);
            }
            else
            {
                Console.Error.WriteLine("Role assigned successfully.");
            }

            return ExitCodes.Success;
        }
        catch (Exception ex)
        {
            var error = ExceptionMapper.Map(ex, context: $"assigning role '{role}' to user '{user}'", debug: globalOptions.Debug);
            writer.WriteError(error);
            return ExceptionMapper.ToExitCode(ex);
        }
    }

    #region Output Models

    private sealed class AssignOutput
    {
        [JsonPropertyName("userId")]
        public Guid UserId { get; set; }

        [JsonPropertyName("userName")]
        public string? UserName { get; set; }

        [JsonPropertyName("roleId")]
        public Guid RoleId { get; set; }

        [JsonPropertyName("roleName")]
        public string RoleName { get; set; } = string.Empty;

        [JsonPropertyName("roleBusinessUnit")]
        public string? RoleBusinessUnit { get; set; }

        [JsonPropertyName("success")]
        public bool Success { get; set; }
    }

    #endregion
}
