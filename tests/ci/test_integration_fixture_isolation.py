"""Offline checks for the live Integration hold, not live execution coverage."""
from copy import deepcopy
import hashlib
import os
from pathlib import Path
import subprocess

import pytest
import yaml
from hang_bound import CHILD_PROCESS_HANG_BOUND_SECONDS  # tests/conftest.py puts tests/ on sys.path

REPO_ROOT = Path(__file__).resolve().parents[2]
REFUSAL_SCRIPT = (
    'echo "::error::Live integration validation is held; no live tests were run."\n'
    'echo "Requires exact source/target/suite authorization and reviewed fixture '
    'ownership/cleanup safety or an approved exclusive disposable environment lifecycle."\n'
    'exit 1\n'
)
# LF-normalized reviewed build/test workflow baselines.
# Node 26 draft refresh: reviewed tooling selection and runtime-change routing,
# plus a blocking Node 22 extension compatibility lane. Permissions and secret
# references are unchanged. Test retains the read-only artifact route, SDK
# servicing and automatic full-.NET routing for SDK/config/props/targets/workflow
# inputs; the separate Integration Tests workflow remains a tokenless refusal.
# No Git calls or mutable refs are used by these tests.
# 2026-11-19: '.editorconfig' added to the build.yml code filter and the
# test.yml code and python filters (it sets CS1591 to error in the libraries).
# 2026-11-20: 'scripts/ci/ci_images.py' (the one container image definition,
# #1794) added to the test.yml extraction filter; no job, permission or secret
# reference changed.
# 2026-11-22: test.yml: a new test-linux job runs the same unit suite on
# ubuntu-latest, and test-status now needs it under the "code" classification.
# The new job reads no secret and has no write permission. No trigger changed
# and no other job changed.
# 2026-11-22: build.yml: build-status needs dependency-review and requires it to
# have succeeded on a pull request (skipped on a push; any other event fails).
# The review job's comments were corrected. No job, permission, trigger or
# secret reference changed.
# 2026-12-01: main and develop share CI. Push paths use the previous branch tip;
# the Codecov upload stays scoped to main and PRs targeting main.
# The Build aggregate also rejects missing classification and skipped selected jobs.
# Staged change-impact rollout: both changes jobs gain actions: read to check that
# the previous tip passed Build and Test, and every suite is selected unless the
# impact step explicitly reports force_full=false. Test adds the native and
# skip_differential outputs; only single-file-extraction uses native. Each push
# gets its own concurrency group. No write scope is added.
# A failed or incomplete path filter, or an adapter result that is not one complete
# valid set, also selects every suite with both reductions off.
# On pull requests both path filters diff the checked-out merge against its base
# commit, with no token, instead of reading the changeable PR file list. Both
# changes jobs therefore drop pull-requests: read. Push selection is unchanged.
# These are fixed LF-normalized digests, so any later workflow edit fails until its
# pin is deliberately updated. Never compute the expected value from the checkout.
# The constant keeps its historical name: a pin records exact content and is not
# evidence of review, approval or a hosted run.
REVIEWED_WORKFLOW_HASHES = {
    "build.yml": "9b50677a7c21001a21e461769b913d7feda6d8b90bd2ef22558ac3f756f18c4a",
    "test.yml": "de240f2ef41176a6c703059cbc7139cef9d97242c82969982b97d0773f4650b8",
}


def load_workflow(name):
    return yaml.safe_load((REPO_ROOT / ".github/workflows" / name).read_text(encoding="utf-8"))


@pytest.fixture(scope="module")
def workflow():
    return load_workflow("integration-tests.yml")


def event_key(workflow):
    return "on" if "on" in workflow else True  # YAML 1.1 parses unquoted on as True.


def assert_manual_only(workflow):
    assert workflow[event_key(workflow)] == {"workflow_dispatch": {}}


def assert_refusal_contract(workflow):
    assert_manual_only(workflow)
    assert set(workflow) == {"name", event_key(workflow), "permissions", "jobs"}
    assert workflow["name"] == "Integration Tests"
    assert workflow["permissions"] == {}
    assert set(workflow["jobs"]) == {"integration-tests-hold"}
    job = workflow["jobs"]["integration-tests-hold"]
    assert set(job) == {"name", "runs-on", "timeout-minutes", "permissions", "steps"}
    assert job["name"] == "Integration Tests (held)"
    assert job["runs-on"] == "ubuntu-latest"
    assert type(job["timeout-minutes"]) is int and job["timeout-minutes"] == 2
    assert job["permissions"] == {}
    assert job["steps"] == [{"name": "Refuse live execution", "shell": "bash", "run": REFUSAL_SCRIPT}]


def test_integration_subscribes_only_to_input_free_manual_dispatch(workflow):
    assert_manual_only(workflow)


@pytest.mark.parametrize("event", ["push", "pull_request", "pull_request_target",
                                    "workflow_run", "workflow_call", "schedule"])
def test_automatic_or_callable_trigger_mutants_are_rejected(workflow, event):
    mutant = deepcopy(workflow)
    mutant[event_key(mutant)][event] = {}
    with pytest.raises(AssertionError):
        assert_manual_only(mutant)


def test_manual_dispatch_input_mutant_is_rejected(workflow):
    mutant = deepcopy(workflow)
    mutant[event_key(mutant)]["workflow_dispatch"] = {"inputs": {"command": {"type": "string"}}}
    with pytest.raises(AssertionError):
        assert_manual_only(mutant)


def test_integration_is_one_bounded_tokenless_refusal(workflow):
    assert_refusal_contract(workflow)


@pytest.mark.parametrize("scope,key,value", [
    ("workflow", "permissions", {"contents": "read"}),
    ("workflow", "env", {"TOKEN": "${{ secrets.SYNTHETIC }}"}),
    ("job", "permissions", {"id-token": "write"}),
    ("job", "environment", "test-dataverse"),
    ("job", "strategy", {"matrix": {"shard": ["live"]}}),
    ("job", "needs", "candidate"),
    ("job", "if", "false"),
    ("job", "continue-on-error", True),
    ("job", "timeout-minutes", 0),
    ("step", "if", "false"),
    ("step", "continue-on-error", True),
    ("step", "uses", "actions/checkout@v6"),
    ("step", "uses", "actions/cache@v6"),
    ("step", "env", {"TOKEN": "${{ secrets.SYNTHETIC }}"}),
    ("step", "run", REFUSAL_SCRIPT.replace("exit 1", "exit 0")),
    ("step", "run", "echo 'Tests passed (or skipped)'\nexit 0\n"),
    ("step", "run", "dotnet test --filter Category=Integration\n"),
])
def test_unsafe_hold_mutants_are_rejected_without_execution(workflow, scope, key, value):
    mutant = deepcopy(workflow)
    job = mutant["jobs"]["integration-tests-hold"]
    target = {"workflow": mutant, "job": job, "step": job["steps"][0]}[scope]
    target[key] = value
    with pytest.raises(AssertionError):
        assert_refusal_contract(mutant)


def test_actual_refusal_bash_fails_and_reports_no_live_tests(workflow, tmp_path):
    # Validate every executable byte before launching only the fixed refusal.
    assert_refusal_contract(workflow)
    bash = Path("C:/Program Files/Git/bin/bash.exe") if os.name == "nt" else Path("/bin/bash")
    assert bash.is_file(), "Bash is required; refusal behavior must not silently skip"
    env = {"PATH": "", "HOME": str(tmp_path), "TMPDIR": str(tmp_path), "LC_ALL": "C"}
    if os.name == "nt":
        env["SYSTEMROOT"] = os.environ["SYSTEMROOT"]
    result = subprocess.run(
        [str(bash), "--noprofile", "--norc", "-e", "-o", "pipefail", "-c",
         workflow["jobs"]["integration-tests-hold"]["steps"][0]["run"]],
        env=env, cwd=tmp_path, stdin=subprocess.DEVNULL,
        capture_output=True, text=True, timeout=CHILD_PROCESS_HANG_BOUND_SECONDS, check=False,
    )
    assert result.returncode == 1, result.stderr
    assert result.stderr == ""
    assert result.stdout == (
        "::error::Live integration validation is held; no live tests were run.\n"
        "Requires exact source/target/suite authorization and reviewed fixture ownership/cleanup "
        "safety or an approved exclusive disposable environment lifecycle.\n"
    )


@pytest.mark.parametrize("name,expected_hash", REVIEWED_WORKFLOW_HASHES.items())
def test_automatic_build_and_test_git_contents_match_reviewed_baselines(name, expected_hash):
    content = (REPO_ROOT / ".github/workflows" / name).read_bytes().replace(b"\r\n", b"\n")
    assert hashlib.sha256(content).hexdigest() == expected_hash


@pytest.mark.parametrize("name,aggregate", [("build.yml", "build-status"), ("test.yml", "test-status")])
def test_automatic_events_and_required_aggregate_names_are_preserved(name, aggregate):
    workflow = load_workflow(name)
    expected_events = {
        "push": {"branches": ["main", "develop"]}, "pull_request": {"branches": ["main", "develop"]},
    }
    expected_name = aggregate
    if name == "test.yml":
        expected_events["workflow_dispatch"] = {}
        expected_name = "${{ github.event_name == 'workflow_dispatch' && 'Native candidate qualification' || 'test-status' }}"
    assert workflow[event_key(workflow)] == expected_events
    selection = next(step for step in workflow["jobs"]["changes"]["steps"]
                     if step.get("uses", "").startswith("dorny/paths-filter@"))
    assert selection["with"]["token"] == "", "pull request selection must not read the changeable PR file list"
    assert selection["with"]["base"] == "${{ github.event.pull_request.base.sha || github.ref }}", (
        "pull requests must use their base commit, and pushes the previous tip of their own branch")
    job = workflow["jobs"][aggregate]
    assert job.get("name", aggregate) == expected_name
    assert job["if"] == "always()"


@pytest.mark.parametrize("name,events", [
    ("credential-store-interop.yml", ("push", "pull_request")),
    ("tui-e2e.yml", ("push", "pull_request")),
    ("reference-cache-trust.yml", ("pull_request",)),
    ("marketplace-listing-gate.yml", ("push",)),
])
def test_path_scoped_checks_cover_both_branches(name, events):
    workflow = load_workflow(name)
    triggers = workflow[event_key(workflow)]
    for event in events:
        assert triggers[event]["branches"] == ["main", "develop"]
        assert triggers[event]["paths"], "preserve the existing scope for this specialized lane"
    if name == "marketplace-listing-gate.yml":
        assert set(triggers["pull_request"]) == {"paths"}, "listing PRs already run on all bases"


@pytest.mark.parametrize("name", ["build.yml", "test.yml"])
def test_pushes_are_not_coalesced_and_other_events_still_cancel(name):
    # The next push needs its parent's completed runs as evidence, so a newer push
    # must not cancel them. Pull requests still cancel superseded runs.
    assert load_workflow(name)["concurrency"] == {
        "group": "${{ github.workflow }}-${{ github.ref }}-"
                 "${{ github.event_name == 'push' && github.run_id || github.event_name }}",
        "cancel-in-progress": True,
    }


def test_build_selects_every_suite_without_an_explicit_proof():
    # A missing or malformed impact result must select the suite, not skip it.
    assert load_workflow("build.yml")["jobs"]["changes"]["outputs"] == {
        name: "${{ steps.impact.outputs.force_full != 'false' && 'true' || steps.filter.outputs." + name + " }}"
        for name in ("code", "extension")
    }


def test_coverage_token_upload_stays_on_its_original_routes():
    workflow = load_workflow("test.yml")
    step = next(step for step in workflow["jobs"]["test"]["steps"]
                if step.get("uses", "").startswith("codecov/codecov-action@"))
    assert step["if"] == "github.ref == 'refs/heads/main' || github.base_ref == 'main'"
