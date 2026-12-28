using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using Microsoft.Extensions.Logging;
using Microsoft.Xrm.Sdk;
using PPDS.Migration.Models;
using PPDS.Migration.Progress;

namespace PPDS.Migration.Formats
{
    /// <summary>
    /// Reads CMT data.zip files.
    /// </summary>
    internal class CmtDataReader : ICmtDataReader
    {
        private readonly ICmtSchemaReader _schemaReader;
        private readonly ILogger<CmtDataReader>? _logger;

        /// <summary>
        /// Initializes a new instance of the <see cref="CmtDataReader"/> class.
        /// </summary>
        /// <param name="schemaReader">The schema reader.</param>
        public CmtDataReader(ICmtSchemaReader schemaReader)
        {
            _schemaReader = schemaReader ?? throw new ArgumentNullException(nameof(schemaReader));
        }

        /// <summary>
        /// Initializes a new instance of the <see cref="CmtDataReader"/> class.
        /// </summary>
        /// <param name="schemaReader">The schema reader.</param>
        /// <param name="logger">The logger.</param>
        public CmtDataReader(ICmtSchemaReader schemaReader, ILogger<CmtDataReader> logger)
            : this(schemaReader)
        {
            _logger = logger;
        }

        /// <inheritdoc />
        public async Task<MigrationData> ReadAsync(string path, IProgressReporter? progress = null, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrEmpty(path))
            {
                throw new ArgumentNullException(nameof(path));
            }

            if (!File.Exists(path))
            {
                throw new FileNotFoundException($"Data file not found: {path}", path);
            }

            _logger?.LogInformation("Reading data from {Path}", path);

#if NET8_0_OR_GREATER
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.Asynchronous);
#else
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.Asynchronous);
#endif
            try
            {
                return await ReadAsync(stream, progress, cancellationToken).ConfigureAwait(false);
            }
            catch (SchemaAttributeException ex) when (ex.ArchiveEntry is not null && ex.ArchiveFile is null)
            {
                // Name the archive the caller gave, so the user knows what to correct (#2081).
                throw ex.InArchive(ex.ArchiveEntry!, path);
            }
        }

        /// <summary>Opens the archive. .NET's own error for a file that is not a ZIP archive does not name the file.</summary>
        private static ZipArchive OpenArchive(Stream stream, string path)
        {
            try
            {
                return new ZipArchive(stream, ZipArchiveMode.Read);
            }
            catch (InvalidDataException ex)
            {
                throw new InvalidDataException($"'{Path.GetFileName(path)}' is not a ZIP archive that PPDS can read: {ex.Message}", ex);
            }
        }

        /// <summary>
        /// Reads only the schema of the data archive at <paramref name="path"/> (its <c>data_schema.xml</c>, else
        /// <c>schema.xml</c>), without reading the records, so a caller can refuse an archive whose schema PPDS cannot
        /// read before it connects to anything.
        /// </summary>
        /// <param name="path">The path of the data archive.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>The archive's schema.</returns>
        /// <exception cref="SchemaAttributeException">The schema holds a setting PPDS cannot read; the message names the entry and the archive.</exception>
        public async Task<MigrationSchema> ReadSchemaAsync(string path, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrEmpty(path))
            {
                throw new ArgumentNullException(nameof(path));
            }

            if (!File.Exists(path))
            {
                throw new FileNotFoundException($"Data file not found: {path}", path);
            }

#if NET8_0_OR_GREATER
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.Asynchronous);
#else
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.Asynchronous);
#endif
            using var archive = OpenArchive(stream, path);
            try
            {
                return await ReadArchiveSchemaAsync(archive, cancellationToken).ConfigureAwait(false);
            }
            catch (SchemaAttributeException ex) when (ex.ArchiveEntry is not null && ex.ArchiveFile is null)
            {
                throw ex.InArchive(ex.ArchiveEntry!, path);
            }
        }

        private async Task<MigrationSchema> ReadArchiveSchemaAsync(ZipArchive archive, CancellationToken cancellationToken)
        {
            var schemaEntry = archive.GetEntry("data_schema.xml") ?? archive.GetEntry("schema.xml")
                ?? throw new InvalidDataException("Data archive does not contain a schema file (data_schema.xml or schema.xml)");

            using var schemaStream = schemaEntry.Open();
            using var memoryStream = new MemoryStream();
            await schemaStream.CopyToAsync(memoryStream, cancellationToken).ConfigureAwait(false);
            memoryStream.Position = 0;
            try
            {
                return await _schemaReader.ReadAsync(memoryStream, cancellationToken).ConfigureAwait(false);
            }
            catch (SchemaAttributeException ex)
            {
                // Name the entry, so the user knows what to correct (#2081).
                throw ex.InArchive(schemaEntry.FullName, archiveFile: null);
            }
        }

        /// <inheritdoc />
        public async Task<MigrationData> ReadAsync(Stream stream, IProgressReporter? progress = null, CancellationToken cancellationToken = default)
        {
            if (stream == null)
            {
                throw new ArgumentNullException(nameof(stream));
            }

            progress ??= IProgressReporter.Silent;

            progress.Report(new ProgressEventArgs
            {
                Phase = MigrationPhase.Analyzing,
                Message = "Opening data archive..."
            });

            using var archive = new ZipArchive(stream, ZipArchiveMode.Read);

            // Read schema from archive
            var schema = await ReadArchiveSchemaAsync(archive, cancellationToken).ConfigureAwait(false);

            // Read data from archive
            var dataEntry = archive.GetEntry("data.xml") ?? throw new InvalidDataException("Data archive does not contain data.xml");

            using var dataStream = dataEntry.Open();
            using var dataMemoryStream = new MemoryStream();
            await dataStream.CopyToAsync(dataMemoryStream, cancellationToken).ConfigureAwait(false);
            dataMemoryStream.Position = 0;

            var emptyColumns = new Dictionary<Entity, IReadOnlyList<string>>(ReferenceEqualityComparer.Instance);
            var (entityData, relationshipData, exportedAt) = await ParseDataXmlAsync(dataMemoryStream, schema, emptyColumns, progress, cancellationToken).ConfigureAwait(false);

            // Read file column data from files/ directory in ZIP
            var fileData = await ReadFileDataFromArchiveAsync(archive, entityData, cancellationToken).ConfigureAwait(false);

            // Strip FileColumnValue markers from entity attributes so they don't leak
            // into Dataverse requests during import (they were only needed for metadata lookup above)
            StripFileColumnMarkers(entityData);

            _logger?.LogInformation("Parsed data with {RecordCount} total records, {M2MCount} M2M relationship groups, and {FileCount} file column entries",
                entityData.Values.Sum(v => v.Count),
                relationshipData.Values.Sum(v => v.Count),
                fileData.Values.Sum(v => v.Count));

            return new MigrationData
            {
                Schema = schema,
                EntityData = entityData,
                EmptyColumns = emptyColumns,
                RelationshipData = relationshipData,
                FileData = fileData,
                ExportedAt = exportedAt
            };
        }

        /// <summary>
        /// The time of the export, or <c>default</c> when the archive has none that can be read. Only an import that
        /// shifts dates needs it, and refuses to start without it.
        /// </summary>
        private static DateTime ParseExportTime(string? value)
        {
            try
            {
                return string.IsNullOrEmpty(value) ? default : CmtValueFormat.ParseDateTime(value!);
            }
            catch (FormatException)
            {
                return default;
            }
        }

        private async Task<(IReadOnlyDictionary<string, IReadOnlyList<Entity>>, IReadOnlyDictionary<string, IReadOnlyList<ManyToManyRelationshipData>>, DateTime)> ParseDataXmlAsync(
            Stream stream,
            MigrationSchema schema,
            Dictionary<Entity, IReadOnlyList<string>> emptyColumns,
            IProgressReporter progress,
            CancellationToken cancellationToken)
        {
#if NET8_0_OR_GREATER
            var doc = await XDocument.LoadAsync(stream, LoadOptions.None, cancellationToken).ConfigureAwait(false);
#else
            var doc = XDocument.Load(stream, LoadOptions.None);
            await Task.CompletedTask;
#endif

            var root = doc.Root ?? throw new InvalidDataException("Data XML has no root element");
            var entitiesElement = root.Name.LocalName.Equals("entities", StringComparison.OrdinalIgnoreCase)
                ? root
                : root.Element("entities") ?? throw new InvalidDataException("Data XML has no <entities> element");

            var entityResult = new Dictionary<string, IReadOnlyList<Entity>>(StringComparer.OrdinalIgnoreCase);
            var relationshipResult = new Dictionary<string, IReadOnlyList<ManyToManyRelationshipData>>(StringComparer.OrdinalIgnoreCase);

            foreach (var entityElement in entitiesElement.Elements("entity"))
            {
                cancellationToken.ThrowIfCancellationRequested();

                var entityName = entityElement.Attribute("name")?.Value;
                if (string.IsNullOrWhiteSpace(entityName))
                {
                    throw new InvalidDataException("An entity in data.xml has no logical name. Re-export the archive.");
                }

                // A missing collection is not proof of a zero-row export. Leave the key absent
                // so import preflight can distinguish missing tables from deliberate skips.
                if (entityElement.Element("record") != null)
                {
                    throw new InvalidDataException(
                        $"A record for '{entityName}' in data.xml is outside <records>. Re-export the archive.");
                }

                if (entityElement.Element("records") != null)
                {
                    if (entityResult.ContainsKey(entityName))
                    {
                        throw new InvalidDataException(
                            $"Duplicate data for '{entityName}' in data.xml. Re-export the archive with one entry per table.");
                    }

                    var entitySchema = schema.GetEntity(entityName);
                    var records = new List<Entity>();
                    foreach (var collection in entityElement.Elements("records"))
                    {
                        foreach (var node in collection.Nodes())
                        {
                            if (node is XElement row && row.Name == "record")
                            {
                                var record = ParseRecord(row, entityName, entitySchema, records.Count + 1);
                                records.Add(record);
                                if (row.Attribute(CmtDataWriter.EmptyFieldsAttribute)?.Value is { } marked)
                                {
                                    emptyColumns[record] = marked.ToLowerInvariant()
                                        .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
                                        .Where(column => !record.Contains(column)).ToArray();
                                }
                            }
                            else if (node is XElement || (node is XText text && !string.IsNullOrWhiteSpace(text.Value)))
                            {
                                throw new InvalidDataException(
                                    $"Unexpected content in <records> for '{entityName}' in data.xml. Re-export the archive.");
                            }
                        }
                    }

                    entityResult.Add(entityName, records);
                    _logger?.LogDebug("Parsed {Count} records for entity {Entity}", records.Count, entityName);
                }

                // Parse M2M relationships
                var m2mElement = entityElement.Element("m2mrelationships");
                if (m2mElement != null)
                {
                    var m2mData = ParseM2MRelationships(m2mElement, entityName);
                    if (m2mData.Count > 0)
                    {
                        relationshipResult[entityName] = m2mData;
                        _logger?.LogDebug("Parsed {Count} M2M relationship groups for entity {Entity}", m2mData.Count, entityName);
                    }
                }
            }

            return (entityResult, relationshipResult, ParseExportTime(entitiesElement.Attribute("timestamp")?.Value ?? root.Attribute("timestamp")?.Value));
        }

        private List<ManyToManyRelationshipData> ParseM2MRelationships(XElement element, string sourceEntityName)
        {
            var result = new List<ManyToManyRelationshipData>();
            var position = 0;

            foreach (var m2mRel in element.Elements("m2mrelationship"))
            {
                position++;
                var sourceId = m2mRel.Attribute("sourceid")?.Value;
                var targetEntityName = m2mRel.Attribute("targetentityname")?.Value;
                var targetEntityPrimaryKey = m2mRel.Attribute("targetentitynameidfield")?.Value;
                var relationshipName = m2mRel.Attribute("m2mrelationshipname")?.Value;
                var where = $"many-to-many relationship '{relationshipName ?? string.Empty}', entry";

                // An unreadable source or target id refuses the archive (#1943); before, it was skipped silently.
                Guid sourceGuid;
                try
                {
                    sourceGuid = CmtValueFormat.ParseGuid(sourceId ?? string.Empty);
                }
                catch (FormatException)
                {
                    throw CreateIdException(sourceEntityName, relationshipName ?? string.Empty, "the sourceid", where, position);
                }

                var targetIds = new List<Guid>();
                var targetPosition = 0;
                foreach (var targetElement in m2mRel.Element("targetids")?.Elements("targetid") ?? Enumerable.Empty<XElement>())
                {
                    targetPosition++;
                    try
                    {
                        targetIds.Add(CmtValueFormat.ParseGuid(targetElement.Value));
                    }
                    catch (FormatException)
                    {
                        throw CreateIdException(sourceEntityName, relationshipName ?? string.Empty,
                            $"target id {targetPosition.ToString(CultureInfo.InvariantCulture)}", where, position);
                    }
                }

                if (targetIds.Count > 0)
                {
                    result.Add(new ManyToManyRelationshipData
                    {
                        RelationshipName = relationshipName ?? string.Empty,
                        SourceEntityName = sourceEntityName,
                        SourceId = sourceGuid,
                        TargetEntityName = targetEntityName ?? string.Empty,
                        TargetEntityPrimaryKey = targetEntityPrimaryKey ?? string.Empty,
                        TargetIds = targetIds
                    });
                }
            }

            return result;
        }

        private Entity ParseRecord(XElement recordElement, string entityName, EntitySchema? entitySchema, int recordPosition)
        {
            // A record without a readable id refuses the archive (#1943); before, the record was left out silently.
            var idAttribute = recordElement.Attribute("id")?.Value;
            Guid recordId;
            try
            {
                recordId = CmtValueFormat.ParseGuid(idAttribute ?? string.Empty);
            }
            catch (FormatException)
            {
                throw CreateIdException(entityName, "id", "the record's id", "record", recordPosition);
            }

            if (recordId == Guid.Empty)
            {
                throw CreateIdException(entityName, "id", "the record's id", "record", recordPosition);
            }

            var entity = new Entity(entityName, recordId);

            foreach (var fieldElement in recordElement.Elements("field"))
            {
                // Lower case, as in the schema: Dataverse drops a value sent under another spelling without an error.
                var fieldName = fieldElement.Attribute("name")?.Value.ToLowerInvariant();
                var fieldValue = fieldElement.Attribute("value")?.Value ?? fieldElement.Value;
                var fieldType = fieldElement.Attribute("type")?.Value;

                if (string.IsNullOrEmpty(fieldName))
                {
                    continue;
                }

                var schemaField = entitySchema?.Fields.FirstOrDefault(f =>
                    f.LogicalName.Equals(fieldName, StringComparison.OrdinalIgnoreCase));

                // A field's own type must not replace a schema type that has a fixed format, or the format check
                // could be skipped (#2281).
                var columnType = CmtValueFormat.HasFixedFormat(schemaField?.Type) ? schemaField!.Type : fieldType ?? schemaField?.Type;
                // Use the same inferred type for parsing and for redacted error messages.
                if (string.IsNullOrEmpty(columnType) && fieldElement.Attribute("lookupentity") != null)
                {
                    columnType = "lookup";
                }

                object? parsedValue;
                try
                {
                    // Activity parties can come as nested elements with an empty value. They must not be dropped.
                    if (fieldElement.HasElements)
                        throw new FormatException();
                    parsedValue = ParseFieldValue(fieldValue, columnType, fieldElement);
                }
                catch (FormatException)
                {
                    throw CreateValueException(entityName, fieldName, columnType ?? string.Empty, recordPosition, fieldValue,
                        markedAsLookup: fieldElement.Attribute("lookupentity") != null || IsLookupType(fieldType));
                }

                if (parsedValue != null)
                {
                    entity[fieldName] = parsedValue;
                }
            }

            return entity;
        }

        /// <summary>
        /// Reads one field value by its column type. A number, yes/no, date and time, choice or id value that is not
        /// in its type's archive format throws <see cref="FormatException"/>; the caller turns it into
        /// <see cref="ArchiveValueFormatException"/> with the table, column and record position.
        /// </summary>
        private object? ParseFieldValue(string? value, string? type, XElement element)
        {
            if (string.IsNullOrEmpty(value))
            {
                return null;
            }

            type = type?.ToLowerInvariant();

            return type switch
            {
                "string" or "memo" or "nvarchar" => value,
                "int" or "integer" or "number" => CmtValueFormat.ParseInt32(value!),
                "bigint" => CmtValueFormat.ParseInt64(value!),
                "decimal" => CmtValueFormat.ParseDecimal(value!),
                // Dataverse accepts a bare decimal for a money column and stores nothing (#2114).
                "money" => new Money(CmtValueFormat.ParseDecimal(value!)),
                "float" or "double" => CmtValueFormat.ParseDouble(value!),
                "bool" or "boolean" => CmtValueFormat.ParseBoolean(value!),
                "datetime" => CmtValueFormat.ParseDateTime(value!),
                "guid" or "uniqueidentifier" => CmtValueFormat.ParseGuid(value!),
                "lookup" or "customer" or "owner" or "entityreference" or "partylist" => ParseEntityReference(element),
                "optionsetvaluecollection" or "virtual" => CmtValueFormat.ParseChoices(value!),
                "optionset" or "optionsetvalue" or "picklist" => new OptionSetValue(CmtValueFormat.ParseInt32(value!)),
                "state" or "status" => new OptionSetValue(CmtValueFormat.ParseInt32(value!)),
                "file" => ParseFileColumnValue(value, element),
                // What PPDS 1.x wrote for a value it had no format for.
                "managedproperty" or "calendarrules" when value!.StartsWith("Microsoft.Xrm.Sdk.", StringComparison.Ordinal) => throw new FormatException(),
                _ => value // Return as string for unknown types
            };
        }

        private static ArchiveValueFormatException CreateValueException(
            string entityName, string fieldName, string columnType, int recordPosition, string value, bool markedAsLookup)
        {
            var type = columnType.ToLowerInvariant();
            var isId = type is "guid" or "uniqueidentifier" || IsLookupType(type) || markedAsLookup
                || LooksLikeId.IsMatch(value);

            // Ids stay out of the message; a long value is cut so the message stays readable.
            string shown;
            if (isId)
            {
                shown = "a value";
            }
            else if (value.Length <= MaxShownValueLength)
            {
                shown = $"'{value}'";
            }
            else
            {
                shown = $"a value of {value.Length.ToString(CultureInfo.InvariantCulture)} characters starting '{value.Substring(0, MaxShownValueLength)}'";
            }

            var message =
                $"The data archive cannot be read: in table '{entityName}', record {recordPosition.ToString(CultureInfo.InvariantCulture)}, " +
                $"the column '{fieldName}' ({columnType}) holds {shown}, which is not {CmtValueFormat.Describe(type)} " +
                "No record from the archive was written. Correct the value in data.xml, then run the import again.";

            return new ArchiveValueFormatException(message, entityName, fieldName, columnType, recordPosition);
        }

        private static bool IsLookupType(string? type) =>
            type?.ToLowerInvariant() is "lookup" or "customer" or "owner" or "entityreference" or "partylist";

        private const int MaxShownValueLength = 40;

        // The start of an id (8 hexadecimal digits, a hyphen, 4 more), kept out of messages in any column.
        private static readonly System.Text.RegularExpressions.Regex LooksLikeId =
            new("[0-9a-fA-F]{8}-[0-9a-fA-F]{4}", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

        /// <summary>
        /// The refusal for an id outside a column value: a record's <c>id</c>, or a many-to-many <c>sourceid</c> or
        /// <c>targetid</c>. The id itself is never repeated.
        /// </summary>
        private static ArchiveValueFormatException CreateIdException(
            string entityName, string fieldName, string what, string where, int position)
        {
            var message =
                $"The data archive cannot be read: in table '{entityName}', {where} {position.ToString(CultureInfo.InvariantCulture)}, " +
                $"{what} is missing or is not {CmtValueFormat.Describe("guid")} " +
                "No record from the archive was written. Correct the value in data.xml, then run the import again.";

            return new ArchiveValueFormatException(message, entityName, fieldName, "id", position);
        }

        /// <summary>
        /// Reads a lookup. An id that is not in the archive's id format or a missing <c>lookupentity</c> throws
        /// <see cref="FormatException"/> (#1943).
        /// </summary>
        private static EntityReference ParseEntityReference(XElement element)
        {
            // CMT format: GUID is element content, entity name is lookupentity attribute
            var idValue = element.Value;  // Element content (CMT format)
            if (string.IsNullOrEmpty(idValue))
            {
                // Fallback for other formats
                idValue = element.Attribute("value")?.Value ?? element.Attribute("id")?.Value;
            }

            var entityName = element.Attribute("lookupentity")?.Value;
            if (string.IsNullOrEmpty(idValue) || string.IsNullOrWhiteSpace(entityName))
            {
                throw new FormatException();
            }

            return new EntityReference(entityName, CmtValueFormat.ParseGuid(idValue!)) { Name = element.Attribute("lookupentityname")?.Value };
        }

        private static void StripFileColumnMarkers(IReadOnlyDictionary<string, IReadOnlyList<Entity>> entityData)
        {
            foreach (var records in entityData.Values)
            {
                foreach (var record in records)
                {
                    var fileColumnKeys = record.Attributes
                        .Where(a => a.Value is FileColumnValue)
                        .Select(a => a.Key)
                        .ToList();

                    foreach (var key in fileColumnKeys)
                    {
                        record.Attributes.Remove(key);
                    }
                }
            }
        }

        private FileColumnValue? ParseFileColumnValue(string? value, XElement element)
        {
            if (string.IsNullOrEmpty(value))
            {
                return null;
            }

            return new FileColumnValue
            {
                FilePath = value,
                FileName = element.Attribute("filename")?.Value ?? string.Empty,
                MimeType = element.Attribute("mimetype")?.Value ?? string.Empty
            };
        }

        private async Task<IReadOnlyDictionary<string, IReadOnlyList<FileColumnData>>> ReadFileDataFromArchiveAsync(
            ZipArchive archive,
            IReadOnlyDictionary<string, IReadOnlyList<Entity>> entityData,
            CancellationToken cancellationToken)
        {
            var result = new Dictionary<string, IReadOnlyList<FileColumnData>>(StringComparer.OrdinalIgnoreCase);

            // Find all entries under files/ prefix
            var fileEntries = archive.Entries
                .Where(e => e.FullName.StartsWith("files/", StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (fileEntries.Count == 0)
            {
                return result;
            }

            var fileDataByEntity = new Dictionary<string, List<FileColumnData>>(StringComparer.OrdinalIgnoreCase);

            // Build O(1) lookup dictionaries per entity to avoid O(N*M) linear search
            var recordLookups = new Dictionary<string, Dictionary<Guid, Entity>>(StringComparer.OrdinalIgnoreCase);
            foreach (var (entName, records) in entityData)
            {
                recordLookups[entName] = records.ToDictionary(r => r.Id);
            }

            foreach (var entry in fileEntries)
            {
                cancellationToken.ThrowIfCancellationRequested();

                // Expected format: files/{entityname}/{recordid}_{fieldname}.bin
                var parts = entry.FullName.Split('/');
                if (parts.Length != 3)
                {
                    continue;
                }

                var entityName = parts[1];
                var fileName = parts[2];

                // Parse recordid and fieldname from filename: {recordid}_{fieldname}.bin
                var binName = Path.GetFileNameWithoutExtension(fileName);
                var underscoreIndex = binName.IndexOf('_');
                if (underscoreIndex < 0)
                {
                    continue;
                }

                var recordIdStr = binName.Substring(0, underscoreIndex);
                var fieldName = binName.Substring(underscoreIndex + 1);

                if (!Guid.TryParse(recordIdStr, out var recordId))
                {
                    continue;
                }

                // Look up the original filename and mimetype from entity data (FileColumnValue in attributes)
                var originalFileName = string.Empty;
                var mimeType = string.Empty;

                if (recordLookups.TryGetValue(entityName, out var lookup) &&
                    lookup.TryGetValue(recordId, out var record) &&
                    record.Contains(fieldName) && record[fieldName] is FileColumnValue fcv)
                {
                    originalFileName = fcv.FileName;
                    mimeType = fcv.MimeType;
                }

                // Read binary data
                using var entryStream = entry.Open();
                using var memoryStream = new MemoryStream();
                await entryStream.CopyToAsync(memoryStream, cancellationToken).ConfigureAwait(false);

                if (!fileDataByEntity.ContainsKey(entityName))
                {
                    fileDataByEntity[entityName] = new List<FileColumnData>();
                }

                fileDataByEntity[entityName].Add(new FileColumnData
                {
                    RecordId = recordId,
                    FieldName = fieldName,
                    FileName = originalFileName,
                    MimeType = mimeType,
                    Data = memoryStream.ToArray()
                });
            }

            foreach (var (entityName, list) in fileDataByEntity)
            {
                result[entityName] = list;
            }

            return result;
        }
    }
}
