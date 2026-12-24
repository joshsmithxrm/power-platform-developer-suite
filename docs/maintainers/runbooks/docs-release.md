# Docs release preview

The site is published from `website/` by [website-deploy.yml](../../../.github/workflows/website-deploy.yml)
when a change reaches `main`. This runbook makes the new reference pages for it.

Older refs still have a workflow that writes to the former site repository. Never dispatch or rerun it. Verify that
both the default branch and selected release ref contain the manual-only
[workflow](../../../.github/workflows/docs-release.yml) before any approved preview.

## Review the preview

1. Confirm the selected ref resolves to the reviewed release commit. After
   approval, the maintainer can run `gh workflow run docs-release.yml --ref <reviewed-ref>`
   with the placeholder replaced. No tag triggers this version of the workflow.
2. Verify the run SHA and download `docs-release-preview`. Inspect CLI, libraries,
   MCP and extension Markdown under `docs/reference/`. Check `surface-summary.md`
   against the intended comparison ref and inspect `rollover.diff`. If generation
   fails or evidence is missing, resolve the discrepancy before proceeding.
3. The net10.0 preview alone cannot establish [full library coverage](../../../scripts/docs-gen/README.md#complete-library-coverage-for-a-companion-refresh).
   Verify released binaries and follow the [distribution checklist](../../CROSS-REPO.md#distribution-and-rollback).
   This preview neither publishes nor opens pull requests.

## Separate product baseline review

Before preparing a rollover, run
`bash scripts/docs-gen/check-open-rollover.sh --repo joshsmithxrm/power-platform-developer-suite`.
Stop on any error or outstanding rollover. Also check for manually named baseline PRs.
Reconcile the diff with the shipped APIs and every applicable tracked baseline.
PPDS.Dataverse, PPDS.Migration and PPDS.Plugins have tracked baselines, and so has
PPDS.Auth, which is not published. Check for missing or newly introduced
files and exclude changes made after the release. A blank diff alone proves nothing.

Record a verified no-op with the release evidence or prepare a separately authorized
product PR for review. Verify sorted, deduplicated Shipped entries, preserved
directives and cleared released entries in Unshipped. Build affected libraries
and check API diagnostics before approval. Record the merged PR or verified no-op
before marking the release complete. Never run legacy publishing helpers.
