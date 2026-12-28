using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.Versioning;
using System.Security;
using System.Security.AccessControl;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using PPDS.Dataverse.Pooling;
using PPDS.Dataverse.Security;
using PPDS.Migration.DependencyInjection;
using PPDS.Migration.Formats;
using PPDS.Migration.Import;
using PPDS.Migration.Models;
using PPDS.Migration.Progress;
using PPDS.Internal;

namespace PPDS.Migration.Export
{
    /// <summary>
    /// Parallel exporter for Dataverse data.
    /// </summary>
    internal class ParallelExporter : IExporter
    {
        private readonly IDataverseConnectionPool _connectionPool;
        private readonly ICmtSchemaReader _schemaReader;
        private readonly ICmtDataWriter _dataWriter;
        private readonly IJsonDataWriter? _jsonDataWriter;
        private readonly FileColumnTransferHelper? _fileTransferHelper;
        private readonly ExportOptions _defaultOptions;
        private readonly ILogger<ParallelExporter>? _logger;

        /// <summary>
        /// Initializes a new instance of the <see cref="ParallelExporter"/> class.
        /// </summary>
        /// <param name="connectionPool">The connection pool.</param>
        /// <param name="schemaReader">The schema reader.</param>
        /// <param name="dataWriter">The data writer.</param>
        public ParallelExporter(
            IDataverseConnectionPool connectionPool,
            ICmtSchemaReader schemaReader,
            ICmtDataWriter dataWriter)
        {
            _connectionPool = connectionPool ?? throw new ArgumentNullException(nameof(connectionPool));
            _schemaReader = schemaReader ?? throw new ArgumentNullException(nameof(schemaReader));
            _dataWriter = dataWriter ?? throw new ArgumentNullException(nameof(dataWriter));
            _defaultOptions = new ExportOptions();
        }

        /// <summary>
        /// Initializes a new instance of the <see cref="ParallelExporter"/> class.
        /// </summary>
        /// <param name="connectionPool">The connection pool.</param>
        /// <param name="schemaReader">The schema reader.</param>
        /// <param name="dataWriter">The CMT XML data writer.</param>
        /// <param name="jsonDataWriter">The JSON data writer (used when <see cref="ExportOptions.Format"/> is <see cref="ExportDataFormat.Json"/>).</param>
        /// <param name="fileTransferHelper">Optional file column transfer helper for downloading file data.</param>
        /// <param name="migrationOptions">Migration options from DI.</param>
        /// <param name="logger">The logger.</param>
        public ParallelExporter(
            IDataverseConnectionPool connectionPool,
            ICmtSchemaReader schemaReader,
            ICmtDataWriter dataWriter,
            IJsonDataWriter? jsonDataWriter = null,
            FileColumnTransferHelper? fileTransferHelper = null,
            IOptions<MigrationOptions>? migrationOptions = null,
            ILogger<ParallelExporter>? logger = null)
            : this(connectionPool, schemaReader, dataWriter)
        {
            _jsonDataWriter = jsonDataWriter;
            _fileTransferHelper = fileTransferHelper;
            _defaultOptions = migrationOptions?.Value.Export ?? new ExportOptions();
            _logger = logger;
        }

        /// <inheritdoc />
        public async Task<ExportResult> ExportAsync(
            string schemaPath,
            string outputPath,
            ExportOptions? options = null,
            IProgressReporter? progress = null,
            CancellationToken cancellationToken = default)
        {
            progress ??= IProgressReporter.Silent;

            progress.Report(new ProgressEventArgs
            {
                Phase = MigrationPhase.Analyzing,
                Message = "Parsing schema..."
            });

            var schema = await _schemaReader.ReadAsync(schemaPath, cancellationToken).ConfigureAwait(false);

            return await ExportAsync(schema, outputPath, options, progress, cancellationToken).ConfigureAwait(false);
        }

        /// <inheritdoc />
        public async Task<ExportResult> ExportAsync(
            MigrationSchema schema,
            string outputPath,
            ExportOptions? options = null,
            IProgressReporter? progress = null,
            CancellationToken cancellationToken = default)
        {
            if (schema == null) throw new ArgumentNullException(nameof(schema));
            if (string.IsNullOrEmpty(outputPath)) throw new ArgumentNullException(nameof(outputPath));

            progress ??= IProgressReporter.Silent;
            options ??= _defaultOptions;
            var stopwatch = Stopwatch.StartNew();
            var entityResults = new ConcurrentBag<EntityExportResult>();
            var entityData = new ConcurrentDictionary<string, IReadOnlyList<Entity>>(StringComparer.OrdinalIgnoreCase);
            var errors = new ConcurrentBag<MigrationError>();

            _logger?.LogInformation("Starting parallel export of {Count} entities with parallelism {Parallelism}",
                schema.Entities.Count, options.DegreeOfParallelism);

            progress.Report(new ProgressEventArgs
            {
                Phase = MigrationPhase.Exporting,
                Message = $"Exporting {schema.Entities.Count} entities..."
            });

            var warnings = new WarningCollector();
            ExportResult published;

            try
            {
                // Every filter is checked before the first query, so that a bad one reads and writes nothing (#47).
                foreach (var entity in schema.Entities)
                    SchemaFilter.Read(entity);

                if (options.MaxRecordsPerEntity.HasValue)
                {
                    if (options.MaxRecordsPerEntity <= 0 || options.PageSize <= 0)
                        throw new ArgumentOutOfRangeException(nameof(options), "Bounded export requires positive row and page limits.");
                    if (options.IncludeFileData || schema.Entities.Any(entity => entity.Relationships.Count != 0 ||
                        entity.Fields.Any(field => field.IsFileColumn ||
                            field.Type.Equals("image", StringComparison.OrdinalIgnoreCase) ||
                            field.Type.Equals("binary", StringComparison.OrdinalIgnoreCase))))
                        throw new InvalidOperationException("Bounded export does not permit relationship or binary/file expansion.") { Data = { [ErrorCodeData.Key] = "Validation.InvalidArguments" } };
                }

                // Pre-fetch approximate record counts for partition routing.
                // Entities whose count query fails are surfaced via WarningCollector (F1);
                // they will fall back to sequential export because recordCount=0 drops them below threshold.
                var countFailures = new ConcurrentBag<string>();
                var recordCounts = options.MaxRecordsPerEntity.HasValue
                    ? new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase)
                    : await GetEntityRecordCountsAsync(schema.Entities, countFailures, cancellationToken).ConfigureAwait(false);

                foreach (var failedEntity in countFailures)
                {
                    warnings.AddWarning(new ImportWarning
                    {
                        Code = ExportWarningCodes.CountFailedSequentialFallback,
                        Entity = failedEntity,
                        Message = $"Record count query failed for entity '{failedEntity}' — falling back to sequential export (partitioning disabled).",
                        Impact = "Reduced export throughput for this entity."
                    });

                    progress.Report(new ProgressEventArgs
                    {
                        Phase = MigrationPhase.Exporting,
                        Entity = failedEntity,
                        Message = $"Warning: count query failed for {failedEntity} — exporting sequentially (no partitioning)."
                    });
                }

                // Export all entities in parallel
                await Parallel.ForEachAsync(
                    schema.Entities,
                    new ParallelOptions
                    {
                        MaxDegreeOfParallelism = options.DegreeOfParallelism,
                        CancellationToken = cancellationToken
                    },
                    async (entitySchema, ct) =>
                    {
                        recordCounts.TryGetValue(entitySchema.LogicalName, out var recordCount);
                        var result = await ExportEntityAsync(entitySchema, options, progress, recordCount, ct).ConfigureAwait(false);
                        entityResults.Add(result);

                        if (result.Success && result.Records != null)
                        {
                            entityData[entitySchema.LogicalName] = result.Records;
                        }
                        else if (!result.Success)
                        {
                            errors.Add(new MigrationError
                            {
                                Phase = MigrationPhase.Exporting,
                                EntityLogicalName = entitySchema.LogicalName,
                                Message = result.ErrorMessage ?? "Unknown error"
                            });
                        }
                    }).ConfigureAwait(false);

                // A bounded export stops here, before the relationship and file steps, as it always has.
                if (options.MaxRecordsPerEntity.HasValue && !errors.IsEmpty)
                    return CompleteWithoutArchive(stopwatch, entityResults, errors, warnings, progress);

                // Export M2M relationships
                progress.Report(new ProgressEventArgs
                {
                    Phase = MigrationPhase.Exporting,
                    Message = "Exporting M2M relationships..."
                });

                var relationshipData = await ExportM2MRelationshipsAsync(
                    schema, entityData, options, progress, errors, cancellationToken).ConfigureAwait(false);

                // Download file column data if opted in. Once a table or relationship has failed no archive will be
                // written, so the (large, chunked) file downloads are skipped (#2087).
                var fileData = new Dictionary<string, IReadOnlyList<FileColumnData>>(StringComparer.OrdinalIgnoreCase);
                if (options.IncludeFileData && _fileTransferHelper != null && errors.IsEmpty)
                {
                    progress.Report(new ProgressEventArgs
                    {
                        Phase = MigrationPhase.Exporting,
                        Message = "Downloading file column data..."
                    });

                    fileData = await DownloadFileColumnDataAsync(
                        schema, entityData, options, progress, errors, cancellationToken).ConfigureAwait(false);
                }

                // A table, relationship or file that could not be read leaves no archive: an archive that silently
                // lacks data would import as if the missing rows did not exist (#2087).
                if (!errors.IsEmpty)
                    return CompleteWithoutArchive(stopwatch, entityResults, errors, warnings, progress);

                // Write to output file
                progress.Report(new ProgressEventArgs
                {
                    Phase = MigrationPhase.Exporting,
                    Message = "Writing output file..."
                });

                // The JSON format is for reading only.
                var emptyColumns = options.Format == ExportDataFormat.Cmt
                    ? await new EmptyColumnFinder(_connectionPool, _logger).FindAsync(
                        schema, entityData, options.DegreeOfParallelism, cancellationToken).ConfigureAwait(false)
                    : new Dictionary<Entity, IReadOnlyList<string>>();

                var migrationData = new MigrationData
                {
                    Schema = schema,
                    EntityData = entityData,
                    EmptyColumns = emptyColumns,
                    RelationshipData = relationshipData,
                    FileData = fileData,
                    ExportedAt = DateTime.UtcNow
                };

                if (options.Format == ExportDataFormat.Json && _jsonDataWriter == null)
                {
                    throw new InvalidOperationException(
                        "JSON export format requested but no IJsonDataWriter is registered. " +
                        "Register PPDS.Migration via AddDataverseMigration() so the JSON writer is available.");
                }

                // Prepare the result before publication. Once the rename succeeds no
                // callback or late cancellation can make the previous archive reappear.
                published = new ExportResult
                {
                    Success = true,
                    EntitiesExported = entityResults.Count(r => r.Success),
                    RecordsExported = entityResults.Sum(r => r.RecordCount),
                    EntityResults = entityResults.ToArray(),
                    OutputPath = outputPath,
                    Warnings = warnings.GetWarnings()
                };
                await WriteArchiveAsync(migrationData, outputPath, options.Format, progress, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // A later progress update can fail after a table, link or file read
                // has failed. Retain those named failures for the SDK and the CLI.
                if (!errors.IsEmpty)
                    return CompleteWithoutArchive(stopwatch, entityResults, errors, warnings, progress);

                stopwatch.Stop();
                var safeMessage = ConnectionStringRedactor.RedactExceptionMessage(ex.Message);
                ReportFailure(progress, new ExportFailedException(safeMessage));

                return new ExportResult
                {
                    Success = false,
                    Duration = stopwatch.Elapsed,
                    EntityResults = entityResults.ToArray(),
                    Errors = new[]
                    {
                        new MigrationError
                        {
                            Phase = MigrationPhase.Exporting,
                            Message = safeMessage
                        }
                    },
                    Warnings = warnings.GetWarnings()
                };
            }

            stopwatch.Stop();
            published.Duration = stopwatch.Elapsed;
            TryNotify(() => _logger?.LogInformation("Export complete: {Entities} entities, {Records} records in {Duration}",
                published.EntitiesExported, published.RecordsExported, published.Duration));
            if (!TryNotify(() => progress.Complete(new MigrationResult
            {
                Success = true,
                RecordsProcessed = published.RecordsExported,
                SuccessCount = published.RecordsExported,
                FailureCount = 0,
                Duration = published.Duration
            })))
            {
                TryNotify(() => _logger?.LogWarning("Export wrote the archive but the completion notification failed."));
            }
            return published;
        }

        // A terminal notification is advisory. Do not replace the actual result
        // with an exception from a reporter or logging sink, or issue it twice.
        private static bool TryNotify(Action notify)
        {
            try { notify(); return true; }
            catch (Exception) { return false; }
        }

        // These descriptions are shared by the SDK result, progress, CLI items and TUI.
        // Keep the reason without carrying provider text or record values into them.
        private static string DescribeReadFailure(Exception error) => error switch
        {
            System.ServiceModel.FaultException<OrganizationServiceFault> { Detail: { } fault } =>
                $"Dataverse returned error 0x{fault.ErrorCode:X8}.",
            TimeoutException => "The request timed out.",
            UnauthorizedAccessException => "Access was denied.",
            IOException => "An I/O error interrupted the read.",
            _ => "The request did not complete."
        };

        private void ReportFailure(IProgressReporter progress, ExportFailedException failure)
        {
            if (ReferenceEquals(progress, IProgressReporter.Silent) ||
                !TryNotify(() => progress.Error(failure, "Export failed")))
                TryNotify(() => _logger?.LogError("Export failed: {Reason}", failure.Message));
        }

        /// <summary>
        /// Ends an export in which something could not be read: no archive is written, a file already at the output
        /// path is not touched, and the result lists each failure.
        /// </summary>
        private ExportResult CompleteWithoutArchive(
            Stopwatch stopwatch,
            ConcurrentBag<EntityExportResult> entityResults,
            ConcurrentBag<MigrationError> errors,
            WarningCollector warnings,
            IProgressReporter progress)
        {
            stopwatch.Stop();

            var errorList = errors
                .OrderBy(e => e.EntityLogicalName ?? string.Empty, StringComparer.OrdinalIgnoreCase)
                .ThenBy(e => e.Message, StringComparer.Ordinal)
                .ToArray();
            var failedEntities = errorList
                .Select(e => e.EntityLogicalName)
                .Where(name => !string.IsNullOrEmpty(name))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            ReportFailure(progress, new ExportFailedException(DescribeFailure(errorList, failedEntities)));

            var results = entityResults.ToArray();
            var result = new ExportResult
            {
                Success = false,
                EntitiesExported = results.Count(r => r.Success),
                RecordsExported = results.Sum(r => r.RecordCount),
                Duration = stopwatch.Elapsed,
                EntityResults = results,
                OutputPath = null,
                Errors = errorList,
                Warnings = warnings.GetWarnings()
            };

            return result;
        }

        /// <summary>
        /// The message for an export that wrote no file: the tables that failed, then one line for each table (or
        /// other part of the export) with its first error and how many more it had.
        /// </summary>
        internal static string DescribeFailure(IReadOnlyList<MigrationError> errors, IReadOnlyList<string?> failedEntities)
        {
            var lines = new List<string>
            {
                failedEntities.Count > 0
                    ? $"No output file was written: {failedEntities.Count} table(s) could not be read completely ({string.Join(", ", failedEntities)}). Any existing file at the output path was left unchanged."
                    : "No output file was written: the export had errors. Any existing file at the output path was left unchanged."
            };

            foreach (var group in errors.GroupBy(e => string.IsNullOrEmpty(e.EntityLogicalName) ? "(export)" : e.EntityLogicalName!,
                         StringComparer.OrdinalIgnoreCase))
            {
                var more = group.Count() - 1;
                lines.Add($"  {group.Key}: {group.First().Message}" + (more > 0 ? $" (and {more} more error(s) for this table)" : string.Empty));
            }

            return string.Join(Environment.NewLine, lines);
        }

        /// <summary>Carries the message of an export that wrote no file to <see cref="IProgressReporter.Error"/>.</summary>
        private sealed class ExportFailedException : Exception
        {
            public ExportFailedException(string message) : base(message)
            {
            }
        }

        /// <summary>
        /// Writes the archive to a temporary file beside <paramref name="outputPath"/> and moves it into place only
        /// once it is complete, so that a failed or cancelled write leaves no partial file and does not touch a file
        /// already at the output path.
        /// </summary>
        /// <remarks>
        /// A symbolic link at the output path is followed: the temporary file is written beside the link's final
        /// target and replaces that target, so the link stays. The temporary file gets the existing file's permissions
        /// before any data is written: its mode on Unix, and its access rules on Windows. If those cannot be read or
        /// applied, nothing is written. On Windows <see cref="File.Replace(string, string, string)"/> carries
        /// forward the existing DACL and folder inheritance can produce duplicate access rules. A new file is
        /// created as before, with the process's default permissions. Errors name the output path or its folder,
        /// never the temporary file.
        /// </remarks>
        private async Task WriteArchiveAsync(
            MigrationData migrationData,
            string outputPath,
            ExportDataFormat format,
            IProgressReporter progress,
            CancellationToken cancellationToken)
        {
            var fullOutputPath = Path.GetFullPath(outputPath);
            var targetPath = fullOutputPath;
            var tempPath = string.Empty;
            try
            {
                targetPath = ResolveFinalTarget(fullOutputPath);
                var directory = Path.GetDirectoryName(targetPath) ?? string.Empty;
                tempPath = Path.Combine(directory, $".ppds-{Guid.NewGuid():N}.tmp");
                var targetExists = File.Exists(targetPath);

                // Reserve the temporary name: CreateNew fails rather than reuse a file that is already there.
                var streamOptions = new FileStreamOptions
                {
                    Mode = FileMode.CreateNew,
                    Access = FileAccess.Write,
                    Share = FileShare.None
                };
                UnixFileMode? targetMode = null;
                if (!OperatingSystem.IsWindows() && targetExists)
                {
                    targetMode = File.GetUnixFileMode(targetPath);
                    streamOptions.UnixCreateMode = targetMode.Value;
                }

                FileSecurity? targetSecurity = null;
                if (OperatingSystem.IsWindows() && targetExists)
                    targetSecurity = GetTemporaryFileSecurity(targetPath);

                try
                {
                    using (OperatingSystem.IsWindows() && targetSecurity != null
                        ? new FileInfo(tempPath).Create(FileMode.CreateNew, FileSystemRights.Write, FileShare.None,
                            bufferSize: 4096, FileOptions.None, targetSecurity)
                        : new FileStream(tempPath, streamOptions))
                    {
                    }
                }
                catch (UnauthorizedAccessException ex)
                {
                    tempPath = string.Empty;
                    throw new OutputFolderNotWritableException(
                        $"Could not write {fullOutputPath}: the export writes a temporary file in the folder {directory} " +
                        "and then moves it into place, and that folder does not allow creating files.", ex);
                }

                var moved = false;
                try
                {
                    // A mode-setting failure also needs cleanup of the file we reserved.
                    if (!OperatingSystem.IsWindows() && targetMode.HasValue)
                        File.SetUnixFileMode(tempPath, targetMode.Value);

                    if (format == ExportDataFormat.Json)
                    {
                        await _jsonDataWriter!.WriteAsync(migrationData, tempPath, progress, cancellationToken).ConfigureAwait(false);
                    }
                    else
                    {
                        await _dataWriter.WriteAsync(migrationData, tempPath, progress, cancellationToken).ConfigureAwait(false);
                    }

                    // A writer may return normally after cancellation was requested.
                    cancellationToken.ThrowIfCancellationRequested();
                    if (OperatingSystem.IsWindows() && File.Exists(targetPath))
                        File.Replace(tempPath, targetPath, destinationBackupFileName: null);
                    else
                        File.Move(tempPath, targetPath, overwrite: true);
                    moved = true;
                }
                finally
                {
                    if (!moved)
                    {
                        try
                        {
                            File.Delete(tempPath);
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                        {
                            TryNotify(() => _logger?.LogWarning(ex, "Could not remove the temporary export file {Path}", tempPath));
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException ||
                                       (ex is IOException && ex is not OutputFolderNotWritableException))
            {
                var reason = string.IsNullOrEmpty(tempPath) ? ex.Message : ex.Message.Replace(tempPath, targetPath);
                throw new IOException($"Could not write {fullOutputPath}: {reason}", ex);
            }
        }

        /// <summary>The output folder does not allow creating the temporary file; the message names the folder.</summary>
        private sealed class OutputFolderNotWritableException : IOException
        {
            public OutputFolderNotWritableException(string message, Exception innerException)
                : base(message, innerException)
            {
            }
        }

        /// <summary>
        /// The access rules of the file at <paramref name="path"/>, without owner or audit details, for creating a
        /// file that inherits nothing from its folder.
        /// </summary>
        /// <remarks>
        /// Inherited rules are made explicit, in their original order: Windows may drop rules still marked as
        /// inherited when a file is created, and SetAccessRuleProtection leaves that mark in place.
        /// </remarks>
        [SupportedOSPlatform("windows")]
        private static FileSecurity GetTemporaryFileSecurity(string path)
        {
            var existing = new FileInfo(path).GetAccessControl(AccessControlSections.Access);
            var descriptor = new RawSecurityDescriptor(existing.GetSecurityDescriptorBinaryForm(), 0);
            if (descriptor.DiscretionaryAcl != null)
            {
                foreach (GenericAce rule in descriptor.DiscretionaryAcl)
                    rule.AceFlags &= ~AceFlags.Inherited;
            }
            descriptor.SetFlags(descriptor.ControlFlags | ControlFlags.DiscretionaryAclProtected);

            var binaryForm = new byte[descriptor.BinaryLength];
            descriptor.GetBinaryForm(binaryForm, 0);
            var security = new FileSecurity();
            security.SetSecurityDescriptorBinaryForm(binaryForm, AccessControlSections.Access);
            return security;
        }

        /// <summary>The final target of a symbolic link at <paramref name="path"/>, or the path itself.</summary>
        private static string ResolveFinalTarget(string path)
        {
            var info = new FileInfo(path);
            if (info.LinkTarget == null)
                return path;

            return info.ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? path;
        }

        private async Task<EntityExportResultWithData> ExportEntityAsync(
            EntitySchema entitySchema,
            ExportOptions options,
            IProgressReporter progress,
            long recordCount,
            CancellationToken cancellationToken)
        {
            var partitionCount = DeterminePartitionCount(recordCount, options);

            if (partitionCount > 1)
            {
                return await ExportEntityPartitionedAsync(
                    entitySchema, partitionCount, recordCount, options, progress, cancellationToken).ConfigureAwait(false);
            }

            return await ExportEntitySequentialAsync(
                entitySchema, options, progress, cancellationToken).ConfigureAwait(false);
        }

        private async Task<EntityExportResultWithData> ExportEntitySequentialAsync(
            EntitySchema entitySchema,
            ExportOptions options,
            IProgressReporter progress,
            CancellationToken cancellationToken)
        {
            var entityStopwatch = Stopwatch.StartNew();
            var records = new List<Entity>();

            try
            {
                _logger?.LogDebug("Exporting entity {Entity} (sequential)", entitySchema.LogicalName);

                var hasFilter = entitySchema.FetchXmlFilter != null;
                var filterDescription = hasFilter ? SummarizeFilter(entitySchema.FetchXmlFilter!) : null;

                // Build FetchXML
                var fetchXml = BuildFetchXml(entitySchema, options.PageSize);
                var pageNumber = 1;
                string? pagingCookie = null;
                var lastReportedCount = 0;

                while (true)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    var remaining = options.MaxRecordsPerEntity.HasValue
                        ? options.MaxRecordsPerEntity.Value - records.Count
                        : int.MaxValue;
                    var requestFetchXml = options.MaxRecordsPerEntity.HasValue
                        ? BuildFetchXml(entitySchema, Math.Min(options.PageSize, remaining))
                        : fetchXml;
                    var pagedFetchXml = AddPaging(requestFetchXml, pageNumber, pagingCookie);

                    // E1: Acquire client per page, release before next iteration's await.
                    // CLAUDE.md NEVER: "Hold single pooled client for multiple queries."
                    EntityCollection response;
                    await using (var client = await _connectionPool.GetClientAsync(null, cancellationToken: cancellationToken).ConfigureAwait(false))
                    {
                        response = options.MaxRecordsPerEntity.HasValue
                            ? await client.RetrieveMultipleAsync(new FetchExpression(pagedFetchXml), cancellationToken).ConfigureAwait(false)
                            : await client.RetrieveMultipleAsync(new FetchExpression(pagedFetchXml)).ConfigureAwait(false);
                    }

                    if (options.MaxRecordsPerEntity.HasValue)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var exceedsBudget = response.Entities.Count > remaining;
                        var cannotContinue = response.MoreRecords &&
                            (response.Entities.Count == 0 || response.Entities.Count == remaining);
                        if (exceedsBudget || cannotContinue)
                            throw new InvalidOperationException("Bounded export exceeded its row budget or received an unsafe paging response; no rows were truncated.") { Data = { [ErrorCodeData.Key] = "Data.ExportFailed" } };
                        if (response.MoreRecords && string.IsNullOrWhiteSpace(response.PagingCookie))
                            throw new InvalidOperationException("Bounded export requires a nonempty paging cookie before continuation; simple paging is not supported.") { Data = { [ErrorCodeData.Key] = "Data.ExportFailed" } };
                    }

                    records.AddRange(WithoutUnrequestedParties(response.Entities, entitySchema));

                    // Report progress at intervals
                    if (records.Count - lastReportedCount >= options.ProgressInterval || !response.MoreRecords)
                    {
                        var rps = entityStopwatch.Elapsed.TotalSeconds > 0
                            ? records.Count / entityStopwatch.Elapsed.TotalSeconds
                            : 0;

                        progress.Report(new ProgressEventArgs
                        {
                            Phase = MigrationPhase.Exporting,
                            Entity = entitySchema.LogicalName,
                            Current = records.Count,
                            Total = records.Count, // We don't know total upfront
                            RecordsPerSecond = rps,
                            FilterApplied = hasFilter,
                            FilterDescription = filterDescription
                        });

                        lastReportedCount = records.Count;
                    }

                    if (!response.MoreRecords)
                    {
                        break;
                    }

                    pagingCookie = response.PagingCookie;
                    pageNumber++;
                }

                entityStopwatch.Stop();

                _logger?.LogDebug("Exported {Count} records from {Entity} in {Duration}",
                    records.Count, entitySchema.LogicalName, entityStopwatch.Elapsed);

                return new EntityExportResultWithData
                {
                    EntityLogicalName = entitySchema.LogicalName,
                    RecordCount = records.Count,
                    Duration = entityStopwatch.Elapsed,
                    Success = true,
                    Records = records
                };
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                entityStopwatch.Stop();

                var safeMessage = ConnectionStringRedactor.RedactExceptionMessage(ex.Message);
                TryNotify(() => _logger?.LogDebug(ex, "Failed to export entity {Entity}", entitySchema.LogicalName));

                return new EntityExportResultWithData
                {
                    EntityLogicalName = entitySchema.LogicalName,
                    RecordCount = records.Count,
                    Duration = entityStopwatch.Elapsed,
                    Success = false,
                    ErrorMessage = safeMessage,
                    Records = null
                };
            }
        }

        private async Task<EntityExportResultWithData> ExportEntityPartitionedAsync(
            EntitySchema entitySchema,
            int partitionCount,
            long recordCount,
            ExportOptions options,
            IProgressReporter? progress,
            CancellationToken cancellationToken)
        {
            var entityStopwatch = Stopwatch.StartNew();
            var allRecords = new ConcurrentBag<Entity>();
            long totalExported = 0;

            try
            {
                _logger?.LogInformation("Exporting entity {Entity} with {Partitions} partitions (page-level parallelism)",
                    entitySchema.LogicalName, partitionCount);

                var hasFilter = entitySchema.FetchXmlFilter != null;
                var filterDescription = hasFilter ? SummarizeFilter(entitySchema.FetchXmlFilter!) : null;

                var partitions = GuidPartitioner.CreatePartitions(partitionCount);
                var fetchXml = BuildFetchXml(entitySchema, options.PageSize);

                await Parallel.ForEachAsync(
                    partitions,
                    new ParallelOptions
                    {
                        MaxDegreeOfParallelism = partitionCount,
                        CancellationToken = cancellationToken
                    },
                    async (partition, ct) =>
                    {
                        var partitionRecords = await ExportPartitionAsync(
                            entitySchema, fetchXml, partition, options, ct).ConfigureAwait(false);

                        foreach (var record in partitionRecords)
                        {
                            allRecords.Add(record);
                        }

                        var currentTotal = Interlocked.Add(ref totalExported, partitionRecords.Count);

                        var rps = entityStopwatch.Elapsed.TotalSeconds > 0
                            ? currentTotal / entityStopwatch.Elapsed.TotalSeconds
                            : 0;

                        progress?.Report(new ProgressEventArgs
                        {
                            Phase = MigrationPhase.Exporting,
                            Entity = entitySchema.LogicalName,
                            Current = (int)currentTotal,
                            Total = (int)(recordCount > 0 ? Math.Max(recordCount, currentTotal) : currentTotal),
                            RecordsPerSecond = rps,
                            FilterApplied = hasFilter,
                            FilterDescription = filterDescription
                        });
                    }).ConfigureAwait(false);

                entityStopwatch.Stop();

                var records = allRecords.ToList();

                _logger?.LogDebug("Exported {Count} records from {Entity} in {Duration} ({Partitions} partitions)",
                    records.Count, entitySchema.LogicalName, entityStopwatch.Elapsed, partitionCount);

                return new EntityExportResultWithData
                {
                    EntityLogicalName = entitySchema.LogicalName,
                    RecordCount = records.Count,
                    Duration = entityStopwatch.Elapsed,
                    Success = true,
                    Records = records
                };
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                entityStopwatch.Stop();

                var safeMessage = ConnectionStringRedactor.RedactExceptionMessage(ex.Message);
                TryNotify(() => _logger?.LogDebug(ex, "Failed to export entity {Entity} (partitioned)", entitySchema.LogicalName));

                return new EntityExportResultWithData
                {
                    EntityLogicalName = entitySchema.LogicalName,
                    RecordCount = allRecords.Count,
                    Duration = entityStopwatch.Elapsed,
                    Success = false,
                    ErrorMessage = safeMessage,
                    Records = null
                };
            }
        }

        private async Task<List<Entity>> ExportPartitionAsync(
            EntitySchema entitySchema,
            string baseFetchXml,
            GuidRange partition,
            ExportOptions options,
            CancellationToken cancellationToken)
        {
            var records = new List<Entity>();

            var fetchXml = AddPartitionFilter(baseFetchXml, entitySchema.PrimaryIdField, partition);
            var pageNumber = 1;
            string? pagingCookie = null;

            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var pagedFetchXml = AddPaging(fetchXml, pageNumber, pagingCookie);

                // E2: Acquire client per page, release before next iteration's await.
                // CLAUDE.md NEVER: "Hold single pooled client for multiple queries."
                EntityCollection response;
                await using (var client = await _connectionPool.GetClientAsync(null, cancellationToken: cancellationToken).ConfigureAwait(false))
                {
                    response = await client.RetrieveMultipleAsync(new FetchExpression(pagedFetchXml)).ConfigureAwait(false);
                }

                records.AddRange(WithoutUnrequestedParties(response.Entities, entitySchema));

                if (!response.MoreRecords)
                {
                    break;
                }

                pagingCookie = response.PagingCookie;
                pageNumber++;
            }

            return records;
        }

        private async Task<IReadOnlyDictionary<string, IReadOnlyList<ManyToManyRelationshipData>>> ExportM2MRelationshipsAsync(
            MigrationSchema schema,
            ConcurrentDictionary<string, IReadOnlyList<Entity>> entityData,
            ExportOptions options,
            IProgressReporter progress,
            ConcurrentBag<MigrationError> errors,
            CancellationToken cancellationToken)
        {
            var result = new Dictionary<string, IReadOnlyList<ManyToManyRelationshipData>>(StringComparer.OrdinalIgnoreCase);

            foreach (var entitySchema in schema.Entities)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var m2mRelationships = entitySchema.Relationships.Where(r => r.IsManyToMany).ToList();
                if (m2mRelationships.Count == 0)
                {
                    continue;
                }

                // Only export M2M for records we actually exported
                if (!entityData.TryGetValue(entitySchema.LogicalName, out var exportedRecords) || exportedRecords.Count == 0)
                {
                    continue;
                }

                var exportedIds = exportedRecords.Select(r => r.Id).ToHashSet();
                var entityM2MData = new List<ManyToManyRelationshipData>();

                foreach (var rel in m2mRelationships)
                {
                    // Report message-only (no Entity) to avoid 0/0 display
                    // Entity progress is reported inside ExportM2MRelationshipAsync with actual counts
                    progress.Report(new ProgressEventArgs
                    {
                        Phase = MigrationPhase.Exporting,
                        Message = $"Exporting {entitySchema.LogicalName} M2M {rel.Name}..."
                    });

                    try
                    {
                        var relData = await ExportM2MRelationshipAsync(
                            entitySchema, rel, exportedIds, options, progress, cancellationToken).ConfigureAwait(false);
                        entityM2MData.AddRange(relData);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        var reason = DescribeReadFailure(ex);
                        TryNotify(() => _logger?.LogDebug("Could not read relationship {Relationship} for table {Entity}: {Reason}",
                            rel.Name, entitySchema.LogicalName, reason));
                        errors.Add(new MigrationError
                        {
                            Phase = MigrationPhase.Exporting,
                            EntityLogicalName = entitySchema.LogicalName,
                            Message = $"M2M relationship '{rel.Name}' export failed: {reason}"
                        });
                    }
                }

                if (entityM2MData.Count > 0)
                {
                    result[entitySchema.LogicalName] = entityM2MData;
                    _logger?.LogDebug("Exported {Count} M2M relationship groups for entity {Entity}",
                        entityM2MData.Count, entitySchema.LogicalName);
                }
            }

            return result;
        }

        /// <summary>The columns of the link table that hold the source and the target record.</summary>
        private static (string Source, string Target) GetIntersectColumns(EntitySchema table, RelationshipSchema rel)
        {
            var primaryId = string.IsNullOrEmpty(table.PrimaryIdField) ? $"{table.LogicalName}id" : table.PrimaryIdField;
            var target = rel.TargetEntityPrimaryKey ?? $"{rel.Entity2}id";

            // Dataverse names the columns of a table linked to itself after its primary id, with "one" and "two" added.
            // The source is always "one", the end that RelationshipProcessor associates it as. Some system
            // relationships have other names (connectionroleid and associatedconnectionroleid) and are read as before.
            var (one, two) = ($"{primaryId}one", $"{primaryId}two");
            if (string.Equals(rel.Entity2, table.LogicalName, StringComparison.OrdinalIgnoreCase) &&
                new[] { primaryId, one, two }.Contains(target, StringComparer.OrdinalIgnoreCase))
            {
                return (one, two);
            }

            // Only a schema that was just generated has the source column; a schema file does not carry it. Without it
            // the column is named after the table, also for an activity table, whose primary id is activityid:
            // campaignactivityitem, for one, has campaignactivityid.
            return (string.IsNullOrEmpty(rel.Entity1Attribute) ? $"{table.LogicalName}id" : rel.Entity1Attribute, target);
        }

        private async Task<List<ManyToManyRelationshipData>> ExportM2MRelationshipAsync(
            EntitySchema entitySchema,
            RelationshipSchema rel,
            HashSet<Guid> exportedSourceIds,
            ExportOptions options,
            IProgressReporter progress,
            CancellationToken cancellationToken)
        {
            // Query intersect entity to get all associations
            var intersectEntity = rel.IntersectEntity ?? rel.Name;
            var (sourceIdField, targetIdField) = GetIntersectColumns(entitySchema, rel);

            // C4: validate and escape all values interpolated into FetchXML to prevent injection.
            ValidateLogicalName(intersectEntity, nameof(intersectEntity));
            ValidateLogicalName(sourceIdField, nameof(sourceIdField));
            ValidateLogicalName(targetIdField, nameof(targetIdField));

            var escapedIntersect = SecurityElement.Escape(intersectEntity);
            var escapedSourceIdField = SecurityElement.Escape(sourceIdField);
            var escapedTargetIdField = SecurityElement.Escape(targetIdField);

            // Build FetchXML to query intersect entity
            var fetchXml = $@"<fetch>
                <entity name='{escapedIntersect}'>
                    <attribute name='{escapedSourceIdField}' />
                    <attribute name='{escapedTargetIdField}' />
                </entity>
            </fetch>";

            var pageNumber = 1;
            string? pagingCookie = null;
            var associations = new List<(Guid SourceId, Guid TargetId)>();
            var lastReportedCount = 0;

            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var pagedFetchXml = AddPaging(fetchXml, pageNumber, pagingCookie);

                // E3: Acquire client per page, release before next iteration's await.
                // CLAUDE.md NEVER: "Hold single pooled client for multiple queries."
                EntityCollection response;
                await using (var client = await _connectionPool.GetClientAsync(null, cancellationToken: cancellationToken).ConfigureAwait(false))
                {
                    response = await client.RetrieveMultipleAsync(new FetchExpression(pagedFetchXml)).ConfigureAwait(false);
                }

                // Only include associations where both fields exist and source was exported
                var validAssociations = response.Entities
                    .Where(entity => entity.Contains(sourceIdField) && entity.Contains(targetIdField))
                    .Select(entity => (
                        SourceId: entity.GetAttributeValue<Guid>(sourceIdField),
                        TargetId: entity.GetAttributeValue<Guid>(targetIdField)))
                    .Where(assoc => exportedSourceIds.Contains(assoc.SourceId));

                associations.AddRange(validAssociations);

                // Report progress at intervals
                if (associations.Count - lastReportedCount >= options.ProgressInterval || !response.MoreRecords)
                {
                    progress.Report(new ProgressEventArgs
                    {
                        Phase = MigrationPhase.Exporting,
                        Entity = entitySchema.LogicalName,
                        Relationship = rel.Name,
                        Current = associations.Count,
                        Total = associations.Count // We don't know total upfront
                    });
                    lastReportedCount = associations.Count;
                }

                if (!response.MoreRecords)
                {
                    break;
                }

                pagingCookie = response.PagingCookie;
                pageNumber++;
            }

            // Group by source ID (CMT format requirement)
            var grouped = associations
                .GroupBy(x => x.SourceId)
                .Select(g => new ManyToManyRelationshipData
                {
                    RelationshipName = rel.Name,
                    SourceEntityName = entitySchema.LogicalName,
                    SourceId = g.Key,
                    TargetEntityName = rel.Entity2,
                    TargetEntityPrimaryKey = targetIdField,
                    TargetIds = g.Select(x => x.TargetId).ToList()
                })
                .ToList();

            return grouped;
        }

        private async Task<Dictionary<string, IReadOnlyList<FileColumnData>>> DownloadFileColumnDataAsync(
            MigrationSchema schema,
            ConcurrentDictionary<string, IReadOnlyList<Entity>> entityData,
            ExportOptions options,
            IProgressReporter progress,
            ConcurrentBag<MigrationError> errors,
            CancellationToken cancellationToken)
        {
            var result = new ConcurrentDictionary<string, IReadOnlyList<FileColumnData>>(StringComparer.OrdinalIgnoreCase);
            var downloadedFiles = 0;

            foreach (var entitySchema in schema.Entities)
            {
                var fileColumns = entitySchema.Fields.Where(f => f.IsFileColumn).ToList();
                if (fileColumns.Count == 0)
                {
                    continue;
                }

                if (!entityData.TryGetValue(entitySchema.LogicalName, out var records) || records.Count == 0)
                {
                    continue;
                }

                var entityFileData = new ConcurrentBag<FileColumnData>();

                await Parallel.ForEachAsync(
                    records,
                    new ParallelOptions
                    {
                        MaxDegreeOfParallelism = options.DegreeOfParallelism,
                        CancellationToken = cancellationToken
                    },
                    async (record, ct) =>
                    {
                        foreach (var fileColumn in fileColumns)
                        {
                            ct.ThrowIfCancellationRequested();

                            try
                            {
                                var (data, storedName) = await _fileTransferHelper!.DownloadAsync(
                                    entitySchema.LogicalName, record.Id, fileColumn.LogicalName, ct).ConfigureAwait(false);

                                if (data.Length > 0)
                                {
                                    var filePath = $"files/{entitySchema.LogicalName}/{record.Id}_{fileColumn.LogicalName}.bin";

                                    // The download gives the stored name but no type, so the type stays generic. The name
                                    // is only data: the archive path above is made from the record and column.
                                    var fileName = storedName.Length > 0 ? storedName : $"{fileColumn.LogicalName}.bin";
                                    var mimeType = "application/octet-stream";

                                    entityFileData.Add(new FileColumnData
                                    {
                                        RecordId = record.Id,
                                        FieldName = fileColumn.LogicalName,
                                        FileName = fileName,
                                        MimeType = mimeType,
                                        Data = data
                                    });

                                    // Set FileColumnValue marker in entity attributes for CmtDataWriter
                                    record[fileColumn.LogicalName] = new FileColumnValue
                                    {
                                        FilePath = filePath,
                                        FileName = fileName,
                                        MimeType = mimeType
                                    };

                                    Interlocked.Increment(ref downloadedFiles);
                                }
                            }
                            catch (Exception ex) when (ex is not OperationCanceledException)
                            {
                                var reason = DescribeReadFailure(ex);
                                TryNotify(() => _logger?.LogDebug("Could not download file column {Field} for table {Entity}: {Reason}",
                                    fileColumn.LogicalName, entitySchema.LogicalName, reason));
                                errors.Add(new MigrationError
                                {
                                    Phase = MigrationPhase.Exporting,
                                    EntityLogicalName = entitySchema.LogicalName,
                                    RecordId = record.Id,
                                    Message = $"File column '{fileColumn.LogicalName}' download failed: {reason}"
                                });
                            }
                        }
                    }).ConfigureAwait(false);

                if (!entityFileData.IsEmpty)
                {
                    result[entitySchema.LogicalName] = entityFileData.ToList();

                    progress.Report(new ProgressEventArgs
                    {
                        Phase = MigrationPhase.Exporting,
                        Entity = entitySchema.LogicalName,
                        Message = $"Downloaded {entityFileData.Count} file(s) for {entitySchema.LogicalName}"
                    });
                }
            }

            _logger?.LogInformation("Downloaded {Count} file column data entries", downloadedFiles);
            return new Dictionary<string, IReadOnlyList<FileColumnData>>(result, StringComparer.OrdinalIgnoreCase);
        }

        private async Task<Dictionary<string, long>> GetEntityRecordCountsAsync(
            IReadOnlyList<EntitySchema> entities,
            ConcurrentBag<string> countFailures,
            CancellationToken cancellationToken)
        {
            var counts = new ConcurrentDictionary<string, long>(StringComparer.OrdinalIgnoreCase);

            await Parallel.ForEachAsync(
                entities,
                new ParallelOptions
                {
                    MaxDegreeOfParallelism = Math.Min(Environment.ProcessorCount, 8),
                    CancellationToken = cancellationToken
                },
                async (entity, ct) =>
                {
                    try
                    {
                        // C4: validate and escape values before interpolating into FetchXML.
                        ValidateLogicalName(entity.LogicalName, nameof(entity.LogicalName));
                        ValidateLogicalName(entity.PrimaryIdField, nameof(entity.PrimaryIdField));
                        var escapedEntity = SecurityElement.Escape(entity.LogicalName);
                        var escapedPk = SecurityElement.Escape(entity.PrimaryIdField);

                        // Acquire and release per query to comply with pool discipline.
                        await using var client = await _connectionPool.GetClientAsync(null, cancellationToken: ct).ConfigureAwait(false);

                        var fetchXml = $@"<fetch aggregate=""true""><entity name=""{escapedEntity}""><attribute name=""{escapedPk}"" alias=""cnt"" aggregate=""count""/></entity></fetch>";

                        var response = await client.RetrieveMultipleAsync(new FetchExpression(fetchXml)).ConfigureAwait(false);
                        var aliased = response.Entities.FirstOrDefault()?.GetAttributeValue<AliasedValue>("cnt");

                        if (aliased?.Value != null)
                        {
                            counts[entity.LogicalName] = Convert.ToInt64(aliased.Value);
                        }
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        // F1: surface at Warning level (not Debug) and record the failure so the
                        // caller can emit a WarningCollector entry. Entity will fall back to
                        // sequential export because recordCount=0 drops it below the partition threshold.
                        _logger?.LogWarning(ex,
                            "Failed to get record count for {Entity} — falling back to sequential export",
                            entity.LogicalName);
                        countFailures.Add(entity.LogicalName);
                    }
                }).ConfigureAwait(false);

            return new Dictionary<string, long>(counts, StringComparer.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Validates that a Dataverse logical name matches the expected shape.
        /// Backstop guard against malicious or malformed names being interpolated into FetchXML.
        /// </summary>
        private static readonly Regex LogicalNamePattern = new("^[a-z][a-z0-9_]*$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

        private static void ValidateLogicalName(string value, string argumentName)
        {
            if (string.IsNullOrEmpty(value) || !LogicalNamePattern.IsMatch(value))
            {
                throw new ArgumentException(
                    $"Invalid Dataverse logical name '{value}'. Must match ^[a-z][a-z0-9_]*$.",
                    argumentName);
            }
        }

        /// <summary>
        /// Determines the number of GUID range partitions to use for a single entity export.
        /// </summary>
        /// <param name="recordCount">Approximate record count for the entity.</param>
        /// <param name="options">Export options controlling parallelism.</param>
        /// <returns>1 for sequential export, or N for partitioned export.</returns>
        public static int DeterminePartitionCount(long recordCount, ExportOptions options)
        {
            if (options.MaxRecordsPerEntity.HasValue)
                return 1;
            if (options.PageLevelParallelism == 1)
                return 1;

            // Explicit partition count always honored (user override)
            if (options.PageLevelParallelism > 1)
                return options.PageLevelParallelism;

            // Auto mode: only partition above threshold
            if (options.PageLevelParallelismThreshold <= 0 || recordCount <= options.PageLevelParallelismThreshold)
                return 1;

            // Auto: scale partitions with entity size, capped at 16
            var auto = (int)(recordCount / options.PageLevelParallelismThreshold);
            return Math.Min(16, Math.Max(2, auto));
        }

        /// <summary>
        /// Adds GUID range filter conditions to FetchXML for partition-based export.
        /// </summary>
        /// <param name="fetchXml">Base FetchXML query.</param>
        /// <param name="primaryKeyField">Primary key field name for the entity.</param>
        /// <param name="partition">GUID range to filter by.</param>
        /// <returns>Modified FetchXML with partition filter conditions.</returns>
        public static string AddPartitionFilter(string fetchXml, string primaryKeyField, GuidRange partition)
        {
            if (partition.IsFull)
                return fetchXml;

            var doc = XDocument.Parse(fetchXml);
            var entity = doc.Root!.Element("entity")!;

            var filter = new XElement("filter", new XAttribute("type", "and"));

            if (partition.LowerBound.HasValue)
            {
                filter.Add(new XElement("condition",
                    new XAttribute("attribute", primaryKeyField),
                    new XAttribute("operator", "ge"),
                    new XAttribute("value", partition.LowerBound.Value.ToString())));
            }

            if (partition.UpperBound.HasValue)
            {
                filter.Add(new XElement("condition",
                    new XAttribute("attribute", primaryKeyField),
                    new XAttribute("operator", "lt"),
                    new XAttribute("value", partition.UpperBound.Value.ToString())));
            }

            entity.Add(filter);

            return doc.ToString(SaveOptions.DisableFormatting);
        }

        private string BuildFetchXml(EntitySchema entitySchema, int pageSize)
        {
            var fetch = new XElement("fetch",
                new XAttribute("count", pageSize),
                new XAttribute("returntotalrecordcount", "false"),
                new XElement("entity",
                    new XAttribute("name", entitySchema.LogicalName),
                    entitySchema.Fields.Select(f => new XElement("attribute",
                        new XAttribute("name", f.LogicalName)))));

            fetch.Element("entity")!.Add(SchemaFilter.Read(entitySchema));

            return fetch.ToString(SaveOptions.DisableFormatting);
        }

        /// <summary>
        /// Asked for one party column of an activity, Dataverse returns all of them. Those the schema does not name
        /// are not part of the export.
        /// </summary>
        private static IEnumerable<Entity> WithoutUnrequestedParties(IEnumerable<Entity> records, EntitySchema entitySchema)
        {
            var requested = entitySchema.Fields.Select(f => f.LogicalName).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var record in records)
            {
                foreach (var name in record.Attributes.Where(a => a.Value is EntityCollection && !requested.Contains(a.Key)).Select(a => a.Key).ToList())
                    record.Attributes.Remove(name);
                yield return record;
            }
        }

        internal const string NoConditionsSummary = "(filter — no conditions)";

        /// <summary>
        /// Summarizes a FetchXML filter into a human-readable description.
        /// Extracts attribute/operator/value from condition elements.
        /// Uses neutral separator since filters may mix AND/OR logic.
        /// </summary>
        public static string SummarizeFilter(string fetchXmlFilter)
        {
            try
            {
                var doc = XDocument.Parse($"<root>{fetchXmlFilter}</root>");
                var conditions = doc.Descendants("condition").ToList();

                if (conditions.Count == 0)
                    return NoConditionsSummary;

                var parts = conditions.Select(c =>
                {
                    var attr = c.Attribute("attribute")?.Value ?? "?";
                    var op = c.Attribute("operator")?.Value ?? "?";
                    var val = c.Attribute("value")?.Value;

                    // Check for child <value> elements (used by 'in', 'not-in' operators)
                    if (val == null)
                    {
                        var childValues = c.Elements("value").Select(v => v.Value).ToList();
                        if (childValues.Count == 1) val = childValues[0];
                        else if (childValues.Count > 1) val = string.Join(",", childValues);
                    }

                    return val != null ? $"{attr} {op} '{val}'" : $"{attr} {op}";
                }).ToList();

                // Cap at 3 conditions to keep output concise
                var summary = parts.Count <= 3
                    ? string.Join(", ", parts)
                    : string.Join(", ", parts.Take(3)) + $" (+{parts.Count - 3} more)";

                return summary;
            }
            catch (Exception)
            {
                // Best-effort summary — malformed XML should not break export
                return "(filter)";
            }
        }

        private string AddPaging(string fetchXml, int pageNumber, string? pagingCookie)
        {
            var doc = XDocument.Parse(fetchXml);
            var fetch = doc.Root!;

            fetch.SetAttributeValue("page", pageNumber);

            if (!string.IsNullOrEmpty(pagingCookie))
            {
                fetch.SetAttributeValue("paging-cookie", pagingCookie);
            }

            return doc.ToString(SaveOptions.DisableFormatting);
        }

        private class EntityExportResultWithData : EntityExportResult
        {
            public IReadOnlyList<Entity>? Records { get; set; }
        }
    }

    /// <summary>
    /// Standard warning codes for export operations.
    /// </summary>
    public static class ExportWarningCodes
    {
        /// <summary>Record count query failed, entity fell back to sequential export.</summary>
        public const string CountFailedSequentialFallback = "COUNT_FAILED_SEQUENTIAL_FALLBACK";
    }
}
