---
title: Exit codes and error codes
description: The exit code of each PPDS CLI error, and what each one means for a script.
sidebar_position: 6
---

# Exit codes and error codes

A command that fails says why with an error code, such as `Plugin.HasChildren`, and ends with an exit code. The error code decides the exit code, so a script can test either one. With `--output-format Json` the error code is `error.code` in the output. In text output it is shown only for some errors, so use JSON to read it.

This page describes PPDS 2.0. Within a major version, an error code keeps its exit code.

## What an exit code means

| Exit code | Meaning | What to do |
|---|---|---|
| 0 | It worked. | |
| 1 | Some of the work was done and some was not, or a comparison found differences. | Read the output for what failed or differs. |
| 2 | It failed, and no other exit code says more. | Read the error. |
| 3 | An argument, or a file you named, cannot be used as it is. Nothing was changed in Dataverse. | Correct the command line or the file. |
| 4 | Dataverse or another service was not reached, did not answer in time, or asked PPDS to slow down. | Try again later. If the command writes, look at the environment first. |
| 5 | You are not signed in, the sign-in was refused, or the sign-in variables are incomplete or wrong. | Check the profile with `ppds auth who`. |
| 6 | Something you named does not exist: a profile, an environment, a file, a table, a record. | Check the name and the environment. |
| 7 | `data load` could not match every column of the file. | Write a mapping file with `--generate-mapping`, or leave the columns out with `--skip-unmapped`. |
| 8 | The input was read and did not pass a check: a mapping file, a filter that matches nothing, more records than `--max-affected`. | Correct what the message names. |
| 9 | It is not allowed: a read-only environment, a managed component, a missing privilege. | Do not try again. Somebody has to change the permission or the environment. |
| 10 | What is there now is in the way: dependents, a name that is taken, a draft or record that changed meanwhile. | Resolve what the message names, then run the command again. |
| 11 | The command needs a confirmation that nobody gave. Nothing was changed. | Check what it would do, then add the option that the message names. |
| 12 | The command ran and cannot say how it ended: a check was not completed, or a write was not confirmed. | Look at the environment before you run it again. |

A command line that cannot be read, such as one with an unknown option, exits 3. A command that you stop, or whose question you answer with no, exits 0 or 2.

## The exit code of each error code

<!-- error-codes:start -->
| Exit code | Error codes |
|---|---|
| 1 | `Operation.PartialFailure` |
| 2 | `Data.ExportFailed`, `Data.LookupDuplicate`, `Data.LookupNotResolved`, `Data.RowRefused`, `Environment.ConfirmationPolicyUnavailable`, `Environment.TargetUnresolved`, `External.DataverseRefused`, `External.GitHubApiError`, `Flow.Cancelled`, `Flow.Incomplete`, `Flow.PreflightFailed`, `Flow.StateChangeFailed`, `Forms.PublicationFailed`, `Forms.RepairFailed`, `Forms.RepairWriteRejected`, `Forms.SolutionAssociationFailed`, `MetadataAuthoring.OperationFailed`, `MetadataAuthoring.SdkOperationFailed`, `ModelDrivenApp.GetFailed`, `ModelDrivenApp.ListFailed`, `ModelDrivenApp.UpdateFailed`, `Operation.Cancelled`, `Operation.FileAccessFailed`, `Operation.Internal`, `Operation.NotSupported`, `Operation.ProtocolMismatch`, `Plugin.DownloadFailed`, `Plugin.FieldCapabilityUnknown`, `Plugin.PackageAssemblyUnavailableAfterUpload`, `Plugin.SetStateFailed`, `Plugin.UpdateNotPersisted`, `Plugin.UploadRefused`, `PluginTrace.CountFailed`, `PluginTrace.DeleteMadeNoProgress`, `PluginTrace.GetSettingsFailed`, `PluginTrace.ListFailed`, `PluginTrace.SetSettingsFailed`, `Query.CompletionFailed`, `Query.ExecutionFailed`, `Query.FilterMetadataUnavailable`, `Query.ResultIncomplete`, `Solution.ExportFailed`, `Solution.GetComponentsFailed`, `Solution.GetFailed`, `Solution.ImportFailed`, `Solution.ListFailed`, `Solution.PublishFailed`, `UpdateCheck.CacheCorrupt`, `UpdateCheck.DotnetNotFound`, `UpdateCheck.UpdateFailed`, `View.AddToSolutionFailed`, `View.GetFailed`, `View.ListFailed`, `View.PublishFailed`, `View.UpdateFailed`, `View.UpdateNotPersisted`, `WebResource.PublishFailed` |
| 3 | `Auth.EnvironmentAmbiguous`, `Connection.AmbiguousEnvironment`, `Connection.InvalidEnvironmentUrl`, `CustomApi.ValidationFailed`, `DataProvider.ValidationFailed`, `Environment.InvalidConfirmationUrl`, `Forms.AmbiguousElement`, `Forms.AmbiguousField`, `Forms.AmbiguousForm`, `Forms.DuplicateGuid`, `Forms.InvalidFieldOrder`, `Forms.InvalidFormXml`, `Forms.InvalidMaxRows`, `Forms.UnsupportedColumnType`, `Forms.UnsupportedLayout`, `MetadataAuthoring.AmbiguousOptionLabel`, `MetadataAuthoring.DuplicateOptionValue`, `MetadataAuthoring.InvalidKeyAttributeCount`, `MetadataAuthoring.InvalidKeyAttribute`, `MetadataAuthoring.InvalidPrefix`, `MetadataAuthoring.InvalidSchemaName`, `MetadataAuthoring.UseRelationshipForLookup`, `MetadataAuthoring.ValidationFailed`, `ModelDrivenApp.ComponentAmbiguous`, `ModelDrivenApp.CopilotAmbiguous`, `ModelDrivenApp.InvalidArguments`, `ModelDrivenApp.InvalidSitemapXml`, `ModelDrivenApp.SitemapNodeAmbiguous`, `Plugin.ImageNotSupported`, `Plugin.NoContent`, `Plugin.PackageAssemblyAmbiguous`, `Profile.InvalidName`, `Query.InvalidFetchXml`, `Query.ParseError`, `Query.TdsIncompatible`, `Query.ValidationFailed`, `ServiceEndpoint.ValidationFailed`, `Validation.ArchiveValueInvalid`, `Validation.EnvironmentConfigInvalid`, `Validation.FilterNotSupported`, `Validation.InvalidArguments`, `Validation.InvalidUrlScheme`, `Validation.InvalidValue`, `Validation.KeyMatchesMultipleRecords`, `Validation.NameMatchesMultipleRecords`, `Validation.PathOutsideWorkspace`, `Validation.ProfilesFileInvalid`, `Validation.RecordIdFileInvalid`, `Validation.RequiredField`, `Validation.SchemaAttributeInvalid`, `Validation.SchemaInvalid`, `View.Ambiguous`, `WebResource.Ambiguous`, `WebResource.NotEditable` |
| 4 | `Auth.BapApiTimeout`, `Connection.DiscoveryFailed`, `Connection.Failed`, `Connection.Throttled`, `Connection.Timeout`, `External.ServiceUnavailable`, `Query.TdsConnectionFailed`, `UpdateCheck.NetworkError` |
| 5 | `Api.AuthFailed`, `Auth.BapApiError`, `Auth.BapApiForbidden`, `Auth.BapApiUnauthorized`, `Auth.CertificateError`, `Auth.Expired`, `Auth.InsufficientPermissions`, `Auth.InteractiveSignInBlocked`, `Auth.InvalidCredentials`, `Auth.NoActiveProfile`, `Auth.TokenCacheUnavailable`, `Auth.WrongAccount`, `External.GitHubAuthError`, `Profile.NoActiveProfile` |
| 6 | `Auth.EnvironmentNotFound`, `Auth.ProfileNotFound`, `Connection.EnvironmentNotFound`, `CustomApi.NotFound`, `CustomApi.ParameterNotFound`, `CustomApi.PluginTypeNotFound`, `DataProvider.NotFound`, `DataSource.NotFound`, `Forms.ColumnNotFound`, `Forms.EntityNotFound`, `Forms.FieldNotInSection`, `Forms.FormNotFound`, `Forms.SectionNotFound`, `Forms.TabNotFound`, `Forms.ViewNotFound`, `MetadataAuthoring.EntityNotFound`, `MetadataAuthoring.OptionNotFound`, `ModelDrivenApp.AppNotFound`, `ModelDrivenApp.ComponentNotFound`, `ModelDrivenApp.CopilotNotFound`, `ModelDrivenApp.CopilotNotInApp`, `ModelDrivenApp.EntityNotFound`, `ModelDrivenApp.EntityNotInApp`, `ModelDrivenApp.SolutionNotFound`, `Operation.NotFound`, `Plugin.MessageFilterNotFound`, `Plugin.NotFound`, `Plugin.PackageAssemblyNotFound`, `Plugin.UserNotFound`, `Profile.NotFound`, `ServiceEndpoint.NotFound`, `Solution.NotFound`, `Validation.DirectoryNotFound`, `Validation.FileNotFound`, `View.ColumnNotFound`, `View.NotFound`, `View.RelationshipNotFound`, `WebResource.NotFound` |
| 7 | `Data.MappingIncomplete` |
| 8 | `Data.LimitExceeded`, `Data.MappingInvalid`, `Data.MappingVersionNotSupported`, `Data.NoRecords` |
| 9 | `Environment.ProtectionLoweringRefused`, `Environment.ReadOnly`, `External.MissingPrivilege`, `Flow.ReadOnly`, `Forms.FormNotCustomizable`, `MetadataAuthoring.CannotDeleteManaged`, `Safety.ShakedownActive`, `View.ManagedComponentNotEditable` |
| 10 | `Auth.ProfileExists`, `CustomApi.HasDependents`, `CustomApi.NameInUse`, `DataSource.HasDependents`, `Flow.BatchLimitExceeded`, `Flow.ConnectionReferenceBlocked`, `Flow.DependenciesUnverified`, `Flow.PlanChanged`, `Flow.PreconditionChanged`, `Flow.PreflightBlocked`, `Flow.SolutionMembershipRequired`, `Flow.StateUnverified`, `Forms.DuplicateSectionName`, `Forms.DuplicateSubgridName`, `Forms.DuplicateTabName`, `Forms.FieldAlreadyInTarget`, `Forms.StaleDraft`, `MetadataAuthoring.DependencyConflict`, `MetadataAuthoring.DuplicateSchemaName`, `MetadataAuthoring.KeyLimitExceeded`, `ModelDrivenApp.CopilotAlreadyInApp`, `ModelDrivenApp.CopilotAppUnsupported`, `ModelDrivenApp.EntityAlreadyInApp`, `ModelDrivenApp.StaleDraft`, `Operation.Dependency`, `Operation.Duplicate`, `Operation.InProgress`, `Operation.SelectionChanged`, `Plugin.FieldNotWritable`, `Plugin.HasChildren`, `Plugin.HasHiddenSteps`, `Plugin.ImageUpdateConflict`, `Plugin.InUse`, `Plugin.PackageAssemblyMismatch`, `Plugin.PackageIdentityChanged`, `Plugin.PackageIdentityMismatch`, `Profile.ChangedElsewhere`, `Profile.Locked`, `Profile.NameInUse`, `ServiceEndpoint.HasDependents`, `ServiceEndpoint.NameInUse`, `View.NoLayout`, `View.StaleDraft`, `WebResource.AlreadyExists`, `WebResource.Conflict` |
| 11 | `Environment.ConfirmationRequired`, `Environment.ConfirmationTargetMismatch`, `Environment.ProtectionLoweringConfirmationRequired`, `Operation.ConfirmationRequired` |
| 12 | `Data.WriteUnconfirmed`, `Flow.OutcomeUnknown`, `Flow.VerificationTimeout`, `Forms.RepairNotVerified`, `Forms.RepairWriteOutcomeUnknown`, `MetadataAuthoring.DependencyCheckIncomplete`, `MetadataAuthoring.PublishNotCompleted`, `MetadataAuthoring.WriteNotConfirmed`, `Operation.Timeout`, `Plugin.VerificationFailed`, `Solution.ImportUnconfirmed`, `View.VerificationFailed` |
<!-- error-codes:end -->

## The codes of each command

Every command can return the error codes that start with `Auth.`, `Connection.`, `Environment.`, `External.`, `Operation.`, `Profile.`, `Safety.` and `Validation.`. This table has what else a command can return. Commands that are not in it have only the shared codes.

<!-- commands:start -->
| Command | Its own error codes | Results with another exit code |
|---|---|---|
| `api` | `Api.*` | `api request` exits 1: Dataverse answered with a status other than 2xx; the answer is the output |
| `custom-apis` | `CustomApi.*` |  |
| `data` | `Data.*`, `Query.*` | `data import` exits 1: some of the records failed, or the first failure stopped it<br/>`data import` exits 12: Dataverse did not answer for some of the records<br/>`data copy` exits 1: some of the records failed, or the first failure stopped it<br/>`data copy` exits 12: Dataverse did not answer for some of the records<br/>`data load` exits 1: some of the records failed, or the first failure stopped it<br/>`data load` exits 12: Dataverse did not answer for some of the records<br/>`data update` exits 1: some of the records failed, or the first failure stopped it<br/>`data update` exits 12: Dataverse did not answer for some of the records<br/>`data delete` exits 1: some of the records failed, or the first failure stopped it<br/>`data delete` exits 12: Dataverse did not answer for some of the records<br/>`data truncate` exits 1: some of the records failed, or the first failure stopped it<br/>`data truncate` exits 12: Dataverse did not answer for some of the records<br/>`data users` exits 1: the mapping was made, and some source users have no user in the target or more than one |
| `data-providers` | `DataProvider.*` |  |
| `data-sources` | `DataSource.*` |  |
| `deployment-settings` |  | `deployment-settings validate` exits 8: the file has errors; they are in the output |
| `env` |  | `env config` exits 11: a change that lowers write protection was refused, whatever the reason |
| `flows` | `Flow.*` | `flows enable` exits 1: some of the flows were changed and some were not<br/>`flows enable` exits 12: the new state of a flow could not be seen<br/>`flows disable` exits 1: some of the flows were changed and some were not<br/>`flows disable` exits 12: the new state of a flow could not be seen |
| `forms` | `Forms.*` |  |
| `import-jobs` | `Solution.*` |  |
| `metadata` | `MetadataAuthoring.*` | `metadata entity delete` exits 10: with `--dry-run`: other components depend on it<br/>`metadata entity delete` exits 12: with `--dry-run`: the dependencies could not all be read<br/>`metadata attribute delete` exits 10: with `--dry-run`: other components depend on it<br/>`metadata attribute delete` exits 12: with `--dry-run`: the dependencies could not all be read<br/>`metadata relationship delete` exits 10: with `--dry-run`: other components depend on it<br/>`metadata relationship delete` exits 12: with `--dry-run`: the dependencies could not all be read<br/>`metadata key delete` exits 10: with `--dry-run`: other components depend on it<br/>`metadata key delete` exits 12: with `--dry-run`: the dependencies could not all be read<br/>`metadata optionset delete` exits 10: with `--dry-run`: other components depend on it<br/>`metadata optionset delete` exits 12: with `--dry-run`: the dependencies could not all be read |
| `model-driven-app` | `ModelDrivenApp.*` | `model-driven-app inspect-app-assistant` exits 10: the diagnosis found a problem; it is in the output |
| `plugin-traces` | `PluginTrace.*` |  |
| `plugins` | `Plugin.*`, `CustomApi.*` | `plugins clean` exits 1: some of the registrations were not deleted<br/>`plugins diff` exits 1: the environment differs from the file<br/>`plugins diff` exits 12: a part of the environment could not be read<br/>`plugins deploy` exits 1: the check after the deployment found a difference<br/>`plugins deploy` exits 12: the check after the deployment could not be completed |
| `publish` | `WebResource.*`, `Solution.*` |  |
| `query` | `Query.*` |  |
| `schema` |  | `schema compare` exits 1: the highest severity of the differences is Warning<br/>`schema compare` exits 8: the highest severity of the differences is Error |
| `service-endpoints` | `ServiceEndpoint.*` |  |
| `solutions` | `Solution.*` |  |
| `version` | `UpdateCheck.*` |  |
| `views` | `View.*` |  |
| `webresources` | `WebResource.*` | `webresources pull` exits 1: some of the web resources were not written<br/>`webresources push` exits 1: some of the web resources were not uploaded<br/>`webresources push` exits 10: a web resource changed in the environment since the pull; nothing was uploaded |
<!-- commands:end -->
