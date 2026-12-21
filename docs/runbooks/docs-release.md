# Docs Release Runbook

**Retirement hold.** The old site repository is frozen. The current unified
tag workflow still attempts to open a pull request there. Do not push a
unified tag or run a write-enabled docs release until the product repository
owns publication. Use the [product preview and rollback checklist](../CROSS-REPO.md#distribution-and-rollback)
for release preparation. A successful preview does not authorize deployment.

## Historical procedure

The steps below describe the previous cross-repository release for reference.

Governing spec: [`specs/docs-generation.md`](../../specs/docs-generation.md). Generators and helpers: [`scripts/docs-gen/README.md`](../../scripts/docs-gen/README.md).

## Prerequisites (one-time)

- **GitHub App provisioned** — `ppds-docs-bot` installed on both `ppds` and `ppds-docs` repos. App ID stored as `PPDS_DOCS_APP_ID` variable, private key stored as `PPDS_DOCS_APP_PRIVATE_KEY` secret, docs repo stored as `PPDS_DOCS_REPO` variable in the ppds repo. See the generator README § "GitHub App setup" for the full procedure.
- **Phase 0 baselines current** — every library in `src/PPDS.{Dataverse,Migration,Auth,Plugins}/` has a non-empty `PublicAPI.Shipped.txt` and an `Unshipped.txt` that either is empty or reflects the net-new public API since the last release.

## Release steps

### 1. Pre-flight check

```bash
# No open rollover PR from a prior tag
gh pr list --state open --search 'in:title "chore(release):" "baseline rollover"'

# Should return empty. If not, merge or close the prior PR first (AC-27).
```

```bash
# No Unshipped drift on main
for proj in Dataverse Migration Auth Plugins; do
  test -s src/PPDS.$proj/PublicAPI.Unshipped.txt && \
    echo "WARN: $proj has accumulated public API since last release"
done
```

If any library has accumulated public API in `Unshipped.txt`, that's expected — the release rollover PR will move those entries to `Shipped.txt`.

### 2. Tag and push (the maintainer's step)

Only the maintainer may create or push tags. Apply the
[release authority checks](release.md#release-authority) to every action here,
including previews, reruns and the two PRs. Follow the
[Step 8 single-tag procedure](release.md#8-post-merge-prepare-the-tag-commands)
for the unified tag only after the preceding product waves have been verified
and reported. Use the reviewed landed commit and the approved version.
For a patch, follow the coordinated patch instructions in Step 8 without
creating a unified tag. Wait for confirmation and independently verify the
actual result before proceeding.

The tag push triggers `.github/workflows/docs-release.yml`.

### 3. Monitor the workflow

Verify the workflow, run ID, attempt and tagged commit before watching the run.

```bash
gh run watch <verified-run-id> --exit-status
```

Expected steps (in order):

1. Check open prior rollover PR (AC-27) — fails fast if violated
2. Build the CLI and MCP projects in Release mode for .NET 10 into `artifacts/bin`
3. Generate the CLI, library and MCP references from assemblies and the extension reference from its package manifest
4. Compute the surface-change summary and record its reported baseline
5. Acquire GitHub App installation token (via `actions/create-github-app-token@v3`)
6. **ppds-docs PR:** create branch `release/v1.1.0-ref-{run_id}` in ppds-docs, push generated markdown, open PR titled `chore(reference): regenerate for v1.1.0`
7. **Rollover PR:** in this repo, move Unshipped entries to Shipped, open PR `chore(release): v1.1.0 baseline rollover`

### 4. Review the ppds-docs PR


- Docusaurus CI should have auto-built a preview — click through a handful of generated pages
- Verify the summary baseline independently before relying on the PR body.
  The workflow invokes the helper without `--since-tag`. Its nearest matching
  `v*` tag can be the current release. With no matching tag it tries
  `HEAD~1`. Neither proves which version shipped previously.
- In a clean checkout of the verified release commit, identify and verify
  the preceding unified release tag and its commit from the release record.
  For each library, verify that Git can read the relevant shipped baseline
  at that tag. A failed read can look like an empty file. Run
  `bash scripts/docs-gen/compute-surface-summary.sh --since-tag <verified-previous-tag>`
  with the placeholder replaced. Compare with the actual changes, including
  unshipped entries, which the helper does not count. For a first release or
  missing baseline, record that limitation and review the API changes manually.
  Resolve discrepancies before accepting the summary.
- The smoke test reusable workflow (`docs-smoke.yml`) runs automatically if ppds-docs is configured to call it — confirms fenced C# blocks still compile against the tagged product assemblies

### 5. Review and merge the rollover PR (in this repo)

- The rollover PR diff should show only `PublicAPI.Shipped.txt` additions and `PublicAPI.Unshipped.txt` resets to `#nullable enable`
- Merge this PR **first** — it resets the baseline so future releases have a clean diff
- **Then** merge the ppds-docs PR — docs go live via Docusaurus/GitHub Pages deploy

## Dry-run

To validate the pipeline without opening real PRs, the maintainer dispatches
the workflow against the approved ref. Verify the preview result before any further action.
**Maintainer runs:**

```bash
gh workflow run docs-release.yml --ref <reviewed-ref> -f dry_run=true
```

Then, read-only:

```bash
gh run watch <verified-run-id> --exit-status
```

The preview skips the open-rollover check, GitHub App authentication and
both PRs. It cannot verify the App token. Check the run log for rollover
output and inspect the generated reference files and proposed PR body in
the `docs-release-dry-run` artifact. Compare the summary with the expected
surface changes before proceeding.

## Recovery

### Release workflow fails mid-run

Only the maintainer can rerun a workflow after the release authority checks.

Before a retry, check the exact tag, attempt, prior operations and current
state of both repositories. Each helper pushes its branch before opening
the PR. A failure can leave a branch without a PR.

- In ppds-docs, check `release/<tag>-ref-<run-id>`. A rerun retains the run ID.
- In PPDS, check `chore/rollover-<tag>`. Even a new run can reuse this name.
- Check for open, merged and closed PRs and verify the commit IDs and files.
  If work exists, preserve it and reconcile the remaining steps with the
  maintainer. Closing a PR does not free its branch. Never assume a retry
  can replace existing work. Any change in either repository needs its own
  authorization.
- If neither operation started, fix and verify the cause before requesting
  a retry. Stop if you cannot establish what already happened.

### Surface-change summary looks wrong

- Repeat the independent comparison in Step 4. The helper compares `PublicAPI.Shipped.txt` from the specified tag with working files.
- If the summary still looks wrong, the baseline may have drifted — inspect `PublicAPI.Shipped.txt` on main vs the tag.

### Smoke test fails on the ppds-docs PR

- The fenced C# block references product surface that changed or was removed.
- Fix the sample in the docs PR to match the new surface, OR restore the removed surface if the removal was unintended.
- Do **not** skip the smoke check — that's the entire point of Phase 4.

## References

- Spec: [`specs/docs-generation.md`](../../specs/docs-generation.md)
- Generator README: [`scripts/docs-gen/README.md`](../../scripts/docs-gen/README.md)
- Release workflow: [`.github/workflows/docs-release.yml`](../../.github/workflows/docs-release.yml)
- Smoke workflow: [`.github/workflows/docs-smoke.yml`](../../.github/workflows/docs-smoke.yml)
