---
title: Move from PPDS.Tools to the CLI
description: Replace PowerShell cmdlets with ppds commands and migrate plugin registrations safely.
---

# Move from PPDS.Tools to the CLI

The PPDS.Tools PowerShell module is retired. Published versions stay installable from the PowerShell Gallery and receive no more updates. Install its replacement with `dotnet tool install --global PPDS.Cli`. CLI 1.4.3 is the published stable version. CLI 2.0 is unreleased.

:::caution[Re-extract 1.1.0 registrations before using the CLI]
PPDS.Tools 1.1.0 writes steps under each assembly's `plugins` property. The CLI reads `types`. CLI 2.0 refuses the old file with exit code 3 before connecting. CLI 1.4.2 and 1.4.3 accept it, see no configured steps, and can delete **every existing step of each listed assembly** with `plugins clean` or `plugins deploy --clean`.

Save a copy of the old file. Extract reads step attributes only from projects built with PPDS.Plugins 3.0.0 or later, so upgrade the package and rebuild first. Run `ppds plugins extract --input <dll-or-nupkg> --output registrations.json --overwrite` (`--force` in CLI 1.4.2). Check that each assembly has the expected types and steps under `types`, then reapply hand-edited settings before diff, deploy, or clean. The 1.2.0-alpha module already writes `types`.

The old removal cmdlet asked for confirmation. Neither CLI cleanup command asks about the deletions. From CLI 2.0.0, both need the address of an environment that is saved as Production or has no saved type: with `--confirm-env <url>`, or typed at the terminal. Preview the same operation with `--dry-run` and review the deletions before applying it. With a missing registration version or `"1.0"`, cleanup removes orphaned steps. With registration version `"2.0"`, cleanup removes only owned images on configured steps. To remove a step explicitly, use `ppds plugins unregister step <step-id>`.
:::

## Replace cmdlets

Stable module 1.1.0 implements five cmdlets: connect, extract, deploy, diff, and clean. Prerelease 1.2.0-alpha3 wraps the CLI for all twelve cmdlets below and was tested with CLI 1.4.1.

| PowerShell cmdlet | CLI command |
|---|---|
| `Connect-DataverseEnvironment` | [`ppds auth create`](../reference/cli/auth/create.md) |
| `Get-DataverseProfile` | [`ppds auth who`](../reference/cli/auth/who.md) |
| `Get-DataverseProfiles` | [`ppds auth list`](../reference/cli/auth/list.md) |
| `Get-DataversePluginRegistrations` | [`ppds plugins extract`](../reference/cli/plugins/extract.md) |
| `Deploy-DataversePlugins` | [`ppds plugins deploy`](../reference/cli/plugins/deploy.md) |
| `Get-DataversePluginDrift` | [`ppds plugins diff`](../reference/cli/plugins/diff.md) |
| `Remove-DataverseOrphanedSteps` | [`ppds plugins clean`](../reference/cli/plugins/clean.md) |
| `Get-DataversePlugins` | [`ppds plugins list`](../reference/cli/plugins/list.md) |
| `Export-DataverseData` | [`ppds data export`](../reference/cli/data/export.md) |
| `Import-DataverseData` | [`ppds data import`](../reference/cli/data/import.md) |
| `Copy-DataverseData` (alias `Invoke-DataverseMigration`) | [`ppds data copy`](../reference/cli/data/copy.md) |
| `Get-DataverseDependencyGraph` | [`ppds data analyze`](../reference/cli/data/analyze.md) |

## Translate 1.2.0-alpha3 parameters

| PowerShell | CLI | Where to use it |
|---|---|---|
| `-Profile`, `-Environment` | `--profile`, `--environment` | Connected plugin commands and data export/import |
| `-PassThru`, `-AsJson` | `--output-format Json` | Parse stdout for structured results |
| `-WhatIf` | `--dry-run` | Plugin deploy and clean |

### Connect with `auth create`

| PowerShell | CLI |
|---|---|
| `-Name` | `--name` |
| `-Environment`, `-EnvironmentUrl` | `--environment` |
| `-DeviceCode` | `--deviceCode` |
| `-ApplicationId` | `--applicationId` |
| `-ClientSecret` | `--clientSecret` |
| `-TenantId` | `--tenant` |
| `-CertificatePath` | `--certificateDiskPath` |
| `-CertificatePassword` | `--certificatePassword` |
| `-CertificateThumbprint` | `--certificateThumbprint` |
| `-ManagedIdentity` | `--managedIdentity` |
| `-Username` | `--username` |
| `-Password` | `--password` |
| `-GitHubFederated` | `--githubFederated` |
| `-AzureDevOpsFederated` | `--azureDevOpsFederated` |
| `-Cloud` | `--cloud` |

### Plugins and data

| Command | PowerShell | CLI |
|---|---|---|
| `plugins extract` | `-InputPath`, `-AssemblyPath` | `--input` |
| `plugins extract` | `-OutputPath` | `--output` |
| `plugins extract` | `-Force` | `--overwrite` (`--force` in CLI 1.4.2) |
| `plugins extract`, `plugins deploy` | `-Solution` | `--solution` |
| `plugins deploy`, `plugins diff`, `plugins clean` | `-ConfigPath` | `--config` |
| `plugins deploy` | `-RegistrationFile` | `--config` |
| `plugins deploy` | `-Clean` | `--clean` |
| `plugins list` | `-Assembly` | `--assembly` |
| `plugins list` | `-Package` | `--package` |
| `data export`, `data copy`, `data analyze` | `-SchemaPath` | `--schema` |
| `data export` | `-OutputPath` | `--output` |
| `data export`, `data copy` | `-Parallel` | `--parallel` |
| `data export`, `data copy` | `-BatchSize` | `--batch-size` |
| `data import` | `-DataPath` | `--data` |
| `data import` | `-Mode` | `--mode` |
| `data import`, `data copy` | `-BypassPlugins` | `--bypass-plugins` |
| `data import`, `data copy` | `-BypassFlows` | `--bypass-flows` |
| `data import`, `data copy` | `-ContinueOnError` | `--continue-on-error` |
| `data import`, `data copy` | `-UserMappingPath` | `--user-mapping` |
| `data import`, `data copy` | `-StripOwnerFields` | `--strip-owner-fields` |
| `data import`, `data copy` | `-SkipMissingColumns` | `--skip-missing-columns` |
| `data copy` | `-SourceProfile` | `--source-profile` |
| `data copy` | `-SourceEnvironment` | `--source-env` |
| `data copy` | `-TargetProfile` | `--target-profile` |
| `data copy` | `-TargetEnvironment` | `--target-env` |
| `data copy` | `-TempDirectory` | `--temp-dir` |

Without `--overwrite`, CLI 2.0 refuses to merge into a 1.1.0 file and leaves it intact.

## Update PowerShell scripts

- **Exit codes.** Check `$LASTEXITCODE` after each native command. A nonzero exit does not normally throw in PowerShell. Success is 0. For `plugins diff`, 1 means drift. In CLI 2.0, 12 means the comparison could not finish.
- **JSON.** Plugin commands return an envelope with `success` and a `data` payload. For example, use `(ppds plugins list --output-format Json | ConvertFrom-Json).data`. Read `active` from `auth who` and `profiles` from `auth list`. `data analyze` returns the graph itself. Data export, import, and copy send progress to stderr. Keep stderr separate when parsing stdout.
- **Environment selection.** CLI 2.0 requires an exact full URL, unique name, display name, or ID. Replace partial names accepted by earlier versions.
- **Sign-in.** Create a named profile once with `ppds auth create --name <name> --environment <url>`, then pass `--profile <name>` to each command that connects. Without `--profile`, the CLI uses the active profile. In CI, CLI 2.0 can connect without a saved profile: set `PPDS_CLIENT_ID`, `PPDS_CLIENT_SECRET`, `PPDS_TENANT_ID`, and `PPDS_ENVIRONMENT_URL` together and omit `--profile`. If you use a profile instead, unset these variables. `data copy` between two environments needs saved profiles, because the variables name one environment. CLI 2.0 refuses a profile that conflicts with them, and earlier versions do not use them for plugin or data commands that use one profile. If a CI job creates a profile, delete it at the end of the job.
- **Deferred lookups.** In CLI 2.0, `data import` and `data copy` fail a record if a deferred lookup points to a record the import did not write. Pass `--skip-unresolved-lookups` to leave that lookup unset and apply the record's other deferred lookups.

## Migrate a deployment

If you are migrating from 1.1.0, follow the caution above first. A new file gets registration version 2.0 in CLI 2.0, so a deploy [resets settings that the file leaves out](./upgrade-to-2.0.md#new-plug-in-registration-files). To keep them, add `--registration-version 1.0` to the extract command. Substitute your built DLL, solution, and exact target environment name. Extract runs locally. For preview and deployment, replace `dev-admin` with your saved profile name. Run the deployment line separately after reviewing the preview.

**Before (1.2.0-alpha3)**

```powershell
Get-DataversePluginRegistrations -InputPath Orders.dll -OutputPath registrations.json -Solution Orders
Deploy-DataversePlugins -ConfigPath registrations.json -Environment Development -WhatIf
Deploy-DataversePlugins -ConfigPath registrations.json -Environment Development
```

**After**

```powershell
ppds plugins extract --input Orders.dll --output registrations.json --solution Orders
if ($LASTEXITCODE -ne 0) { throw "Extraction failed" }
ppds plugins deploy --config registrations.json --profile dev-admin --environment Development --dry-run
if ($LASTEXITCODE -ne 0) { throw "Preview failed" }
```

After reviewing the target and changes, run:

```powershell
ppds plugins deploy --config registrations.json --profile dev-admin --environment Development
```

Starting with CLI 2.0.0, add `--confirm-env` with the full URL if the environment is saved as Production or has no saved type.

## Migrate a data copy

Substitute your schema and exact source and target environment names. In the CLI example, replace `dev-reader` with the profile that reads from the source and `test-writer` with the profile that writes to the target.

```powershell
# Before (1.2.0-alpha3)
Copy-DataverseData -SchemaPath schema.xml -SourceEnvironment Development -TargetEnvironment Test

# After
ppds data copy --schema schema.xml --source-profile dev-reader --source-env Development --target-profile test-writer --target-env Test
```

Starting with CLI 2.0.0, a target that is saved as Production, or has no saved type, also needs `--confirm-env` with its full URL.

## Replace 1.1.0-only parameters

| Old parameter | What to do in the CLI |
|---|---|
| Deploy `-Force` | Use `--clean`. Preview with `--clean --dry-run` first. |
| Deploy `-DetectDrift` | Run `ppds plugins diff --config registrations.json` after deployment. |
| Deploy `-SkipAssembly` | No equivalent. Deploy always uploads the assembly. |
| Drift or clean `-AssemblyName` | Supply a registrations file listing only that assembly. |
| `-Connection` | Select a saved profile with `--profile`. |
| Connect `-ConnectionString` or `-EnvFile` | Create a profile with `ppds auth create`. |
| Connect `-Interactive` | Run `ppds auth create` without an authentication method option. |
| Extract `-Project`, `-RepositoryRoot`, `-Configuration`, or `-Build` | Build with `dotnet build` and pass the resulting DLL to `--input`. |
