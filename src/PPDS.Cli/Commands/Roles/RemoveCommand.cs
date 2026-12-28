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
/// Remove a role from a user.
/// </summary>
public static class RemoveCommand
{
    public static Command Create() => Create(null);

    /// <summary>Creates the command; tests pass <paramref name="providerFactory"/> to supply the services.</summary>
    internal static Command Create(
        Func<string?, string?, GlobalOptionValues, CancellationToken, Task<ServiceProvider>>? providerFactory)
    {
        var roleArgument = RecordIdValues.IdOrName(new Argument<string>("role")
        {
            Description = "Role ID (GUID) or name. A name must match exactly one role the user holds (of --business-unit, when given)"
        });

        var userOption = RecordIdValues.IdOrName(new Option<string>("--user", "-u")
        {
            Description = "User ID (GUID) or domain name",
            Required = true
        });

        var command = new Command("remove", "Remove a role from a user")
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
            await EnvironmentConfirmation.EnsureAsync(serviceProvider, "roles.remove", globalOptions, cancellationToken);

            var roleService = serviceProvider.GetRequiredService<IRoleService>();
            var userService = serviceProvider.GetRequiredService<IUserService>();

            if (!globalOptions.IsJsonMode)
            {
                var connectionInfo = serviceProvider.GetRequiredService<ResolvedConnectionInfo>();
                ConsoleHeader.WriteConnectedAs(connectionInfo);
                Console.Error.WriteLine();
            }

            // Resolve user first: a role name is resolved among the roles the user holds (#1937)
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

            // Resolve role: an id, or a name that matches exactly one role the user holds; several are refused
            var roleInfo = await roleService.ResolveForRemoveAsync(role, userInfo, businessUnit, cancellationToken);

            if (roleInfo == null)
            {
                var message = Guid.TryParse(role, out _)
                    ? $"Role '{role}' not found."
                    : $"User '{userInfo.FullName ?? userInfo.DomainName}' holds no role named '{role}'" +
                      (businessUnit is null ? "." : $" in business unit '{businessUnit}'.");
                var error = new StructuredError(
                    ErrorCodes.Operation.NotFound,
                    message,
                    null,
                    role);
                writer.WriteError(error);
                return ExitCodes.NotFoundError;
            }

            // Remove the role
            if (!globalOptions.IsJsonMode)
            {
                Console.Error.WriteLine($"Removing role '{roleInfo.Name}' of business unit '{roleInfo.BusinessUnitName ?? "(unknown)"}' from user '{userInfo.FullName ?? userInfo.DomainName}'...");
            }

            await roleService.RemoveRoleAsync(userInfo.Id, roleInfo.Id, cancellationToken);

            if (globalOptions.IsJsonMode)
            {
                var output = new RemoveOutput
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
                Console.Error.WriteLine("Role removed successfully.");
            }

            return ExitCodes.Success;
        }
        catch (Exception ex)
        {
            var error = ExceptionMapper.Map(ex, context: $"removing role '{role}' from user '{user}'", debug: globalOptions.Debug);
            writer.WriteError(error);
            return ExceptionMapper.ToExitCode(ex);
        }
    }

    #region Output Models

    private sealed class RemoveOutput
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
