using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.Linq;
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

    // The organization table holds the environment's settings; it has no early-bound class either.
    private const string OrganizationEntity = "organization";
    private const string OrgDbOrgSettingsField = "orgdborgsettings";
    private const string OwnershipAcrossBusinessUnitsSetting = "EnableOwnershipAcrossBusinessUnits";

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
        catch (Exception ex) when (MissingRecord.IsReportedBy(ex))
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
        return ResolveCoreAsync(role, businessUnit, defaultBusinessUnitId: null, heldByUserId: null, anyBusinessUnit: false, scope, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<RoleResolution> ResolveForAssignAsync(
        string role,
        UserInfo user,
        string? businessUnit = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(user);

        if (businessUnit is not null)
        {
            var scope = $"in business unit '{businessUnit}'";
            return new RoleResolution(
                await ResolveCoreAsync(role, businessUnit, null, null, anyBusinessUnit: false, scope, cancellationToken),
                scope,
                RoleNameScope.NamedBusinessUnit);
        }

        if (string.IsNullOrWhiteSpace(role) || Guid.TryParse(role, out _))
        {
            return new RoleResolution(
                await ResolveCoreAsync(role, null, null, null, anyBusinessUnit: false, string.Empty, cancellationToken),
                string.Empty,
                RoleNameScope.Id);
        }

        // The platform assigns a user only roles of the user's own business unit unless record ownership across
        // business units is on (EnableOwnershipAcrossBusinessUnits). Where it requires that, the name is looked up
        // there: roles are copied into child business units, so the user's business unit holds its own copy of each
        // role inherited from above it. Where it does not, a role of any business unit can be assigned, so the name
        // is looked up in every business unit and refused when it matches more than one role.
        if (await AllowsRolesOfAnyBusinessUnitAsync(cancellationToken))
        {
            const string anyScope = "in any business unit (this environment allows a role of any business unit to be assigned)";
            return new RoleResolution(
                await ResolveCoreAsync(role, null, null, null, anyBusinessUnit: true, anyScope, cancellationToken),
                anyScope,
                RoleNameScope.AnyBusinessUnit);
        }

        var userBusinessUnitId = user.BusinessUnitId ?? throw new PpdsException(
            ErrorCodes.Operation.Dependency,
            "The user's business unit could not be read, so a role name cannot be resolved for them. " +
            "Name the role by id, or by name with --business-unit. Nothing was changed.");
        var userScope = $"in business unit '{user.BusinessUnitName}', the user's business unit";
        return new RoleResolution(
            await ResolveInUsersBusinessUnitAsync(role, userBusinessUnitId, userScope, cancellationToken),
            userScope,
            RoleNameScope.UsersBusinessUnit);
    }

    /// <summary>
    /// Resolves a role name in the user's business unit, without depending on the organization setting having been
    /// read correctly: the name is looked up in every business unit, and the one role of the user's business unit is
    /// used only when every role of that name elsewhere is a copy of the same root role. A different role of the same
    /// name in another business unit (one the user could be given where record ownership across business units is on)
    /// is refused with <see cref="ErrorCodes.Validation.NameMatchesMultipleRecords"/>, listing every match.
    /// </summary>
    private async Task<RoleInfo?> ResolveInUsersBusinessUnitAsync(
        string role,
        Guid userBusinessUnitId,
        string userScope,
        CancellationToken cancellationToken)
    {
        var query = RoleNameQuery(role);
        var matches = await RetrieveAllAsync(query, cancellationToken);

        var inUsersUnit = matches
            .Where(m => m.GetAttributeValue<EntityReference>(Role.Fields.BusinessUnitId)?.Id == userBusinessUnitId)
            .ToList();
        if (inUsersUnit.Count > 1)
        {
            throw AmbiguousRoleName(role, userScope, inUsersUnit);
        }

        if (inUsersUnit.Count == 0)
        {
            return null;
        }

        var root = RootRoleId(inUsersUnit[0]);
        if (matches.Any(m => RootRoleId(m) != root))
        {
            throw AmbiguousRoleName(
                role,
                "in different business units, and they are not all copies of one role",
                matches);
        }

        return MapToRoleInfo(inUsersUnit[0]);
    }

    /// <summary>
    /// The root role a role was copied from (itself for a root role). A role whose root cannot be read counts as its
    /// own root, so it is never taken for a copy of another role.
    /// </summary>
    private static Guid RootRoleId(Entity role) =>
        role.GetAttributeValue<EntityReference>(Role.Fields.ParentRootRoleId)?.Id ?? role.Id;

    private static QueryExpression RoleNameQuery(string role)
    {
        var query = new QueryExpression(Role.EntityLogicalName)
        {
            ColumnSet = new ColumnSet(
                Role.Fields.RoleId,
                Role.Fields.Name,
                Role.Fields.Description,
                Role.Fields.BusinessUnitId,
                Role.Fields.ParentRoleId,
                Role.Fields.ParentRootRoleId,
                Role.Fields.IsManaged,
                Role.Fields.IsCustomizable,
                Role.Fields.CreatedOn,
                Role.Fields.ModifiedOn)
        };
        query.Criteria.AddCondition(Role.Fields.Name, ConditionOperator.Equal, role);
        // Read page by page: without an order Dataverse promises none, and a page could repeat one copy of the role and miss another.
        query.AddOrder(Role.Fields.RoleId, OrderType.Ascending);
        return query;
    }

    /// <summary>
    /// Reads whether the environment lets a user be assigned a role of a business unit other than the user's own
    /// (record ownership across business units, the <c>EnableOwnershipAcrossBusinessUnits</c> entry of the
    /// organization's <c>orgdborgsettings</c>). An absent entry is the platform default, off. A setting that cannot
    /// be read as true or false is refused rather than guessed.
    /// </summary>
    private async Task<bool> AllowsRolesOfAnyBusinessUnitAsync(CancellationToken cancellationToken)
    {
        var query = new QueryExpression(OrganizationEntity)
        {
            ColumnSet = new ColumnSet(OrgDbOrgSettingsField),
            TopCount = 1
        };

        EntityCollection result;
        await using (var client = await _pool.GetClientAsync(cancellationToken: cancellationToken))
        {
            result = await client.RetrieveMultipleAsync(query, cancellationToken);
        }

        static PpdsException Unreadable() => new(
            ErrorCodes.Operation.Dependency,
            "Whether this environment allows a role of another business unit to be assigned could not be read, " +
            "so a role name cannot be resolved for the user. Name the role by id, or by name with --business-unit. " +
            "Nothing was changed.");

        var organization = result.Entities.FirstOrDefault() ?? throw Unreadable();
        var settings = organization.GetAttributeValue<string>(OrgDbOrgSettingsField);
        if (string.IsNullOrWhiteSpace(settings))
        {
            return false;
        }

        XElement root;
        try
        {
            root = XElement.Parse(settings);
        }
        catch (XmlException)
        {
            throw Unreadable();
        }

        var entries = root.Elements(OwnershipAcrossBusinessUnitsSetting).ToList();
        if (entries.Count == 0)
        {
            return false;
        }

        if (entries.Count == 1 && bool.TryParse(entries[0].Value.Trim(), out var enabled))
        {
            return enabled;
        }

        throw Unreadable();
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
        return ResolveCoreAsync(role, businessUnit, defaultBusinessUnitId: null, heldByUserId: user.Id, anyBusinessUnit: false, scope, cancellationToken);
    }

    /// <summary>
    /// Resolves a role id, or a role name that must match exactly one role in the given scope: the business unit
    /// named by <paramref name="businessUnit"/> (a name or an id), else <paramref name="defaultBusinessUnitId"/>,
    /// else every role of every business unit when <paramref name="anyBusinessUnit"/> is set, else root roles only;
    /// and, when <paramref name="heldByUserId"/> is set, only roles that user holds.
    /// A name that matches several roles is refused with <see cref="ErrorCodes.Validation.NameMatchesMultipleRecords"/>.
    /// </summary>
    private async Task<RoleInfo?> ResolveCoreAsync(
        string role,
        string? businessUnit,
        Guid? defaultBusinessUnitId,
        Guid? heldByUserId,
        bool anyBusinessUnit,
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

        var query = RoleNameQuery(role);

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
        else if (heldByUserId is null && !anyBusinessUnit)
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
        query.AddOrder(BusinessUnitIdField, OrderType.Ascending); // an order keeps the pages apart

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
        await using var client = await _pool.GetClientAsync(cancellationToken: cancellationToken);
        return await NameLookupPaging.RetrieveAllAsync(client, query, cancellationToken);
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
                [ExceptionMapper.MatchesContextKey] = string.Join("; ", matches.Select(m => $"{m.Id:D} {Describe(m)}"))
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
