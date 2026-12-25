using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using Microsoft.Extensions.Logging;
using PPDS.Migration.Import;
using PPDS.Migration.Models;
using PPDS.Internal;

namespace PPDS.Migration.Formats
{
    /// <summary>
    /// Reads CMT schema.xml files.
    /// </summary>
    internal class CmtSchemaReader : ICmtSchemaReader
    {
        private readonly ILogger<CmtSchemaReader>? _logger;

        /// <summary>
        /// Initializes a new instance of the <see cref="CmtSchemaReader"/> class.
        /// </summary>
        public CmtSchemaReader()
        {
        }

        /// <summary>
        /// Initializes a new instance of the <see cref="CmtSchemaReader"/> class.
        /// </summary>
        /// <param name="logger">The logger.</param>
        public CmtSchemaReader(ILogger<CmtSchemaReader> logger)
        {
            _logger = logger;
        }

        /// <inheritdoc />
        public async Task<MigrationSchema> ReadAsync(string path, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrEmpty(path))
            {
                throw new ArgumentNullException(nameof(path));
            }

            if (!File.Exists(path))
            {
                throw new FileNotFoundException($"Schema file not found: {path}", path);
            }

            _logger?.LogInformation("Reading schema from {Path}", path);

#if NET8_0_OR_GREATER
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.Asynchronous);
#else
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.Asynchronous);
#endif
            try
            {
                return await ReadAsync(stream, cancellationToken).ConfigureAwait(false);
            }
            catch (SchemaAttributeException ex)
            {
                // Name the file the caller gave, so the user knows what to correct (#2081).
                throw ex.InSchemaFile(path);
            }
        }

        /// <inheritdoc />
        public async Task<MigrationSchema> ReadAsync(Stream stream, CancellationToken cancellationToken = default)
        {
            if (stream == null)
            {
                throw new ArgumentNullException(nameof(stream));
            }

#if NET8_0_OR_GREATER
            var doc = await XDocument.LoadAsync(stream, LoadOptions.None, cancellationToken).ConfigureAwait(false);
#else
            var doc = XDocument.Load(stream, LoadOptions.None);
            await Task.CompletedTask; // Keep async signature
#endif

            var schema = ParseSchema(doc);

            _logger?.LogInformation("Parsed schema with {EntityCount} entities", schema.Entities.Count);

            return schema;
        }

        private MigrationSchema ParseSchema(XDocument doc)
        {
            var root = doc.Root ?? throw new InvalidOperationException("Schema XML has no root element") { Data = { [ErrorCodeData.Key] = "Validation.SchemaInvalid" } };

            // CMT format: <entities> root or <ImportExportXml> with <entities> child
            var entitiesElement = root.Name.LocalName.Equals("entities", StringComparison.OrdinalIgnoreCase)
                ? root
                : root.Element("entities") ?? throw new InvalidOperationException("Schema XML has no <entities> element") { Data = { [ErrorCodeData.Key] = "Validation.SchemaInvalid" } };

            // The Configuration Migration Tool writes the date mode chosen for the whole file on the root.
            var fileDateMode = ParseDateMode(
                ReadKnownAttribute(entitiesElement, "dateMode", DateModeValues, entityName: string.Empty, fieldName: null),
                entityName: string.Empty, fieldName: null);

            var entities = new List<EntitySchema>();
            // Match MigrationSchema.GetEntity so a later "skip" cannot be hidden by the first definition.
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var entityElement in entitiesElement.Elements("entity"))
            {
                var entity = ParseEntity(entityElement, fileDateMode);
                if (!names.Add(entity.LogicalName))
                {
                    throw SchemaAttributeException.DuplicateTable(entity.LogicalName);
                }

                entities.Add(entity);
            }

            return new MigrationSchema
            {
                Version = root.Attribute("version")?.Value ?? "1.0",
                GeneratedAt = ParseDateTime(root.Attribute("timestamp")?.Value),
                Entities = entities
            };
        }

        private EntitySchema ParseEntity(XElement element, DateMode fileDateMode)
        {
            var logicalName = element.Attribute("name")?.Value;
            if (string.IsNullOrWhiteSpace(logicalName))
            {
                throw new InvalidOperationException("Entity element is missing required 'name' attribute.") { Data = { [ErrorCodeData.Key] = "Validation.SchemaInvalid" } };
            }
            var displayName = element.Attribute("displayname")?.Value ?? logicalName;
            var objectTypeCode = ParseObjectTypeCode(
                ReadKnownAttribute(element, "etc", ObjectTypeCodeValues, logicalName, fieldName: null), logicalName);
            var primaryIdField = element.Attribute("primaryidfield")?.Value ?? $"{logicalName}id";
            var primaryNameField = element.Attribute("primarynamefield")?.Value ?? "name";
            var disablePlugins = ParseDisablePlugins(
                ReadKnownAttribute(element, "disableplugins", BooleanValues, logicalName, fieldName: null), logicalName);
            var importMode = ParseImportMode(
                ReadKnownAttribute(element, "importMode", ImportModeValues, logicalName, fieldName: null), logicalName);

            var fields = new List<FieldSchema>();
            var fieldsElement = element.Element("fields");
            if (fieldsElement != null)
            {
                foreach (var fieldElement in fieldsElement.Elements("field"))
                {
                    var field = ParseField(fieldElement, logicalName, fileDateMode);
                    fields.Add(field);
                }
            }

            var relationships = new List<RelationshipSchema>();
            var relationshipsElement = element.Element("relationships");
            if (relationshipsElement != null)
            {
                foreach (var relElement in relationshipsElement.Elements("relationship"))
                {
                    var relationship = ParseRelationship(relElement, logicalName);
                    relationships.Add(relationship);
                }
            }

            // Check for filter element — use inner XML to preserve nested <filter>/<condition> elements
            // (.Value only returns concatenated text content, losing element structure)
            var filterElements = element.Elements("filter").ToList();
            if (filterElements.Count > 1)
                throw new InvalidOperationException($"Table '{logicalName}' has more than one <filter> element in the schema. Put all its conditions in one.") { Data = { [ErrorCodeData.Key] = "Validation.SchemaInvalid" } };
            var filterElement = filterElements.FirstOrDefault();
            string? fetchXmlFilter = null;
            if (filterElement != null)
            {
                // <filter type="or"><condition .../></filter> is itself the FetchXML filter; its type must not be lost (#47).
                fetchXmlFilter = filterElement.HasAttributes || filterElement.Element("condition") != null ? filterElement.ToString()
                    : filterElement.HasElements ? string.Concat(filterElement.Nodes())
                    : filterElement.Value;
            }

            return new EntitySchema
            {
                LogicalName = logicalName,
                DisplayName = displayName,
                PrimaryIdField = primaryIdField,
                PrimaryNameField = primaryNameField,
                DisablePlugins = disablePlugins,
                ObjectTypeCode = objectTypeCode,
                ImportMode = importMode,
                SkipUpdate = ParseBool(element.Attribute("skipupdate")?.Value.Trim()),
                Fields = fields,
                Relationships = relationships,
                FetchXmlFilter = fetchXmlFilter
            };
        }

        private FieldSchema ParseField(XElement element, string entityName, DateMode fileDateMode)
        {
            // Logical names are always lower case. Dataverse drops a value sent under another spelling without an error.
            var logicalName = element.Attribute("name")?.Value.ToLowerInvariant();
            if (string.IsNullOrWhiteSpace(logicalName))
            {
                throw new InvalidOperationException("Field element is missing required 'name' attribute.") { Data = { [ErrorCodeData.Key] = "Validation.SchemaInvalid" } };
            }
            var displayName = element.Attribute("displayname")?.Value ?? logicalName;
            var type = element.Attribute("type")?.Value ?? "string";
            var lookupEntity = element.Attribute("lookupType")?.Value;
            var isCustomField = ParseBool(element.Attribute("customfield")?.Value);
            var isRequired = ParseBool(element.Attribute("isrequired")?.Value);
            var isPrimaryKey = ParseBool(element.Attribute("primaryKey")?.Value);

            // Parse validity flags - default to true for backwards compatibility
            var isValidForCreate = ParseBool(element.Attribute("isValidForCreate")?.Value, defaultValue: true);
            var isValidForUpdate = ParseBool(element.Attribute("isValidForUpdate")?.Value, defaultValue: true);
            var writtenDateMode = ReadKnownAttribute(element, "dateMode", DateModeValues, entityName, logicalName);
            var dateMode = writtenDateMode != null
                ? ParseDateMode(writtenDateMode, entityName, logicalName)
                : type.Equals("datetime", StringComparison.OrdinalIgnoreCase) ? fileDateMode : DateMode.Absolute;

            return new FieldSchema
            {
                LogicalName = logicalName,
                DisplayName = displayName,
                Type = type,
                LookupEntity = lookupEntity,
                IsCustomField = isCustomField,
                IsRequired = isRequired,
                StatesRequired = element.Attribute("isrequired") != null,
                IsPrimaryKey = isPrimaryKey,
                IsValidForCreate = isValidForCreate,
                IsValidForUpdate = isValidForUpdate,
                DateMode = dateMode,
                MaxLength = ParseInt(element.Attribute("maxlength")?.Value),
                Precision = ParseInt(element.Attribute("precision")?.Value),
                MaxFileSizeKB = ParseInt(element.Attribute("maxFileSizeKB")?.Value)
            };
        }

        private RelationshipSchema ParseRelationship(XElement element, string parentEntity)
        {
            var name = element.Attribute("name")?.Value ?? string.Empty;
            var isManyToMany = ParseBool(element.Attribute("manyToMany")?.Value);
            var isReflexive = ParseBool(element.Attribute("isreflexive")?.Value);
            var relatedEntity = element.Attribute("relatedEntityName")?.Value ?? string.Empty;
            var intersectEntity = element.Attribute("intersectEntityName")?.Value;

            string entity1, entity1Attribute, entity2, entity2Attribute;
            string? targetEntityPrimaryKey = null;

            if (isManyToMany)
            {
                // M2M relationship
                // In CMT format: relatedEntityName is the intersect entity, m2mTargetEntity is the target
                entity1 = parentEntity;
                entity1Attribute = string.Empty;
                entity2 = element.Attribute("m2mTargetEntity")?.Value ?? relatedEntity;
                entity2Attribute = string.Empty;
                targetEntityPrimaryKey = element.Attribute("m2mTargetEntityPrimaryKey")?.Value;
                // If intersectEntity not explicitly set, use relatedEntityName for M2M
                if (string.IsNullOrEmpty(intersectEntity))
                {
                    intersectEntity = relatedEntity;
                }
            }
            else
            {
                // One-to-Many relationship
                entity1 = element.Attribute("referencingEntity")?.Value ?? parentEntity;
                entity1Attribute = element.Attribute("referencingAttribute")?.Value ?? string.Empty;
                entity2 = element.Attribute("referencedEntity")?.Value ?? relatedEntity;
                entity2Attribute = element.Attribute("referencedAttribute")?.Value ?? string.Empty;
            }

            return new RelationshipSchema
            {
                Name = name,
                Entity1 = entity1,
                Entity1Attribute = entity1Attribute,
                Entity2 = entity2,
                Entity2Attribute = entity2Attribute,
                IsManyToMany = isManyToMany,
                IsReflexive = isReflexive,
                IntersectEntity = intersectEntity,
                TargetEntityPrimaryKey = targetEntityPrimaryKey
            };
        }

        private static bool ParseBool(string? value, bool defaultValue = false)
        {
            if (string.IsNullOrEmpty(value))
            {
                return defaultValue;
            }

            return value.Equals("true", StringComparison.OrdinalIgnoreCase) ||
                   value.Equals("1", StringComparison.Ordinal) ||
                   value.Equals("yes", StringComparison.OrdinalIgnoreCase);
        }

        private static int? ParseInt(string? value)
        {
            if (string.IsNullOrEmpty(value))
            {
                return null;
            }

            // Read independently of the machine's culture (#1943); a value in another form is not used, as before.
            try
            {
                return CmtValueFormat.ParseInt32(value!);
            }
            catch (FormatException)
            {
                return null;
            }
        }

        private static DateTime? ParseDateTime(string? value)
        {
            if (string.IsNullOrEmpty(value))
            {
                return null;
            }

            // The archive's date and time format with its zone, independent of the machine's culture (#1943);
            // a timestamp in another form is not used, as before.
            try
            {
                return CmtValueFormat.ParseDateTime(value!);
            }
            catch (FormatException)
            {
                return null;
            }
        }

        // Settings whose misreading changes what is written (#2081). A value is read in any case with surrounding
        // white space ignored; any other value, an empty one included, is refused. Their names are read only as
        // spelled here: a name that differs only by case is refused. Attributes PPDS does not know are ignored.
        private static readonly string[] ImportModeValues = { "create", "update", "upsert", "skip" };
        private static readonly string[] BooleanValues = { "true", "false", "1", "0", "yes", "no" };
        private static readonly string[] DateModeValues = { "absolute", "relative", "relativeDaily", "relativeExact" };
        private static readonly string[] ObjectTypeCodeValues = { "a whole number" };

        /// <summary>
        /// Returns the value of the attribute spelled exactly <paramref name="expectedName"/>, or null when there is none.
        /// Refuses an attribute (outside any namespace) whose name differs from it only by case.
        /// </summary>
        private static string? ReadKnownAttribute(
            XElement element, string expectedName, IReadOnlyList<string> acceptedValues, string entityName, string? fieldName)
        {
            foreach (var attribute in element.Attributes())
            {
                var name = attribute.Name;
                if (name.Namespace == XNamespace.None
                    && !string.Equals(name.LocalName, expectedName, StringComparison.Ordinal)
                    && string.Equals(name.LocalName, expectedName, StringComparison.OrdinalIgnoreCase))
                {
                    throw SchemaAttributeException.MisspelledName(
                        entityName, fieldName, name.LocalName, expectedName, attribute.Value, acceptedValues);
                }
            }

            return element.Attribute(expectedName)?.Value;
        }

        private static bool ParseDisablePlugins(string? value, string entityName)
        {
            if (value == null)
            {
                return false;
            }

            switch (value.Trim().ToLowerInvariant())
            {
                case "true":
                case "1":
                case "yes":
                    return true;
                case "false":
                case "0":
                case "no":
                    return false;
                default:
                    throw SchemaAttributeException.UnreadableValue(entityName, null, "disableplugins", value, BooleanValues);
            }
        }

        private static int? ParseObjectTypeCode(string? value, string entityName)
        {
            // An empty etc is read as no code, as before; CMT and PPDS write a number.
            if (string.IsNullOrWhiteSpace(value))
            {
                return null;
            }

            return ParseInt(value!.Trim())
                ?? throw SchemaAttributeException.UnreadableValue(entityName, null, "etc", value!, ObjectTypeCodeValues);
        }

        private static DateMode ParseDateMode(string? value, string entityName, string? fieldName)
        {
            if (value == null)
            {
                return DateMode.Absolute;
            }

            return value.Trim().ToLowerInvariant() switch
            {
                "absolute" => DateMode.Absolute,
                "relative" => DateMode.Relative,
                "relativedaily" => DateMode.RelativeDaily,
                "relativeexact" => DateMode.RelativeExact,
                _ => throw SchemaAttributeException.UnreadableValue(entityName, fieldName, "dateMode", value, DateModeValues)
            };
        }

        private static ImportMode? ParseImportMode(string? value, string entityName)
        {
            if (value == null)
            {
                return null;
            }

            return value.Trim().ToLowerInvariant() switch
            {
                "create" => ImportMode.Create,
                "update" => ImportMode.Update,
                "upsert" => ImportMode.Upsert,
                "skip" => ImportMode.Skip,
                _ => throw SchemaAttributeException.UnreadableValue(entityName, null, "importMode", value, ImportModeValues)
            };
        }
    }
}
