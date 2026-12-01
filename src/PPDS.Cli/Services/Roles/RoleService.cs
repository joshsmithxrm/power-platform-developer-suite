using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Infrastructure.Safety;
using PPDS.Cli.Services.Users;
using PPDS.Dataverse.Generated;
using PPDS.Dataverse.Models;
using PPDS.Dataverse.Pooling;

namespace PPDS.Cli.Services.Roles;

/// <summary>
/// Service for role operations.
/// </summary>
public class RoleService : IRoleService
{
    private readonly IDataverseConnectionPool _pool;
    private readonly IShakedownGuard _guard;
    private readonly ILogger<RoleService> _logger;

    // The businessunit table has no early-bound class in PPDS.Dataverse.Generated.
    private const string BusinessUnitEntity = "businessunit";
    private const string BusinessUnitIdField = "businessunitid";
    private const string BusinessUnitNameField = "name";
    private const string BusinessUnitParentField = "parentbusinessunitid";

    // Page size for name lookups, which read every page before deciding whether a name matches one record.
    private const int LookupPageSize = 250;

    private static readonly Dictionary<int, string> AccessModeNames = new()
    {
        { 0, "Read-Write" },
        { 1, "Administrative" },
        { 2, "Read" },
        { 3, "Support User" },
        { 4, "Non-interactive" },
        { 5, "Delegated Admin" }
    };

    /// <summary>
    /// Initializes a new instance of the <see cref="RoleService"/> class.
    /// </summary>
    /// <param name="pool">The connection pool.</param>
    /// <param name="guard">The shakedown guard.</param>
    /// <param name="logger">The logger.</param>
    public RoleService(
        IDataverseConnectionPool pool,
        IShakedownGuard guard,
        ILogger<RoleService> logger)
    {
        _pool = pool ?? throw new ArgumentNullException(nameof(pool));
        _guard = guard ?? throw new ArgumentNullException(nameof(guard));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <inheritdoc />
    public async Task<ListResult<RoleInfo>> ListAsync(
        string? filter = null,
        CancellationToken cancellationToken = default)
    {
        await using var client = await _pool.GetClientAsync(cancellationToken: cancellationToken);

        var query = new QueryExpression(Role.EntityLogicalName)
        {
            ColumnSet = new ColumnSet(
                Role.Fields.RoleId,
                Role.Fields.Name,
                Role.Fields.Description,
                Role.Fields.BusinessUnitId,
                Role.Fields.IsManaged,
                Role.Fields.IsCustomizable,
                Role.Fields.CreatedOn,
                Role.Fields.ModifiedOn),
            Orders = { new OrderExpression(Role.Fields.Name, OrderType.Ascending) }
        };

        // Only get root roles (not inherited business unit copies)
        query.Criteria.AddCondition(Role.Fields.ParentRoleId, ConditionOperator.Null);

        // Apply filter
        if (!string.IsNullOrEmpty(filter))
        {
            query.Criteria.AddCondition(Role.Fields.Name, ConditionOperator.Like, $"%{filter}%");
        }

        _logger.LogDebug("Querying roles with filter: {Filter}", filter);
        var result = await client.RetrieveMultipleAsync(query, cancellationToken);

        var items = result.Entities.Select(MapToRoleInfo).ToList();

        return new ListResult<RoleInfo>
        {
            Items = items,
            TotalCount = items.Count,
            FiltersApplied = ["root roles only"]
        };
    }

    /// <inheritdoc />
    public async Task<RoleInfo?> GetByIdAsync(
        Guid roleId,
        CancellationToken cancellationToken = default)
    {
        await using var client = await _pool.GetClientAsync(cancellationToken: cancellationToken);

        try
        {
            var role = await client.RetrieveAsync(
                Role.EntityLogicalName,
                roleId,
                new ColumnSet(true),
                cancellationToken);

            return MapToRoleInfo(role);
        }
        catch (Exception ex) when (ex.Message.Contains("does not exist"))
        {
            return null;
        }
    }

    /// <inheritdoc />
    public Task<RoleInfo?> ResolveAsync(
        string role,
        string? businessUnit = null,
        CancellationToken cancellationToken = default)
    {
        var scope = businessUnit is null ? "among root roles" : $"in business unit '{businessUnit}'";
        return ResolveCoreAsync(role, businessUnit, defaultBusinessUnitId: null, heldByUserId: null, scope, cancellationToken);
    }

    /// <inheritdoc />
    public Task<RoleInfo?> ResolveForAssignAsync(
        string role,
        UserInfo user,
        string? businessUnit = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(user);

        // In the default (hierarchical) model a user is assigned a role of their own business unit; a role of
        // another business unit is chosen explicitly (--business-unit or an id), as the platform's own UI does
        // when record ownership across business units is on. Roles are copied into child business units, so the
        // user's business unit holds its own copy of each role inherited from above it.
        Guid? defaultBusinessUnitId = null;
        string scope;
        if (businessUnit is not null)
        {
            scope = $"in business unit '{businessUnit}'";
        }
        else if (Guid.TryParse(role, out _))
        {
            scope = string.Empty;
        }
        else
        {
            defaultBusinessUnitId = user.BusinessUnitId ?? throw new PpdsException(
                ErrorCodes.Operation.Dependency,
                "The user's business unit could not be read, so a role name cannot be resolved for them. " +
                "Name the role by id, or by name with --business-unit. Nothing was changed.");
            scope = $"in business unit '{user.BusinessUnitName}', the user's business unit";
        }

        return ResolveCoreAsync(role, businessUnit, defaultBusinessUnitId, heldByUserId: null, scope, cancellationToken);
    }

    /// <inheritdoc />
    public Task<RoleInfo?> ResolveForRemoveAsync(
        string role,
        UserInfo user,
        string? businessUnit = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(user);

        var scope = $"among the roles user '{user.FullName ?? user.DomainName}' holds" +
                    (businessUnit is null ? string.Empty : $" in business unit '{businessUnit}'");
        return ResolveCoreAsync(role, businessUnit, defaultBusinessUnitId: null, heldByUserId: user.Id, scope, cancellationToken);
    }

    /// <summary>
    /// Resolves a role id, or a role name that must match exactly one role in the given scope: the business unit
    /// named by <paramref name="businessUnit"/> (a name or an id), else <paramref name="defaultBusinessUnitId"/>,
    /// else root roles only; and, when <paramref name="heldByUserId"/> is set, only roles that user holds.
    /// A name that matches several roles is refused with <see cref="ErrorCodes.Validation.NameMatchesMultipleRecords"/>.
    /// </summary>
    private async Task<RoleInfo?> ResolveCoreAsync(
        string role,
        string? businessUnit,
        Guid? defaultBusinessUnitId,
        Guid? heldByUserId,
        string scope,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(role))
        {
            throw new PpdsValidationException("role", "A role id or name is required.");
        }

        if (businessUnit is not null && string.IsNullOrWhiteSpace(businessUnit))
        {
            throw new PpdsValidationException("business-unit", "--business-unit needs a business unit name or id.");
        }

        if (Guid.TryParse(role, out var roleId))
        {
            if (businessUnit is not null)
            {
                throw new PpdsValidationException("business-unit",
                    "--business-unit narrows a role name; a role id already names one role. Give the id alone. Nothing was changed.");
            }

            return await GetByIdAsync(roleId, cancellationToken);
        }

        var query = new QueryExpression(Role.EntityLogicalName)
        {
            ColumnSet = new ColumnSet(
                Role.Fields.RoleId,
                Role.Fields.Name,
                Role.Fields.Description,
                Role.Fields.BusinessUnitId,
                Role.Fields.ParentRoleId,
                Role.Fields.IsManaged,
                Role.Fields.IsCustomizable,
                Role.Fields.CreatedOn,
                Role.Fields.ModifiedOn)
        };
        query.Criteria.AddCondition(Role.Fields.Name, ConditionOperator.Equal, role);

        if (businessUnit is not null)
        {
            // The business unit is resolved on its own first: a name that is not one business unit is refused
            // before any role or membership filter could make it look like one.
            var businessUnitId = await ResolveBusinessUnitIdAsync(businessUnit, cancellationToken);
            query.Criteria.AddCondition(Role.Fields.BusinessUnitId, ConditionOperator.Equal, businessUnitId);
        }
        else if (defaultBusinessUnitId is { } defaultId)
        {
            query.Criteria.AddCondition(Role.Fields.BusinessUnitId, ConditionOperator.Equal, defaultId);
        }
        else if (heldByUserId is null)
        {
            // Only root roles (not inherited business unit copies), as `roles list` shows them
            query.Criteria.AddCondition(Role.Fields.ParentRoleId, ConditionOperator.Null);
        }

        if (heldByUserId is { } userId)
        {
            var held = query.AddLink(SystemUserRoles.EntityLogicalName, Role.Fields.RoleId, SystemUserRoles.Fields.RoleId);
            held.LinkCriteria.AddCondition(SystemUserRoles.Fields.SystemUserId, ConditionOperator.Equal, userId);
        }

        var matches = await RetrieveAllAsync(query, cancellationToken);

        return matches.Count switch
        {
            0 => null,
            1 => MapToRoleInfo(matches[0]),
            _ => throw AmbiguousRoleName(role, scope, matches)
        };
    }

    /// <summary>
    /// Resolves a <c>--business-unit</c> selector to one business unit id. An id is used as given. A name must match
    /// exactly one business unit: the platform makes a name unique only within its parent business unit
    /// (BusinessUnitAlreadyExists, 0x80048d32), so units under different parents can share it. No match is not found;
    /// several are refused with <see cref="ErrorCodes.Validation.NameMatchesMultipleRecords"/>, listing each with its
    /// parent, before any role is looked up.
    /// </summary>
    private async Task<Guid> ResolveBusinessUnitIdAsync(string businessUnit, CancellationToken cancellationToken)
    {
        if (Guid.TryParse(businessUnit, out var id))
        {
            return id;
        }

        var query = new QueryExpression(BusinessUnitEntity)
        {
            ColumnSet = new ColumnSet(BusinessUnitIdField, BusinessUnitNameField, BusinessUnitParentField)
        };
        query.Criteria.AddCondition(BusinessUnitNameField, ConditionOperator.Equal, businessUnit);

        var units = await RetrieveAllAsync(query, cancellationToken);
        if (units.Count == 0)
        {
            throw new PpdsNotFoundException("Business unit", businessUnit);
        }

        if (units.Count == 1)
        {
            return units[0].Id;
        }

        static string Describe(Entity unit) =>
            $"'{unit.GetAttributeValue<string>(BusinessUnitNameField)}' " +
            (unit.GetAttributeValue<EntityReference>(BusinessUnitParentField) is { } parent
                ? $"under parent business unit '{parent.Name ?? "(unknown)"}'"
                : "(the root business unit)");

        throw new PpdsException(
            ErrorCodes.Validation.NameMatchesMultipleRecords,
            $"The business unit name '{businessUnit}' matches {units.Count} business units, so it does not name one " +
            "business unit. Nothing was changed. Matches: " + string.Join("; ", units.Select(Describe)) + ". " +
            "Name one by its id with --business-unit <id> (the ids are in the error details).",
            new Dictionary<string, object>
            {
                [ExceptionMapper.MatchesContextKey] = string.Join("; ", units.Select(u => $"{u.Id:D} {Describe(u)}"))
            });
    }

    /// <summary>
    /// Reads every page of <paramref name="query"/>. A lookup decides "one match" only from all the rows: one page
    /// with <c>MoreRecords</c> set is not proof that no other record matches.
    /// </summary>
    private async Task<List<Entity>> RetrieveAllAsync(QueryExpression query, CancellationToken cancellationToken)
    {
        var rows = new List<Entity>();
        string? pagingCookie = null;
        var pageNumber = 1;

        await using var client = await _pool.GetClientAsync(cancellationToken: cancellationToken);
        while (true)
        {
            query.PageInfo = new PagingInfo
            {
                PageNumber = pageNumber,
                Count = LookupPageSize,
                PagingCookie = pagingCookie
            };

            var page = await client.RetrieveMultipleAsync(query, cancellationToken);
            rows.AddRange(page.Entities);

            if (!page.MoreRecords)
            {
                return rows;
            }

            pagingCookie = page.PagingCookie;
            pageNumber++;
        }
    }

    /// <summary>
    /// The refusal for a role name that matches several roles. The message lists each match by name and business unit
    /// and says how to name one; the ids are in the <c>matches</c> context entry, never in the message.
    /// </summary>
    private static PpdsException AmbiguousRoleName(string name, string scope, IReadOnlyList<Entity> matches)
    {
        static string Describe(Entity role) =>
            $"'{role.GetAttributeValue<string>(Role.Fields.Name)}' in business unit " +
            $"'{role.GetAttributeValue<EntityReference>(Role.Fields.BusinessUnitId)?.Name ?? "(unknown)"}'" +
            (role.GetAttributeValue<EntityReference>(Role.Fields.ParentRoleId) is null
                ? string.Empty
                : " (inherited from a parent business unit)");

        var message =
            $"The role name '{name}' matches {matches.Count} roles {scope}, so it does not name one role. " +
            "Nothing was changed. Matches: " + string.Join("; ", matches.Select(Describe)) + ". " +
            "Name one exactly: by its role id (the ids are in the error details), or by name with " +
            "--business-unit <business unit> when the matches are in different business units.";

        return new PpdsException(
            ErrorCodes.Validation.NameMatchesMultipleRecords,
            message,
            new Dictionary<string, object>
            {
                [ExceptionMapper.MatchesContextKey] =string.Join("; ", matches.Select(m => $"{m.Id:D} {Describe(m)}"))
            });
    }

    /// <inheritdoc />
    public async Task<List<UserInfo>> GetRoleUsersAsync(
        Guid roleId,
        CancellationToken cancellationToken = default)
    {
        await using var client = await _pool.GetClientAsync(cancellationToken: cancellationToken);

        // Query users via the systemuserroles relationship
        var query = new QueryExpression(SystemUser.EntityLogicalName)
        {
            ColumnSet = new ColumnSet(
                SystemUser.Fields.SystemUserId,
                SystemUser.Fields.FullName,
                SystemUser.Fields.FirstName,
                SystemUser.Fields.LastName,
                SystemUser.Fields.DomainName,
                SystemUser.Fields.InternalEMailAddress,
                SystemUser.Fields.JobTitle,
                SystemUser.Fields.IsDisabled,
                SystemUser.Fields.IsLicensed,
                SystemUser.Fields.AccessMode,
                SystemUser.Fields.AzureActiveDirectoryObjectId,
                SystemUser.Fields.BusinessUnitId,
                SystemUser.Fields.CreatedOn,
                SystemUser.Fields.ModifiedOn)
        };

        var link = query.AddLink(
            SystemUserRoles.EntityLogicalName,
            SystemUser.Fields.SystemUserId,
            SystemUserRoles.Fields.SystemUserId);
        link.LinkCriteria.AddCondition(SystemUserRoles.Fields.RoleId, ConditionOperator.Equal, roleId);

        query.Orders.Add(new OrderExpression(SystemUser.Fields.FullName, OrderType.Ascending));

        var result = await client.RetrieveMultipleAsync(query, cancellationToken);
        return result.Entities.Select(MapToUserInfo).ToList();
    }

    /// <inheritdoc />
    public async Task AssignRoleAsync(
        Guid userId,
        Guid roleId,
        CancellationToken cancellationToken = default)
    {
        _guard.EnsureCanMutate("roles.assignRole");

        await using var client = await _pool.GetClientAsync(cancellationToken: cancellationToken);

        // Use Associate to add the role to the user
        var relationship = new Relationship("systemuserroles_association");
        var roleRefs = new EntityReferenceCollection
        {
            new EntityReference(Role.EntityLogicalName, roleId)
        };

        _logger.LogDebug("Assigning role {RoleId} to user {UserId}", roleId, userId);
        await client.AssociateAsync(
            SystemUser.EntityLogicalName,
            userId,
            relationship,
            roleRefs,
            cancellationToken);
    }

    /// <inheritdoc />
    public async Task RemoveRoleAsync(
        Guid userId,
        Guid roleId,
        CancellationToken cancellationToken = default)
    {
        _guard.EnsureCanMutate("roles.removeRole");

        await using var client = await _pool.GetClientAsync(cancellationToken: cancellationToken);

        // Use Disassociate to remove the role from the user
        var relationship = new Relationship("systemuserroles_association");
        var roleRefs = new EntityReferenceCollection
        {
            new EntityReference(Role.EntityLogicalName, roleId)
        };

        _logger.LogDebug("Removing role {RoleId} from user {UserId}", roleId, userId);
        await client.DisassociateAsync(
            SystemUser.EntityLogicalName,
            userId,
            relationship,
            roleRefs,
            cancellationToken);
    }

    private static RoleInfo MapToRoleInfo(Entity role)
    {
        var businessUnit = role.GetAttributeValue<EntityReference>(Role.Fields.BusinessUnitId);
        var isCustomizable = role.GetAttributeValue<BooleanManagedProperty>(Role.Fields.IsCustomizable);

        return new RoleInfo
        {
            Id = role.Id,
            Name = role.GetAttributeValue<string>(Role.Fields.Name) ?? string.Empty,
            Description = role.GetAttributeValue<string>(Role.Fields.Description),
            BusinessUnitName = businessUnit?.Name,
            IsManaged = role.GetAttributeValue<bool>(Role.Fields.IsManaged),
            IsCustomizable = isCustomizable?.Value,
            CreatedOn = role.GetAttributeValue<DateTime?>(Role.Fields.CreatedOn),
            ModifiedOn = role.GetAttributeValue<DateTime?>(Role.Fields.ModifiedOn)
        };
    }

    private static UserInfo MapToUserInfo(Entity user)
    {
        var accessModeValue = user.GetAttributeValue<OptionSetValue>(SystemUser.Fields.AccessMode)?.Value;
        var businessUnit = user.GetAttributeValue<EntityReference>(SystemUser.Fields.BusinessUnitId);

        return new UserInfo
        {
            Id = user.Id,
            FullName = user.GetAttributeValue<string>(SystemUser.Fields.FullName),
            FirstName = user.GetAttributeValue<string>(SystemUser.Fields.FirstName),
            LastName = user.GetAttributeValue<string>(SystemUser.Fields.LastName),
            DomainName = user.GetAttributeValue<string>(SystemUser.Fields.DomainName),
            InternalEmailAddress = user.GetAttributeValue<string>(SystemUser.Fields.InternalEMailAddress),
            JobTitle = user.GetAttributeValue<string>(SystemUser.Fields.JobTitle),
            IsDisabled = user.GetAttributeValue<bool>(SystemUser.Fields.IsDisabled),
            IsLicensed = user.GetAttributeValue<bool?>(SystemUser.Fields.IsLicensed),
            AccessMode = accessModeValue.HasValue && AccessModeNames.TryGetValue(accessModeValue.Value, out var name)
                ? name
                : accessModeValue?.ToString(),
            AzureActiveDirectoryObjectId = user.GetAttributeValue<Guid?>(SystemUser.Fields.AzureActiveDirectoryObjectId),
            BusinessUnitName = businessUnit?.Name,
            CreatedOn = user.GetAttributeValue<DateTime?>(SystemUser.Fields.CreatedOn),
            ModifiedOn = user.GetAttributeValue<DateTime?>(SystemUser.Fields.ModifiedOn)
        };
    }
}
