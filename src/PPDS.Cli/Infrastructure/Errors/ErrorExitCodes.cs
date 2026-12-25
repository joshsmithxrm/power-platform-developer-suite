using PPDS.Auth;
using PPDS.Cli.Services.Environment;
using PPDS.Cli.Services.Forms;
using PPDS.Cli.Services.ModelDrivenApps;
using PPDS.Dataverse.Metadata.Authoring;

namespace PPDS.Cli.Infrastructure.Errors;

/// <summary>
/// The exit code of each error code (#1672). A command that ends with an error exits with the code this table gives for
/// it, so the two can never say different things. Every error code has a row; a test fails when one is missing.
/// </summary>
/// <remarks>
/// The website's page of exit and error codes is written from this table (<c>ExitCodeContractTests</c>). Within a major
/// version a row does not change (rule 3.6 of docs/VERSIONING.md).
/// </remarks>
public static class ErrorExitCodes
{
    /// <summary>
    /// The key in <see cref="Exception.Data"/> under which PPDS.Auth, PPDS.Dataverse and PPDS.Migration, which do not
    /// know the CLI's exceptions, say which error code a failure has.
    /// </summary>
    public const string DataKey = "PPDS.ErrorCode";

    /// <summary>Each error code with its exit code.</summary>
    public static IReadOnlyDictionary<string, int> All { get; } = new (int ExitCode, string[] ErrorCodes)[]
    {
        (ExitCodes.PartialSuccess, [ErrorCodes.Operation.PartialFailure]),

        // The operation failed, and no other exit code says more.
        (ExitCodes.Failure,
        [
            ErrorCodes.Operation.Cancelled, ErrorCodes.Operation.Internal, ErrorCodes.Operation.NotSupported,
            ErrorCodes.Operation.ProtocolMismatch, ErrorCodes.Operation.FileAccessFailed,
            ErrorCodes.Data.ExportFailed, ErrorCodes.Data.RowRefused, ErrorCodes.Data.LookupNotResolved, ErrorCodes.Data.LookupDuplicate,
            ErrorCodes.Query.ExecutionFailed, ErrorCodes.Query.CompletionFailed, ErrorCodes.Query.FilterMetadataUnavailable, ErrorCodes.Query.ResultIncomplete,
            ErrorCodes.External.DataverseRefused, ErrorCodes.External.GitHubApiError,
            ErrorCodes.Solution.ListFailed, ErrorCodes.Solution.GetFailed, ErrorCodes.Solution.GetComponentsFailed,
            ErrorCodes.Solution.ExportFailed, ErrorCodes.Solution.ImportFailed, ErrorCodes.Solution.PublishFailed,
            ErrorCodes.PluginTrace.ListFailed, ErrorCodes.PluginTrace.CountFailed, ErrorCodes.PluginTrace.GetSettingsFailed,
            ErrorCodes.PluginTrace.SetSettingsFailed, ErrorCodes.PluginTrace.DeleteMadeNoProgress,
            ErrorCodes.Plugin.FieldCapabilityUnknown, ErrorCodes.Plugin.UpdateNotPersisted, ErrorCodes.Plugin.UploadRefused,
            ErrorCodes.Plugin.DownloadFailed, ErrorCodes.Plugin.SetStateFailed, ErrorCodes.Plugin.PackageAssemblyUnavailableAfterUpload,
            ErrorCodes.UpdateCheck.CacheCorrupt, ErrorCodes.UpdateCheck.DotnetNotFound, ErrorCodes.UpdateCheck.UpdateFailed,
            ErrorCodes.MetadataAuthoring.OperationFailed, MetadataErrorCodes.SdkOperationFailed,
            ErrorCodes.WebResource.PublishFailed,
            ErrorCodes.View.ListFailed, ErrorCodes.View.GetFailed, ErrorCodes.View.UpdateFailed, ErrorCodes.View.UpdateNotPersisted,
            ErrorCodes.View.PublishFailed, ErrorCodes.View.AddToSolutionFailed,
            FormErrorCodes.RepairFailed, FormErrorCodes.RepairWriteRejected, FormErrorCodes.SolutionAssociationFailed, FormErrorCodes.PublicationFailed,
            ModelDrivenAppErrorCodes.ListFailed, ModelDrivenAppErrorCodes.GetFailed, ModelDrivenAppErrorCodes.UpdateFailed,
            ErrorCodes.Flow.Cancelled, ErrorCodes.Flow.Incomplete, ErrorCodes.Flow.PreflightFailed, ErrorCodes.Flow.StateChangeFailed,
            EnvironmentConfirmationErrorCodes.Unresolved, EnvironmentConfirmationErrorCodes.PolicyUnavailable,
        ]),

        // What was typed, or a file that was named, cannot be used as it is.
        (ExitCodes.InvalidArguments,
        [
            ErrorCodes.Validation.RequiredField, ErrorCodes.Validation.InvalidValue, ErrorCodes.Validation.InvalidArguments,
            ErrorCodes.Validation.SchemaInvalid, ErrorCodes.Validation.SchemaAttributeInvalid, ErrorCodes.Validation.ArchiveValueInvalid,
            ErrorCodes.Validation.KeyMatchesMultipleRecords, ErrorCodes.Validation.NameMatchesMultipleRecords, ErrorCodes.Validation.RecordIdFileInvalid,
            ErrorCodes.Validation.InvalidUrlScheme, ErrorCodes.Validation.PathOutsideWorkspace, ErrorCodes.Validation.FilterNotSupported,
            ErrorCodes.Validation.EnvironmentConfigInvalid, ErrorCodes.Validation.ProfilesFileInvalid,
            EnvironmentConfirmationErrorCodes.InvalidUrl,
            ErrorCodes.Profile.InvalidName,
            ErrorCodes.Connection.AmbiguousEnvironment, ErrorCodes.Connection.InvalidEnvironmentUrl, AuthErrorCodes.EnvironmentAmbiguous,
            ErrorCodes.Query.ParseError, ErrorCodes.Query.InvalidFetchXml, ErrorCodes.Query.ValidationFailed, ErrorCodes.Query.TdsIncompatible,
            ErrorCodes.Plugin.NoContent, ErrorCodes.Plugin.ImageNotSupported, ErrorCodes.Plugin.PackageAssemblyAmbiguous,
            ErrorCodes.ServiceEndpoint.ValidationFailed, ErrorCodes.CustomApi.ValidationFailed, ErrorCodes.DataProvider.ValidationFailed,
            ErrorCodes.MetadataAuthoring.ValidationFailed, ErrorCodes.MetadataAuthoring.AmbiguousOptionLabel,
            MetadataErrorCodes.InvalidSchemaName, MetadataErrorCodes.InvalidPrefix, MetadataErrorCodes.InvalidKeyAttributeCount,
            MetadataErrorCodes.InvalidKeyAttribute, MetadataErrorCodes.DuplicateOptionValue, MetadataErrorCodes.UseRelationshipForLookup,
            ErrorCodes.WebResource.NotEditable, ErrorCodes.WebResource.Ambiguous,
            ErrorCodes.View.Ambiguous,
            FormErrorCodes.AmbiguousForm, FormErrorCodes.AmbiguousElement, FormErrorCodes.AmbiguousField, FormErrorCodes.InvalidFieldOrder,
            FormErrorCodes.InvalidMaxRows, FormErrorCodes.InvalidFormXml, FormErrorCodes.DuplicateGuid,
            FormErrorCodes.UnsupportedColumnType, FormErrorCodes.UnsupportedLayout,
            ModelDrivenAppErrorCodes.InvalidArguments, ModelDrivenAppErrorCodes.InvalidSitemapXml, ModelDrivenAppErrorCodes.SitemapNodeAmbiguous,
            ModelDrivenAppErrorCodes.AppAmbiguous, ModelDrivenAppErrorCodes.ComponentAmbiguous, ModelDrivenAppErrorCodes.CopilotAmbiguous,
        ]),

        // Dataverse or another service was not reached, or did not answer in time.
        (ExitCodes.ConnectionError,
        [
            ErrorCodes.Connection.Failed, ErrorCodes.Connection.Throttled, ErrorCodes.Connection.Timeout, ErrorCodes.Connection.DiscoveryFailed,
            ErrorCodes.External.ServiceUnavailable, AuthErrorCodes.BapApiTimeout, ErrorCodes.UpdateCheck.NetworkError, ErrorCodes.Query.TdsConnectionFailed,
        ]),

        (ExitCodes.AuthError,
        [
            ErrorCodes.Auth.NoActiveProfile, ErrorCodes.Profile.NoActiveProfile,
            ErrorCodes.Auth.Expired, ErrorCodes.Auth.InvalidCredentials, ErrorCodes.Auth.InsufficientPermissions, ErrorCodes.Auth.CertificateError,
            ErrorCodes.Auth.InteractiveSignInBlocked, ErrorCodes.Auth.TokenCacheUnavailable, ErrorCodes.Auth.WrongAccount, ErrorCodes.Auth.SignInTimedOut,
            ErrorCodes.Auth.IncompleteEnvironmentConfig, ErrorCodes.Auth.InvalidEnvironmentUrl, ErrorCodes.Auth.InvalidCloud, ErrorCodes.Auth.CredentialStoreFailure,
            AuthErrorCodes.BapApiForbidden, AuthErrorCodes.BapApiUnauthorized, AuthErrorCodes.BapApiError,
            ErrorCodes.External.GitHubAuthError, ErrorCodes.Api.AuthFailed,
        ]),

        // Something that was named does not exist.
        (ExitCodes.NotFoundError,
        [
            ErrorCodes.Operation.NotFound, ErrorCodes.Validation.FileNotFound, ErrorCodes.Validation.DirectoryNotFound,
            ErrorCodes.Profile.NotFound, ErrorCodes.Auth.ProfileNotFound, ErrorCodes.Connection.EnvironmentNotFound, AuthErrorCodes.EnvironmentNotFound,
            ErrorCodes.Solution.NotFound,
            ErrorCodes.Plugin.NotFound, ErrorCodes.Plugin.UserNotFound, ErrorCodes.Plugin.MessageFilterNotFound, ErrorCodes.Plugin.PackageAssemblyNotFound,
            ErrorCodes.ServiceEndpoint.NotFound, ErrorCodes.CustomApi.NotFound, ErrorCodes.CustomApi.ParameterNotFound, ErrorCodes.CustomApi.PluginTypeNotFound,
            ErrorCodes.DataProvider.NotFound, ErrorCodes.DataSource.NotFound,
            MetadataErrorCodes.EntityNotFound, MetadataErrorCodes.OptionNotFound,
            ErrorCodes.WebResource.NotFound, ErrorCodes.View.NotFound, ErrorCodes.View.ColumnNotFound, ErrorCodes.View.RelationshipNotFound,
            FormErrorCodes.EntityNotFound, FormErrorCodes.FormNotFound, FormErrorCodes.TabNotFound, FormErrorCodes.SectionNotFound,
            FormErrorCodes.ColumnNotFound, FormErrorCodes.ViewNotFound, FormErrorCodes.FieldNotInSection,
            ModelDrivenAppErrorCodes.AppNotFound, ModelDrivenAppErrorCodes.EntityNotFound, ModelDrivenAppErrorCodes.SolutionNotFound,
            ModelDrivenAppErrorCodes.ComponentNotFound, ModelDrivenAppErrorCodes.EntityNotInApp,
            ModelDrivenAppErrorCodes.CopilotNotFound, ModelDrivenAppErrorCodes.CopilotNotInApp,
        ]),

        (ExitCodes.MappingRequired, [ErrorCodes.Data.MappingIncomplete]),

        // The input was read, and what it selects or describes did not pass a check.
        (ExitCodes.ValidationError,
        [
            ErrorCodes.Data.MappingInvalid, ErrorCodes.Data.MappingVersionNotSupported, ErrorCodes.Data.NoRecords, ErrorCodes.Data.LimitExceeded,
        ]),

        // Not allowed, whatever the input is.
        (ExitCodes.Forbidden,
        [
            EnvironmentConfirmationErrorCodes.ReadOnly, EnvironmentConfirmationErrorCodes.ProtectionLoweringRefused, ErrorCodes.Flow.ReadOnly,
            ErrorCodes.Safety.ShakedownActive, ErrorCodes.External.MissingPrivilege,
            MetadataErrorCodes.CannotDeleteManaged, ErrorCodes.View.ManagedComponentNotEditable, FormErrorCodes.FormNotCustomizable,
        ]),

        // What is there now is in the way.
        (ExitCodes.PreconditionFailed,
        [
            ErrorCodes.Operation.Duplicate, ErrorCodes.Operation.Dependency, ErrorCodes.Operation.InProgress, ErrorCodes.Operation.SelectionChanged,
            ErrorCodes.Profile.NameInUse, ErrorCodes.Profile.ChangedElsewhere, ErrorCodes.Profile.Locked, ErrorCodes.Auth.ProfileExists,
            ErrorCodes.Plugin.HasChildren, ErrorCodes.Plugin.HasHiddenSteps, ErrorCodes.Plugin.InUse, ErrorCodes.Plugin.FieldNotWritable,
            ErrorCodes.Plugin.ImageUpdateConflict, ErrorCodes.Plugin.PackageIdentityMismatch, ErrorCodes.Plugin.PackageIdentityChanged,
            ErrorCodes.Plugin.PackageAssemblyMismatch,
            ErrorCodes.ServiceEndpoint.NameInUse, ErrorCodes.ServiceEndpoint.HasDependents,
            ErrorCodes.CustomApi.NameInUse, ErrorCodes.CustomApi.HasDependents, ErrorCodes.DataSource.HasDependents,
            MetadataErrorCodes.DuplicateSchemaName, MetadataErrorCodes.DependencyConflict, MetadataErrorCodes.KeyLimitExceeded,
            ErrorCodes.WebResource.AlreadyExists, ErrorCodes.WebResource.Conflict,
            ErrorCodes.View.StaleDraft, ErrorCodes.View.NoLayout, ErrorCodes.View.FilterKindsMixed, ErrorCodes.View.NotQuickFind,
            FormErrorCodes.StaleDraft, FormErrorCodes.FieldAlreadyInTarget,
            FormErrorCodes.DuplicateTabName, FormErrorCodes.DuplicateSectionName, FormErrorCodes.DuplicateSubgridName,
            ModelDrivenAppErrorCodes.StaleDraft, ModelDrivenAppErrorCodes.EntityAlreadyInApp,
            ModelDrivenAppErrorCodes.CopilotAlreadyInApp, ModelDrivenAppErrorCodes.CopilotAppUnsupported,
            ErrorCodes.Flow.BatchLimitExceeded, ErrorCodes.Flow.PreflightBlocked, ErrorCodes.Flow.PlanChanged, ErrorCodes.Flow.PreconditionChanged,
            ErrorCodes.Flow.SolutionMembershipRequired, ErrorCodes.Flow.ConnectionReferenceBlocked,
            ErrorCodes.Flow.DependenciesUnverified, ErrorCodes.Flow.StateUnverified,
        ]),

        (ExitCodes.ConfirmationRequired,
        [
            ErrorCodes.Operation.ConfirmationRequired,
            EnvironmentConfirmationErrorCodes.Required, EnvironmentConfirmationErrorCodes.TargetMismatch,
            EnvironmentConfirmationErrorCodes.ProtectionLoweringConfirmationRequired,
        ]),

        // The command ran and cannot say how it ended: a check that was not completed, or a write that was not confirmed.
        (ExitCodes.Incomplete,
        [
            ErrorCodes.Operation.Timeout, ErrorCodes.Data.WriteUnconfirmed, ErrorCodes.Operation.WriteNotConfirmed, ErrorCodes.Solution.ImportUnconfirmed,
            ErrorCodes.Plugin.VerificationFailed, ErrorCodes.View.VerificationFailed,
            ErrorCodes.MetadataAuthoring.DependencyCheckIncomplete, MetadataErrorCodes.WriteNotConfirmed, MetadataErrorCodes.PublishNotCompleted,
            FormErrorCodes.RepairWriteOutcomeUnknown, FormErrorCodes.RepairNotVerified,
            ErrorCodes.Flow.OutcomeUnknown, ErrorCodes.Flow.VerificationTimeout,
        ]),
    }
    .SelectMany(group => group.ErrorCodes, (group, code) => (Code: code, group.ExitCode))
    .ToDictionary(row => row.Code, row => row.ExitCode, StringComparer.Ordinal);

    /// <summary>The exit code of an error code; <see cref="ExitCodes.Failure"/> for a code the table does not hold.</summary>
    public static int Of(string errorCode) => All.TryGetValue(errorCode, out var exitCode) ? exitCode : ExitCodes.Failure;
}
