# GitHub Actions token permissions

Every job must resolve to an explicit `permissions` map on the job or its
workflow. Avoid `read-all`, `write-all`, and implicit repository defaults.
A job-level map replaces the workflow map; omitted scopes become `none`.

Build and Test use read-only checkout credentials. Path filters also read pull requests.
Both status jobs have empty permissions. Full verification grants read access per job.
Its callers delegate the scopes listed below. No job in these workflows persists checkout credentials.

The reusable docs-smoke caller must grant `contents: read`; a called workflow
cannot elevate its caller's permissions.

Integration is held: its only trigger is input-free manual dispatch, and its
single refusal job has `permissions: {}`. It checks out nothing, declares no
environment or credentials, and exits unsuccessfully with no live tests run.
There is no Integration OIDC exception or skipped-as-passed aggregate. This
workflow hold does not revoke credentials, historical runs or other refs, and
does not change Build/Test protection or certify live acceptance.

## Adopting the Integration hold

A PR base change is the `edited` activity. Build/Test use the default
`pull_request` activities, so retargeting alone may not create their checks.
Inspect the actual merge source and required checks after targeting main; use a
separately reviewed safe synchronization when needed. Never substitute a
historical Integration rerun or an absent/skipped Integration check for live
acceptance.

## Intentional elevated scopes

The regression suite inventories all jobs and permits only these existing
write grants. Adding another writer requires an explicit policy review and
an update to the test allowlist and this table.

| Workflow / job | Elevated scope | Purpose |
| --- | --- | --- |
| `codeql.yml` / `analyze` | `security-events: write` | Upload CodeQL results; retain its existing read scopes. |
| `dependabot-label.yml` / `label-major-updates` | `issues: write`, `pull-requests: write` | Reconcile the evaluation label on open, same-repository Dependabot PRs using scheduled default-branch code. |
| `publish-nuget.yml` / `publish` | `id-token: write` | Proposed trusted publishing for canonical repository component-tag pushes; activation requires the reviewed NuGet policy and confirmed individual creator configuration. |
| `extension-publish.yml` / `publish` | `id-token: write` | Marketplace trusted publishing from the `release` environment. |
| `milestone-release-check.yml` / `check-milestone-completion` | `issues: write` | Maintain release-tracking issues. |
| `post-merge-release-check.yml` / `extension-corelease-detection` | `issues: write` | Maintain release-tracking issues. |
| `full-verification.yml` / `csharp` | `security-events: write` | Upload C# analysis. |
| `full-verification.yml` / `report` | `issues: write` | Open or update the nightly failure issue. |
| `test.yml` and `nightly.yml` / `full` | `security-events: write`, `issues: write` | Allow the reusable jobs to request these scopes. Only nightly requests failure reporting. |
| `release-cli.yml` / `release` | `contents: write` | Publish the CLI GitHub release and its assets. |

NuGet publication exchanges the upload-only publishing job's OIDC identity for a
temporary scoped key. The build/signing and public verification jobs have no OIDC
grant. A fresh publisher checks the exact source/run/producer artifact, package
hashes and current tag/vacancy as data before login; restore/build/pack and
artifact-provided code never run with OIDC authority. The existing Plugins private
signing key is still exposed to MSBuild/package targets in the separate build job;
this separation does not resolve that signing-key or build-output trust risk.

Marketplace publication retains its own credentials. The manual docs-release
preview uses only `contents: read`, disables checkout credential persistence
and needs no GitHub App or repository writer.

## Repository default and rollout

The intended repository setting is `default_workflow_permissions: read`.
Merge explicit workflow maps first, then update any active branches that still
depend on inherited permissions before reducing the repository default. Verify
the setting by reading the Actions workflow-permissions API after changing it.
This document describes policy, not a live settings snapshot.

The preview no longer needs `can_approve_pull_request_reviews`. Before any
separate settings change for #1231, verify promotion and audit remaining
writers on all active refs. Older workflows may still create PRs. Do not
publish releases or create probe PRs to test the migration.

## Validation

Run `python -m pytest tests/ci/test_workflow_permissions.py -q` for the token
policy, then `python -m pytest tests/ -q` for the existing regression suite.
The policy tests discover all workflow jobs, check the read-only validation
workflows and checkout credentials, and enforce the elevated-scope allowlist.
Hosted PR checks verify the paths-filter API access and normal CI execution.

References: [GitHub permission maps](https://docs.github.com/en/actions/reference/workflows-and-actions/workflow-syntax#permissions),
[the PR creation and approval setting](https://docs.github.com/en/repositories/managing-your-repositorys-settings-and-features/enabling-features-for-your-repository/managing-github-actions-settings-for-a-repository#preventing-github-actions-from-creating-or-approving-pull-requests),
and [paths-filter permissions](https://github.com/dorny/paths-filter#supported-workflows).

The release workflows' first job (`require-full-verification`, or `preflight` for the extension) has `actions: read` to look up the Full verification run.

NuGet isolation: `build-package` retains only `contents: read`; the upload-only
`publish` job adds `actions: read` for exact artifact/producer metadata and the
already reviewed `id-token: write`. It executes no restore/build/pack/signing or
artifact-supplied code. The build job still holds the existing Plugins signing
secret when required; OIDC isolation does not resolve that separate key risk.
