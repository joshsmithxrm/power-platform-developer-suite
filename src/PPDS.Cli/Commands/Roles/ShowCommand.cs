using System.CommandLine;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using PPDS.Cli.Infrastructure;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Infrastructure.InputRules;
using PPDS.Cli.Infrastructure.Output;
using PPDS.Cli.Services.Roles;

namespace PPDS.Cli.Commands.Roles;

/// <summary>
/// Show role details.
/// </summary>
public static class ShowCommand
{
    public static Command Create() => Create(null);

    /// <summary>Creates the command; tests pass <paramref name="providerFactory"/> to supply the services.</summary>
    internal static Command Create(
        Func<string?, string?, GlobalOptionValues, CancellationToken, Task<ServiceProvider>>? providerFactory)
    {
        var roleArgument = RecordIdValues.IdOrName(new Argument<string>("role")
        {
            Description = "Role ID (GUID) or name. A name must match exactly one root role, or one role of --business-unit"
        });

        var command = new Command("show", "Show role details and assigned users")
        {
            roleArgument,
            RolesCommandGroup.BusinessUnitOption,
            RolesCommandGroup.ProfileOption,
            RolesCommandGroup.EnvironmentOption
        };

        GlobalOptions.AddToCommand(command);

        command.SetAction(async (parseResult, cancellationToken) =>
        {
            var role = parseResult.GetValue(roleArgument)!;
            var businessUnit = parseResult.GetValue(RolesCommandGroup.BusinessUnitOption);
            var profile = parseResult.GetValue(RolesCommandGroup.ProfileOption);
            var environment = parseResult.GetValue(RolesCommandGroup.EnvironmentOption);
            var globalOptions = GlobalOptions.GetValues(parseResult);

            return await ExecuteAsync(role, businessUnit, profile, environment, globalOptions, cancellationToken, providerFactory);
        });

        return command;
    }

    private static async Task<int> ExecuteAsync(
        string role,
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

            var roleService = serviceProvider.GetRequiredService<IRoleService>();
            var connectionInfo = serviceProvider.GetRequiredService<ResolvedConnectionInfo>();

            // An id, or a name that matches exactly one role; several matches are refused (#1937)
            var roleInfo = await roleService.ResolveAsync(role, businessUnit, cancellationToken);

            if (roleInfo == null)
            {
                var error = new StructuredError(
                    ErrorCodes.Operation.NotFound,
                    businessUnit is null ? $"Role '{role}' not found." : $"Role '{role}' not found in business unit '{businessUnit}'.",
                    null,
                    role);
                writer.WriteError(error);
                return ExitCodes.NotFoundError;
            }

            // Get users assigned to this role
            var users = await roleService.GetRoleUsersAsync(roleInfo.Id, cancellationToken);

            if (globalOptions.IsJsonMode)
            {
                var output = new RoleDetails
                {
                    Id = roleInfo.Id,
                    Name = roleInfo.Name,
                    Description = roleInfo.Description,
                    BusinessUnitName = roleInfo.BusinessUnitName,
                    IsManaged = roleInfo.IsManaged,
                    IsCustomizable = roleInfo.IsCustomizable,
                    CreatedOn = roleInfo.CreatedOn,
                    ModifiedOn = roleInfo.ModifiedOn,
                    Users = users.Select(u => new UserItem
                    {
                        Id = u.Id,
                        FullName = u.FullName,
                        DomainName = u.DomainName
                    }).ToList()
                };
                writer.WriteSuccess(output);
            }
            else
            {
                ConsoleHeader.WriteConnectedAs(connectionInfo);
                Console.Error.WriteLine();

                Console.WriteLine($"Name:           {roleInfo.Name}");
                Console.WriteLine($"Description:    {roleInfo.Description ?? "-"}");
                Console.WriteLine($"Business Unit:  {roleInfo.BusinessUnitName ?? "-"}");
                Console.WriteLine($"Is Managed:     {roleInfo.IsManaged}");
                Console.WriteLine($"Is Customizable:{roleInfo.IsCustomizable?.ToString() ?? "-"}");
                Console.WriteLine($"Created:        {roleInfo.CreatedOn?.ToString("yyyy-MM-dd HH:mm:ss") ?? "-"}");
                Console.WriteLine($"Modified:       {roleInfo.ModifiedOn?.ToString("yyyy-MM-dd HH:mm:ss") ?? "-"}");
                Console.WriteLine();
                Console.WriteLine($"Assigned Users ({users.Count}):");
                if (users.Count == 0)
                {
                    Console.WriteLine("  (none)");
                }
                else
                {
                    foreach (var user in users)
                    {
                        var disabled = user.IsDisabled ? " [Disabled]" : "";
                        Console.WriteLine($"  - {user.FullName ?? user.DomainName}{disabled}");
                    }
                }
            }

            return ExitCodes.Success;
        }
        catch (Exception ex)
        {
            var error = ExceptionMapper.Map(ex, context: $"showing role '{role}'", debug: globalOptions.Debug);
            writer.WriteError(error);
            return ExceptionMapper.ToExitCode(ex);
        }
    }

    #region Output Models

    private sealed class RoleDetails
    {
        [JsonPropertyName("id")]
        public Guid Id { get; set; }

        [JsonPropertyName("name")]
        public string Name { get; set; } = string.Empty;

        [JsonPropertyName("description")]
        public string? Description { get; set; }

        [JsonPropertyName("businessUnitName")]
        public string? BusinessUnitName { get; set; }

        [JsonPropertyName("isManaged")]
        public bool IsManaged { get; set; }

        [JsonPropertyName("isCustomizable")]
        public bool? IsCustomizable { get; set; }

        [JsonPropertyName("createdOn")]
        public DateTime? CreatedOn { get; set; }

        [JsonPropertyName("modifiedOn")]
        public DateTime? ModifiedOn { get; set; }

        [JsonPropertyName("users")]
        public List<UserItem> Users { get; set; } = new();
    }

    private sealed class UserItem
    {
        [JsonPropertyName("id")]
        public Guid Id { get; set; }

        [JsonPropertyName("fullName")]
        public string? FullName { get; set; }

        [JsonPropertyName("domainName")]
        public string? DomainName { get; set; }
    }

    #endregion
}
