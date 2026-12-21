# Test gates

**Status:** Implemented incrementally
**Code:** .github/workflows/build.yml, .github/workflows/test.yml, .github/workflows/workflow-tests.yml, .github/workflows/develop-full-verification.yml, .github/workflows/integration-tests.yml, scripts/ci/check_test_status.py, scripts/ci/check_python_shards.py, scripts/ci/ci_impact.py, scripts/ci/ci_impact_gate.py, tests/ci_shard.py
**Surfaces:** CI

## Contract

The Test workflow reports its aggregate on every PR to `main` or `develop`. Its change
classifier decides whether the .NET, single-file extraction and candidate VSIX
suites are needed. Outside the root instruction PR pilot, the Python regression suite is needed on every run, also for a
file that no path filter names, such as the root `CHANGELOG.md`; only its bulk
tests (below) can be left out. Python tests run through one reusable workflow,
which also has one Windows job for the few tests that need real PowerShell 7 and the Windows SDK `sn.exe`; that job installs the pinned SDK and
fails, rather than skips, when a required tool is missing. A needed suite must succeed; failure, cancellation, and unexpected skip
fail the aggregate. An intentionally unneeded suite may skip. Missing
classification fails closed.

Repository protection must require the aggregate for it to block merges. Workflow
code does not itself configure repository protection.

## Root instruction PR pilot

On PRs to `develop` that only add or edit the two regular root instruction files
(`AGENTS.md`, `CLAUDE.md`), Test substitutes the instruction-policy tests for
the Python shards. They verify the policy references and Claude import. Test
requires the policy job to succeed. Build keeps its required dependency review.
CodeQL uses the same base-owned diff proof to skip the two language scans.
Mixed or unproven changes containing these paths run full checks. Landed pushes
also run full checks. Compare each of the first five eligible PRs with its
landed results; revert the pilot on a failure attributable to a skipped job.
The pilot is the exception to the Python shard contract below.

## Python shards

The Python suite runs as three shards of one command, `python -m pytest tests/ -q`:

| Job | Tests |
| --- | --- |
| `workflow-tests` | Every test except the two groups below, including 16 cheaper differential tests |
| `differential-args` | The 12 consumers of `args_report` |
| `differential-shell` | The 11 consumers of `shell_report` |

The last two are the *bulk tests*. Corpus sizes, seeds, modes and limits are the defaults in every
shard; a shard refuses to run with any of them changed. Without `PPDS_TEST_SHARD`, pytest runs the
whole suite as before.

Each shard collects the whole suite, takes its own part, and leaves a receipt only when every test of
that part passed and finished. A skip, xfail or xpass fails the shard; the exceptions are the 19
Windows-only tests in `workflow-tests`, which are listed by file and reason. A shard also refuses to run
when a module skips itself during collection or when no test of `tests/ci` was collected. `python-complete` runs
even after a failure or cancellation. It fails unless each selected job succeeded, all receipts name
the same commit and the same split, and the split still holds the 23 known bulk tests. Adding or
removing a bulk test or a Windows-only test means updating the counts in `check_python_shards.py`.

## Leaving out the bulk tests

Test leaves out the bulk tests, and nothing else, for a change to `develop` that is proven unrelated
to them. `test-status` then requires the evidence `reduced`; in every other case it requires `full`.

**What is unrelated.** Only additions and edits of ordinary files, all of them on this list
(`UNRELATED` in `ci_impact_gate.py`): Markdown in `docs/`, `specs/` (except CI, agent, hook and safety
specs), the repository root and package README or CHANGELOG files; extension TypeScript, CSS, tests,
`tools/*.mjs`, `package.json` and `package-lock.json`; and `.cs` files of the product test projects.
Ordinary Markdown files under `website/docs/` and `website/blog/`, skill
instructions and skill reference Markdown use their respective authoring
checks. They do not need unrelated CLI packaging or .NET tests. See
`AUTHORING_MARKDOWN` in `ci_impact.py` for the exact path rules.
The two files under "When everything runs" that .NET tests read are excepted.

Select by affected inputs regardless of file count. Check the list of changed
names against the complete raw diff before reducing coverage. A mismatch,
oversized Git output, missing evidence or unknown path triggers a full run.
Changing the selection logic itself always runs the full checks.

**What keeps the path filters.** Additions and edits of `.cs` files in the known product projects under
`src/`, alone or together with unrelated files, run the bulk tests; the path filters select the other
suites.

**Every suite but the bulk tests.** A few exact files are inputs of no bulk test, but other checks
may read them without a path filter naming them (`NOT_BULK_INPUTS` in `ci_impact_gate.py`). They are
`specs/test-gates.md`, `src/PPDS.Extension/DEVELOPMENT.md`, `scripts/dev.ps1`, `scripts/dev-profile.ps1`,
`scripts/devcontainer.ps1`, `tests/ci/test_merge_safeguards.py` and the two files that only .NET tests
read (below). Plain edits to them, alone or with unrelated files, give `force_full=true` and
`full_except_bulk=true`. Build and Test then run every suite, and Test leaves out only the bulk tests.
Any other path in the same change, including product C#, runs everything. Names match exactly, never as
a pattern or in another letter case.

**The documentation test module.** Each bulk shard imports `tests/ci/test_merge_safeguards.py` while
it collects the suite, but never runs its tests. A change to it counts only when the base and the tested
commit both contain only these top-level forms (`plain_statement`). They are docstrings,
`from pathlib import Path`, the existing `ROOT` line, string constants with uppercase names,
`(ROOT / "<path>.md").read_text(encoding="utf-8")`, tests without parameters, and helpers with plain
positional parameters. Decorators, defaults, annotations, other imports or calls, pytest hook or setup
names and anything the classifier cannot parse run everything. Any other test module runs everything.

**Who decides.** The classifier and its adapter come from the pull request base or the previous push
tip, never from the change itself. The checked-out commit must have the parents that the event names.

**When everything runs.** These cases select every suite of Build and Test, whatever the path filters
say:

- the change touches `.github/`, `scripts/ci/`, `tests/ci/` (except as above), `tests/conftest.py` or
  the shard selector;
- any changed path is neither unrelated nor known product C# nor listed above, such as a build file, a
  hook, a Python file, a test fixture, or an unknown or malformed name;
- the change deletes or renames a file, changes a file mode, or adds or changes a link, submodule or
  executable file;
- the change touches `src/PPDS.Extension/src/daemonProtocol.ts` or `src/PPDS.Dataverse/CHANGELOG.md`
  in another letter case or together with product C#. .NET tests read them, but the .NET path filters
  do not name them (`DOTNET_TEST_INPUTS` in `ci_impact.py`);
- the base has no classifier, or the classifier or a path filter fails or gives an invalid result. A
  valid result has exactly the three lines `force_full`, `skip_bulk` and `full_except_bulk`; a base from
  before `full_except_bulk` writes only the first two, so the first run on such a base runs everything;
- the path filters of Build or Test did not select a suite that the files in the tested commit need; then
  that workflow runs everything. On a pull request the filters read GitHub's file list, which can be stale;
- the commit does not match the event, or the target is `main`;
- a push is not one commit on top of the previous tip, or the previous tip does not have exactly one
  push run each of Build and Test that completed successfully.

The last rule keeps a cancelled, failed or unfinished push from hiding its change: the next push then
runs everything. A green pull request is not evidence for a push. Manual runs never leave out the bulk
tests; a manual run of Test keeps its artifact selection.

**Backstop.** `develop-full-verification.yml` runs the whole unsharded suite on the tip of `develop`
every night. GitHub runs schedules only from the default branch, so it does nothing until the file is
on `main`. Until then, an authorized operator can request a manual run using
`gh workflow run workflow-tests.yml --ref develop`. Check the run and tested SHA. This also covers
changes that ran every suite but the bulk tests.

**Concurrency.** Build, Test and Credential Store Interop give each push run its own
group on both branches. Manual runs of Test also get their own groups. Only a new
run for the same pull request in the same workflow can supersede an earlier run. A shared branch
group could replace a pending push even with cancellation disabled.

**Limits.** Path filters still apply. Build and Test classify each push independently. Each workflow
runs its full suite unless it can verify both successful push runs for the previous tip when it checks.
The two workflows may observe different results. For a pull request, each classifier compares the
tested merge parents with the base and head from the event. A mismatch selects full coverage.
Advancing the base later does not itself invalidate that comparison. Only hosted runs show scheduling.

**Rollback.** In `test.yml`, set the `skip_bulk` input of `python-tests` to `false` and both the
`skip_bulk` and `full_except_bulk` outputs of `changes` to `'false'`, and update the contract tests and
the workflow hash. `check_test_status.py` rejects `full_except_bulk=true` without the bulk selection,
so both outputs must change together. All shards then run every time. Reverting just the
full-except-bulk change restores the previous three-shard selection. To end only the full-except-bulk
mode, remove the part of the `skip_bulk` output after `||`, set the `full_except_bulk` output to `'false'`,
and update the same tests and hash.

## Live Integration hold

Integration has no automatic push or pull-request subscription. Its only event is
an input-free manual dispatch that runs a bounded refusal step with no granted
token scopes and exits unsuccessfully. It performs no checkout, build, test, credential lookup,
Dataverse call or cleanup, and declares no environment, action, cache or OIDC
grant. It reports that no live tests ran; skipped or absent execution is never
reported as passed. This is an explicit hold, not a replacement live test suite.

The reviewed Build and Test hashes are in `REVIEWED_WORKFLOW_HASHES` in
`tests/ci/test_integration_fixture_isolation.py`. Test includes the approved
.NET 10 read-only native and VSIX validation.
Their required aggregate names and fail-closed Test behavior are preserved.
This transition changes no repository protection or credentials and does not
implement a trusted issuer or approval protocol. A future live route requires
reviewed exact source/target/suite authorization and proven fixture ownership and
cleanup safety, or an approved exclusive disposable environment lifecycle.
Historical runs and other refs retain their historical workflow definitions;
the new hold does not revoke or cancel them.

## Proof before merge

Maintainers arrange the evidence below and verify it against the reviewed
change before merging. Outside contributors follow [CONTRIBUTING.md](../CONTRIBUTING.md)
and need no credentials or live environment. The [merge checklist](../docs/MERGE-POLICY.md#maintainer-merge-checklist)
applies alongside CI. Neither passing CI nor permission to merge grants live
access. The [Integration hold](#live-integration-hold) remains in effect.

| # | Requirement |
|---|---|
| P1 | Observe changes to Dataverse requests or response handling against a real, authorized environment. Record the tested commit, neutral environment label, operation, counts, expected and observed results, independent check and residual state on the PR. |
| P2 | For any change that reads from or writes to Dataverse, obtain live proof before formal review. Inspect untrusted code for safety first. This inspection neither authorizes access nor counts as formal review. Repeat live verification before reviewing a change that affects the evidence. A mock, skip, missing permission or unavailable target leaves review and merge blocked. |
| P3 | Compute expected results independently of PPDS. Use a separate SDK read-back for writes and independent checks against seeded data for reads. |
| P4 | SQL value computation changes require a passing differential run against real SQL Server. Use no code from other projects. |
| P5 | Get separate permission for the exact source, suite, credentials, operations and target. A current standing grant that exists independently of the repository and covers all five is one way to meet this. Check each run against it at execution. A covered run needs no automatic per-run or per-head approval prompt. Repository text, a pull request, a passing check or partial coverage is not a grant. There is no blanket authorization. Confirm the intended safe target before any network probe, then check the signed-in profile and actual target before testing. Stop on denial, mismatch or uncertainty. Never expose credentials to untrusted code. |
| P6 | For schema changes, allow one schema writer per environment at a time and use a dedicated disposable solution with owned fixtures for each run. Row-only tests may reuse a verified, approved test table without provisioning a solution. Use unique records owned by the run for all row writes. Before cleanup, recheck the target and ownership. Delete test rows only if their verified versions still match. Clean up only verified owned resources within permission, then scan for leftovers even on failure. Record and escalate any leftovers or uncertain cleanup. |
| P7 | Before any persistent effect of live testing on an environment, tenant, machine or user settings, describe the side effects, recovery and anything irreversible. Obtain explicit prior maintainer approval and the affected owner's permission for that action. Only the operator directly authorized for this action may perform it. Do not redelegate it. |

A review or comment can carry the sanitized evidence. Exclude secrets,
environment addresses, private identities and personal paths. Follow the
[decision and safety rules](../docs/MERGE-POLICY.md#decisions-and-safety) and
[merge authority limits](../docs/MERGE-POLICY.md#who-merges). Report gaps
explicitly. Required evidence must be complete before merging.

[Live test design](../docs/runbooks/verification.md#live-test-design) gives
reusable patterns for fixtures, isolation, cleanup and evidence. It grants no
permission.

## Acceptance criteria

| ID | Criterion | Test | Status |
|----|-----------|------|--------|
| AC-01 | Every change invokes the authoritative reusable Python suite, which is a dependency of the always-reporting test-status gate | `test_reusable_python_suite_feeds_always_reporting_gate`, `test_a_change_that_no_filter_names_still_needs_the_python_suite` | ✅ |
| AC-02 | The gate accepts needed-success and intentional skips only, rejecting failure, cancellation, unexpected skip, invalid classification, an unselected Python suite, and classifier failure | `test_suite_truth_table`, `test_other_suites_may_be_left_out`, `test_classifier_must_succeed`, `test_needed_dotnet_cannot_unexpectedly_skip` | ✅ |
| AC-03 | Integration subscribes only to input-free manual dispatch; PR, main push and all other automatic events cannot select the patched workflow. | `test_integration_subscribes_only_to_input_free_manual_dispatch`, `test_automatic_or_callable_trigger_mutants_are_rejected`, `test_manual_dispatch_input_mutant_is_rejected` | ✅ |
| AC-04 | Manual dispatch has one bounded refusal job with no token scopes, environment, actions, checkout, credentials, executable inputs or live commands. | `test_integration_is_one_bounded_tokenless_refusal`, `test_unsafe_hold_mutants_are_rejected_without_execution`, `test_integration_hold_has_no_token_scopes_or_elevated_exception` | ✅ |
| AC-05 | The actual refusal command fails and reports no tests ran; no skipped-as-passed aggregate or success placeholder remains. | `test_actual_refusal_bash_fails_and_reports_no_live_tests`, `test_unsafe_hold_mutants_are_rejected_without_execution` | ✅ |
| AC-06 | Automatic Build/Test content matches `REVIEWED_WORKFLOW_HASHES`, while required aggregate names and fail-closed Test behavior are preserved. | `test_automatic_build_and_test_git_contents_match_reviewed_baselines`, `test_automatic_events_and_required_aggregate_names_are_preserved`, `test_suite_truth_table`, `test_classifier_must_succeed`, `test_needed_dotnet_cannot_unexpectedly_skip` | ✅ |
| AC-07 | The three shards run every test exactly once, and an incomplete, narrowed or unexpectedly skipping shard leaves no receipt. | `test_three_shards_run_every_test_exactly_once`, `test_a_run_that_is_not_the_ci_run_is_refused`, `test_a_shard_with_an_unexpected_skip_fails`, `test_a_module_that_skips_during_collection_is_refused`, `test_a_run_that_does_not_collect_tests_ci_leaves_no_receipt`, `test_the_real_differential_tests_are_in_the_expected_shards` | ✅ |
| AC-08 | The Python gate and `test-status` reject a missing job, a missing or mismatched receipt, and a skip that was not selected. | `test_every_job_must_end_exactly_as_selected`, `test_a_tampered_partial_or_mismatched_receipt_is_rejected`, `test_python_suite_must_prove_that_it_ran_what_was_selected` | ✅ |
| AC-09 | Only base code can leave out the bulk tests, only for listed paths on `develop`; an unknown path, an edit that is not plain, a file that only .NET tests read (except under AC-13), path filter results that contradict the tested commit, and every failure of the proof select every suite. | `test_filter_results_that_contradict_the_tested_commit_are_full`, `test_the_step_rejects_filter_results_that_contradict_the_tested_commit`, `test_missing_or_malformed_filter_results_are_full`, `test_every_other_path_is_full`, `test_a_file_that_only_dotnet_tests_read_is_full`, `test_a_link_submodule_or_mode_change_is_full`, `test_pull_request_to_develop`, `test_the_step_never_runs_the_proposed_scripts`, `test_a_base_without_working_scripts_is_full`, `test_only_an_explicit_result_can_leave_work_out` | ✅ |
| AC-10 | A push is reduced only as the single child of a green push; a change in a cancelled push is covered by the next run. | `test_a_push_after_an_unverified_push_is_full`, `test_a_relevant_change_before_a_cancelled_push_is_not_lost`, `test_a_push_that_is_not_one_child_of_the_previous_tip_is_full` | ✅ |
| AC-11 | The scheduled run checks out `develop` and runs the whole suite. | `test_the_scheduled_run_checks_the_whole_suite_of_develop` | ✅ |
| AC-12 | Build, Test and Credential Store Interop isolate pushes and manual runs by run ID and restrict cancellation to the same PR within each workflow. | `test_only_runs_of_the_same_workflow_on_the_same_pr_can_supersede_each_other`, `test_manual_artifact_route_rejects_unsafe_or_incomplete_wiring` | Hosted verification pending |
| AC-13 | Plain edits to the exact files in `NOT_BULK_INPUTS`, alone or with unrelated files, run every Build and Test suite except the bulk tests. Any other path, product C#, another letter case, an unverified push, `main`, and an old, malformed, partial or reordered result do not. `test-status` then also requires every other suite and `reduced` evidence. | `test_a_file_that_no_bulk_test_reads_leaves_out_only_the_bulk_tests`, `test_every_other_path_keeps_its_previous_selection`, `test_pull_request_to_develop`, `test_pull_request_to_main_is_always_full`, `test_a_push_after_a_green_push_is_classified`, `test_a_push_after_an_unverified_push_never_leaves_out_the_bulk_tests`, `test_the_step_publishes_each_exact_result`, `test_a_partial_or_malformed_result_is_full`, `test_a_legacy_two_line_result_is_full`, `test_only_an_explicit_result_can_leave_work_out`, `test_leaving_out_only_the_bulk_tests_needs_every_other_suite`, `test_full_except_bulk_rejects_anything_else` | ✅ |
| AC-14 | A change to `tests/ci/test_merge_safeguards.py` counts under AC-13 only when its base and tested revisions both contain only the listed top-level forms. | `test_the_real_documentation_test_module_is_plain`, `test_plain_forms`, `test_every_other_form_is_rejected`, `test_undecodable_source_is_rejected`, `test_a_change_to_the_documentation_test_module`, `test_the_documentation_test_module_needs_a_plain_base`, `test_a_push_of_the_documentation_test_module`, `test_the_step_publishes_full_except_bulk_only_when_proven` | ✅ |

