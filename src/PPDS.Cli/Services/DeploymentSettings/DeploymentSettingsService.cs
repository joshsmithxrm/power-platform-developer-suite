using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Services.ConnectionReferences;
using PPDS.Cli.Services.EnvironmentVariables;

namespace PPDS.Cli.Services.DeploymentSettings;

/// <summary>
/// Service for deployment settings file operations.
/// </summary>
public class DeploymentSettingsService : IDeploymentSettingsService
{
    private readonly IEnvironmentVariableService _envVarService;
    private readonly IConnectionReferenceService _connectionRefService;
    private readonly ILogger<DeploymentSettingsService> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="DeploymentSettingsService"/> class.
    /// </summary>
    public DeploymentSettingsService(
        IEnvironmentVariableService envVarService,
        IConnectionReferenceService connectionRefService,
        ILogger<DeploymentSettingsService> logger)
    {
        _envVarService = envVarService ?? throw new ArgumentNullException(nameof(envVarService));
        _connectionRefService = connectionRefService ?? throw new ArgumentNullException(nameof(connectionRefService));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <inheritdoc />
    public async Task<DeploymentSettingsFile> GenerateAsync(
        string solutionName,
        CancellationToken cancellationToken = default)
    {
        _logger.LogDebug("Generating deployment settings for solution '{Solution}'", solutionName);

        // Get current environment variables and connection references from the solution
        var envVarsResult = await _envVarService.ListAsync(solutionName: solutionName, cancellationToken: cancellationToken);
        var connectionRefsResult = await _connectionRefService.ListAsync(solutionName, cancellationToken: cancellationToken);
        var envVars = envVarsResult.Items;
        var connectionRefs = connectionRefsResult.Items;

        var secretCount = envVars.Count(ev => ev.Type == "Secret");
        var settings = new DeploymentSettingsFile
        {
            EnvironmentVariables = envVars
                .Where(ev => ev.Type != "Secret") // Don't include secrets in deployment settings
                .Select(ev => new EnvironmentVariableEntry
                {
                    SchemaName = ev.SchemaName,
                    Value = ev.CurrentValue ?? ev.DefaultValue ?? string.Empty
                })
                .OrderBy(ev => ev.SchemaName, StringComparer.Ordinal)
                .ToList(),

            ConnectionReferences = connectionRefs
                .Select(cr => new ConnectionReferenceEntry
                {
                    LogicalName = cr.LogicalName,
                    ConnectionId = cr.ConnectionId ?? string.Empty,
                    ConnectorId = cr.ConnectorId ?? string.Empty
                })
                .OrderBy(cr => cr.LogicalName, StringComparer.Ordinal)
                .ToList()
        };

        _logger.LogDebug(
            "Generated settings: {EnvVarCount} environment variables, {CRCount} connection references, {SecretCount} secrets excluded",
            settings.EnvironmentVariables.Count,
            settings.ConnectionReferences.Count,
            secretCount);

        return settings;
    }

    /// <inheritdoc />
    public async Task<DeploymentSettingsSyncResult> SyncAsync(
        string solutionName,
        DeploymentSettingsFile? existingSettings,
        CancellationToken cancellationToken = default)
    {
        _logger.LogDebug("Syncing deployment settings for solution '{Solution}'", solutionName);

        // Get current state from environment
        var currentEnvVarsResult = await _envVarService.ListAsync(solutionName: solutionName, cancellationToken: cancellationToken);
        var currentConnectionRefsResult = await _connectionRefService.ListAsync(solutionName, cancellationToken: cancellationToken);
        var currentEnvVars = currentEnvVarsResult.Items;
        var currentConnectionRefs = currentConnectionRefsResult.Items;

        // Dataverse names differ by more than letter case, so an entry typed in another case is the same entry.
        var currentEnvVarNames = currentEnvVars
            .Select(ev => ev.SchemaName)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var currentCRNames = currentConnectionRefs
            .Select(cr => cr.LogicalName)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var existingEnvVars = ByName(existingSettings?.EnvironmentVariables, ev => ev.SchemaName);
        var existingCRs = ByName(existingSettings?.ConnectionReferences, cr => cr.LogicalName);

        var hasEntries = existingEnvVars.Count + existingCRs.Count > 0;
        if (hasEntries
            && !existingEnvVars.Keys.Any(currentEnvVarNames.Contains)
            && !existingCRs.Keys.Any(currentCRNames.Contains))
        {
            throw new PpdsException(ErrorCodes.Validation.InvalidValue,
                "The settings file was not changed: nothing in it is in the chosen solution, so a sync would remove every entry. " +
                "Check the solution, or delete the file first to start again from this solution.");
        }

        // Process environment variables
        var secretCount = 0;

        var syncedEnvVars = new List<EnvironmentVariableEntry>();
        var evStats = new SyncStatisticsBuilder();

        foreach (var ev in currentEnvVars)
        {
            if (existingEnvVars.TryGetValue(ev.SchemaName, out var existing))
            {
                // Preserve existing value
                syncedEnvVars.Add(new EnvironmentVariableEntry
                {
                    SchemaName = ev.SchemaName,
                    Value = existing.Value
                });
                evStats.Preserved++;
            }
            else if (ev.Type == "Secret")
            {
                // A sync never adds a secret, but keeps an entry the file already has.
                secretCount++;
            }
            else
            {
                // New entry - use current environment value
                syncedEnvVars.Add(new EnvironmentVariableEntry
                {
                    SchemaName = ev.SchemaName,
                    Value = ev.CurrentValue ?? ev.DefaultValue ?? string.Empty
                });
                evStats.Added++;
            }
        }

        // Count removed entries
        evStats.Removed = existingEnvVars.Keys.Count(name => !currentEnvVarNames.Contains(name));

        // Process connection references
        var syncedCRs = new List<ConnectionReferenceEntry>();
        var crStats = new SyncStatisticsBuilder();

        foreach (var cr in currentConnectionRefs)
        {
            if (existingCRs.TryGetValue(cr.LogicalName, out var existing))
            {
                // Preserve existing values
                syncedCRs.Add(new ConnectionReferenceEntry
                {
                    LogicalName = cr.LogicalName,
                    ConnectionId = existing.ConnectionId,
                    ConnectorId = existing.ConnectorId
                });
                crStats.Preserved++;
            }
            else
            {
                // New entry - use current environment value
                syncedCRs.Add(new ConnectionReferenceEntry
                {
                    LogicalName = cr.LogicalName,
                    ConnectionId = cr.ConnectionId ?? string.Empty,
                    ConnectorId = cr.ConnectorId ?? string.Empty
                });
                crStats.Added++;
            }
        }

        // Count removed entries
        crStats.Removed = existingCRs.Keys.Count(name => !currentCRNames.Contains(name));

        // Sort for deterministic output
        var settings = new DeploymentSettingsFile
        {
            EnvironmentVariables = syncedEnvVars
                .OrderBy(ev => ev.SchemaName, StringComparer.Ordinal)
                .ToList(),
            ConnectionReferences = syncedCRs
                .OrderBy(cr => cr.LogicalName, StringComparer.Ordinal)
                .ToList()
        };

        _logger.LogDebug(
            "Sync complete - EnvVars: +{EVAdded} -{EVRemoved} ={EVPreserved}, CRs: +{CRAdded} -{CRRemoved} ={CRPreserved}, {SecretCount} secrets not added",
            evStats.Added, evStats.Removed, evStats.Preserved,
            crStats.Added, crStats.Removed, crStats.Preserved,
            secretCount);

        return new DeploymentSettingsSyncResult
        {
            Settings = settings,
            EnvironmentVariables = evStats.Build(),
            ConnectionReferences = crStats.Build()
        };
    }

    /// <summary>Indexes the file's entries, and refuses a name that is there twice rather than drop one of its values.</summary>
    private static Dictionary<string, T> ByName<T>(IEnumerable<T>? entries, Func<T, string> name)
    {
        var byName = new Dictionary<string, T>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in entries ?? [])
        {
            if (!byName.TryAdd(name(entry), entry))
                throw new PpdsException(ErrorCodes.Validation.InvalidValue,
                    $"The settings file was not changed: it lists '{name(entry)}' more than once. Remove the entry you do not want.");
        }
        return byName;
    }

    /// <inheritdoc />
    public async Task<DeploymentSettingsValidation> ValidateAsync(
        string solutionName,
        DeploymentSettingsFile settings,
        CancellationToken cancellationToken = default)
    {
        _logger.LogDebug("Validating deployment settings for solution '{Solution}'", solutionName);

        var issues = new List<ValidationIssue>();

        // Get current state from environment
        var currentEnvVarsResult = await _envVarService.ListAsync(solutionName: solutionName, cancellationToken: cancellationToken);
        var currentConnectionRefsResult = await _connectionRefService.ListAsync(solutionName, cancellationToken: cancellationToken);
        var currentEnvVars = currentEnvVarsResult.Items;
        var currentConnectionRefs = currentConnectionRefsResult.Items;

        var currentEnvVarNames = currentEnvVars
            .ToDictionary(ev => ev.SchemaName, ev => ev, StringComparer.Ordinal);
        var currentCRNames = currentConnectionRefs
            .ToDictionary(cr => cr.LogicalName, cr => cr, StringComparer.Ordinal);

        // Validate environment variables
        foreach (var ev in settings.EnvironmentVariables)
        {
            if (!currentEnvVarNames.TryGetValue(ev.SchemaName, out var current))
            {
                issues.Add(new ValidationIssue
                {
                    Severity = ValidationSeverity.Warning,
                    EntryType = "EnvironmentVariable",
                    Name = ev.SchemaName,
                    Message = "Not found in solution - entry will be ignored during import"
                });
            }
            else if (string.IsNullOrEmpty(ev.Value) && current.IsRequired)
            {
                issues.Add(new ValidationIssue
                {
                    Severity = ValidationSeverity.Error,
                    EntryType = "EnvironmentVariable",
                    Name = ev.SchemaName,
                    Message = "Required environment variable has empty value"
                });
            }
        }

        // Check for missing required environment variables
        foreach (var ev in currentEnvVars.Where(ev => ev.IsRequired && ev.Type != "Secret"))
        {
            if (!settings.EnvironmentVariables.Any(e =>
                string.Equals(e.SchemaName, ev.SchemaName, StringComparison.Ordinal)))
            {
                issues.Add(new ValidationIssue
                {
                    Severity = ValidationSeverity.Error,
                    EntryType = "EnvironmentVariable",
                    Name = ev.SchemaName,
                    Message = "Required environment variable missing from settings file"
                });
            }
        }

        // Validate connection references
        foreach (var cr in settings.ConnectionReferences)
        {
            if (!currentCRNames.ContainsKey(cr.LogicalName))
            {
                issues.Add(new ValidationIssue
                {
                    Severity = ValidationSeverity.Warning,
                    EntryType = "ConnectionReference",
                    Name = cr.LogicalName,
                    Message = "Not found in solution - entry will be ignored during import"
                });
            }
            else if (string.IsNullOrEmpty(cr.ConnectionId))
            {
                issues.Add(new ValidationIssue
                {
                    Severity = ValidationSeverity.Warning,
                    EntryType = "ConnectionReference",
                    Name = cr.LogicalName,
                    Message = "Missing ConnectionId - will prompt during import"
                });
            }
        }

        // Check for missing connection references
        foreach (var cr in currentConnectionRefs)
        {
            if (!settings.ConnectionReferences.Any(c =>
                string.Equals(c.LogicalName, cr.LogicalName, StringComparison.Ordinal)))
            {
                issues.Add(new ValidationIssue
                {
                    Severity = ValidationSeverity.Warning,
                    EntryType = "ConnectionReference",
                    Name = cr.LogicalName,
                    Message = "Connection reference missing from settings file - will prompt during import"
                });
            }
        }

        _logger.LogDebug("Validation complete: {IssueCount} issues found", issues.Count);

        return new DeploymentSettingsValidation { Issues = issues };
    }

    /// <summary>
    /// Helper to build sync statistics.
    /// </summary>
    private sealed class SyncStatisticsBuilder
    {
        public int Added { get; set; }
        public int Removed { get; set; }
        public int Preserved { get; set; }

        public SyncStatistics Build() => new()
        {
            Added = Added,
            Removed = Removed,
            Preserved = Preserved
        };
    }
}
