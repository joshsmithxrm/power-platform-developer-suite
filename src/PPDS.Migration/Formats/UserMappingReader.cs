using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using Microsoft.Extensions.Logging;
using PPDS.Migration.Models;
using PPDS.Internal;

namespace PPDS.Migration.Formats
{
    /// <summary>
    /// Reads user mapping files.
    /// </summary>
    internal class UserMappingReader : IUserMappingReader
    {
        private readonly ILogger<UserMappingReader>? _logger;

        /// <summary>
        /// Initializes a new instance of the <see cref="UserMappingReader"/> class.
        /// </summary>
        public UserMappingReader()
        {
        }

        /// <summary>
        /// Initializes a new instance of the <see cref="UserMappingReader"/> class.
        /// </summary>
        /// <param name="logger">The logger.</param>
        public UserMappingReader(ILogger<UserMappingReader> logger)
        {
            _logger = logger;
        }

        /// <inheritdoc />
        public async Task<UserMappingCollection> ReadAsync(string path, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrEmpty(path))
            {
                throw new ArgumentNullException(nameof(path));
            }

            if (!File.Exists(path))
            {
                throw new FileNotFoundException($"User mapping file not found: {path}", path);
            }

            _logger?.LogInformation("Reading user mappings from {Path}", path);

#if NET8_0_OR_GREATER
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.Asynchronous);
#else
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.Asynchronous);
#endif
            return await ReadAsync(stream, cancellationToken).ConfigureAwait(false);
        }

        /// <inheritdoc />
        public async Task<UserMappingCollection> ReadAsync(Stream stream, CancellationToken cancellationToken = default)
        {
            if (stream == null)
            {
                throw new ArgumentNullException(nameof(stream));
            }

#if NET8_0_OR_GREATER
            var doc = await XDocument.LoadAsync(stream, LoadOptions.None, cancellationToken).ConfigureAwait(false);
#else
            var doc = XDocument.Load(stream, LoadOptions.None);
            await Task.CompletedTask;
#endif

            var collection = ParseMappings(doc);

            _logger?.LogInformation("Loaded {Count} user mappings", collection.Mappings.Count);

            return collection;
        }

        // A misplaced decision must not turn a conflicted source into an ordinary
        // unmapped user. Leave legacy documents without conflict metadata alone.
        private static void ValidateConflictStructure(XElement root)
        {
            static bool IsMetadata(XName name) =>
                name.LocalName.StartsWith("identityConflict", StringComparison.OrdinalIgnoreCase);

            if (!root.DescendantsAndSelf().Any(element =>
                    IsMetadata(element.Name) || element.Attributes().Any(attribute => IsMetadata(attribute.Name))))
                return;

            // A misspelled or misplaced decision can otherwise be silently ignored.
            static bool Allowed(XElement element, XAttribute attribute)
            {
                if (attribute.IsNamespaceDeclaration) return true;
                if (attribute.Name.Namespace != XNamespace.None) return false;
                var name = attribute.Name.LocalName;
                return element.Name.LocalName switch
                {
                    "mappings" or "userMappings" => name is "defaultUserId" or "useCurrentUserAsDefault"
                        or "identityConflictCount" or "identityConflictSources",
                    "identityConflict" => name is "sourceId" or "sourceName" or "useCurrentUser",
                    "mapping" => name is "sourceId" or "sourceName" or "targetId" or "targetName",
                    _ => false
                };
            }

            if ((root.Name != "mappings" && root.Name != "userMappings") ||
                root.Nodes().OfType<XText>().Any(text => !string.IsNullOrWhiteSpace(text.Value)) ||
                root.Attributes().Any(attribute => !Allowed(root, attribute)) ||
                root.Elements().Any(entry =>
                    (entry.Name != "identityConflict" && entry.Name != "mapping") ||
                    entry.HasElements || !string.IsNullOrWhiteSpace(entry.Value) ||
                    entry.Attributes().Any(attribute => !Allowed(entry, attribute))))
            {
                throw new InvalidDataException(
                    "Invalid mapping structure. Place mapping and identityConflict directly under the root. Use targetId on mapping and useCurrentUser on identityConflict.");
            }
        }

        private UserMappingCollection ParseMappings(XDocument doc)
        {
            var root = doc.Root ?? throw new InvalidOperationException("User mapping XML has no root element") { Data = { [ErrorCodeData.Key] = "Validation.SchemaInvalid" } };
            ValidateConflictStructure(root);
            var collection = new UserMappingCollection();

            // Parse default settings
            var defaultUserAttr = root.Attribute("defaultUserId")?.Value;
            if (!string.IsNullOrEmpty(defaultUserAttr) && Guid.TryParse(defaultUserAttr, out var defaultUserId))
            {
                collection.DefaultUserId = defaultUserId;
            }

            var useCurrentAttr = root.Attribute("useCurrentUserAsDefault")?.Value;
            if (!string.IsNullOrEmpty(useCurrentAttr))
            {
                collection.UseCurrentUserAsDefault =
                    useCurrentAttr.Equals("true", StringComparison.OrdinalIgnoreCase) ||
                    useCurrentAttr == "1";
            }

            // A generated conflict file must survive manual editing without losing a marker
            // or accepting two different decisions for the same source.
            var expected = root.Attribute("identityConflictCount");
            foreach (var entry in root.Elements("identityConflict"))
            {
                var choice = entry.Attribute("useCurrentUser");
                var acknowledged = false;
                if (!Guid.TryParse(entry.Attribute("sourceId")?.Value, out var id) || id == Guid.Empty ||
                    collection.IdentityConflicts.ContainsKey(id) ||
                    (choice != null && !bool.TryParse(choice.Value, out acknowledged)))
                {
                    throw new InvalidDataException("Invalid or duplicate identityConflict. Regenerate the user mapping file.");
                }

                collection.IdentityConflicts.Add(id, acknowledged);
            }

            var guarded = collection.IdentityConflicts.Count != 0;
            // The generated index catches pasted or replaced entries even when the count is unchanged.
            var sources = root.Attribute("identityConflictSources");
            if (expected != null || sources != null || guarded)
            {
                if (!int.TryParse(expected?.Value, out var count) || count != collection.IdentityConflicts.Count || count <= 0 ||
                    sources?.Value != string.Join(" ", collection.IdentityConflicts.Keys.OrderBy(id => id)))
                {
                    throw new InvalidDataException("Missing or inconsistent identityConflict entries. Regenerate the user mapping file.");
                }
            }

            // Parse mappings
            foreach (var mappingElement in root.Elements("mapping"))
            {
                var sourceIdAttr = mappingElement.Attribute("sourceId")?.Value;
                var targetIdAttr = mappingElement.Attribute("targetId")?.Value;

                if (!Guid.TryParse(sourceIdAttr, out var sourceId) || !Guid.TryParse(targetIdAttr, out var targetId))
                {
                    if (guarded)
                    {
                        throw new InvalidDataException("Invalid sourceId or targetId in a user mapping with identity conflicts.");
                    }

                    continue;
                }

                if (guarded && (sourceId == Guid.Empty || targetId == Guid.Empty || collection.Mappings.ContainsKey(sourceId) ||
                    (collection.IdentityConflicts.TryGetValue(sourceId, out var acknowledged) && acknowledged)))
                {
                    throw new InvalidDataException($"Invalid or contradictory user mapping for {sourceId}. Choose a single nonempty target or acknowledge the importing user.");
                }

                collection.Mappings[sourceId] = new Models.UserMapping
                {
                    SourceUserId = sourceId,
                    SourceUserName = mappingElement.Attribute("sourceName")?.Value,
                    TargetUserId = targetId,
                    TargetUserName = mappingElement.Attribute("targetName")?.Value
                };
            }

            return collection;
        }
    }

    /// <summary>
    /// Interface for reading user mappings.
    /// </summary>
    internal interface IUserMappingReader
    {
        /// <summary>
        /// Reads user mappings from a file.
        /// </summary>
        Task<UserMappingCollection> ReadAsync(string path, CancellationToken cancellationToken = default);

        /// <summary>
        /// Reads user mappings from a stream.
        /// </summary>
        Task<UserMappingCollection> ReadAsync(Stream stream, CancellationToken cancellationToken = default);
    }
}
