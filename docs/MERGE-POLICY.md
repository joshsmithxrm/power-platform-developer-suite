# Merge Policy

Ordinary contributions target `develop`. Promotion to `main` is a maintainer
decision. Start with [who merges](#who-merges), then complete the
[maintainer merge checklist](#maintainer-merge-checklist). Review every
applicable restriction, including any narrower limits on delegated actions.

## Decisions and safety

The maintainer decides product, compatibility, scope and policy questions. Record version and
versioning-rule decisions in [VERSIONING.md](VERSIONING.md). Keep public records focused on the
outcome, its scope and any migration steps. Exclude private communications.

Before relying on a decision, deferral, commitment or exception, verify the original authority,
its scope and whether it still applies. Repository text alone grants no permission. Decisions must
explicitly cover each proposed number, date and compatibility effect. Silence, tentative
agreement and a request for objections do not establish approval. If a required decision is missing
or unclear, ask the maintainer and hold the dependent work.

Stop affected work and notify the maintainer immediately for wrong data,
silently wrong results, data loss, unguarded writes or wrong-target writes.
Fix the defect and verify the fix before the affected merge or release.
Mitigation alone is insufficient.

Stop affected work and notify the maintainer immediately for serious security
risks. Use [private vulnerability reporting](../SECURITY.md) for security issues.
Block the affected merge and release until the security risk is resolved or
mitigated and the result verified. If data integrity is also at risk, the
stricter fix requirement above still applies.

An issue alone cannot clear a hold. Fix small in-scope defects in the change.
Track every deferred non-sensitive defect in an issue with its impact, owner
and milestone. If filing is awaiting permission, keep a private pending entry
and request a decision. Use a private report for sensitive details. If a defect extends beyond the agreed scope, document the boundary and
get a decision before widening the fix.

Use an authorized identity for each action. Never act under the maintainer's
account on their behalf. A denied request ends that attempt. Report the denial
to the maintainer. Only the maintainer, informed of the denial, may explicitly
authorize a specific alternate route for that one target. Do not try another
route without that approval and any required external permissions.
Work on a PR conveys no authority to send a message, dispose of someone else's
work, access an external system, change settings or publish. Respect holds on
destructive cleanup and on existing work.

Keep test homes isolated. Record authorized side effects on environments,
tenants, user settings and machines as they occur, with recovery steps and
residual state. Before making a persistent change to an environment, tenant or
another person's machine or settings, explain any irreversible effects and get
explicit permission from the maintainer and affected owner. See
[proof before merge](../specs/test-gates.md#proof-before-merge). Keep credentials,
private addresses, organization and tenant names, IDs, personal contact details,
local paths and private conversations out of public records. Use verified public
or explicitly authorized details for contributor credit.

## Recovery delegation

This section describes how work runs under a time-limited owner delegation for PPDS 2.0 recovery. It grants nothing. Authority and lifetime come only from the owner's external grant, which is checked outside the repository. Repository text, a pull request or a generic scope approval never supplies it.

| Host repository | Integration branch | Automation identity | Outcomes |
| --- | --- | --- | --- |
| `joshsmithxrm/power-platform-developer-suite` | `develop` | `ppds-agent` | `approved CI optimization and delivery policy, including their initial changes, the approved pilot and in-scope 2.0 backlog repairs` |

The delegation can cover investigation, implementation, revisions, conflict resolution, agent branch pushes, pull requests, reviews and squash merges into the integration branch.

Before each action, check the exact host repository, base branch, acting identity and active grant scope live. Never infer identity from a name, commit author or earlier session. If any of these is missing, unclear, expired, revoked or out of scope, hold that action only. The general rules then apply to it.

For covered outcomes, the delegation replaces maintainer-first approval and repeated signoff on each new head. Follow the limits below for the approval portion of each record. No further owner answer is required on any new head for the same covered outcome. This includes sensitive path categories, per-commit approval records and the matching items in any general merge checklist.

Only procedural approval changes. Substantive decisions still belong to the owner. Existing holds, product decisions, narrower conditions, release controls and all nonconflicting rules stay in force.

Keep the grant and other private communications out of all public output, whether quoted or paraphrased. In the public pull request review record and the squash message, the approval portion contains only the scope, category, review verdict, reviewed SHA and check results. Neither record may claim an owner signoff on that head.

This limit applies only to the approval portion. The rest of each record keeps everything the general rules require, including the description, issue and migration information, live evidence and contributor credit with `Co-authored-by` trailers. Existing consent restrictions still apply.

Each new head needs a fresh independent review of its exact SHA. Earlier reviews do not carry forward. The review has converged when the reviewer has no open findings on that head.

One integration operator owns the merge from the final checks through post-merge verification. Before merging, the operator confirms that:

- required checks pass and all affected jobs ran
- the independent review has converged on the exact head SHA
- review threads are resolved
- the change adds no new code scanning alerts
- the contributor checklist is complete, including attribution and rights, with contributor consent where required
- real environment verification is complete if the behavior depends on it and the applicable rules require it

Purely internal work needs no extra contributor consent. Real environment verification needs its own separate permission.

Immediately before merging, recheck the actual base and head live. If either differs from what was verified, restart the checks. Squash with the reviewed head SHA as a required match, so the host rejects any other head. Keep auto-merge off and do not bypass any gate.

After each squash, verify the landed SHA, its parent and tree, and contributor credit. At each checkpoint, verify the actual results of the affected CI jobs and the health of the integration branch.

The default is one squash per checkpoint. Before enabling paired checkpoints, prove that the job selector and required gate cover all cumulative changes since the last verified ancestor, including changes from cancelled runs. The gate must fail if any affected job is missing, failed, cancelled or unexpectedly skipped. If coverage is uncertain, the selector must fall back to full checks.

Once that is proven, two independent changes may share a checkpoint. Land them one at a time, each with its own review and checks. The second squash must use the first landed commit as its verified base. Before the second squash, the actual combined tree must pass the union of both changes' affected jobs. A predicted tree or independent green branches alone do not count. The second squash must produce that same verified tree. If any of these conditions is not met, use one squash per checkpoint.

Never supersede a suite that is still running on the same ref. On red, stop merging other changes until recovery is verified. The recovery change must pass the same gates.

These decisions stay with the owner:

- unresolved data-loss or security questions
- new breaking behavior, new scope and open product choices
- external access beyond the grant and persistent environment changes
- destructive cleanup and closing unrelated changes
- any change to the primary branch, main
- any release, tag or publication

## Who merges

The maintainer controls merging. A different operator must have separate,
current authority for the specific action. Check the live repository, target
branch, identity, scope and exclusions before acting. If authority is unclear,
expired or revoked, hold the action. Possession of a token, an available button,
repository instructions or a passing check gives no permission.

Classify the PR from its destination, full diff, labels, linked issues, PR
author and all incorporated work. Ordinary PRs require the same independent
review and evidence as sensitive ones. If any category below applies or the
classification is uncertain, use the maintainer-first route. Apply
[recovery delegation](#recovery-delegation) only when independently verified
for that exact outcome. It changes procedural approval only.

### Maintainer first

For categories 1–5, 7 and 8, any change to a covered file or item counts,
including comments, deletions, renames, moves and refactors. Protections follow
the code to its new location. Category 7 has one narrow help-text exception.

1. **Repository configuration.** This covers files under `.github/`, including composite actions,
   `dependabot.yml`, and issue and pull request templates. For pull requests into `develop`, this
   category excludes `.github/workflows/`.
2. **Project rules, settings and hooks.** This covers everything under `.claude/`, plus `AGENTS.md`,
   `CLAUDE.md`, `CONTRIBUTING.md`, `docs/MERGE-POLICY.md`, `docs/MAINTAINER-SESSION-RULES.md`,
   `docs/CONTRIBUTOR-LIFECYCLE.md`, `specs/test-gates.md`,
   `docs/runbooks/release.md`, `docs/runbooks/docs-release.md` and
   `docs/runbooks/dependency-review.md`.
3. **Scripts that a workflow runs, or that decide what merges.** Today these are `scripts/ci/`,
   `scripts/dependabot/` and `scripts/docs-gen/`. A script in any other folder joins this category
   the day a workflow runs it.
4. **Signing.** This covers:
   - the plugin key files: `src/PPDS.Plugins/PPDS.Plugins.PublicKey` and any `.snk` file;
   - the properties `SignAssembly`, `PublicSign`, `DelaySign` and `AssemblyOriginatorKeyFile` in any
     `.csproj`, `.props` or `.targets` file;
   - the signing workflows and scripts.
5. **Sign-in and crypto code.** This covers `src/PPDS.Auth/` and changes elsewhere
   to code that encrypts, decrypts or stores credentials or tokens. A Dependabot
   bump of an [auth-critical package](#auth-critical-packages) at any version
   requires the area's tests, fresh review and a maintainer decision.
6. **Data safety.** This covers a pull request labelled `data-safety`, and one that closes or fixes
   an issue labelled `data-safety`, label or not. The label means wrong data, lost data, an unguarded
   or wrong-target write, or a silently wrong result. A pull request that only reads is in this
   category through the label, or because it closes or fixes a `data-safety` issue, and not
   otherwise.
7. **Write paths.** This covers any file that contains code that runs when PPDS creates, changes or
   deletes records or metadata in an environment. A pull request that changes such a file is in this
   category whatever part of the file the diff changes (a read method, a comment, a rename). Write
   code is:
   - code that builds or sends the request;
   - code that chooses the target environment for a write;
   - code that decides whether to ask for confirmation.

   Most of this code lives in:
   - `src/PPDS.Dataverse/BulkOperations/` and `src/PPDS.Dataverse/Metadata/Authoring/`;
   - `src/PPDS.Dataverse/Query/Planning/Nodes/DmlExecuteNode.cs` and
     `src/PPDS.Query/Planning/ExecutionPlanBuilder.Dml.cs`;
   - `src/PPDS.Migration/Import/`;
   - `src/PPDS.Cli/Services/Metadata/Authoring/` and `src/PPDS.Cli/Plugins/Registration/`;
   - the write commands under `src/PPDS.Cli/Commands/`, the write tools under `src/PPDS.Mcp/Tools/`,
     and the service files under `src/PPDS.Cli/Services/` that contain write code.

   A file with write code outside these paths is still in this category. Where it is not clear whether code runs
   during a write, the rule at the top of this section applies. Refactors count, even when no
   behaviour is meant to change. A change only to help text or a
   description in a write command is not in this category, unless the text says whether a write
   happens or is confirmed.
8. **The environment-safety checks.** These are:
   - `src/PPDS.Cli/Services/Query/DmlSafetyGuard.cs`;
   - `src/PPDS.Cli/Services/Environment/WriteProtectionResolver.cs` and `EnvironmentConfirmationService.cs`;
   - `src/PPDS.Cli/Services/WebApi/WebApiWriteGuard.cs`;
   - `src/PPDS.Cli/Services/Metadata/Authoring/DataverseMetadataAuthoringService.WriteConfirmation.cs`;
   - `src/PPDS.Cli/Infrastructure/Safety/`;
   - `src/PPDS.Auth/Profiles/EnvironmentType.cs` and `QuerySafetySettings.cs`;
   - `src/PPDS.Extension/src/utils/dmlSafety.ts`;
   - `.claude/hooks/shakedown-safety.py`;
   - any pull request that closes or fixes issue #1814.
9. **Dependabot's GitHub Actions bumps.** Every version and group is Group C.
10. **Outside contributions.** Check both the PR author and every commit author.
    Anyone outside the maintainer, designated project automation account and
    Dependabot counts, including an outside author on an otherwise internal PR.
    Check incorporated work even if commits were rewritten. The maintainer
    is responsible for verifying rights and any required consent before merge.
    Maintainers arrange and record any [required live proof](../specs/test-gates.md#proof-before-merge).
    Outside contributors are never asked to supply it.
11. **Releases.** During release work, obtain separate, explicit prior
    maintainer approval for each push to `main` or a release branch (including
    prerelease, stable and stabilization branches), remote branch deletion,
    PR creation, marking ready and merge. This includes the
    [release runbook](runbooks/release.md) step 7 PR and focused patch CHANGELOG
    PR. The same action-specific approval applies to issue creation, comments
    and closure, contributor replies, closing source PRs, and changes to the
    maintainer's installed tools.

    The maintainer alone creates and pushes tags, controls signing policy and
    production keys, publishes, writes to releases (including drafts), handles
    advisories and deprecation, and dispatches or reruns signing, publishing
    or docs release workflows. This includes decisions about deleting,
    unlisting, moving or replacing published artifacts. See
    [versioning rule 9.2](VERSIONING.md#9-decisions-in-documents). Approval for
    one action never permits another or transfers maintainer-only operations.

**Approval for a specific head.** Outside [recovery delegation](#recovery-delegation),
the maintainer may merge personally. Before another authorized operator merges a
maintainer-first PR, the maintainer must explicitly approve that PR and exact
reviewed head SHA. Give the maintainer the category and review verdict. Verify
the decision and record the approval date, outcome, category, verdict and
reviewed SHA in the PR and squash message. A new head needs fresh review and
approval.

For a covered recovery outcome, use only the approval fields in that section
for both records. A new head for the same outcome still needs fresh independent
review, without repeated signoff. Keep private communications out of both
records in all cases.

## Auto-Merge

Repository settings allow auto-merge. Delegated operators keep it off.
Outside recovery, the maintainer may use it only where passing CI suffices
and all applicable policy checks remain satisfied, including independent
review and a match to the reviewed head. Use a direct pinned squash when
auto-merge cannot preserve the verified revision and evidence. Auto-merge
does not wait for every advisory result.

The exception excludes release branches, manual verification steps in a
runbook and changes whose runtime behaviour the reviewer wants to inspect.

## Grouped Dependabot PRs

Follow the [dependency review guide](runbooks/dependency-review.md) and run
`scripts/dependabot/classify.py` on the complete PR. Check the result against
the actual diff, notes and [maintainer-first categories](#maintainer-first).
Apply the most conservative result across all members, including grouped and
multi-package updates. A classification cannot waive a review or permit a merge.
During a release or while `main` is red, hold routine dependency integration.

Any minor update in a group requires at least Group B, including tooling and
test packages, even if the classifier reports Group A. Check every member.
Group C always takes precedence.

- **Group A.** Routine patches, lockfile-only changes and individual non-major
  tooling or test updates need a fresh independent review and the applicable
  checks unless a stricter rule applies.
- **Group B.** Run the affected area's tests before independent review.
  This includes grouped minor updates, runtime minor updates and non-major
  auth-critical bumps. Auth-critical packages and auth code also require
  the maintainer-first route, even for patches.
- **Group C.** The maintainer decides major, breaking, uncertain and GitHub
  Actions updates. The classifier also escalates dependency changes under
  `.github/`. Record the group and reason. Treat a break found during review
  as Group C even if the classifier missed it. Preserve
  [major dependency evidence](#pre-merge-gate-rules).

## Auth-Critical Packages

The following packages are flagged as **auth-critical** — bumps to them at any non-major version are Group B in the classifier and are maintainer first ([Who merges](#who-merges), category 5), and major bumps go through Group C (manual review). This list is the **single source of truth**; the classifier in `scripts/dependabot/classify.py` mirrors it as `AUTH_CRITICAL_PACKAGES`, and a unit test (`TestAuthCriticalDocCodeDrift.test_doc_list_matches_code_list`) fails if the two diverge.

<!-- AUTH_CRITICAL_PACKAGES:BEGIN -->
- `Microsoft.Identity.Client`
- `Microsoft.Identity.Client.Extensions.Msal`
- `Azure.Identity`
- `Azure.Core`
- `Microsoft.PowerPlatform.Dataverse.Client`
- `System.Security.Cryptography.Xml`
- `System.Security.Cryptography.Pkcs`
<!-- AUTH_CRITICAL_PACKAGES:END -->

To add or remove a package: edit the list above (between the `BEGIN`/`END` markers), update `AUTH_CRITICAL_PACKAGES` in `scripts/dependabot/classify.py`, and re-run `pytest tests/scripts/dependabot/`. The drift test will confirm the lists match.

## Branch Protection

Both `develop` and `main` require `build-status`, `test-status` and resolved
conversations. Protection does not require a positive review or a branch update
on every base change. The policy still requires independent review and current
integration evidence. Check the actual affected jobs and the latest results,
including CodeQL, Codecov, applicable end-to-end tests, the Pre-Merge Gate and
the Changelog Check. Advisory status describes GitHub enforcement only.

## Maintainer merge checklist

An outside contributor's pull request is maintainer first ([Who merges](#who-merges), category 10). Before merging a PR that may incorporate outside work, apply the shared [contributor lifecycle](CONTRIBUTOR-LIFECYCLE.md): prefer the original PR when practical, verify the actual proposed squash author and message and the resulting credit, and name the owners of contributor communication and source-PR disposition. Record one route:

- [ ] No external contribution incorporated; reason recorded.
- [ ] Original contributor PR lands directly; exact source/head and credit recorded.
- [ ] Work incorporated elsewhere; reason, source PR/head, verified identity and landing PR recorded.
- [ ] If applicable: proposed squash author/message checked; communication and disposition owners named; exact reply/decision prepared when permission is needed.

The no-contribution route adds no credit or consent requirements. Other approval requirements still apply. The offline validator (`scripts/ci/check_contributor_provenance.py`) checks supplied records, not semantic overlap or live state.

### Review

- Keep each PR focused on one reviewable outcome. Reconcile every affected
  requirement, spec statement and acceptance criterion with the diff and
  tests. Check the changelog and breaking declaration in the same change.
  Separate unrelated scope and recheck overlap against the actual base.
- Before formal review, obtain [proof for Dataverse reads and writes](../specs/test-gates.md#proof-before-merge)
  where applicable. A prior safety inspection may determine whether the code
  can be tested safely. It grants no permission.
- A reviewer independent of the author verifies the requirements, diff and
  evidence on the exact head SHA. Review the fixes themselves and resolve
  every finding and thread. Each new head requires fresh independent review.
  Hold the merge until the reviewer has no open findings. Automated comments
  and green checks cannot establish that verdict.
- For each delegated independent review, use a fresh reviewer who neither
  wrote the change nor assessed an earlier revision. Supply the requirements,
  complete diff and verification evidence in a clean workspace. Withhold
  author drafts, advocacy and prior verdicts until the reviewer has formed
  an independent assessment. Then reconcile earlier findings and fixes.
- Record the scope, category, reviewed SHA, findings and their disposition,
  verdict, checks, gaps and applicable approval evidence on the PR. For sensitive
  findings, keep details private and record only the safe disposition. A review
  or comment can supply maintainer evidence. Retain the review evidence
  through the release. Follow the privacy limits above.
- Obtain [proof before merge](../specs/test-gates.md#proof-before-merge).
  Verify what available and authorized environments can show. State any
  remaining uncertainty and why. Missing required proof blocks the merge.

### Integration

One operator owns final verification through the post-merge checkpoint.
Verify current authority, rights and any required contributor consent. Confirm
both required checks, every affected job and the latest Pre-Merge Gate passed.
Wait for code scanning and confirm no new alerts. Investigate failures in
release or security checks.
Resolve applicable changelog failures. Never bypass checks or supersede a
queued or running suite on the same ref.

Immediately before merging, compare the live base and head with the verified
revisions. If either changed, restart verification. Use a
[pinned squash](#squash-policy). Verify the landed SHA. Compare the parent and
tree with the verified base and result, and the author, message and trailers
with the proposal. Record the landed revision and recovery path.
Confirm affected jobs and branch health on the resulting push before further
integration. Only the proven paired checkpoint procedure
in [recovery delegation](#recovery-delegation) can vary this sequence.
If the branch goes red, suspend other merges until the fix or revert passes
the same review and checks and recovery is verified.

### CI failures

Investigate failures before retrying. Track timing failures and fix the cause
or quarantine the test with an issue reference. Never rerun a flaky test to
get a green result. An authorized operator may retry a proven infrastructure
failure once with sanitized log evidence. Investigate a repeat and obtain
maintainer authorization for other reruns. Release and signing restrictions
always apply.

## Pre-Merge Gate Rules

The [`pre-merge-gate.yml`](../.github/workflows/pre-merge-gate.yml) workflow runs on every PR. It evaluates one rule (Rule 3, below) and reports PR size for information. Each check is its own job in the PR Checks tab; the aggregate `Pre-Merge Gate` check succeeds iff Rule 3 passes. The aggregate is not a required status check, so GitHub does not block a merge on it: whoever merges must not merge, or enable auto-merge on, a PR whose `Pre-Merge Gate` has failed.

The gate runs again when a PR is opened, reopened, pushed to, marked ready for review, or edited (title, description or base branch: Rule 3 reads the title and description). Only one run per PR is active. A new commit cancels the run in progress, because that run evaluates a superseded head. Marking ready and editing do not cancel: the new run waits until the run in progress ends, then evaluates the PR as it is at that time, so its result is the newest. A later event replaces a run that is still waiting. Read the result of the newest run: while a run is waiting, the result shown can be from before the latest edit.

Rule logic lives in `scripts/ci/`.

### PR size (informational, `scripts/ci/check_pr_size.py`)

Not a rule and never a merge blocker. The `PR size (informational)` job writes the PR's changed files, additions and deletions to the job log and the GitHub step summary, and marks the PR "large" when it exceeds 50 files or 2000 LoC (additions + deletions) so reviewers can plan for it. It always exits 0. If the PR data cannot be read (for example a `gh` failure) the job still succeeds and shows a `::warning::` annotation and a summary note instead of numbers. There is no bypass marker because there is nothing to bypass.

Large diffs remain a review-quality concern (PR #792 merged 131 files / 7.5K LoC unreviewed): prefer splitting, and say in the description how a large diff was reviewed.

### Rule 3 — Major dependency evidence (`scripts/ci/check_major_bump_tested.py`)

For dependency PRs (label `dependencies` OR author `app/dependabot` / `dependabot[bot]`), the shared classifier in `scripts/dependabot/classify.py` determines both update type and ecosystem. Major-version updates require passing evidence from the affected surface. Unclassifiable versions are treated like majors so ambiguity cannot silently bypass the gate.

| Ecosystem | Required workflow / job | Evidence |
|-----------|-------------------------|----------|
| NuGet | `Test / test` | The real .NET unit-test job ran |
| npm | `Build / extension` | Extension typecheck, lint, build, and tests ran |
| GitHub Actions | `Test / Python tests / workflow-tests` | Executable workflow-policy regression tests ran |

The gate matches both workflow and job name, so an unrelated generic `test` check cannot satisfy the rule. It evaluates only the newest matching GitHub Actions attempt, ordered by start time, workflow-run ID, run-attempt number, and job ID; an older success cannot mask a newer failure or in-progress rerun. It blocks when the required job is `SKIPPED`, failed, still pending, absent, or missing unambiguous ordering metadata. If the ecosystem cannot be determined from labels, Dependabot branch naming, or a single dependency-manifest/workflow surface, the gate also blocks rather than choosing an unrelated test.

`.github/workflows/dependabot-label.yml` is scheduled twice daily at 00:37 and 12:37 UTC from the default branch. It uses the same classifier to reconcile `status:needs-evaluation` on open, same-repository Dependabot PRs across base branches. Major or unclassifiable updates receive the label. Other updates lose it. Scheduling delays and missing labels have no effect on Rule 3. Do not duplicate version heuristics in workflow YAML.

**No bypass marker.** A major update without relevant executable evidence is unverified — fix the cause or re-run the relevant workflow after it passes; don't wave it through.

Catches the failure mode from PR #806 (`vite 5 → 8` — two major-version jumps, auto-merged after only `check-changes` ran).

## Squash Policy

Use a squash pinned to the reviewed head so the host rejects a different
revision. For a direct merge with GitHub CLI, pass
`gh pr merge <number> --squash --match-head-commit <reviewed-sha>` after
checking the proposed author, title, message and credit. Supply the verified
message and trailers explicitly if defaults would lose them. Merges to
`main` use branch deletion. Verify authority and ownership before any branch
cleanup. Rebase merges are disabled.

## Dependabot Cadence

Dependabot config lives in `.github/dependabot.yml`. Each Dependabot pull request is classified, reviewed and merged one at a time, as [Who merges](#who-merges) says. None is enabled for auto-merge in batch. Group C bumps (majors, breaking changes, GitHub Actions) wait for the maintainer, with the verification steps documented in the relevant spec or commit message.

For roll-up branches consolidating many bumps into one PR: avoid them. Per-bump squash commits give better `git bisect` granularity and clearer attribution than a single roll-up commit.

## Changelog Check (not required)

The [`changelog-check.yml`](../.github/workflows/changelog-check.yml) workflow
runs `scripts/ci/check_changelog_entry.py` on every pull request to `main` or `develop`,
and again when the description or labels change (#1789). It is **not** a
required status check.

A pull request that changes a package under `src/<package>/` must, in the same
pull request, do two things.

**1. Add a changelog entry** to `src/<package>/CHANGELOG.md`, under that
package's `## [X.Y.Z] - Unreleased` section.
- An entry under the empty `## [Unreleased]` section fails, and so does an
  entry under a released version.
- A line that is only a list marker, only a heading or only an HTML comment
  is not an entry.
- A pull request that changes two packages needs an entry in each. A file
  moved from one package to another counts for both.
- Deleting a package's CHANGELOG does not take the package out of the check.
- If the CHANGELOG has no `## [X.Y.Z] - Unreleased` section at all, the
  message says a maintainer step is missing (release runbook, step 3, "Open
  the next version").

**2. State in the description whether it is breaking**: the template's
"Breaking changes" section, or a `Breaking:` line. The statement is the whole
section, with HTML comments and a trailing "Generated with …" footer removed.
- **Not breaking**: only exactly `Breaking: no` (or `No`, `None`, `N/A`,
  `Not breaking`), in any case, with optional emphasis or backticks and a
  final full stop, and nothing else. A reason for "no" belongs in the other
  sections of the description.
- **Breaking**: a statement that starts with `Yes`, followed by what breaks
  and how to migrate. A `Breaking: yes` line anywhere in the description wins.
- **Any other text is not a "no"**, whatever the separator: "No, but exit
  code 3 changes to 12", "None; `plugins diff` now exits 12", "No: internal
  refactor", "None" followed by a list item, "This is not a breaking change."
  With the `breaking-change` label it is the description of the break. Without
  the label it fails as unclear, with a message that says how to write the
  line.
- A breaking statement needs the `breaking-change` label, and the label needs
  a breaking statement.
- The changelog entry of a breaking change must say "breaking" ("non-breaking"
  does not count).
- The label is what makes the release plan refuse a non-major version for that
  package ([Release Scope Analysis](RELEASE.md#breaking-changes-refuse-a-non-major-plan)).

**Not checked:**
- Pull requests a maintainer has labelled `internal` (nothing user-visible changed).
  `internal` together with `breaking-change` fails.
- Dependabot pull requests, by author; major updates are covered by Rule 3.
- These files under `src/`, which the check knows by location:
  - `src/PPDS.Extension/src/**/__tests__/`;
  - `src/PPDS.Extension/e2e/`;
  - `src/PPDS.Extension/tools/*.test.mjs`;
  - `src/PPDS.Extension/tsconfig.test.json` and `vitest.config.ts`;
  - `*.md` and `*.mdx` documentation;
  - the package's own CHANGELOG.
- `src/PPDS.Analyzers`, which has no CHANGELOG.

A product folder named `Test`, `tests` or `fixtures` is checked. Generated code
such as `src/PPDS.Dataverse/Generated/` ships in the package and is checked. A
revert that only removes its own unreleased entry fails, with a message that
says so; it needs the `internal` exemption.

To make the check required, the maintainer adds the check `Changelog entry and
breaking statement` to the required status checks of `main`. Before that, the
check should have run on open pull requests long enough to show it does not
fail correct ones.
