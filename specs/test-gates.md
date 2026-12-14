# Test gates

**Status:** Implemented incrementally
**Code:** .github/workflows/build.yml, .github/workflows/test.yml, .github/workflows/workflow-tests.yml, .github/workflows/develop-full-verification.yml, .github/workflows/integration-tests.yml, scripts/ci/check_test_status.py, scripts/ci/check_python_shards.py, scripts/ci/ci_impact.py, scripts/ci/ci_impact_gate.py, tests/ci_shard.py
**Surfaces:** CI

## Contract

The Test workflow reports its aggregate on every pull request to main. Its change
classifier decides whether the .NET, single-file extraction and candidate VSIX
suites are needed. The Python regression suite is needed on every run, also for a
file that no path filter names, such as the root `CHANGELOG.md`; only its bulk
tests (below) can be left out. Python tests run through one reusable workflow,
which also has one Windows job for the few tests that need real PowerShell 7 and the Windows SDK `sn.exe`; that job installs the pinned SDK and
fails, rather than skips, when a required tool is missing. A needed suite must succeed; failure, cancellation, and unexpected skip
fail the aggregate. An intentionally unneeded suite may skip. Missing
classification fails closed.

Repository protection must require the aggregate for it to block merges. Workflow
code does not itself configure repository protection.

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
The two files under "When everything runs" that .NET tests read are excepted.

**What keeps the path filters.** Additions and edits of `.cs` files in the known product projects under
`src/`, alone or together with unrelated files, run the bulk tests; the path filters select the other
suites. Every other change runs everything.

**Who decides.** The classifier and its adapter come from the pull request base or the previous push
tip, never from the change itself. The checked-out commit must have the parents that the event names.

**When everything runs.** These cases select every suite of Build and Test, whatever the path filters
say:

- the change touches `.github/`, `scripts/ci/`, `tests/ci/`, `tests/conftest.py` or the shard selector;
- any changed path is neither unrelated nor known product C#, such as a build file, a hook, a Python
  file, a test fixture, or an unknown or malformed name;
- the change deletes or renames a file, changes a file mode, or adds or changes a link, submodule or
  executable file;
- the change touches `src/PPDS.Extension/src/daemonProtocol.ts` or `src/PPDS.Dataverse/CHANGELOG.md`, in
  any letter case: .NET tests read them, but the .NET path filters do not name them
  (`DOTNET_TEST_INPUTS` in `ci_impact.py`);
- the base has no classifier, or the classifier or a path filter fails or gives an invalid result;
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
on `main`. Until then, run it by hand: `gh workflow run workflow-tests.yml --ref develop`.

**Concurrency.** Build, Test, TUI E2E Tests and Credential Store Interop give each push run its own
group on both branches. Manual runs of Test and TUI E2E Tests also get their own groups. Only a new
run for the same pull request in the same workflow can supersede an earlier run. A shared branch
group could replace a pending push even with cancellation disabled.

**Limits.** Path filters still apply. Build and Test classify each push independently. Each workflow
runs its full suite unless it can verify both successful push runs for the previous tip when it checks.
The two workflows may observe different results. For a pull request, each classifier compares the
tested merge parents with the base and head from the event. A mismatch selects full coverage.
Advancing the base later does not itself invalidate that comparison. Only hosted runs show scheduling.

**Rollback.** In `test.yml`, set the `skip_bulk` input of `python-tests` to `false` and the `skip_bulk`
output of `changes` to `'false'`, and update the contract tests and the workflow hash. All shards then
run every time. Reverting the whole change also restores the single job.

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

These rules bind agent sessions that work for the maintainer (the coordinating
session and its worker sessions); the contributor process in
[CONTRIBUTING.md](../CONTRIBUTING.md) is unchanged for everyone else. They say
what must be observed before such a session's pull request merges. Who may merge
which pull request is in
[docs/MERGE-POLICY.md](../docs/MERGE-POLICY.md#who-merges). They are separate from
the suites above, which gate CI.

| # | Rule |
|---|---|
| P1 | A change to what is sent to Dataverse, or to how its response is read, does not merge until it has been observed against a real environment. The pull request states the run: commit, environment (by its neutral name), counts, what was left behind. "Not run live" is a reason not to merge. |
| P2 | Live proof comes first, before review rounds, for anything that reads from or writes to Dataverse. |
| P3 | Expected results are computed without PPDS: an SDK read-back, test code over seeded data, or a real SQL Server for expression values. |
| P4 | A change to SQL value computation does not merge without a green differential run against a real SQL Server. |
| P5 | The live-test route through the signed-in profile is checked in the first ten minutes of a batch. |
| P6 | One schema-changing session per test environment at a time. The coordinating session assigns an environment to a worker; a worker never picks one. Every run uses its own throwaway solution and ends with a leftovers scan. |
| P7 | A change that persists in an environment or in the maintainer's user settings (a provisioned language, an organisation setting, the maintainer's interface language) is made from the main session, after the maintainer's yes, with what cannot be undone stated first. |

The pull request template has a required line for the live run (P1). The merge
tiers are in [docs/MERGE-POLICY.md](../docs/MERGE-POLICY.md#who-merges). Review rules
are in [docs/MERGE-POLICY.md](../docs/MERGE-POLICY.md#maintainer-merge-checklist);
rules for decisions, triage and sessions are in
[docs/MAINTAINER-SESSION-RULES.md](../docs/MAINTAINER-SESSION-RULES.md).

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
| AC-09 | Only base code can leave out the bulk tests, only for listed paths on `develop`; an unknown path, an edit that is not plain, a file that only .NET tests read, path filter results that contradict the tested commit, and every failure of the proof select every suite. | `test_filter_results_that_contradict_the_tested_commit_are_full`, `test_the_step_rejects_filter_results_that_contradict_the_tested_commit`, `test_missing_or_malformed_filter_results_are_full`, `test_every_other_path_is_full`, `test_a_file_that_only_dotnet_tests_read_is_full`, `test_a_link_submodule_or_mode_change_is_full`, `test_pull_request_to_develop`, `test_the_step_never_runs_the_proposed_scripts`, `test_a_base_without_working_scripts_is_full`, `test_only_an_explicit_result_can_leave_work_out` | ✅ |
| AC-10 | A push is reduced only as the single child of a green push; a change in a cancelled push is covered by the next run. | `test_a_push_after_an_unverified_push_is_full`, `test_a_relevant_change_before_a_cancelled_push_is_not_lost`, `test_a_push_that_is_not_one_child_of_the_previous_tip_is_full` | ✅ |
| AC-11 | The scheduled run checks out `develop` and runs the whole suite. | `test_the_scheduled_run_checks_the_whole_suite_of_develop` | ✅ |
| AC-12 | Build, Test, TUI E2E Tests and Credential Store Interop isolate pushes and manual runs by run ID and restrict cancellation to the same PR within each workflow. | `test_only_runs_of_the_same_workflow_on_the_same_pr_can_supersede_each_other`, `test_manual_artifact_route_rejects_unsafe_or_incomplete_wiring` | Hosted verification pending |

