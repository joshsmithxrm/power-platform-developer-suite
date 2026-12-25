namespace PPDS.Cli.Infrastructure.Errors;

/// <summary>
/// Hierarchical error codes for structured error reporting.
/// Format: Category.Subcategory (e.g., "Auth.ProfileNotFound").
/// </summary>
/// <remarks>
/// <para>
/// These codes are designed for programmatic error handling by consumers
/// (VS Code extension, scripts, CI/CD pipelines). Use the hierarchical
/// format to enable both specific and category-level error matching.
/// </para>
/// <para>
/// <b>Category conventions:</b>
/// </para>
/// <list type="bullet">
/// <item>
/// <term><see cref="Auth"/> / <see cref="Profile"/></term>
/// <description>Authentication, authorization, and profile management
/// failures (token expiry, missing credentials, unknown profile).</description>
/// </item>
/// <item>
/// <term><see cref="Connection"/></term>
/// <description>Dataverse connectivity problems (network, throttling,
/// environment discovery, URL validation).</description>
/// </item>
/// <item>
/// <term><see cref="Validation"/></term>
/// <description>User-input validation — missing required fields, invalid
/// values, schema violations, disallowed paths or URL schemes.</description>
/// </item>
/// <item>
/// <term><see cref="Operation"/></term>
/// <description>Generic operation outcomes — not found, duplicate,
/// dependency missing, cancelled, timeout, partial failure.</description>
/// </item>
/// <item>
/// <term><see cref="Query"/></term>
/// <description>Query engine errors (SQL parsing, FetchXML, TDS endpoint,
/// DML safety guards, aggregation limits).</description>
/// </item>
/// <item>
/// <term><see cref="External"/> / <see cref="UpdateCheck"/></term>
/// <description>Failures in out-of-process calls to external services
/// (GitHub API, NuGet, <c>dotnet tool update</c>).</description>
/// </item>
/// <item>
/// <term>Domain categories (<see cref="Solution"/>, <see cref="Plugin"/>,
/// <see cref="ServiceEndpoint"/>, <see cref="CustomApi"/>,
/// <see cref="DataProvider"/>, <see cref="DataSource"/>,
/// <see cref="MetadataAuthoring"/>, <see cref="WebResource"/>)</term>
/// <description>Feature-specific validation/not-found/conflict errors.
/// Prefer a domain category when the failure is tightly coupled to a
/// specific Dataverse entity type.</description>
/// </item>
/// </list>
/// <para>
/// <b>Cross-project bridge (deferred to v1.1):</b>
/// <see cref="PPDS.Cli"/> defines these codes but <see cref="PPDS.Dataverse"/>
/// uses its own enum <c>BulkOperationErrorCode</c> for bulk-op failures. For
/// v1 they remain independent: <c>PPDS.Dataverse</c> throws its own exceptions
/// with <c>BulkOperationErrorCode</c> values, and service-layer code wraps
/// those in <see cref="PpdsException"/> using <see cref="Operation.PartialFailure"/>
/// or a more specific code as appropriate. v1.1 will bridge the two via a
/// static translation layer so callers see a single <see cref="ErrorCodes"/>
/// surface regardless of which project raised the error.
/// </para>
/// </remarks>
public static class ErrorCodes
{
    /// <summary>
    /// Profile management errors.
    /// </summary>
    public static class Profile
    {
        /// <summary>The requested profile was not found.</summary>
        public const string NotFound = "Profile.NotFound";

        /// <summary>No active profile is configured.</summary>
        public const string NoActiveProfile = "Profile.NoActiveProfile";

        /// <summary>Profile name is already in use.</summary>
        public const string NameInUse = "Profile.NameInUse";

        /// <summary>Profile name is invalid.</summary>
        public const string InvalidName = "Profile.InvalidName";

        /// <summary>
        /// A change to the profiles was refused and nothing was written: the profile it was made against was deleted or
        /// replaced by another profile by another PPDS process since this one read it (#1828). Running the command again
        /// reads the profiles as they are now.
        /// </summary>
        public const string ChangedElsewhere = PPDS.Auth.Profiles.ProfileConflictException.Code;

        /// <summary>
        /// The profiles lock (<c>profiles.json.lock</c>) could not be taken in time, usually because another PPDS command
        /// holds it; nothing was read or written (#1828). A local lock, not a connection: running the command again once
        /// the other command has finished succeeds.
        /// </summary>
        public const string Locked = PPDS.Auth.Profiles.ProfileStoreLockException.Code;
    }

    /// <summary>
    /// Authentication-related errors.
    /// </summary>
    public static class Auth
    {
        /// <summary>The requested profile was not found.</summary>
        public const string ProfileNotFound = "Auth.ProfileNotFound";

        /// <summary>Authentication token has expired.</summary>
        public const string Expired = "Auth.Expired";

        /// <summary>Invalid credentials were provided.</summary>
        public const string InvalidCredentials = "Auth.InvalidCredentials";

        /// <summary>Interactive sign-in was blocked by the host or environment.</summary>
        public const string InteractiveSignInBlocked = "Auth.InteractiveSignInBlocked";

        /// <summary>The saved token cache could not be read.</summary>
        public const string TokenCacheUnavailable = "Auth.TokenCacheUnavailable";

        /// <summary>The user signed in with another account than the profile's.</summary>
        public const string WrongAccount = "Auth.WrongAccount";

        /// <summary>Nobody finished the sign-in in the browser or with the device code in time.</summary>
        public const string SignInTimedOut = "Auth.SignInTimedOut";

        /// <summary>Some of the four sign-in variables are set and some are not.</summary>
        public const string IncompleteEnvironmentConfig = "Auth.IncompleteEnvironmentConfig";

        /// <summary>The sign-in variable for the environment does not hold an https address.</summary>
        public const string InvalidEnvironmentUrl = "Auth.InvalidEnvironmentUrl";

        /// <summary>The sign-in variable for the cloud names a cloud PPDS does not know.</summary>
        public const string InvalidCloud = "Auth.InvalidCloud";

        /// <summary>The operating system's credential store could not be used.</summary>
        public const string CredentialStoreFailure = "Auth.CredentialStoreFailure";

        /// <summary>User lacks required permissions.</summary>
        public const string InsufficientPermissions = "Auth.InsufficientPermissions";

        /// <summary>No active profile is configured.</summary>
        public const string NoActiveProfile = "Auth.NoActiveProfile";

        /// <summary>Profile name is already in use.</summary>
        public const string ProfileExists = "Auth.ProfileExists";

        /// <summary>Certificate file not found or invalid.</summary>
        public const string CertificateError = "Auth.CertificateError";
    }

    /// <summary>
    /// Connection-related errors.
    /// </summary>
    public static class Connection
    {
        /// <summary>Failed to establish connection.</summary>
        public const string Failed = "Connection.Failed";

        /// <summary>Request was throttled by service protection limits.</summary>
        public const string Throttled = "Connection.Throttled";

        /// <summary>Connection timed out.</summary>
        public const string Timeout = "Connection.Timeout";

        /// <summary>The specified environment was not found.</summary>
        public const string EnvironmentNotFound = "Connection.EnvironmentNotFound";

        /// <summary>Multiple environments matched the query.</summary>
        public const string AmbiguousEnvironment = "Connection.AmbiguousEnvironment";

        /// <summary>Environment URL is invalid or malformed.</summary>
        public const string InvalidEnvironmentUrl = "Connection.InvalidEnvironmentUrl";

        /// <summary>Environment discovery failed.</summary>
        public const string DiscoveryFailed = "Connection.DiscoveryFailed";
    }

    /// <summary>
    /// Validation-related errors.
    /// </summary>
    public static class Validation
    {
        /// <summary>A required field is missing.</summary>
        public const string RequiredField = "Validation.RequiredField";

        /// <summary>A field has an invalid value.</summary>
        public const string InvalidValue = "Validation.InvalidValue";

        /// <summary>The specified file was not found.</summary>
        public const string FileNotFound = "Validation.FileNotFound";

        /// <summary>The specified directory was not found.</summary>
        public const string DirectoryNotFound = "Validation.DirectoryNotFound";

        /// <summary>Schema validation failed.</summary>
        public const string SchemaInvalid = "Validation.SchemaInvalid";

        /// <summary>Invalid command-line argument combination.</summary>
        public const string InvalidArguments = "Validation.InvalidArguments";

        /// <summary>
        /// The <c>--key</c> of <c>data delete</c> or <c>data update</c> matches more than one record, so it does not name
        /// one record; nothing was changed (#1918).
        /// </summary>
        public const string KeyMatchesMultipleRecords = "Validation.KeyMatchesMultipleRecords";

        /// <summary>
        /// A role name (<c>roles assign</c>, <c>remove</c>, <c>show</c>) or a user's domain name matches more than one
        /// record, so it does not name one record; nothing was changed. The ids of the matches are in the exception's
        /// <c>matches</c> context entry (#1937).
        /// </summary>
        public const string NameMatchesMultipleRecords = "Validation.NameMatchesMultipleRecords";

        /// <summary>
        /// A file of record ids (<c>data delete --file</c>) cannot be read exactly as a list of the table's record ids: an
        /// unknown shape, a missing id column, an entry without the id or with a value that is not an id, or an id given
        /// twice. Nothing was read from or changed in Dataverse beyond the table's metadata (#1915).
        /// </summary>
        public const string RecordIdFileInvalid = "Validation.RecordIdFileInvalid";

        /// <summary>
        /// A value in a data archive (<c>data import</c>) is not in the fixed format of its column's type, such as
        /// <c>1,5</c> for a decimal column. The message names the table, the column and the record's position; the
        /// archive is refused before any record from it is written (#1943).
        /// </summary>
        public const string ArchiveValueInvalid = PPDS.Migration.Formats.ArchiveValueFormatException.Code;

        /// <summary>URL scheme is not permitted (only http/https may be opened externally).</summary>
        public const string InvalidUrlScheme = "Validation.InvalidUrlScheme";

        /// <summary>
        /// A user-supplied path resolved outside the allowed workspace root.
        /// Raised by RPC handlers and CLI commands that reject arbitrary filesystem access.
        /// </summary>
        public const string PathOutsideWorkspace = "Validation.PathOutsideWorkspace";

        /// <summary>
        /// The environments file holds a value PPDS cannot read (for example a type or protection that is not a
        /// member name) or is not valid JSON. The message names the file, the entry and the field (#1829).
        /// </summary>
        public const string EnvironmentConfigInvalid = PPDS.Auth.Profiles.EnvironmentConfigFileException.Code;

        /// <summary>
        /// A <c>--filter</c> of <c>data delete</c> or <c>data update</c> holds a part that FetchXML cannot express exactly
        /// (a function, arithmetic, a column compared with a column, NOT, a comparison with NULL, ...); nothing was read.
        /// </summary>
        public const string FilterNotSupported = "Validation.FilterNotSupported";

        /// <summary>
        /// The profiles file exists but cannot be read: it is empty, cut short, not valid JSON or not the profile format.
        /// The message names the file and says what to do; the file is left unchanged, never deleted (#2001).
        /// </summary>
        public const string ProfilesFileInvalid = PPDS.Auth.Profiles.ProfilesFileException.Code;

        /// <summary>
        /// A migration schema file, or the schema inside a data archive, holds a per-table or per-field setting
        /// (<c>importMode</c>, <c>disableplugins</c>, <c>etc</c>, <c>dateMode</c>) that PPDS cannot read exactly: a value
        /// that is not accepted, or a name that differs from the known one only by case. The message names the table,
        /// the attribute as written and the accepted values; nothing is exported or imported (#2081).
        /// </summary>
        public const string SchemaAttributeInvalid = PPDS.Migration.Formats.SchemaAttributeException.Code;
    }

    /// <summary>
    /// Operation-related errors.
    /// </summary>
    public static class Operation
    {
        /// <summary>The requested resource was not found.</summary>
        public const string NotFound = "Operation.NotFound";

        /// <summary>A duplicate resource was detected.</summary>
        public const string Duplicate = "Operation.Duplicate";

        /// <summary>A dependency is missing or invalid.</summary>
        public const string Dependency = "Operation.Dependency";

        /// <summary>Some items in a batch operation failed.</summary>
        public const string PartialFailure = "Operation.PartialFailure";

        /// <summary>The operation was cancelled.</summary>
        public const string Cancelled = "Operation.Cancelled";

        /// <summary>The command stopped waiting. What it waited for can still be running, so its outcome is unknown.</summary>
        public const string Timeout = "Operation.Timeout";

        /// <summary>A change was sent and Dataverse did not answer, so it may have been made.</summary>
        public const string WriteNotConfirmed = "Operation.WriteNotConfirmed";

        /// <summary>An internal error occurred.</summary>
        public const string Internal = "Operation.Internal";

        /// <summary>The operation is not supported.</summary>
        public const string NotSupported = "Operation.NotSupported";

        /// <summary>
        /// The client and the daemon speak different RPC protocol versions, or the client did not say which one
        /// it speaks (<c>daemon/hello</c>). The message says which side to update.
        /// </summary>
        public const string ProtocolMismatch = "Operation.ProtocolMismatch";

        /// <summary>A conflicting operation is already in progress.</summary>
        public const string InProgress = "Operation.InProgress";

        /// <summary>
        /// The records a <c>--filter</c> matches changed between the preview and the write, so nothing was written.
        /// </summary>
        public const string SelectionChanged = "Operation.SelectionChanged";

        /// <summary>
        /// The command asks before it goes on, and standard input is redirected, so nobody can answer. Nothing was
        /// changed. Exit code 11.
        /// </summary>
        public const string ConfirmationRequired = "Operation.ConfirmationRequired";

        /// <summary>A file could not be read or written: no permission, in use by another program, or no space left.</summary>
        public const string FileAccessFailed = "Operation.FileAccessFailed";
    }

    /// <summary>
    /// Errors of the <c>ppds data</c> commands.
    /// </summary>
    public static class Data
    {
        /// <summary>
        /// A data export failed: a table, relationship or file could not be read, or the output could not be
        /// written. No output file was written, and a file already at the output path was left unchanged.
        /// </summary>
        public const string ExportFailed = "Data.ExportFailed";

        /// <summary>The input file holds no records.</summary>
        public const string NoRecords = "Data.NoRecords";

        /// <summary>More records are affected than the limit the user gave allows. Nothing was written.</summary>
        public const string LimitExceeded = "Data.LimitExceeded";

        /// <summary>Columns of a CSV file could not be matched to columns of the table.</summary>
        public const string MappingIncomplete = "Data.MappingIncomplete";

        /// <summary>The mapping file does not say what to do with every column of the CSV file.</summary>
        public const string MappingInvalid = "Data.MappingInvalid";

        /// <summary>The mapping file has a format version this CLI cannot read.</summary>
        public const string MappingVersionNotSupported = "Data.MappingVersionNotSupported";

        /// <summary>A lookup value of a row matches no record.</summary>
        public const string LookupNotResolved = "Data.LookupNotResolved";

        /// <summary>A lookup value of a row matches several records.</summary>
        public const string LookupDuplicate = "Data.LookupDuplicate";

        /// <summary>Dataverse did not answer for the write of a row. Check the target before writing it again.</summary>
        public const string WriteUnconfirmed = "Data.WriteUnconfirmed";

        /// <summary>Dataverse refused a row.</summary>
        public const string RowRefused = "Data.RowRefused";
    }

    /// <summary>Errors of <c>flows enable</c> and <c>flows disable</c>.</summary>
    public static class Flow
    {
        /// <summary>More flows were selected than <c>--max-flows</c> allows; nothing was changed.</summary>
        public const string BatchLimitExceeded = "Flow.BatchLimitExceeded";

        /// <summary>At least one selected flow cannot be changed as it is; nothing was changed.</summary>
        public const string PreflightBlocked = "Flow.PreflightBlocked";

        /// <summary>The conditions for the change could not be read; nothing was changed.</summary>
        public const string PreflightFailed = "Flow.PreflightFailed";

        /// <summary>The session is read-only.</summary>
        public const string ReadOnly = "Flow.ReadOnly";

        /// <summary>The flow is not a component of the solution, or of any solution.</summary>
        public const string SolutionMembershipRequired = "Flow.SolutionMembershipRequired";

        /// <summary>The flows are not as they were in the dry run that <c>--expected-plan-hash</c> names; nothing was changed.</summary>
        public const string PlanChanged = "Flow.PlanChanged";

        /// <summary>A flow changed after the plan was made, so its change was not sent.</summary>
        public const string PreconditionChanged = "Flow.PreconditionChanged";

        /// <summary>The flow's current state is missing or unknown.</summary>
        public const string StateUnverified = "Flow.StateUnverified";

        /// <summary>The flow's connection references could not be read.</summary>
        public const string DependenciesUnverified = "Flow.DependenciesUnverified";

        /// <summary>A connection reference of the flow is missing, inactive or has no connection.</summary>
        public const string ConnectionReferenceBlocked = "Flow.ConnectionReferenceBlocked";

        /// <summary>Dataverse refused the change, or it failed before it was sent.</summary>
        public const string StateChangeFailed = "Flow.StateChangeFailed";

        /// <summary>The change was sent and not answered, so it is not known whether it happened.</summary>
        public const string OutcomeUnknown = "Flow.OutcomeUnknown";

        /// <summary>The change was accepted, and the new state could not be seen in time.</summary>
        public const string VerificationTimeout = "Flow.VerificationTimeout";

        /// <summary>The command was cancelled at this flow. Its message says whether the change had been sent.</summary>
        public const string Cancelled = "Flow.Cancelled";

        /// <summary>Not every selected flow was changed. The result of each flow says why.</summary>
        public const string Incomplete = "Flow.Incomplete";
    }

    /// <summary>Errors of <c>api request</c>.</summary>
    public static class Api
    {
        /// <summary>No sign-in could be obtained for the request, so it was not sent.</summary>
        public const string AuthFailed = "Api.AuthFailed";
    }

    /// <summary>
    /// Query-related errors.
    /// </summary>
    public static class Query
    {
        /// <summary>SQL parse error.</summary>
        public const string ParseError = "Query.ParseError";

        /// <summary>Invalid FetchXML syntax.</summary>
        public const string InvalidFetchXml = "Query.InvalidFetchXml";

        /// <summary>Query execution failed.</summary>
        public const string ExecutionFailed = "Query.ExecutionFailed";

        /// <summary>IntelliSense completion lookup failed.</summary>
        public const string CompletionFailed = "Query.CompletionFailed";

        /// <summary>SQL validation failed.</summary>
        public const string ValidationFailed = "Query.ValidationFailed";

        /// <summary>Dataverse cannot run the SQL: it writes, for example.</summary>
        public const string TdsIncompatible = "Query.TdsIncompatible";

        /// <summary>TDS Endpoint connection failed (endpoint may be disabled on environment).</summary>
        public const string TdsConnectionFailed = "Query.TdsConnectionFailed";

        /// <summary>
        /// The column metadata of the table a <c>data delete</c> or <c>data update</c> <c>--filter</c> names could not be
        /// read, so the filter's values cannot be checked against their columns' types; nothing was read or changed.
        /// </summary>
        public const string FilterMetadataUnavailable = "Query.FilterMetadataUnavailable";

        /// <summary>The query has more rows than were read, and the output cannot say so; no rows were written.</summary>
        public const string ResultIncomplete = "Query.ResultIncomplete";
    }

    /// <summary>
    /// External service errors.
    /// </summary>
    public static class External
    {
        /// <summary>GitHub API call failed.</summary>
        public const string GitHubApiError = "External.GitHubApiError";

        /// <summary>GitHub authentication failed.</summary>
        public const string GitHubAuthError = "External.GitHubAuthError";

        /// <summary>External service is unavailable.</summary>
        public const string ServiceUnavailable = "External.ServiceUnavailable";

        /// <summary>Dataverse refused the request. The message gives its reason.</summary>
        public const string DataverseRefused = "External.DataverseRefused";

        /// <summary>Dataverse refused the request because the user lacks a privilege. A new sign-in does not help.</summary>
        public const string MissingPrivilege = "External.MissingPrivilege";
    }

    /// <summary>
    /// Solution-related errors.
    /// </summary>
    public static class Solution
    {
        /// <summary>The requested solution was not found.</summary>
        public const string NotFound = "Solution.NotFound";

        /// <summary>Failed to list solutions from Dataverse.</summary>
        public const string ListFailed = "Solution.ListFailed";

        /// <summary>Failed to retrieve solution details from Dataverse.</summary>
        public const string GetFailed = "Solution.GetFailed";

        /// <summary>Failed to retrieve solution components from Dataverse.</summary>
        public const string GetComponentsFailed = "Solution.GetComponentsFailed";

        /// <summary>Failed to export the solution from Dataverse.</summary>
        public const string ExportFailed = "Solution.ExportFailed";

        /// <summary>Failed to import the solution into Dataverse.</summary>
        public const string ImportFailed = "Solution.ImportFailed";

        /// <summary>A solution import was sent, and it is not known whether the solution was imported.</summary>
        public const string ImportUnconfirmed = "Solution.ImportUnconfirmed";

        /// <summary>Failed to publish all customizations.</summary>
        public const string PublishFailed = "Solution.PublishFailed";
    }

    /// <summary>
    /// Plugin trace log errors.
    /// </summary>
    public static class PluginTrace
    {
        /// <summary>Failed to list plugin trace logs from Dataverse.</summary>
        public const string ListFailed = "PluginTrace.ListFailed";

        /// <summary>Failed to count plugin trace logs in Dataverse.</summary>
        public const string CountFailed = "PluginTrace.CountFailed";

        /// <summary>Failed to retrieve plugin trace log settings.</summary>
        public const string GetSettingsFailed = "PluginTrace.GetSettingsFailed";

        /// <summary>Failed to update plugin trace log settings.</summary>
        public const string SetSettingsFailed = "PluginTrace.SetSettingsFailed";

        /// <summary>A delete by filter listed a full page again and could delete none of it, so it stopped.</summary>
        public const string DeleteMadeNoProgress = "PluginTrace.DeleteMadeNoProgress";
    }

    /// <summary>
    /// Plugin-related errors.
    /// </summary>
    public static class Plugin
    {
        /// <summary>Plugin entity not found.</summary>
        public const string NotFound = "Plugin.NotFound";

        /// <summary>Target metadata does not permit the requested plugin field mutation.</summary>
        public const string FieldNotWritable = "Plugin.FieldNotWritable";

        /// <summary>Target field capability or the required current value could not be established.</summary>
        public const string FieldCapabilityUnknown = "Plugin.FieldCapabilityUnknown";

        /// <summary>The image changed after its update snapshot was read.</summary>
        public const string ImageUpdateConflict = "Plugin.ImageUpdateConflict";

        /// <summary>An acknowledged plugin update did not persist the requested value.</summary>
        public const string UpdateNotPersisted = "Plugin.UpdateNotPersisted";

        /// <summary>An acknowledged plugin update could not be verified by a fresh read.</summary>
        public const string VerificationFailed = "Plugin.VerificationFailed";

        /// <summary>The selected package does not contain the expected artifact identity.</summary>
        public const string PackageIdentityMismatch = "Plugin.PackageIdentityMismatch";

        /// <summary>A package identity observation changed before the planned mutation.</summary>
        public const string PackageIdentityChanged = "Plugin.PackageIdentityChanged";

        /// <summary>Assembly or package has no binary content.</summary>
        public const string NoContent = "Plugin.NoContent";

        /// <summary>Dataverse refused an uploaded assembly or package; the message gives its reason.</summary>
        public const string UploadRefused = "Plugin.UploadRefused";

        /// <summary>Package download failed or returned incomplete binary data.</summary>
        public const string DownloadFailed = "Plugin.DownloadFailed";

        /// <summary>Message does not support plugin images.</summary>
        public const string ImageNotSupported = "Plugin.ImageNotSupported";

        /// <summary>Entity has child components that must be removed first.</summary>
        public const string HasChildren = "Plugin.HasChildren";

        /// <summary>A hidden step, usually the one Dataverse makes for a Custom API, is in the way of an unregister. --cascade does not help.</summary>
        public const string HasHiddenSteps = "Plugin.HasHiddenSteps";

        /// <summary>Something else, for example a data provider or a workflow, uses the record to unregister or one of its plugin types. Nothing was deleted, and --cascade does not help.</summary>
        public const string InUse = "Plugin.InUse";

        /// <summary>Specified user for impersonation was not found.</summary>
        public const string UserNotFound = "Plugin.UserNotFound";

        /// <summary>No SDK message filter exists for the requested message/entity combination.</summary>
        public const string MessageFilterNotFound = "Plugin.MessageFilterNotFound";

        /// <summary>Failed to enable or disable a plugin processing step.</summary>
        public const string SetStateFailed = "Plugin.SetStateFailed";

        /// <summary>No plausible primary plugin assembly was found in a NuGet package.</summary>
        public const string PackageAssemblyNotFound = "Plugin.PackageAssemblyNotFound";

        /// <summary>Multiple plausible primary plugin assemblies were found in a NuGet package.</summary>
        public const string PackageAssemblyAmbiguous = "Plugin.PackageAssemblyAmbiguous";

        /// <summary>The configured assembly name does not match the inspected package assembly.</summary>
        public const string PackageAssemblyMismatch = "Plugin.PackageAssemblyMismatch";

        /// <summary>Dataverse did not expose the expected assembly after a package upload.</summary>
        public const string PackageAssemblyUnavailableAfterUpload = "Plugin.PackageAssemblyUnavailableAfterUpload";
    }

    /// <summary>
    /// Update check and self-update errors.
    /// </summary>
    public static class UpdateCheck
    {
        /// <summary>NuGet API query failed (network, timeout, non-2xx).</summary>
        public const string NetworkError = "UpdateCheck.NetworkError";

        /// <summary>Cache file is corrupt or unreadable.</summary>
        public const string CacheCorrupt = "UpdateCheck.CacheCorrupt";

        /// <summary>Cannot locate the dotnet runtime executable.</summary>
        public const string DotnetNotFound = "UpdateCheck.DotnetNotFound";

        /// <summary>The dotnet tool update process exited with non-zero.</summary>
        public const string UpdateFailed = "UpdateCheck.UpdateFailed";
    }

    /// <summary>
    /// Service endpoint operation errors.
    /// </summary>
    public static class ServiceEndpoint
    {
        /// <summary>Service endpoint not found by ID or name.</summary>
        public const string NotFound = "ServiceEndpoint.NotFound";

        /// <summary>Service endpoint name is already in use.</summary>
        public const string NameInUse = "ServiceEndpoint.NameInUse";

        /// <summary>Input validation failed (URL, SAS key length, namespace format, etc.).</summary>
        public const string ValidationFailed = "ServiceEndpoint.ValidationFailed";

        /// <summary>Service endpoint has dependent step registrations that must be removed first.</summary>
        public const string HasDependents = "ServiceEndpoint.HasDependents";
    }

    /// <summary>
    /// Custom API operation errors.
    /// </summary>
    public static class CustomApi
    {
        /// <summary>Custom API not found by ID or unique name.</summary>
        public const string NotFound = "CustomApi.NotFound";

        /// <summary>Custom API unique name is already in use.</summary>
        public const string NameInUse = "CustomApi.NameInUse";

        /// <summary>Input validation failed (binding type, bound entity, parameter type, etc.).</summary>
        public const string ValidationFailed = "CustomApi.ValidationFailed";

        /// <summary>Custom API has parameters/properties that must be removed first (use --cascade).</summary>
        public const string HasDependents = "CustomApi.HasDependents";

        /// <summary>Parameter or response property not found by ID.</summary>
        public const string ParameterNotFound = "CustomApi.ParameterNotFound";

        /// <summary>Plugin type not found by name.</summary>
        public const string PluginTypeNotFound = "CustomApi.PluginTypeNotFound";
    }

    /// <summary>
    /// Data provider operation errors.
    /// </summary>
    public static class DataProvider
    {
        /// <summary>Data provider not found by ID or name.</summary>
        public const string NotFound = "DataProvider.NotFound";

        /// <summary>Input validation failed (name, data source, plugin type, etc.).</summary>
        public const string ValidationFailed = "DataProvider.ValidationFailed";
    }

    /// <summary>
    /// Data source operation errors.
    /// </summary>
    public static class DataSource
    {
        /// <summary>Data source not found by ID or name.</summary>
        public const string NotFound = "DataSource.NotFound";

        /// <summary>Data source has dependent data providers that must be removed first.</summary>
        public const string HasDependents = "DataSource.HasDependents";
    }

    /// <summary>
    /// Metadata authoring errors.
    /// </summary>
    public static class MetadataAuthoring
    {
        /// <summary>Metadata authoring validation failed (schema name, required fields, constraints).</summary>
        public const string ValidationFailed = "MetadataAuthoring.ValidationFailed";

        /// <summary>A general metadata authoring operation failed.</summary>
        public const string OperationFailed = "MetadataAuthoring.OperationFailed";

        /// <summary>A --label selector matched more than one option; the target is ambiguous and must be disambiguated with --value.</summary>
        public const string AmbiguousOptionLabel = "MetadataAuthoring.AmbiguousOptionLabel";

        /// <summary>The components that depend on the one to delete could not all be read, so nothing was deleted.</summary>
        public const string DependencyCheckIncomplete = "MetadataAuthoring.DependencyCheckIncomplete";

        /// <summary>Schema name is invalid (must start with letter, alphanumeric + underscore only).</summary>
        public const string InvalidSchemaName = PPDS.Dataverse.Metadata.Authoring.MetadataErrorCodes.InvalidSchemaName;

        /// <summary>Schema name does not start with the expected publisher prefix.</summary>
        public const string InvalidPrefix = PPDS.Dataverse.Metadata.Authoring.MetadataErrorCodes.InvalidPrefix;

        /// <summary>Key attribute count is outside the allowed range (1-16).</summary>
        public const string InvalidKeyAttributeCount = PPDS.Dataverse.Metadata.Authoring.MetadataErrorCodes.InvalidKeyAttributeCount;

        /// <summary>Duplicate option values detected within a single option set.</summary>
        public const string DuplicateOptionValue = PPDS.Dataverse.Metadata.Authoring.MetadataErrorCodes.DuplicateOptionValue;

        /// <summary>The referenced entity was not found.</summary>
        public const string EntityNotFound = PPDS.Dataverse.Metadata.Authoring.MetadataErrorCodes.EntityNotFound;

        /// <summary>Lookup columns must be created via a relationship, not directly.</summary>
        public const string UseRelationshipForLookup = PPDS.Dataverse.Metadata.Authoring.MetadataErrorCodes.UseRelationshipForLookup;

        /// <summary>The maximum number of alternate keys per entity has been reached.</summary>
        public const string KeyLimitExceeded = PPDS.Dataverse.Metadata.Authoring.MetadataErrorCodes.KeyLimitExceeded;

        /// <summary>One or more key attributes are invalid for alternate key use.</summary>
        public const string InvalidKeyAttribute = PPDS.Dataverse.Metadata.Authoring.MetadataErrorCodes.InvalidKeyAttribute;

        /// <summary>A component with the same schema name already exists.</summary>
        public const string DuplicateSchemaName = PPDS.Dataverse.Metadata.Authoring.MetadataErrorCodes.DuplicateSchemaName;

        /// <summary>Cannot delete a managed component.</summary>
        public const string CannotDeleteManaged = PPDS.Dataverse.Metadata.Authoring.MetadataErrorCodes.CannotDeleteManaged;

        /// <summary>Deletion is blocked by existing dependencies.</summary>
        public const string DependencyConflict = PPDS.Dataverse.Metadata.Authoring.MetadataErrorCodes.DependencyConflict;

        /// <summary>The targeted status reason or local option was not found by value or label.</summary>
        public const string OptionNotFound = PPDS.Dataverse.Metadata.Authoring.MetadataErrorCodes.OptionNotFound;

        /// <summary>
        /// A Dataverse SDK request failed with an unexpected error. This makes no statement about whether a write was
        /// applied: for a write that was sent and not answered the message says the outcome is unknown and how to check it.
        /// </summary>
        public const string SdkOperationFailed = PPDS.Dataverse.Metadata.Authoring.MetadataErrorCodes.SdkOperationFailed;

        /// <summary>
        /// The write request returned success, but a follow-up confirmation (for example the stored option colour) failed
        /// or disagreed. The message states what was written and that publication was not attempted when it was requested.
        /// </summary>
        public const string WriteNotConfirmed = PPDS.Dataverse.Metadata.Authoring.MetadataErrorCodes.WriteNotConfirmed;

        /// <summary>
        /// The write was committed (and its labels confirmed, when labels were sent), but the publication requested with it
        /// was cancelled: whether it was published is unknown when the publish request had been sent, and it is not published
        /// when the cancellation came first. The message states what was written, which of the two applies, and the publish
        /// command that completes it.
        /// </summary>
        public const string PublishNotCompleted = PPDS.Dataverse.Metadata.Authoring.MetadataErrorCodes.PublishNotCompleted;
    }

    /// <summary>
    /// Web resource operation errors.
    /// </summary>
    public static class WebResource
    {
        /// <summary>Web resource not found by ID.</summary>
        public const string NotFound = "WebResource.NotFound";

        /// <summary>A web resource with the requested name already exists.</summary>
        public const string AlreadyExists = "WebResource.AlreadyExists";

        /// <summary>The web resource is not text that PPDS can read or edit: it is binary (PNG/JPG/GIF/ICO/XAP), or not valid UTF-8.</summary>
        public const string NotEditable = "WebResource.NotEditable";

        /// <summary>Content conflict — server version has changed since last fetch.</summary>
        public const string Conflict = "WebResource.Conflict";

        /// <summary>Publish failed for one or more web resources.</summary>
        public const string PublishFailed = "WebResource.PublishFailed";

        /// <summary>Multiple web resources matched a partial name.</summary>
        public const string Ambiguous = "WebResource.Ambiguous";
    }

    /// <summary>
    /// View (savedquery) management errors.
    /// </summary>
    public static class View
    {
        /// <summary>No savedqueries record matches entity + name.</summary>
        public const string NotFound = "View.NotFound";

        /// <summary>Multiple records match the view name.</summary>
        public const string Ambiguous = "View.Ambiguous";

        /// <summary>Attribute not present in layoutxml.</summary>
        public const string ColumnNotFound = "View.ColumnNotFound";

        /// <summary>--via-relationship attribute not found in entity metadata.</summary>
        public const string RelationshipNotFound = "View.RelationshipNotFound";

        /// <summary>Dataverse query for savedqueries failed.</summary>
        public const string ListFailed = "View.ListFailed";

        /// <summary>Retrieve of view record failed.</summary>
        public const string GetFailed = "View.GetFailed";

        /// <summary>PATCH to savedqueries failed.</summary>
        public const string UpdateFailed = "View.UpdateFailed";

        /// <summary>The draft could not be updated with its original row version.</summary>
        public const string StaleDraft = "View.StaleDraft";

        /// <summary>Dataverse rejected an XML write to a managed view, which may be locked.</summary>
        public const string ManagedComponentNotEditable = "View.ManagedComponentNotEditable";

        /// <summary>The accepted write's draft does not match the requested XML or the record is missing.</summary>
        public const string UpdateNotPersisted = "View.UpdateNotPersisted";

        /// <summary>The write was accepted but draft read-back was unavailable.</summary>
        public const string VerificationFailed = "View.VerificationFailed";

        /// <summary>PublishXmlRequest failed.</summary>
        public const string PublishFailed = "View.PublishFailed";

        /// <summary>AddSolutionComponentRequest failed.</summary>
        public const string AddToSolutionFailed = "View.AddToSolutionFailed";

        /// <summary>View has no layoutxml and cannot be modified (e.g. system-generated "My" views).</summary>
        public const string NoLayout = "View.NoLayout";

        /// <summary>Find columns are nested in an ordinary filter or sit on a related table, so a filter command cannot change one kind alone.</summary>
        public const string FilterKindsMixed = "View.FilterKindsMixed";

        /// <summary>Find columns were given for a view that is not a Quick Find view.</summary>
        public const string NotQuickFind = "View.NotQuickFind";
    }

    /// <summary>
    /// Safety-guard errors (e.g., refused mutations during shakedown).
    /// </summary>
    public static class Safety
    {
        /// <summary>A mutation was refused because a shakedown session is active.
        /// Bypass: unset PPDS_SHAKEDOWN and/or remove .claude/state/shakedown-active.json.</summary>
        public const string ShakedownActive = "Safety.ShakedownActive";
    }
}
