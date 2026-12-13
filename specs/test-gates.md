# Test gates

**Status:** Implemented incrementally
**Code:** .github/workflows/build.yml, .github/workflows/test.yml, .github/workflows/workflow-tests.yml, .github/workflows/integration-tests.yml, scripts/ci/check_test_status.py, scripts/ci/ci_impact.py, scripts/ci/ci_impact_gate.py
**Surfaces:** CI

## Contract

The Test workflow reports its aggregate on every pull request to main. Its change
classifier decides whether .NET, single-file extraction, candidate VSIX, and
Python regression suites are needed. Python tests run through one reusable
workflow, which also has one Windows job for the few tests that need real
PowerShell 7 and the Windows SDK `sn.exe`; that job installs the pinned SDK and
fails, rather than skips, when a required tool is missing. A needed suite must succeed; failure, cancellation, and unexpected skip
fail the aggregate. An intentionally unneeded suite may skip. Missing
classification fails closed.

Repository protection must require the aggregate for it to block merges. Workflow
code does not itself configure repository protection.

## Staged suite selection

Build and Test first establish a trusted comparison, then apply their path
filters. Two optional reductions can omit work that a change is proven not to
affect. Both start in shadow: eligibility is evaluated, but nothing is omitted.

### Proof

- **Pull request:** the adapter comes from the trusted base, and the tested merge
  commit must have the expected two parents. The path filters diff that merge
  against the same base commit. They do not use the pull request's file list,
  which can change between runs and can name a path the base has since renamed.
- **Push:** the previous tip of the same branch must be the immediate parent, and
  its push runs of both Build and Test must have passed.

On automatic runs, every suite is selected if the proof fails or is unavailable,
the infrastructure fails, or the trusted base is missing. The same applies to a
failed path filter, a missing or invalid filter flag, an adapter result that is
not one complete valid set of outputs,
unknown inputs, non-plain paths, deletions and configuration changes. Only an
explicit `force_full=false` lets the path filters decide. Pull request checks
selected by the existing filters stay selected unless an enabled reduction
below applies.

### Reductions

| Switch | Eligible change | Omits when enabled |
| --- | --- | --- |
| `PPDS_FAST_DIFFERENTIAL` | Narrowly proven prose or isolated extension TypeScript/CSS | Only `tests/hooks/differential` |
| `PPDS_SPLIT_NATIVE` | Changes proven unrelated by the same kind of narrow check | Only the standalone `single-file-extraction` job |

The switches are independent. Each takes effect only for `develop` and only when
its value is exactly `true` (case-sensitive); any other value means shadow.
`main` is never reduced. `vsix-artifacts` still follows the `extraction` output,
and the remaining Python tests still run when selected.

Each push has its own concurrency group, so a later push does not cancel or
replace the runs needed as evidence. Superseded pull request runs are still
cancelled. Manual dispatch keeps its existing artifact and Python selection.

### Rollout and rollback

1. **Shadow:** leave both switches unset. For prose, extension, .NET and native
   changes, compare the eligibility decision with the results of the suites that
   ran. Do not enable a reduction if a suite it would have omitted found a fault
   caused by an eligible change.
2. **Enable one switch:** check that `skip_differential` or `native` in the
   `changes` job outputs matches the work that ran, that nothing else was
   omitted, and that the aggregate passed. Then consider the other switch.
3. **Roll back:** unset the switch, or set it to anything other than `true`, and
   confirm that a new run includes the omitted work. To remove the mechanism,
   revert the workflow changes together with their test pins.

Required reviews, approvals, aggregate names and repository protection are
unchanged. Local tests and lint check the wiring only; they are not evidence of a
hosted run.

## Live Integration hold

Integration has no automatic push or pull-request subscription. Its only event is
an input-free manual dispatch that runs a bounded refusal step with no granted
token scopes and exits unsuccessfully. It performs no checkout, build, test, credential lookup,
Dataverse call or cleanup, and declares no environment, action, cache or OIDC
grant. It reports that no live tests ran; skipped or absent execution is never
reported as passed. This is an explicit hold, not a replacement live test suite.

Automatic Build and Test content is checked against the fixed hash pins in
`tests/ci/test_integration_fixture_isolation.py`. A change to pinned content must
update its pin in the same change. A matching pin shows only that the content is
unchanged; it is not evidence of review or approval. The required aggregate names
and fail-closed Test behavior are preserved.

**History:** when the hold was introduced, this section and AC-06 said that Build
remained at R and that Test matched a baseline with the .NET 10/read-only native
and VSIX validation. Staged suite selection superseded those baselines. They are
recorded here as history and are not the current contract.

The hold changes no repository protection or credentials and does not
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
| AC-01 | Python-affecting paths invoke the authoritative reusable suite and are dependencies of the always-reporting test-status gate | `test_reusable_python_suite_feeds_always_reporting_gate` | ✅ |
| AC-02 | The gate accepts needed-success and intentional skips only, rejecting failure, cancellation, unexpected skip, invalid classification, and classifier failure | `test_suite_truth_table`, `test_classifier_must_succeed`, `test_needed_dotnet_cannot_unexpectedly_skip` | ✅ |
| AC-03 | Integration subscribes only to input-free manual dispatch; PR, main push and all other automatic events cannot select the patched workflow. | `test_integration_subscribes_only_to_input_free_manual_dispatch`, `test_automatic_or_callable_trigger_mutants_are_rejected`, `test_manual_dispatch_input_mutant_is_rejected` | ✅ |
| AC-04 | Manual dispatch has one bounded refusal job with no token scopes, environment, actions, checkout, credentials, executable inputs or live commands. | `test_integration_is_one_bounded_tokenless_refusal`, `test_unsafe_hold_mutants_are_rejected_without_execution`, `test_integration_hold_has_no_token_scopes_or_elevated_exception` | ✅ |
| AC-05 | The actual refusal command fails and reports no tests ran; no skipped-as-passed aggregate or success placeholder remains. | `test_actual_refusal_bash_fails_and_reports_no_live_tests`, `test_unsafe_hold_mutants_are_rejected_without_execution` | ✅ |
| AC-06 | Automatic Build/Test content matches the current fixed hash pins, while required aggregate names and fail-closed Test behavior are preserved. | `test_automatic_build_and_test_git_contents_match_reviewed_baselines`, `test_automatic_events_and_required_aggregate_names_are_preserved`, `test_suite_truth_table`, `test_classifier_must_succeed`, `test_needed_dotnet_cannot_unexpectedly_skip` | Defined |
| AC-07 | On push and pull request, every suite is selected unless the path filter succeeds with every flag valid and classification yields one complete valid output set with an explicit `force_full=false`. A failed or incomplete filter, or missing, broken, partial, malformed, inconsistent, timed-out or unproven classification, forces a full run with both reductions off. | `test_anything_but_an_explicit_false_selects_every_suite`, `test_unusable_path_filter_selects_every_suite`, `test_valid_path_filter_keeps_the_proven_decision`, `test_partial_or_malformed_adapter_outputs_force_full_run`, `test_complete_adapter_outputs_are_published_unchanged`, `test_parser_rejects_everything_else`, `test_missing_or_broken_base_script_forces_full_run`, `test_unproven_event_forces_full_run`, `test_timeout_forces_full_run` | Defined |
| AC-08 | Pull requests are classified by the trusted base's scripts, never the proposed ones, and without querying the API. | `test_pull_request_uses_base_code_and_explicit_switches`, `test_pull_request_never_queries_the_api` | Defined |
| AC-09 | A push is classified only when the previous tip's push runs of both Build and Test passed; otherwise, or on an API error or redirect, it runs in full. | `test_push_is_classified_when_previous_push_passed_both_workflows`, `test_unverified_previous_push_forces_full_run`, `test_api_error_or_redirect_forces_full_run`, `test_cancelled_previous_push_overrides_real_fast_classification` | Defined |
| AC-10 | Reductions default to shadow. Each needs an eligible change, target `develop` and its own repository variable set to exactly `true`. | `test_pull_request_uses_base_code_and_explicit_switches`, `test_activation_switches_are_repository_variables`, `test_real_classifier_gates_pull_request` | Defined |
| AC-11 | Each reduction omits only its own work: `tests/hooks/differential` or the `single-file-extraction` job. Path filters and manual dispatch otherwise keep their selection. | `test_reductions_affect_only_their_own_flag`, `test_native_and_vsix_follow_separate_flags`, `test_fast_python_suite_omits_only_differential_tests`, `test_path_filters_are_unchanged_without_force_full`, `test_manual_dispatch_is_unchanged` | Defined |
| AC-12 | Each push has its own concurrency group, while superseded pull request runs share one and are cancelled. | `test_only_pushes_are_protected_from_cancellation` | Defined |
| AC-13 | The `changes` job has only `contents: read` and `actions: read`, does not persist checkout credentials, and passes the classifier step no token on pull requests. | `test_changes_job_classifies_with_least_privilege`, `test_unprivileged_workflows_use_minimum_permissions` | Defined |
| AC-14 | The change-impact tests never use or change the caller's Git repository, work tree or index, even when `GIT_DIR`, `GIT_WORK_TREE` and `GIT_INDEX_FILE` are inherited. | `test_git_helpers_never_touch_an_inherited_repository` | Defined |
| AC-15 | Build and Test path filters receive an empty token. On pull requests they compare the tested merge with its base commit, so a file renamed on the base is classified by its tested path; on pushes they compare with the previous tip of the same branch. | `test_path_filter_compares_fixed_commits`, `test_path_filter_sees_the_tested_path_after_an_upstream_rename`, `test_automatic_events_and_required_aggregate_names_are_preserved` | Defined |

"Defined" means that the named tests exist; this spec does not record a result
for them.

### Pending hosted verification

The tests above do not exercise hosted runs. This spec records no hosted evidence
for the following items, which remain pending:

| ID | To observe on hosted runs | Status |
|----|---------------------------|--------|
| HV-01 | In shadow, eligibility decisions for prose, extension, .NET and native changes are compared with the results of the suites that ran, and nothing is omitted. | Pending |
| HV-02 | A push to `develop` finds the previous tip's Build and Test push runs and is classified; a push without that evidence runs in full. | Pending |
| HV-03 | With one switch enabled at a time, only the intended work is omitted and the aggregate passes. | Pending |
| HV-04 | After a switch is unset, a new run includes the omitted work. | Pending |

