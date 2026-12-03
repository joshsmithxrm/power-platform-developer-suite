using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using PPDS.Cli.Services.Users;
using PPDS.Dataverse.Models;

namespace PPDS.Cli.Services.Roles;

/// <summary>
/// Service for role operations.
/// </summary>
public interface IRoleService
{
    /// <summary>
    /// Lists all security roles.
    /// </summary>
    /// <param name="filter">Optional filter string (matches name).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>List of role info.</returns>
    Task<ListResult<RoleInfo>> ListAsync(
        string? filter = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets a specific role by ID.
    /// </summary>
    /// <param name="roleId">The role ID.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The role info, or null if not found.</returns>
    Task<RoleInfo?> GetByIdAsync(
        Guid roleId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Resolves the role a command names, for reading it. A role id names one role. A name must match exactly one
    /// root role, or exactly one role of <paramref name="businessUnit"/> when it is given.
    /// </summary>
    /// <param name="role">A role id or an exact role name.</param>
    /// <param name="businessUnit">Optional business unit name or id that narrows a role name.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The role info, or null if no role matches.</returns>
    /// <exception cref="PPDS.Cli.Infrastructure.Errors.PpdsException">
    /// <see cref="PPDS.Cli.Infrastructure.Errors.ErrorCodes.Validation.NameMatchesMultipleRecords"/> when the name
    /// matches more than one role.
    /// </exception>
    Task<RoleInfo?> ResolveAsync(
        string role,
        string? businessUnit = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Resolves the role to assign to <paramref name="user"/>. A role id names one role. A name must match exactly
    /// one role of <paramref name="businessUnit"/> when it is given; otherwise, where the platform assigns a user
    /// only roles of the user's own business unit (record ownership across business units off, the default),
    /// exactly one role of the user's business unit, and no different role of that name (one that is not a copy of
    /// the same root role) in another business unit; and where it does not, exactly one role of any business unit.
    /// </summary>
    /// <param name="role">A role id or an exact role name.</param>
    /// <param name="user">The user the role is for.</param>
    /// <param name="businessUnit">Optional business unit name or id that narrows a role name.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The role (null if no role matches) and the scope the name was looked up in.</returns>
    /// <exception cref="PPDS.Cli.Infrastructure.Errors.PpdsException">
    /// <see cref="PPDS.Cli.Infrastructure.Errors.ErrorCodes.Validation.NameMatchesMultipleRecords"/> when the name
    /// matches more than one role; <see cref="PPDS.Cli.Infrastructure.Errors.ErrorCodes.Operation.Dependency"/> when
    /// the environment's setting or the user's business unit cannot be read.
    /// </exception>
    Task<RoleResolution> ResolveForAssignAsync(
        string role,
        UserInfo user,
        string? businessUnit = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Resolves the role to remove from <paramref name="user"/>. A role id names one role. A name must match exactly
    /// one role the user holds, of <paramref name="businessUnit"/> when it is given.
    /// </summary>
    /// <param name="role">A role id or an exact role name.</param>
    /// <param name="user">The user the role is removed from.</param>
    /// <param name="businessUnit">Optional business unit name or id that narrows a role name.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The role info, or null if the user holds no role that matches.</returns>
    /// <exception cref="PPDS.Cli.Infrastructure.Errors.PpdsException">
    /// <see cref="PPDS.Cli.Infrastructure.Errors.ErrorCodes.Validation.NameMatchesMultipleRecords"/> when the name
    /// matches more than one role.
    /// </exception>
    Task<RoleInfo?> ResolveForRemoveAsync(
        string role,
        UserInfo user,
        string? businessUnit = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets users assigned to a role.
    /// </summary>
    /// <param name="roleId">The role ID.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>List of user info.</returns>
    Task<List<UserInfo>> GetRoleUsersAsync(
        Guid roleId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Assigns a role to a user.
    /// </summary>
    /// <param name="userId">The user ID.</param>
    /// <param name="roleId">The role ID.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    Task AssignRoleAsync(
        Guid userId,
        Guid roleId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Removes a role from a user.
    /// </summary>
    /// <param name="userId">The user ID.</param>
    /// <param name="roleId">The role ID.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    Task RemoveRoleAsync(
        Guid userId,
        Guid roleId,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Where <see cref="IRoleService.ResolveForAssignAsync"/> looked a role up.
/// </summary>
public enum RoleNameScope
{
    /// <summary>The role was given by id.</summary>
    Id,

    /// <summary>The name was looked up in the business unit the caller named.</summary>
    NamedBusinessUnit,

    /// <summary>The name was looked up in the user's business unit, as the platform requires by default.</summary>
    UsersBusinessUnit,

    /// <summary>The name was looked up in every business unit: the environment allows a role of any of them.</summary>
    AnyBusinessUnit
}

/// <summary>
/// The result of resolving a role to assign: the role, or null when none matches, and where it was looked up.
/// </summary>
/// <param name="Role">The role, or null when no role matches.</param>
/// <param name="ScopeDescription">Where the name was looked up, as a phrase for messages; empty for an id.</param>
/// <param name="Scope">Where the name was looked up.</param>
public sealed record RoleResolution(RoleInfo? Role, string ScopeDescription, RoleNameScope Scope);

/// <summary>
/// Security role information.
/// </summary>
public sealed record RoleInfo
{
    /// <summary>Gets the role ID.</summary>
    public required Guid Id { get; init; }

    /// <summary>Gets the role name.</summary>
    public required string Name { get; init; }

    /// <summary>Gets the role description.</summary>
    public string? Description { get; init; }

    /// <summary>Gets the business unit name.</summary>
    public string? BusinessUnitName { get; init; }

    /// <summary>Gets whether the role is managed.</summary>
    public bool IsManaged { get; init; }

    /// <summary>Gets whether the role is customizable.</summary>
    public bool? IsCustomizable { get; init; }

    /// <summary>Gets the created date.</summary>
    public DateTime? CreatedOn { get; init; }

    /// <summary>Gets the modified date.</summary>
    public DateTime? ModifiedOn { get; init; }
}
