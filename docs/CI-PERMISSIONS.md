# GitHub Actions token permissions

Every job must resolve to an explicit `permissions` map on the job or its
workflow. Avoid `read-all`, `write-all`, and implicit repository defaults.
A job-level map replaces the workflow map; omitted scopes become `none`.

Build, test, website and skill packages, docs smoke, Marketplace listing, TUI E2E, Python regression, and
reference-cache trust workflows use `contents: read`. Native extraction and
cache-trust jobs retain that read-only scope. Their `dorny/paths-filter` jobs additionally
need `pull-requests: read` to list changed files on PR events. In Build and Test
those jobs also have `actions: read`: a push checks that the previous push of
`develop` passed both workflows before any work is left out
([specs/test-gates.md](../specs/test-gates.md)). Their classification step gets the
token only on a push, and runs scripts from the previous tip, not from the pushed
commit. The scheduled `develop-full-verification.yml` has `contents: read`. Status-only
aggregators use `permissions: {}`. The Test aggregate uses `contents: read`
to check out its tested status evaluator; it has no write grant. These workflows'
checkouts set `persist-credentials: false`: their later steps do not push Git
changes. Public-history fetches do not require persisted checkout credentials.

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
| `docs-release.yml` / `release` | `contents: write`, `pull-requests: write` | Push the primary repository's baseline rollover branch and create its PR. |
| `publish-nuget.yml` / `publish` | `id-token: write` | Proposed trusted publishing for canonical repository component-tag pushes; activation requires the reviewed NuGet policy and confirmed individual creator configuration. |
| `milestone-release-check.yml` / `check-milestone-completion` | `issues: write` | Maintain release-tracking issues. |
| `post-merge-release-check.yml` / `patch-release-detection`, `extension-corelease-detection` | `issues: write` | Maintain release-tracking issues. |
| `release-cadence-check.yml` / `cadence-check` | `issues: write` | Maintain release-tracking issues. |
| `release-cli.yml` / `release` | `contents: write` | Publish the CLI GitHub release and its assets. |

NuGet publication exchanges the upload-only publishing job's OIDC identity for a
temporary scoped key. The build/signing and public verification jobs have no OIDC
grant. A fresh publisher checks the exact source/run/producer artifact, package
hashes and current tag/vacancy as data before login; restore/build/pack and
artifact-provided code never run with OIDC authority. The existing Plugins private
signing key is still exposed to MSBuild/package targets in the separate build job;
this separation does not resolve that signing-key or build-output trust risk.

Marketplace publication and the docs companion PR retain their own credentials.
The `GITHUB_TOKEN` permission map does not limit those credentials.
Keep the docs App installation and its token scoped to `ppds-docs`.

## Repository default and rollout

The intended repository setting is `default_workflow_permissions: read`.
Merge explicit workflow maps first, then update any active branches that still
depend on inherited permissions before reducing the repository default. Verify
the setting by reading the Actions workflow-permissions API after changing it.
This document describes policy, not a live settings snapshot.

Keep `can_approve_pull_request_reviews: true` while `docs-release.yml` uses
`GITHUB_TOKEN` to create the primary rollover PR. GitHub's setting controls
both PR **creation** and approval; turning it off blocks that writer even
with explicit `pull-requests: write`. Neither docs writer approves a PR.
Issue #1231 remains partially addressed until a separately reviewed migration
allows this toggle to be disabled and the remaining writer validation is complete.

Do not test this migration by publishing a release or creating a probe PR.
Use nonempty offline fixtures with mocked Git/GitHub write boundaries for the
writer scripts. These checks verify script behavior, not live credential or
repository-policy enforcement.

## Validation

Run `python -m pytest tests/ci/test_workflow_permissions.py -q` for the token
policy, then `python -m pytest tests/ -q` for the existing regression suite.
The policy tests discover all workflow jobs, check the read-only validation
workflows and checkout credentials, and enforce the elevated-scope allowlist.
Hosted PR checks verify the paths-filter API access and normal CI execution.

References: [GitHub permission maps](https://docs.github.com/en/actions/reference/workflows-and-actions/workflow-syntax#permissions),
[the PR creation and approval setting](https://docs.github.com/en/repositories/managing-your-repositorys-settings-and-features/enabling-features-for-your-repository/managing-github-actions-settings-for-a-repository#preventing-github-actions-from-creating-or-approving-pull-requests),
and [paths-filter permissions](https://github.com/dorny/paths-filter#supported-workflows).

NuGet isolation: `build-package` retains only `contents: read`; the upload-only
`publish` job adds `actions: read` for exact artifact/producer metadata and the
already reviewed `id-token: write`. It executes no restore/build/pack/signing or
artifact-supplied code. The build job still holds the existing Plugins signing
secret when required; OIDC isolation does not resolve that separate key risk.
