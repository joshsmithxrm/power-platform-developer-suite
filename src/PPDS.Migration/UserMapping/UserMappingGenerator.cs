using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using Microsoft.Extensions.Logging;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using PPDS.Migration.Constants;
using PPDS.Dataverse.Pooling;
using PPDS.Migration.Models;

namespace PPDS.Migration.UserMapping
{
    /// <summary>
    /// Generates user mapping files for cross-environment migration.
    /// Matches users by Azure AD Object ID or domain name.
    /// </summary>
    internal class UserMappingGenerator : IUserMappingGenerator
    {
        private readonly ILogger<UserMappingGenerator>? _logger;

        /// <summary>
        /// Initializes a new instance of the <see cref="UserMappingGenerator"/> class.
        /// </summary>
        public UserMappingGenerator()
        {
        }

        /// <summary>
        /// Initializes a new instance of the <see cref="UserMappingGenerator"/> class.
        /// </summary>
        /// <param name="logger">The logger.</param>
        public UserMappingGenerator(ILogger<UserMappingGenerator> logger)
        {
            _logger = logger;
        }

        /// <inheritdoc />
        public async Task<UserMappingResult> GenerateAsync(
            IDataverseConnectionPool sourcePool,
            IDataverseConnectionPool targetPool,
            UserMappingOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            options ??= new UserMappingOptions();

            // Disabled source users are read too: records in the source still refer to them (owner, created by,
            // modified by), and leaving them out hid that those records go to the importing user (#2035).
            // Disabled target users are not read: no record is mapped to a user who is disabled in the target.
            _logger?.LogInformation("Querying users from source environment");
            var sourceUsers = await QueryUsersAsync(sourcePool, includeDisabled: true, cancellationToken).ConfigureAwait(false);
            _logger?.LogInformation("Found {Count} users in source", sourceUsers.Count);

            _logger?.LogInformation("Querying users from target environment");
            var targetUsers = await QueryUsersAsync(targetPool, includeDisabled: false, cancellationToken).ConfigureAwait(false);
            _logger?.LogInformation("Found {Count} users in target", targetUsers.Count);

            // Lookups by AAD Object ID and, as fallback, by domain name. Every target user that shares a key is kept,
            // so a source user whose key matches more than one enabled target user is reported as ambiguous and left
            // unmapped instead of being mapped to one of them (#2019).
            var targetByAadId = targetUsers
                .Where(u => u.AadObjectId.HasValue)
                .GroupBy(u => u.AadObjectId!.Value)
                .ToDictionary(g => g.Key, g => (IReadOnlyList<UserInfo>)g.ToList());

            var targetByDomain = targetUsers
                .Where(u => !string.IsNullOrWhiteSpace(u.DomainName))
                .GroupBy(u => DomainKey(u.DomainName!))
                .ToDictionary(g => g.Key, g => (IReadOnlyList<UserInfo>)g.ToList());

            // Match users
            var mappings = new List<UserMappingMatch>();
            var unmapped = new List<UserInfo>();
            var ambiguous = new List<UserMappingAmbiguity>();
            var conflicts = new List<UserMappingIdentityConflict>();

            foreach (var sourceUser in sourceUsers)
            {
                IReadOnlyList<UserInfo>? candidates = null;
                string? matchedBy = null;

                // Try AAD Object ID first (most reliable)
                if (sourceUser.AadObjectId.HasValue &&
                    targetByAadId.TryGetValue(sourceUser.AadObjectId.Value, out candidates))
                {
                    matchedBy = "AadObjectId";
                }
                // Fallback to domain name
                else if (!string.IsNullOrWhiteSpace(sourceUser.DomainName) &&
                         targetByDomain.TryGetValue(DomainKey(sourceUser.DomainName!), out candidates))
                {
                    matchedBy = "DomainName";
                }

                if (candidates == null || matchedBy == null)
                {
                    unmapped.Add(sourceUser);
                    continue;
                }

                if (candidates.Count > 1)
                {
                    _logger?.LogWarning(
                        "Source user {SourceUser} matches {Count} enabled target users by {MatchedBy}; left unmapped",
                        sourceUser.FullName, candidates.Count, matchedBy);

                    candidates = candidates
                        .OrderBy(u => u.FullName, StringComparer.OrdinalIgnoreCase)
                        .ThenBy(u => u.DomainName, StringComparer.OrdinalIgnoreCase)
                        .ThenBy(u => u.SystemUserId)
                        .ToList();
                    ambiguous.Add(new UserMappingAmbiguity
                    {
                        Source = sourceUser,
                        MatchedBy = matchedBy,
                        Candidates = candidates
                    });
                }

                // A domain can be reused. Even one known mismatch among several candidates
                // requires a per-source decision before the importer may use its default.
                if (matchedBy == "DomainName" && sourceUser.AadObjectId.HasValue)
                {
                    var mismatches = candidates.Where(candidate => candidate.AadObjectId.HasValue &&
                        candidate.AadObjectId != sourceUser.AadObjectId).ToList();
                    if (mismatches.Count > 0)
                    {
                        conflicts.Add(new UserMappingIdentityConflict
                        {
                            Source = sourceUser,
                            ConflictingCandidates = mismatches
                        });
                        continue;
                    }
                }

                if (candidates.Count == 1)
                {
                    mappings.Add(new UserMappingMatch
                    {
                        Source = sourceUser,
                        Target = candidates[0],
                        MatchedBy = matchedBy
                    });
                }
            }

            var disabledSource = sourceUsers
                .Where(u => u.IsDisabled)
                .OrderBy(u => u.FullName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(u => u.DomainName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(u => u.SystemUserId)
                .ToList();

            _logger?.LogInformation("Matched {Matched} users, {Unmapped} unmapped, {Ambiguous} ambiguous, {Conflicts} identity conflicts, {Disabled} disabled in source",
                mappings.Count, unmapped.Count, ambiguous.Count, conflicts.Count, disabledSource.Count);

            return new UserMappingResult
            {
                SourceUserCount = sourceUsers.Count,
                TargetUserCount = targetUsers.Count,
                Mappings = mappings,
                UnmappedUsers = unmapped,
                AmbiguousUsers = ambiguous,
                IdentityConflicts = conflicts,
                DisabledSourceUsers = disabledSource,
                MatchedByAadId = mappings.Count(m => m.MatchedBy == "AadObjectId"),
                MatchedByDomain = mappings.Count(m => m.MatchedBy == "DomainName")
            };
        }

        /// <inheritdoc />
        public async Task WriteAsync(
            UserMappingResult result,
            string outputPath,
            CancellationToken cancellationToken = default)
        {
            if (result == null) throw new ArgumentNullException(nameof(result));
            if (string.IsNullOrEmpty(outputPath)) throw new ArgumentNullException(nameof(outputPath));

            _logger?.LogInformation("Writing user mapping to {Path}", outputPath);

            var doc = new XDocument(
                new XElement("mappings",
                    new XAttribute("useCurrentUserAsDefault", "true"),
                    result.IdentityConflicts.Count > 0
                        ? new XAttribute("identityConflictCount", result.IdentityConflicts.Count)
                        : null,
                    result.IdentityConflicts.Count > 0
                        ? new XAttribute("identityConflictSources", string.Join(" ", result.IdentityConflicts
                            .Select(c => c.Source.SystemUserId).OrderBy(id => id)))
                        : null,
                    new XComment($" Generated {DateTime.UtcNow:O} "),
                    new XComment($" Source: {result.SourceUserCount} users ({result.DisabledSourceUsers.Count} disabled), Target: {result.TargetUserCount} enabled users "),
                    new XComment($" Matched: {result.Mappings.Count} (AAD: {result.MatchedByAadId}, Domain: {result.MatchedByDomain}) "),
                    result.AmbiguousUsers.Count > 0
                        ? new XComment($" Ambiguous, not mapped: {result.AmbiguousUsers.Count} (each matches more than one target user) ")
                        : null,
                    result.IdentityConflicts.Count > 0
                        ? new XComment($" Not mapped: {result.NotMappedCount} source users, including {result.IdentityConflicts.Count} identity conflicts ({result.AmbiguousIdentityConflictCount} also ambiguous). Map these conflicts explicitly or acknowledge fallback to the importing user. ")
                        : result.NotMappedCount > 0
                            ? new XComment($" Not mapped: {result.NotMappedCount} source users; with useCurrentUserAsDefault=\"true\" their new records belong to the user who runs the import, and existing records keep their owner ")
                            : null,
                    result.IdentityConflicts.Count > 0
                        ? new XComment(" Keep every identityConflict entry. Add a mapping for its sourceId or set useCurrentUser=\"true\" on the entry. Older importers ignore these entries. Use this version or later. Regenerate older mapping files. ")
                        : null,
                    result.IdentityConflicts.Select(conflict => new XElement("identityConflict",
                        new XAttribute("sourceId", conflict.Source.SystemUserId),
                        new XAttribute("sourceName", conflict.Source.FullName))),
                    result.Mappings.Select(m => new XElement("mapping",
                        new XAttribute("sourceId", m.Source.SystemUserId),
                        new XAttribute("sourceName", m.Source.FullName),
                        new XAttribute("targetId", m.Target.SystemUserId),
                        new XAttribute("targetName", m.Target.FullName)
                    ))
                )
            );

            // Ensure directory exists
            var directory = Path.GetDirectoryName(outputPath);
            if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
            {
                Directory.CreateDirectory(directory);
            }

#if NET8_0_OR_GREATER
            await using var stream = new FileStream(outputPath, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.Asynchronous);
            await doc.SaveAsync(stream, SaveOptions.None, cancellationToken).ConfigureAwait(false);
#else
            doc.Save(outputPath);
            await Task.CompletedTask;
#endif

            _logger?.LogInformation("Wrote {Count} user mappings", result.Mappings.Count);
        }

        // Domain names are compared ignoring case and surrounding white space.
        private static string DomainKey(string domainName) => domainName.Trim().ToLowerInvariant();

        private static async Task<List<UserInfo>> QueryUsersAsync(
            IDataverseConnectionPool pool,
            bool includeDisabled,
            CancellationToken cancellationToken)
        {
            // F2: Thread PageInfo through the query and loop until MoreRecords == false.
            // Without paging, large user directories (>5000) are silently truncated.
            const int pageSize = 5000;
            var users = new List<UserInfo>();
            var pageNumber = 1;
            string? pagingCookie = null;

            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var query = new QueryExpression(SystemUser.EntityLogicalName)
                {
                    ColumnSet = new ColumnSet(
                        SystemUser.Fields.SystemUserId,
                        SystemUser.Fields.FullName,
                        SystemUser.Fields.DomainName,
                        SystemUser.Fields.InternalEMailAddress,
                        SystemUser.Fields.AzureActiveDirectoryObjectId,
                        SystemUser.Fields.IsDisabled,
                        SystemUser.Fields.AccessMode,
                        SystemUser.Fields.BusinessUnitId
                    ),
                    // Dataverse promises no order for a query that names none, so pages could overlap and miss a user.
                    Orders = { new OrderExpression(SystemUser.Fields.SystemUserId, OrderType.Ascending) },
                    PageInfo = new PagingInfo
                    {
                        Count = pageSize,
                        PageNumber = pageNumber,
                        PagingCookie = pagingCookie
                    }
                };

                if (!includeDisabled)
                {
                    query.Criteria.AddCondition(SystemUser.Fields.IsDisabled, ConditionOperator.Equal, false);
                }

                // Acquire-per-page to comply with pool discipline.
                EntityCollection results;
                await using (var client = await pool.GetClientAsync(cancellationToken: cancellationToken).ConfigureAwait(false))
                {
                    results = await client.RetrieveMultipleAsync(query).ConfigureAwait(false);
                }

                foreach (var e in results.Entities)
                {
                    var businessUnit = e.GetAttributeValue<EntityReference>(SystemUser.Fields.BusinessUnitId);
                    // A zero GUID is not an identity. Treat it like an absent value on both sides.
                    var aadId = e.GetAttributeValue<Guid?>(SystemUser.Fields.AzureActiveDirectoryObjectId);
                    users.Add(new UserInfo
                    {
                        SystemUserId = e.Id,
                        FullName = e.GetAttributeValue<string>(SystemUser.Fields.FullName) ?? "(no name)",
                        DomainName = e.GetAttributeValue<string>(SystemUser.Fields.DomainName),
                        Email = e.GetAttributeValue<string>(SystemUser.Fields.InternalEMailAddress),
                        AadObjectId = aadId == Guid.Empty ? null : aadId,
                        IsDisabled = e.GetAttributeValue<bool>(SystemUser.Fields.IsDisabled),
                        AccessMode = e.GetAttributeValue<Microsoft.Xrm.Sdk.OptionSetValue>(SystemUser.Fields.AccessMode)?.Value ?? 0,
                        BusinessUnitId = businessUnit?.Id,
                        BusinessUnitName = !string.IsNullOrEmpty(businessUnit?.Name)
                            ? businessUnit!.Name
                            : e.FormattedValues.TryGetValue(SystemUser.Fields.BusinessUnitId, out var formatted) ? formatted : null
                    });
                }

                if (!results.MoreRecords)
                {
                    break;
                }

                pagingCookie = results.PagingCookie;
                pageNumber++;
            }

            return users;
        }
    }

    /// <summary>
    /// Interface for generating user mappings.
    /// </summary>
    internal interface IUserMappingGenerator
    {
        /// <summary>
        /// Generates user mappings between source and target environments. Every source user is read, disabled ones
        /// included (also returned in <see cref="UserMappingResult.DisabledSourceUsers"/>); only enabled target users
        /// are read, so a source user whose only match in the target is disabled is unmapped. A source user whose key
        /// matches more than one enabled target user is not mapped; it is returned in
        /// <see cref="UserMappingResult.AmbiguousUsers"/>. A domain match with any conflicting non-empty
        /// Entra ID is also reported in <see cref="UserMappingResult.IdentityConflicts"/>.
        /// </summary>
        Task<UserMappingResult> GenerateAsync(
            IDataverseConnectionPool sourcePool,
            IDataverseConnectionPool targetPool,
            UserMappingOptions? options = null,
            CancellationToken cancellationToken = default);

        /// <summary>
        /// Writes user mappings to an XML file.
        /// </summary>
        Task WriteAsync(
            UserMappingResult result,
            string outputPath,
            CancellationToken cancellationToken = default);
    }

    /// <summary>
    /// Options for user mapping generation.
    /// </summary>
    internal class UserMappingOptions
    {
        /// <summary>
        /// Not used by <see cref="UserMappingGenerator"/>: disabled source users are always read and reported, and
        /// disabled target users are never read.
        /// </summary>
        public bool IncludeDisabledUsers { get; set; }
    }

    /// <summary>
    /// Result of user mapping generation.
    /// </summary>
    internal class UserMappingResult
    {
        /// <summary>
        /// Gets or sets the number of users in the source environment, disabled users included.
        /// </summary>
        public int SourceUserCount { get; set; }

        /// <summary>
        /// Gets or sets the number of enabled users in the target environment (disabled target users are not read).
        /// </summary>
        public int TargetUserCount { get; set; }

        /// <summary>
        /// Gets or sets the matched user mappings.
        /// </summary>
        public IReadOnlyList<UserMappingMatch> Mappings { get; set; } = Array.Empty<UserMappingMatch>();

        /// <summary>
        /// Gets or sets the source users that match no target user. Users in <see cref="AmbiguousUsers"/> are not
        /// included.
        /// </summary>
        public IReadOnlyList<UserInfo> UnmappedUsers { get; set; } = Array.Empty<UserInfo>();

        /// <summary>
        /// Gets or sets the source users whose Azure AD Object ID, or else domain name, matches more than one enabled
        /// target user. They are left unmapped (not in <see cref="Mappings"/>) and are not in
        /// <see cref="UnmappedUsers"/>.
        /// </summary>
        public IReadOnlyList<UserMappingAmbiguity> AmbiguousUsers { get; set; } = Array.Empty<UserMappingAmbiguity>();

        /// <summary>
        /// Gets or sets the sources with at least one domain match whose known Entra object ID differs.
        /// A source appears once here and may also appear in <see cref="AmbiguousUsers"/>.
        /// </summary>
        public IReadOnlyList<UserMappingIdentityConflict> IdentityConflicts { get; set; } = Array.Empty<UserMappingIdentityConflict>();

        /// <summary>
        /// Gets the number of source users without a generated mapping, counting each user once.
        /// </summary>
        public int NotMappedCount => UnmappedUsers.Count + AmbiguousUsers.Count + IdentityConflicts.Count - AmbiguousIdentityConflictCount;

        /// <summary>Gets the number of sources counted as both ambiguous and conflicting.</summary>
        public int AmbiguousIdentityConflictCount => IdentityConflicts.Count == 0 || AmbiguousUsers.Count == 0
            ? 0
            : IdentityConflicts.Select(c => c.Source.SystemUserId)
                .Intersect(AmbiguousUsers.Select(a => a.Source.SystemUserId)).Count();

        /// <summary>
        /// Gets or sets the source users that are disabled in the source environment, ordered by full name, then domain
        /// name, then system user ID. They are counted in <see cref="SourceUserCount"/> and matched like any other source
        /// user, so each is also in <see cref="Mappings"/>, <see cref="UnmappedUsers"/>, <see cref="AmbiguousUsers"/> or <see cref="IdentityConflicts"/>.
        /// </summary>
        public IReadOnlyList<UserInfo> DisabledSourceUsers { get; set; } = Array.Empty<UserInfo>();

        /// <summary>
        /// Gets or sets the count of users matched by AAD Object ID.
        /// </summary>
        public int MatchedByAadId { get; set; }

        /// <summary>
        /// Gets or sets the count of users matched by domain name.
        /// </summary>
        public int MatchedByDomain { get; set; }
    }

    /// <summary>
    /// A source user whose domain name matches one or more enabled targets with different Entra object IDs.
    /// </summary>
    internal class UserMappingIdentityConflict
    {
        /// <summary>Gets or sets the source user whose mapping was withheld.</summary>
        public UserInfo Source { get; set; } = null!;

        /// <summary>Gets or sets only the candidates with a known, conflicting Entra object ID.</summary>
        public IReadOnlyList<UserInfo> ConflictingCandidates { get; set; } = Array.Empty<UserInfo>();
    }

    /// <summary>
    /// A matched user mapping.
    /// </summary>
    internal class UserMappingMatch
    {
        /// <summary>
        /// Gets or sets the source user.
        /// </summary>
        public UserInfo Source { get; set; } = null!;

        /// <summary>
        /// Gets or sets the target user.
        /// </summary>
        public UserInfo Target { get; set; } = null!;

        /// <summary>
        /// Gets or sets how the match was determined.
        /// </summary>
        public string MatchedBy { get; set; } = "";
    }

    /// <summary>
    /// A source user that matches more than one enabled target user and is therefore left unmapped.
    /// </summary>
    internal class UserMappingAmbiguity
    {
        /// <summary>
        /// Gets or sets the source user.
        /// </summary>
        public UserInfo Source { get; set; } = null!;

        /// <summary>
        /// Gets or sets the key that matched more than one target user: <c>AadObjectId</c> or <c>DomainName</c>.
        /// </summary>
        public string MatchedBy { get; set; } = "";

        /// <summary>
        /// Gets or sets the target users that match, ordered by full name, then domain name, then system user ID.
        /// </summary>
        public IReadOnlyList<UserInfo> Candidates { get; set; } = Array.Empty<UserInfo>();
    }

    /// <summary>
    /// Information about a system user.
    /// </summary>
    internal class UserInfo
    {
        /// <summary>
        /// Gets or sets the system user ID.
        /// </summary>
        public Guid SystemUserId { get; set; }

        /// <summary>
        /// Gets or sets the full name.
        /// </summary>
        public string FullName { get; set; } = "";

        /// <summary>
        /// Gets or sets the domain name (UPN).
        /// </summary>
        public string? DomainName { get; set; }

        /// <summary>
        /// Gets or sets the email address.
        /// </summary>
        public string? Email { get; set; }

        /// <summary>
        /// Gets or sets the Azure AD Object ID.
        /// </summary>
        public Guid? AadObjectId { get; set; }

        /// <summary>
        /// Gets or sets whether the user is disabled.
        /// </summary>
        public bool IsDisabled { get; set; }

        /// <summary>
        /// Gets or sets the access mode.
        /// </summary>
        public int AccessMode { get; set; }

        /// <summary>
        /// Gets or sets the ID of the user's business unit.
        /// </summary>
        public Guid? BusinessUnitId { get; set; }

        /// <summary>
        /// Gets or sets the name of the user's business unit.
        /// </summary>
        public string? BusinessUnitName { get; set; }
    }
}
