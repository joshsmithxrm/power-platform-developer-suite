"""Offline checks for the live Integration hold, not live execution coverage."""
from copy import deepcopy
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


@pytest.mark.parametrize("name,events", [
    ("credential-store-interop.yml", ("push", "pull_request")),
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


@pytest.mark.parametrize("name", ["build", "test", "credential-store-interop"])
def test_only_runs_of_the_same_workflow_on_the_same_pr_can_supersede_each_other(name):
    workflow = load_workflow(f"{name}.yml")
    # A shared branch group can replace a pending push even with cancellation disabled.
    assert workflow["concurrency"] == {
        "group": "${{ github.event_name == 'pull_request' && format('" + name + "-pr-{0}', github.event.pull_request.number)"
                 " || format('" + name + "-run-{0}', github.run_id) }}",
        "cancel-in-progress": "${{ github.event_name == 'pull_request' }}",
    }
    assert all("concurrency" not in job for job in workflow["jobs"].values())


def test_coverage_token_upload_stays_on_its_original_routes():
    workflow = load_workflow("full-verification.yml")
    step = next(step for step in workflow["jobs"]["dotnet"]["steps"]
                if step.get("uses", "").startswith("codecov/codecov-action@"))
    assert step["if"] == "runner.os == 'Windows' && (inputs.ref || github.base_ref || github.ref_name) == 'main'"
