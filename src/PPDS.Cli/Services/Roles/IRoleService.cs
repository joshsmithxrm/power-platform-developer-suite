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
    /// one role of the user's business unit, or of <paramref name="businessUnit"/> when it is given.
    /// </summary>
    /// <param name="role">A role id or an exact role name.</param>
    /// <param name="user">The user the role is for.</param>
    /// <param name="businessUnit">Optional business unit name or id that narrows a role name.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The role info, or null if no role matches.</returns>
    /// <exception cref="PPDS.Cli.Infrastructure.Errors.PpdsException">
    /// <see cref="PPDS.Cli.Infrastructure.Errors.ErrorCodes.Validation.NameMatchesMultipleRecords"/> when the name
    /// matches more than one role.
    /// </exception>
    Task<RoleInfo?> ResolveForAssignAsync(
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
