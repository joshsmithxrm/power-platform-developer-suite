# Release Runbook

The step-by-step procedure for cutting a PPDS release: CHANGELOGs, version
bumps, the tag commands the maintainer runs, CI monitoring and post-publish
verification. Use it
for prereleases and stable releases alike; the mechanics are the same and only
the version suffixes differ.

Related documents:

- [docs/RELEASE.md](../RELEASE.md) is the reference for the release model and
  policy this procedure relies on: tags, channels and lineage, scope analysis,
  CLI/Extension co-release, publisher checks, public artifact verification,
  signing and keys, and the native runtime.
- [specs/release-cycle.md](../../specs/release-cycle.md) decides when a release
  is warranted (a fix the maintainer picks, or a finished milestone) and the branching policy.
- [docs/runbooks/docs-release.md](docs-release.md) covers the docs-site release
  that a unified `v*` tag triggers.

Every tag push, GitHub release and publish is an irreversible action that the
maintainer performs deliberately. Nothing in this procedure is automatic
approval for the next step.

## Release authority

**The maintainer creates and pushes every tag and makes every publication**
([VERSIONING.md](../VERSIONING.md#9-decisions-in-documents), rule 9.2).
The release preparer checks scope, CHANGELOGs, cited PR numbers and versions,
prepares the exact commands and verifies the results with read-only checks.
The preparer can be the maintainer, another contributor or an automated tool.
Preparing a release confers no authority to publish it.

Only the maintainer may perform the following operations. Automation may
prepare the commands for review but must never execute them, even on request.

- Create or push a release tag, including a unified tag.
- Create, edit, upload to or delete a GitHub release, including a draft.
- Dispatch or rerun a signing, publication or documentation release workflow.
- Delete, unlist, deprecate, move or replace a published tag, release or package.
  The recovery restrictions below still apply.

For every restricted action, verify the account, repository, intended ref,
approved commit and scope immediately before handoff. For an existing tag,
verify its recorded object ID and peeled commit. Check for pending or partial
publication, including drafts, assets and package versions. Identify the
workflow, event, exact run ID and attempt when applicable. An uncertain result
or partial upload stops the handoff pending a reviewed recovery decision.

Hand over one action at a time. Wait for the maintainer to confirm completion,
verify its result independently with read-only checks and report the outcome
before proceeding. This applies within a wave and to dispatches, reruns, edits,
release creation and cleanup as well as tags. Do not infer consent from an
earlier action.

Use a **Maintainer runs** block with the actual versions and full commit hash.
Each tag command must name that hash. Wait for confirmation that the maintainer
completed each wave. Verify and report its public results before preparing the next wave.

GitHub lets only the maintainer update `main`, so prepare a PR to `main` and hand it over to merge.
Get explicit maintainer approval separately for each release branch push,
remote branch deletion, PR creation or transition to ready.
The same applies to issue creation, comments, contributor replies, issue or
PR closure and changes to the maintainer's installed CLI or extension.
Preserve the co-release issue as the durable opt-out record. Obtain any
required contributor consent under the [contributor lifecycle](../CONTRIBUTOR-LIFECYCLE.md#choose-the-landing-route-early).

## When to Use

- Cutting a coordinated prerelease or stable release (`X.Y.0`)
- Shipping a focused patch after a fix has merged (see
  [Patch Release Procedure](#patch-release-procedure))
- Acting on a release issue opened by `post-merge-release-check.yml` or
  `milestone-release-check.yml`

Not for:

- Implementing a hot-fix: open a normal PR; after it merges, use the
  [Patch Release Procedure](#patch-release-procedure) and its scope advisory
  before choosing tags
- Documentation-only changes, which do not need a release
- Strong-name key rotation, which is an incident procedure
  ([docs/RELEASE.md](../RELEASE.md#manual-strong-name-rotation-incident-response-only))

## Prerequisites

1. **All in-flight PRs are merged or explicitly deferred.** Decide before you
   start; otherwise you either forget them or rush-merge them.
2. **CI on `main` is green.** Check `gh run list --branch main --limit 5`. If it
   is red, fix it first.
3. **Security review for stable releases.** A stable release (`vX.Y.0`)
   cannot proceed without a completed security review artifact at
   `docs/qa/security-review-*.md` covering the diff since the last stable
   release. Step 6 checks it. Patches (`X.Y.Z`, Z > 0) and prereleases are
   exempt. This gate is checked by the maintainer, not by CI.
4. **Know the previous release point.** The CHANGELOG range is "since when?":
   ```bash
   git log --grep='chore(release)' --oneline -5
   ```

## Process

### 1. Create the Release Branch and Worktree

Create a dated release worktree (`.worktrees/` is git-ignored):

```bash
# From the main repository root
git worktree add .worktrees/release-YYYY-MM-DD -b release/prerelease-YYYY-MM-DD origin/main
# Stable: git worktree add .worktrees/release-v1.0.0 -b release/v1.0.0 origin/main
```

Branch names:

- Prerelease: `release/prerelease-YYYY-MM-DD`
- Stable: `release/vMAJOR.MINOR.PATCH`

These are short-lived PR branches. They are not the `release/X.Y`
[stabilization branch](#stabilization-branch), and tags are cut from `main`
after the release PR merges.

### 2. Generate and Review the Release Scope Advisory

Reconcile every included `develop` PR and its breaking declaration with the
reviewed promotion PR, its actual diff and its landed commit. A squash can
remove the original commit IDs from the release range. Carry required
breaking labels, changelogs, migration instructions and contributor credit
through promotion. Stop if the mapping is incomplete or a declaration is
missing. A list of PRs into `main` alone cannot prove completeness.

Run the read-only release model against the exact release range.

```bash
gh pr list --state merged --base main --label breaking-change --limit 1000 \
  --json number,title,mergeCommit > breaking-prs.json
```

```bash
python scripts/ci/release_plan.py \
  --base <base-commit> \
  --head HEAD \
  --release-kind <patch|minor|major> \
  --channel <stable|prerelease> \
  --breaking-prs-file breaking-prs.json \
  --format markdown
```

If the plan has a **Refused** section (exit 1), stop:

- a `breaking-change` pull request is in the range and the release kind is
  not major, or the package's planned version (its `## [X.Y.Z] - Unreleased`
  CHANGELOG section) is not a new major: plan a major for that package, or
  take the pull request out of the range;
- or the breaking data was not supplied: run the `gh pr list` command above.
  `--breaking-checked-elsewhere "<how>"` records that it was checked another
  way.

`gh pr list --base main` does not list pull requests merged straight into a
`release/X.Y` branch. When releasing from a stabilization branch, also run it
with `--base release/X.Y` and merge the two lists:

```bash
gh pr list --state merged --base release/X.Y --label breaking-change --limit 1000 \
  --json number,title,mergeCommit > breaking-prs-release.json
jq -s 'add' breaking-prs.json breaking-prs-release.json > breaking-prs-all.json
```

Pull requests in the file whose merge commit is not in the range are listed
under "Breaking Pull Requests Outside the Range". On a
[stabilization branch](#stabilization-branch), a fix picked with
`git cherry-pick -x` counts by its `(cherry picked from commit …)` line; a pick
without `-x` is listed as outside the range.

Review all five lists before drafting CHANGELOGs: **direct product changes**,
**internal build changes**, **downstream deliverables**, **same-commit delivery
tag prerequisites** and **same-commit MinVer tag prerequisites**. What each list
means and how the model builds it is in
[Release Scope Analysis](../RELEASE.md#release-scope-analysis).

The command is advisory only. It never creates tags, publishes packages or
dispatches release workflows. Resolve any malformed-tag diagnostics it reports
before choosing versions.

### 3. Draft CHANGELOGs and Contributor Credit

Each of the 8 surfaces has its own CHANGELOG: `src/PPDS.<Surface>/CHANGELOG.md`
for Auth, Cli, Dataverse, Extension, Mcp, Migration, Plugins and Query. Update
every release target from Step 2.

For each package, collect the changes in the range and write user-facing
entries:

```bash
git log --oneline <last-release-commit>..HEAD -- src/PPDS.<Surface>/
```

Format (Keep a Changelog 1.1.0):

- Sections in this order, dropping any that are empty: Added, Changed, Fixed,
  Deprecated, Removed, Security.
- One bullet per logical change, not one per commit. Describe what changed for
  the user, not which files moved.
- Reference the PR or issue as `(#NNN)`. Every cited number must exist
  (`gh pr view NNN`).

Placement:

- **Prerelease:** add `## [<version>-<suffix>] - YYYY-MM-DD` below
  `## [Unreleased]`.
- **Stable:** consolidate the accumulated prerelease entries into one
  `## [<version>] - YYYY-MM-DD`.
- **Always leave the `## [Unreleased]` heading empty at the top** for the next
  release.
- **Open the next version.** In the same release PR, add the next
  `## [X.Y.Z] - Unreleased` section (the next patch version unless the next
  release is already known) below `## [Unreleased]` in every package you
  release. Pull requests add their entries there; until it exists the
  Changelog Check fails every pull request that changes the package, with a
  message that names this step.
- Update the link references at the bottom of the file to the
  `compare/<Prefix>-v<previous>...<Prefix>-v<new>` form the files already use,
  and point `[Unreleased]` at `compare/<Prefix>-v<new>...HEAD`.

Contributor credit: for every included external contribution, follow the
[contributor lifecycle](../CONTRIBUTOR-LIFECYCLE.md). Verify the actual landed
author and trailers, and put the source PR and verified contributor credit in the
release notes now. After publication (Step 11) check the actual published notes.
Keep contributor communication and the original PR's disposition with their named
owners; if sending a reply or closing a PR needs the maintainer's permission,
prepare the exact reply and decision and get that decision rather than leaving
closeout silently unowned or marking it done. Use the policy's explicit
no-contribution record when nothing external is included. None of this grants
merge, publication or communication authority; who may merge is in
[MERGE-POLICY.md](../MERGE-POLICY.md#who-decides).

### 4. Version Bumps

**NuGet packages (7): no csproj edits.** PPDS.Auth, PPDS.Cli, PPDS.Dataverse,
PPDS.Mcp, PPDS.Migration, PPDS.Plugins and PPDS.Query are versioned by MinVer
from git tags. Never edit `<Version>` in a csproj; the version is whatever tag
the maintainer pushes in Step 8.

**Extension: bump `package.json` by hand.** The Extension version is the only
one in a tracked file:

```
src/PPDS.Extension/package.json       "version": "X.Y.Z"
src/PPDS.Extension/package-lock.json  must match
```

Pick the minor by the odd/even channel rule
([Release model](../RELEASE.md#release-model-tags-channels-and-lineage)), then
sync the lock file:

```bash
( cd src/PPDS.Extension && npm install )
```

### 5. Choose Versions

Take the latest valid tag for each surface from the Step 2 advisory, which
orders tags by strict SemVer 2.0 precedence. Do not substitute `git --sort=-v:refname`:
refname sorting can rank `beta.2` above stable `1.0.0` and misorder
multi-digit prerelease identifiers such as `beta.10`. Do not copy a version table
into notes or this runbook; query the current state each time.

Pick the next version per package. What a patch, a minor and a major may
contain, and what counts as a breaking change, is defined in
[VERSIONING.md](../VERSIONING.md) (sections 2 to 4); do not restate it here. A
major needs a CHANGELOG entry under Removed, or a `feat!:`/`fix!:` commit, that
explains what broke.

- Heuristic: any `feat:` commit in the range means minor; any `feat!:` or
  `fix!:` means major; otherwise patch.
- Prereleases increment the prerelease number (for example `-beta.N` or
  `-rc.N`) without bumping the base version until it is promoted to stable.

Each package keeps its own lineage, PPDS.Plugins in particular, and a
strong-name key change forces a major. Both rules are in the
[Release model](../RELEASE.md#release-model-tags-channels-and-lineage).

### 6. Pre-Merge Verification

The pull request to `main` runs Full verification. To run it separately, dispatch it on a branch or tag that points at
the release commit; this works once `full-verification.yml` is on `main`. Confirm the resolved SHA and check every job.

Run every gate below locally. Build and Test check PRs and pushes on both
`develop` and `main`. A push of a short-lived release branch alone does not
exercise those gates. For a PR to `main` the [test gates](../../specs/test-gates.md)
require Full verification alongside the fast checks. Verify every
affected job on the exact commit. Local verification remains required.

```bash
# Restore and build (the repository NuGet.config pins nuget.org)
dotnet restore PPDS.sln
dotnet build PPDS.sln --no-restore -v q

# Unit suite across target frameworks
dotnet test PPDS.sln --no-build --filter "Category!=Integration" -v minimal

# Extension checks (the same three the Extension publisher runs)
( cd src/PPDS.Extension && npm run typecheck:all && npm run lint && npm test )

# Dependency audit
dotnet list package --vulnerable
( cd src/PPDS.Extension && npm audit --omit=dev --audit-level=high )
```

All must be green. No exceptions.

#### Security Review Gate (stable releases only)

For a stable release (`vX.Y.0`), confirm a completed security review artifact
exists and covers this release:

```bash
ls docs/qa/security-review-*.md
```

The artifact must cover `<last-stable-tag>..HEAD`; an artifact from an earlier
release does not satisfy the gate. If none does, complete a security review of
that diff and record it as a new `docs/qa/security-review-<scope>.md` before
continuing. Patches and prereleases are not subject to this gate.

Spot-check:

- Every PR number cited in the CHANGELOGs exists (`gh pr view NNN`).
- Extension `package.json` and `package-lock.json` versions match.
- Stable releases: the security review artifact exists and covers the current
  delta.
- Stable releases: any "What's new" document (for example `docs/whats-new-v1.md`)
  reflects the final feature list.

### 7. Open the Release PR

Open it as a **draft**, wait for its CI to finish, and mark it ready only when
every check is green. This is where build or configuration problems surface
(see [Build or configuration fixes needed mid-release](#build-or-configuration-fixes-needed-mid-release)).
Green hosted checks do not replace the local Step 6 gates.

```bash
gh pr create --draft \
  --base main \
  --head <release branch from Step 1> \
  --title "chore(release): <prerelease|stable> bump for all packages — <version/date>" \
  --body-file release-pr-body.md
```

The PR body contains:

- **Summary** of the release window (dates, commit range)
- **Versions table**: previous to new for each package
- **Highlights**: one line per package of user-facing changes
- **Release plan** listing the proposed versions, prerequisites and waves. Wait for the verified landed commit in Step 8 to prepare tag commands.
- **Test plan**: what to verify before and after merge

PR #785 is a worked reference (`gh pr view 785 --json body`).

When CI on the draft is green, mark it ready with `gh pr ready <pr-number>`. The maintainer merges it.

### 8. Post-Merge: Prepare the Tag Commands

The tags are created from `main` (or from a `release/X.Y` stabilization branch),
never from a feature branch, so the published commit is on the mainline. **You do
not create or push them.** You prepare the exact commands below and hand them to
the maintainer, one wave at a time. Every tag command names the commit it
points at (`git tag <name> <full-sha>`), so the tag lands on the reviewed release
commit whatever the maintainer has checked out.

**Co-release rule:** a release train that includes a `Cli-v*` tag also includes
an `Extension-v*` tag on the same commit, because the Extension bundles the CLI
from that exact tag. The rule, how the advisory issue reconciles, and how to opt
out with a durable record are in
[CLI/Extension Co-release Reconciliation](../RELEASE.md#cli-extension-co-release-reconciliation).

After merge, verify the intended repository, merged PR, base branch, reviewed
head and full landed commit ID against the approved release record. Compare
the landed tree to the verified tree. For a stabilization branch use its
separately reviewed and verified release commit. Record that commit as
`<release-commit-full-sha>`. A branch tip by itself cannot identify the
approved release. Run the following read-only checks with the actual PR number
and intended release ref (`main` or `release/X.Y`).

```bash
gh pr view <pr-number> --json state,baseRefName,headRefOid,mergeCommit
git ls-remote origin "refs/heads/<intended-release-ref>"
```

Start Full verification on that commit and wait until it passes. Every publishing workflow refuses a tag whose exact
commit has no passing run that was started this way. The run of the release pull request does not count, because it
tested a temporary merge commit. One run covers every tag on the commit.

```bash
gh workflow run full-verification.yml --ref <intended-release-ref>
gh run list --workflow full-verification.yml --event workflow_dispatch --commit <release-commit-full-sha>
```

If the ref has moved on, the run tests another commit and the second command lists nothing. Then test a temporary
branch at the release commit, and delete that branch when the run has finished:

```bash
git push origin <release-commit-full-sha>:refs/heads/verify-<short-sha>
gh workflow run full-verification.yml --ref verify-<short-sha>
```

Require a single matching ref with exactly the recorded commit ID. Recheck
the ref and the tag names before each wave. If anything differs, stop and
reconcile the release with the maintainer. Never substitute a newer tip.
Prepare only the current wave's commands, using the reviewed version and
commit for each package. The example below shows the first Auth tag.

Before preparing any handoff, check the tag prefixes against the
[release model](../RELEASE.md#release-model-tags-channels-and-lineage) and each
project's `<MinVerTagPrefix>`. Check every planned tag for local and remote
vacancy before the first wave, including the unified tag. Before each later
wave, separate the recorded results from the pending work.

- For a verified tag, confirm its remote object ID, peeled release commit and
  public artifacts still match the release record. Never create it again.
- For a pending tag, require both local and remote vacancy. A local-only tag,
  unexpected remote tag or uncertain previous upload requires reconciliation.
  Stop on any missing prerequisite or inconclusive check.

Give the maintainer the following block separately for each approved pending
tag, with all four values filled in. Confirm the intended PPDS repository and
account on the maintainer's machine. Use the exact reviewed fetch and push URL
for `joshsmithxrm/power-platform-developer-suite`. A checkout with different
fetch and push destinations or multiple push URLs needs separate reconciliation.
In the maintainer's checkout, fetch the reviewed branch, check its tip and
repeat the vacancy checks. If any step fails, stop. If the local tag was
created but the push failed, keep it for investigation. Never force an update
or rerun the block blindly.

**Maintainer runs** one complete block for a single tag.

```bash
(
  approved_url='<verified-PPDS-origin-url>'
  branch='<intended-release-ref>'
  commit='<release-commit-full-sha>'
  tag='<approved-tag-name>'
  [[ $commit =~ ^[0-9a-f]{40}$ && $tag =~ ^[A-Za-z0-9][A-Za-z0-9.+-]*$ ]] || exit 1
  [[ $branch == main || $branch =~ ^release/[0-9]+[.][0-9]+$ ]] || exit 1
  fetch_url=$(git remote get-url --all origin) || exit 1
  push_url=$(git remote get-url --push --all origin) || exit 1
  [[ -n $approved_url && $fetch_url == "$approved_url" && $push_url == "$approved_url" ]] || exit 1
  git fetch --no-tags origin "refs/heads/$branch" || exit 1
  landed=$(git rev-parse --verify 'FETCH_HEAD^{commit}') || exit 1
  [[ $landed == "$commit" ]] || exit 1
  ref="refs/tags/$tag"
  local_tag=$(git tag --list "$tag") || exit 1
  remote_tag=$(git ls-remote --refs origin "$ref") || exit 1
  [[ -z $local_tag && -z $remote_tag ]] || exit 1
  git tag "$tag" "$commit" || exit 1
  object=$(git rev-parse --verify "$ref") || exit 1
  target=$(git rev-parse --verify "$object^{commit}") || exit 1
  [[ $target == "$commit" ]] || exit 1
  git push --no-follow-tags origin "$object:$ref" || exit 1
  published=$(git ls-remote --refs origin "$ref") || exit 1
  [[ $published == "$object"$'\t'"$ref" ]] || exit 1
)
```

Record the tag name, object ID, release commit, workflow results and public
verification. A successful push alone does not complete a wave.

The maintainer pushes **one tag at a time** (see
[Large tag batches suppress GitHub Actions events](#large-tag-batches-suppress-github-actions-events)),
in dependency waves, and waits for each wave's public verification (Step 10)
before starting the next. Verify and report each action in a wave before
handing over another. Follow this dependency order.

1. Auth, Dataverse, Plugins (independent roots)
2. Query, Migration
3. CLI (NuGet package and GitHub binaries)
4. MCP
5. Extension (same reviewed commit as CLI)

For example, the first wave can start with `Auth-v<auth-version>` using the
single-tag block above. Report verification before handing over a later wave.

The Extension tag push publishes to its inferred channel by itself. The
maintainer does not also dispatch `extension-publish.yml` for the same version.

Plugins: the Plugins publish path stays blocked until its signing policy is
activated; check
[Isolated Plugins signing preparation](../RELEASE.md#isolated-plugins-signing-preparation)
before preparing a `Plugins-v*` tag.

#### First NuGet publish through trusted publishing

Temporary note: remove this subsection after the first successful
trusted-publishing release. `publish-nuget.yml` has used
NuGet trusted publishing (OIDC login, no stored key) since #1564 (2026-11-09), and
no package tag has been published through it yet; the newest package tags
(2026-11-02) predate it. On the first wave of the next release, the maintainer
pushes a single tag and the preparer watches its `publish` job (read-only) before
handing over any other:

- `Validate trusted publishing identity` and `NuGet login` must succeed. A
  failure there means the token exchange or the nuget.org policy is wrong; no
  package has been uploaded, and there is no stored-key fallback.
- `Push packages to NuGet` and `Push symbols to NuGet` must succeed, and the
  `verify-public-artifact` job must find the version on nuget.org.

If login or upload fails, the preparer stops and reports to the maintainer. See
[NuGet trusted publishing](../RELEASE.md#nuget-trusted-publishing) for what is
unverified about the policy; nothing is changed or rerun until the maintainer decides.

The historical release in PR #785 predates these checks. Preserve the
reviewed version map and wait for verification between waves.

#### Unified v* Tag (minor/stable releases only)

**Hold unified tags.** Do not push a coordinated tag such as `v1.1.0` until
product publishing is approved. Per-package release rules still apply.
The revised `docs-release.yml` runs only by manual dispatch. Older refs may
still write to the frozen site repository. Follow the [preview and baseline
review](docs-release.md) for coordinated releases and patches. Recapture skills
against the final CLI/MCP versions independently.

### 9. Monitor CI Workflow Runs

Which tag starts which workflow is in the
[tag table](../RELEASE.md#release-model-tags-channels-and-lineage). Watch the runs:

```bash
gh run list --limit 20 --json status,conclusion,createdAt,displayTitle,workflowName
```

Expected sequence (timings are estimates; advance only after verification):

1. Each component tag starts its own `publish-nuget.yml` run, about 3-5 minutes.
   Work through the dependency waves from Step 8.
2. The CLI tag also starts `release-cli.yml`, which builds the five native
   binaries on Windows, macOS and Linux runners, about 8-15 minutes. Both runs
   must finish and verify before the next wave.
3. `extension-publish.yml` runs on the `Extension-v*` tag push, about 10-15
   minutes, with the channel inferred from the minor version.
4. Verify the separate [docs preview and product baseline review](docs-release.md)
   or documented baseline no-op. Component publication does not refresh docs.

Let `release-cli.yml` own the CLI GitHub release: no one pre-creates a draft or
uses auto-generated notes. Its draft, resume and asset rules are in
[Pre-upload release-input checks](../RELEASE.md#pre-upload-release-input-checks).

Do not assume success: check each publish separately. One surface can succeed
while another fails, and an unverified tag leaves the channels inconsistent.

### 10. Verify Publishes

Every publish workflow already ends with an automated check through the public
channel ([Automated Public Artifact Verification](../RELEASE.md#automated-public-artifact-verification)).
Confirm the results yourself as well.

Stable releases require full verification of every check below before the
release is called done. Prereleases tolerate a gotcha being caught after
publication; stable releases should not.

#### NuGet.org

```bash
# The v3-flatcontainer path segment MUST be lowercase (ppds.auth, ppds.cli),
# even though the PackageId is PPDS.<Name>. Mixed case returns 404.
curl -s https://api.nuget.org/v3-flatcontainer/<package-id-lowercase>/index.json | jq '.versions' | tail -5
```

```
https://api.nuget.org/v3-flatcontainer/ppds.auth/index.json   # correct
https://api.nuget.org/v3-flatcontainer/PPDS.Auth/index.json   # 404
```

Or open `https://www.nuget.org/packages/PPDS.<Package>/`.

#### CLI GitHub Release

```bash
gh release view Cli-v<cli-version>
```

- Five binaries attached (`ppds-win-x64.exe`, `ppds-win-arm64.exe`,
  `ppds-osx-x64`, `ppds-osx-arm64`, `ppds-linux-x64`) plus `checksums.sha256`
- Release notes taken from the CLI CHANGELOG section

#### VS Code Marketplace

Open `https://marketplace.visualstudio.com/items?itemName=JoshSmithXRM.power-platform-developer-suite`:

- The latest version matches the tag
- The channel is right (pre-release or stable)
- The changelog tab shows the new entry
- The `displayName` and README render correctly; the Marketplace strips some
  Markdown that GitHub renders

#### Smoke test installs

```bash
# CLI tool
dotnet tool install -g PPDS.Cli --version <cli-version>
ppds --version
dotnet tool uninstall -g PPDS.Cli

# A library resolves (in a throwaway project)
dotnet add package PPDS.Auth --version <X.Y.Z>

# Extension
code --install-extension JoshSmithXRM.power-platform-developer-suite --pre-release  # pre-release channel
code --install-extension JoshSmithXRM.power-platform-developer-suite                # stable
# Open VS Code: the sidebar loads, the version matches, basic commands work
```

Also download a CLI binary from the GitHub release, run `./ppds --version` and
confirm it matches the tag.

If a smoke check fails, file a hotfix issue and prepare a patch release. Do not
alter the existing release; prepare a new one for the maintainer to publish.

### 11. Create GitHub Releases for the Other Surfaces

Only the CLI gets a GitHub release automatically. Every other released surface
(NuGet libraries and the Extension) needs one created by the maintainer from its
CHANGELOG section. For each released `<Prefix>-vX.Y.Z` **except `Cli`**:

1. The preparer copies the `## [X.Y.Z]` section of
   `src/PPDS.<Surface>/CHANGELOG.md` (from the version heading to the next
   `## [` heading) into a notes file.
2. The maintainer creates the release from that file. **Maintainer runs:**

```bash
gh release create <Prefix>-vX.Y.Z \
  --title "PPDS.<Surface> X.Y.Z" \
  --notes-file <notes.md> \
  --verify-tag --latest=false
```

Existing releases title the Extension `PPDS Extension X.Y.Z`. `--latest=false`
keeps library and Extension releases from taking the repository's "Latest" badge
from the CLI. Pass the notes with `--notes-file`, not inline: CHANGELOG bodies
contain backticks and command examples that a shell would interpret.

Check every published package tag against the release record. A failed read
leaves publication unverified. Stop on any failure, mismatched name, unexpected
draft, repository or assets. Check the CLI workflow-owned release separately.
A unified docs tag alone does not imply a GitHub package release.

```bash
gh release view "<published-package-tag>" --json tagName,isDraft,url || exit 1
```

Finally, complete the post-publication contributor check from Step 3 against the
published notes.

## Patch Release Procedure

A focused patch (one bug fix or security fix) does not need the full process
above. Use this abbreviated flow when the scope advisory confirms a single-package
target. [specs/release-cycle.md](../../specs/release-cycle.md) is the policy for
when a merged fix warrants a patch release.

**When to use:**

- The advisory's release targets are one NuGet package; prerequisite-only tags
  (for example Dataverse for a Query patch) do not count as extra targets
- The change is a bug fix or security fix, not a feature

For a patch with several release targets, or any patch that touches the
Extension, use the full process in Steps 1-11. A `Cli-v*` patch is also subject
to the co-release rule in Step 8.

**Steps (abbreviated):**

1. Run the Step 2 release advisory for the merged PR. Review direct changes,
   downstream deliverables and same-commit MinVer prerequisites separately.
2. Update the CHANGELOG of each release target. A prerequisite-only package may
   say "No user-facing changes; version consistency for stable dependencies."
3. Open a focused CHANGELOG PR, merge it, then rerun the advisory on the final
   commit.
4. Verify the exact release commit as in Step 8, including its Full verification run. Prepare only the next wave.
   For example, a stable Query patch can require a Dataverse prerequisite.
   Prepare its handoff only when that prerequisite is required.

   Use the Step 8 single-tag block for `Dataverse-v<X.Y.Z>`.

5. Monitor every workflow for the prerequisite, verify its public results
   under Step 10 and report them. Stop if verification is incomplete.
   Only then recheck Step 8 and hand over the dependent tag.

   Use the Step 8 single-tag block for `Query-v<X.Y.Z>`.

6. Monitor every workflow for the target. A `Cli-v*` tag also starts
   `release-cli.yml`. Watch both workflows. Verify and report publication
   under Step 10 and prepare the Step 11 GitHub release command for each
   non-CLI target for the maintainer to run.

**No full release PR is required for a focused patch**: the original fix PR and
the focused CHANGELOG PR are the audit trail.

## Stabilization Branch

Stabilization branches (`release/X.Y`) are an **escape hatch**, used only when
development for the next minor (`X.(Y+1)`) has started on `main` before `X.Y` is
verified and shipped. For a solo maintainer this is the rare exception. The
default is to tag from `main`.

**When to create one:**

- Milestone `vX.Y.0` is feature-complete on `main`, but unrelated work for
  `vX.(Y+1).0` must keep merging before `vX.Y.0` is verified
- A stable release is soaking and needs bug fixes without freezing `main`

**When not to:**

- The common case: tag directly from `main`, with no branch and no merge-back
- Patches: use the [Patch Release Procedure](#patch-release-procedure)

**Create it** at the exact reviewed commit where the milestone is
feature-complete on `main`. Verify the repository and the full source ID
against the remote. Use a dedicated clean checkout. Require that
`release/X.Y` is absent locally and remotely. Obtain the maintainer's
decision before creating the branch. Push only the reviewed commit to that
new branch, and confirm the remote tip before continuing.

A branch cut from a commit without `scripts/ci/require_full_verification.py`, such as a 1.x release, still has the old
publishing workflows. They do not check for Full verification, and it cannot be started there. Before any tag, bring over
from `main`: `publish-nuget.yml`, `release-cli.yml`, `extension-publish.yml`, `full-verification.yml` and the scripts they
call. This has not been tried yet, so expect small adaptations and review them like any other change.

**Apply bug fixes only.** Verify that the release branch is checked out,
clean and still at the expected commit. Apply each approved fix from
`main` with `git cherry-pick -x <commit-sha-from-main>` so its provenance
is visible during merge-back. Review and test the result before requesting
the next push. Verify the destination, the existing remote tip and the
approved new commit each time. Stop on a conflict, failure or unexpected
ref. Never force an update.

A push to `release/X.Y` does not trigger the Build and Test workflows
for `main` and `develop`. Run Step 6 and Full verification on the actual branch commit before
tagging. A draft PR to `main` can also exercise the full comparison gates.
Check which tree those jobs verified. Keep the PR unmerged until the
post-release comparison below.

**Tag from the verified stabilization commit.** Use Step 8 for each pending
tag, with the approved `release/X.Y` branch and its full reviewed commit.
Verify and report each wave before moving on.

**Compare with main after publication.** Verify each cherry-pick against
its source commit and check for differences. If every fix is already on
`main`, there is no merge to perform. Otherwise reconcile each difference
in a reviewed PR to `main`, which the maintainer merges. Verify the result before cleanup.

**Cleanup is optional.** Keep the branch until every fix is on `main`.
Check for uncommitted or unpublished work and inspect `git worktree list`.
Switch away from the release branch in each affected checkout only after
saving the work. Verify the exact local and remote tips against the reviewed
stabilization commit. Stop if a tip changed or another worktree is using
the branch. A squash or cherry-pick may preserve a fix without preserving
ancestry. If safe local deletion fails, retain the branch and investigate.

Remote deletion needs a separate maintainer decision for the exact branch
and commit. Require a server-side match on the verified tip. If the tip
cannot be pinned, leave the branch in place. Stop on any earlier failure.

Afterwards, when working out what shipped, trust the tag rather than the branch
([Tags, not release branches, record what shipped](../RELEASE.md#tags-not-release-branches-record-what-shipped)).

## Known Gotchas

### `release-cli.yml` fails with HTTP 422 "tag_name was used by an immutable release"

**Symptom:** `release-cli.yml` fails while publishing the release with:

```
HTTP 422: Validation Failed
tag_name was used by an immutable release
```

**Diagnosis:** inspect the exact tag, workflow run and public or draft release
state. The input guard rejects already-published versions and drafts whose
source, workflow ownership, notes or assets cannot be verified. A failed read is
not proof that no release exists.

**Recovery:** preserve the existing tags, assets and failed run. The maintainer
may resume a known owned draft, and only when the guard verifies it; otherwise the
preparer stops and obtains a deliberate recovery decision from the maintainer. No
one deletes a draft, moves or re-pushes a tag, or replaces assets as a routine
fix. Let the workflow own the release lifecycle.

### Extension publish: manual dispatch needs `--ref`

`extension-publish.yml` runs on every `Extension-v*` tag push and infers the
channel from the minor version. For a preview, recheck the exact release tag
and prior run as described under [release authority](#release-authority).
**The maintainer runs the preview only.** Set `<channel>` to `pre-release`
for an odd minor version or `stable` for an even minor version.

```bash
gh workflow run extension-publish.yml --ref 'Extension-v<version>' -f dry_run=true -f 'channel=<channel>'
```

Verify the preview run, attempt, ref, channel and artifacts. The VSIX check
rejects a channel mismatch even for a dry run. There is no channel override.
An actual publication requires a separate decision on the verified ref and
matching channel. Do not duplicate an automatic publication. Without
`--ref` the workflow runs on the default branch and fails its tag check.

### MinVer produces the wrong version if the tag prefix is off

**Symptom:** a package publishes with the wrong (often stale) version.

**Cause:** MinVer reads `<MinVerTagPrefix>` from the csproj and only considers
tags with that prefix. If `Cli-v1.0.0` is pushed but the csproj said `CLI-v`,
MinVer falls back to older tags.

**Fix:** the maintainer tags with exactly the prefixes in the
[Release model](../RELEASE.md#release-model-tags-channels-and-lineage); they are
case-sensitive on Linux runners. Do not invent a new prefix without changing the matching csproj. To see recent prefix
changes: `git log --oneline --grep='MinVerTagPrefix'`.

### Build or configuration fixes needed mid-release

Releases have needed inline build fixes; the 2026-04-17 prerelease (#785) had to
set `NuGetAuditMode=direct` in `Directory.Build.props` to unblock CI.

**Prevention:** run all the Step 6 gates locally, then open the release PR as a
draft and let its CI finish before marking it ready (Step 7), so these surface
before the merge. PRs to `main` require Full verification (Step 6).

### Large tag batches suppress GitHub Actions events

**Symptom:** after more than three tags were pushed in one operation, no
`publish-nuget.yml` or `release-cli.yml` runs appear.

**Cause:** GitHub does not create push events for tags when more than three tags
are pushed at once
([GitHub's push-event documentation](https://docs.github.com/en/actions/reference/workflows-and-actions/events-that-trigger-workflows#push)).

**Fix:** the maintainer pushes tags individually in the dependency order from
Step 8. A delay is not a substitute for waiting for the preceding wave's public
verification.

### MSYS2 path conversion breaks `/p:` MSBuild properties

**Symptom:** `dotnet pack` for Plugins fails with MSB1008 in a `shell: bash` step
on `windows-latest`.

**Cause:** Git Bash (MSYS2) rewrites `/p:PropertyName=value` into a Windows path
such as `C:/msys64/p:PropertyName=value`.

**Fix:** use `-p:` instead of `/p:` for MSBuild properties in bash steps; it is
equivalent and not path-converted. Fixed in the workflows by PR #884.

## Rollback and Recovery

### A tag published a broken package

Stop downstream distribution and inspect the exact public artifacts and the
failed phase. Preserve successful immutable versions, tags and evidence. Prepare
a reviewed fix-forward patch. Deleting, unlisting or any other exceptional
recovery needs a separate, explicit decision; it is never a routine release step.

### The release stopped at "Require a passing Full verification run on this commit"

Nothing was built or published. Start Full verification on the tagged commit ([Step 8](#8-post-merge-prepare-the-tag-commands))
and wait until it passes. If it finds a real defect, leave the tag alone and release a new version. Otherwise the
maintainer re-runs the failed jobs of the release.

### A publish or signing job failed

Do not retag. The preparer investigates the failure with read-only checks. The
maintainer fixes the credential where it lives:

- **NuGet, tag on a commit that includes #1564:** there is no NuGet secret. A
  login or upload failure points at the trusted-publishing policy on nuget.org or
  the workflow's identity
  ([NuGet trusted publishing](../RELEASE.md#nuget-trusted-publishing)).
- **NuGet, tag on an older commit:** a rerun executes that tag's historical
  publisher, which reads the `NUGET_API_KEY` repository secret. It fails once that secret is
  deleted; release a new version instead.
- **Extension:** there is no stored token. A failure points at the trusted publishing policy on the publisher's Marketplace page.
  A rerun of an older tag reads the `ADO_MARKETPLACE_PAT` repository secret and fails once that is deleted.
- **Plugins signing:** the `PLUGINS_SNK_BASE64` repository secret, once the
  signing policy is active.

Each credential is listed in
[Signing and credentials](../RELEASE.md#signing-and-credentials). Then the
maintainer may authorize recovery only after reconciling every prior attempt
and checking for partial uploads under [release authority](#release-authority).
Recheck the existing tag and use the verified run ID. **Maintainer runs:**

```bash
gh run rerun <run-id>
```

Rerun the whole run rather than a single NuGet publisher job, and remember that a
rerun executes the workflow as it was at that tag; both behaviors are explained in
[Publishing pipeline](../RELEASE.md#publishing-pipeline) and
[NuGet trusted publishing](../RELEASE.md#nuget-trusted-publishing).

### Fix-forward

Bump the patch version (for example `1.0.0` to `1.0.1`), write a new CHANGELOG
entry, and run the [Patch Release Procedure](#patch-release-procedure) for the
affected package.

### Never

- Create or push a tag, create or edit a GitHub release, or dispatch or rerun a
  publish or docs workflow on behalf of the maintainer. The maintainer runs those commands.
- Force-push, move or rewrite a published tag. Consumers have already pulled it,
  and package indexes and caches break.
- Reuse a version number for different content. SemVer consumers treat the tag
  and version as immutable identity.
- Skip CI monitoring and public verification.
- Commit a strong-name `.snk` file
  ([Strong-Name Keys](../RELEASE.md#strong-name-keys)).
- Expose a release secret anywhere outside the repository's Actions secrets
  ([Signing and credentials](../RELEASE.md#signing-and-credentials)).

## Post-Release Cleanup

After every publish verifies:

1. Confirm what was published in Step 11. Announcements need explicit approval.
2. Before any separately authorized cleanup, check the worktree and branch
   from Step 1 for local changes, ignored files, unpublished commits and use
   by other checkouts. Preserve anything uncertain. Stop on any failure.
3. Record follow-up findings privately. Obtain permission before filing
   public issues and keep sensitive evidence private.
4. Update the release plan with the observed results and remaining actions.
5. **Fix this runbook** if any step was wrong, missing or ambiguous.

## References

- Release model and policy: [docs/RELEASE.md](../RELEASE.md)
- Release policy spec: [specs/release-cycle.md](../../specs/release-cycle.md)
- Docs-site release: [docs/runbooks/docs-release.md](docs-release.md)
- Workflows: `.github/workflows/publish-nuget.yml`,
  `.github/workflows/release-cli.yml`, `.github/workflows/extension-publish.yml`,
  `.github/workflows/docs-release.yml`
- Previous prerelease: PR #785 (2026-04-17), commit `5bb4d5b90`
- CHANGELOG format: [Keep a Changelog 1.1.0](https://keepachangelog.com/en/1.1.0/)
- Versioning policy: [docs/VERSIONING.md](../VERSIONING.md), built on [Semantic Versioning 2.0.0](https://semver.org/spec/v2.0.0.html)
