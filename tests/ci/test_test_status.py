"""Behavior and workflow wiring for the required test aggregate."""
import importlib.util
import re
from pathlib import Path

import pytest
import yaml

ROOT = Path(__file__).resolve().parents[2]
spec = importlib.util.spec_from_file_location("test_status", ROOT / "scripts/ci/check_test_status.py")
gate = importlib.util.module_from_spec(spec)
spec.loader.exec_module(gate)


def needs(selected="true", result="success"):
    return {
        "changes": {"result": "success", "outputs": {"code": "false", "extraction": "false", "python": selected,
                                                     "skip_bulk": "false", "full_except_bulk": "false"}},
        "test": {"result": "skipped"},
        "test-linux": {"result": "skipped"},
        "single-file-extraction": {"result": "skipped"},
        "vsix-artifacts": {"result": "skipped"},
        "python-tests": {"result": result, "outputs": {"evidence": "full"}},
    }


@pytest.mark.parametrize("selected,result,passes", [
    ("true", "success", True), ("true", "failure", False),
    ("true", "cancelled", False), ("true", "skipped", False),
    ("true", "missing", False), ("false", "skipped", False),  # Every run needs the Python suite.
    ("false", "success", False), ("false", "cancelled", False),
    ("false", "failure", False), ("false", "missing", False),
    (None, "skipped", False), ("", "success", False), (None, "success", False),
])
def test_suite_truth_table(selected, result, passes):
    assert (not gate.failures(needs(selected, result))) == passes


@pytest.mark.parametrize("flag,jobs", [
    ("code", ["test", "test-linux"]), ("extraction", ["single-file-extraction", "vsix-artifacts"]),
])
@pytest.mark.parametrize("selected,result,passes", [
    ("true", "success", True), ("true", "skipped", False), ("false", "skipped", True), ("false", "success", True),
    ("false", "failure", False), ("false", "cancelled", False), (None, "skipped", False), ("", "success", False),
])
def test_other_suites_may_be_left_out(flag, jobs, selected, result, passes):
    payload = needs()
    payload["changes"]["outputs"][flag] = selected
    for job in jobs:
        payload[job]["result"] = result
    assert (not gate.failures(payload)) == passes


@pytest.mark.parametrize("python,skip_bulk,evidence,passes", [
    ("true", "false", "full", True), ("true", "true", "reduced", True),
    ("true", "false", "reduced", False),  # The bulk tests were needed, but were left out.
    ("true", "true", "full", False), ("true", "false", "", False), ("true", "false", None, False),
    ("true", "true", None, False), ("true", None, "full", False), ("true", "", "reduced", False),
    ("true", "True", "reduced", False),
    # A run without the Python suite is never accepted, such as when only the root CHANGELOG.md changed.
    ("false", "true", None, False), ("false", "false", None, False), ("false", None, None, False),
    ("false", "true", "reduced", False), (None, "true", "reduced", False), ("", "true", "reduced", False),
    ("True", "true", "reduced", False),
])
def test_python_suite_must_prove_that_it_ran_what_was_selected(python, skip_bulk, evidence, passes):
    payload = needs(python, "skipped" if evidence is None and python != "true" else "success")
    payload["changes"]["outputs"]["skip_bulk"] = skip_bulk
    payload["python-tests"]["outputs"] = {} if evidence is None else {"evidence": evidence}
    assert (not gate.failures(payload)) == passes


def full_except_bulk():
    """A green run that left out only the bulk tests."""
    payload = needs()
    payload["changes"]["outputs"].update(code="true", extraction="true", skip_bulk="true", full_except_bulk="true")
    for job in ("test", "test-linux", "single-file-extraction", "vsix-artifacts"):
        payload[job]["result"] = "success"
    payload["python-tests"]["outputs"]["evidence"] = "reduced"
    return payload


def test_leaving_out_only_the_bulk_tests_needs_every_other_suite():
    assert gate.failures(full_except_bulk()) == []
    for job in ("test", "test-linux", "single-file-extraction", "vsix-artifacts", "python-tests"):
        for result in ("failure", "cancelled", "skipped", "missing"):
            payload = full_except_bulk()
            payload[job]["result"] = result
            assert gate.failures(payload), (job, result)


@pytest.mark.parametrize("change", [
    {"code": "false"}, {"extraction": "false"}, {"skip_bulk": "false"}, {"full_except_bulk": None},
    {"full_except_bulk": ""}, {"full_except_bulk": "True"}, {"evidence": "full"}, {"evidence": None},
])
def test_full_except_bulk_rejects_anything_else(change):
    payload = full_except_bulk()
    outputs = payload["changes"]["outputs"]
    for name, value in change.items():
        target = payload["python-tests"]["outputs"] if name == "evidence" else outputs
        target.pop(name) if value is None else target.update({name: value})
    if change.get("code") == "false" or change.get("extraction") == "false":
        for job in ("test", "test-linux", "single-file-extraction", "vsix-artifacts"):
            payload[job]["result"] = "skipped"  # Even when the unselected suites skip as allowed.
    assert gate.failures(payload)


@pytest.mark.parametrize("result", ["failure", "cancelled", "skipped", "missing"])
def test_evidence_does_not_replace_the_result(result):
    assert gate.failures(needs("true", result))


def test_missing_python_job_or_outputs_fail():
    payload = needs()
    del payload["python-tests"]["outputs"]
    assert gate.failures(payload)
    del payload["python-tests"]
    assert gate.failures(payload)


@pytest.mark.parametrize("result", ["failure", "cancelled", "skipped", None])
def test_classifier_must_succeed(result):
    payload = needs()
    payload["changes"]["result"] = result
    assert gate.failures(payload)


def test_needed_dotnet_cannot_unexpectedly_skip():
    payload = needs()
    payload["changes"]["outputs"]["code"] = "true"
    assert gate.failures(payload)


@pytest.mark.parametrize("job", ["test", "test-linux"])
@pytest.mark.parametrize("result", ["failure", "cancelled", "skipped", "missing"])
def test_selected_dotnet_suite_must_succeed_on_each_platform(job, result):
    payload = needs()
    payload["changes"]["outputs"]["code"] = "true"
    payload["test"]["result"] = payload["test-linux"]["result"] = "success"
    assert gate.failures(payload) == []
    payload[job]["result"] = result
    assert any(error.startswith(f"{job}:") for error in gate.failures(payload))


def test_linux_dotnet_suite_runs_the_same_tests_and_feeds_the_gate():
    jobs = yaml.safe_load((ROOT / ".github/workflows/test.yml").read_text())["jobs"]
    windows, linux = jobs["test"], jobs["test-linux"]
    assert windows["runs-on"] == "windows-latest" and linux["runs-on"] == "ubuntu-latest"
    assert linux["needs"] == "changes" and linux["if"] == windows["if"] == "needs.changes.outputs.code == 'true'"
    assert linux["timeout-minutes"] <= 30
    assert "test-linux" in jobs["test-status"]["needs"]
    assert ("code", "test-linux") in gate.SUITES

    def step(job, name):
        return next(item for item in job["steps"] if item.get("name") == name)

    # Same SDKs and the same selection of tests; only coverage collection differs.
    assert step(linux, "Setup .NET")["with"] == step(windows, "Setup .NET")["with"]
    selection = '--filter "Category!=Integration"'
    assert selection in step(windows, "Test with Coverage")["run"]
    assert step(linux, "Test")["run"] == f"dotnet test --configuration Release --no-build --verbosity normal {selection}"
    assert "continue-on-error" not in linux and all("continue-on-error" not in item for item in linux["steps"])
    assert "secrets." not in yaml.safe_dump(linux)


@pytest.mark.parametrize("result", ["failure", "cancelled", "skipped", "missing"])
def test_selected_vsix_matrix_must_succeed(result):
    payload = needs()
    payload["changes"]["outputs"]["extraction"] = "true"
    payload["single-file-extraction"]["result"] = "success"
    payload["vsix-artifacts"]["result"] = result
    assert any("vsix-artifacts" in error for error in gate.failures(payload))


@pytest.mark.parametrize("status", ["success", "skipped", "failure", "cancelled", None])
def test_instruction_pr_requires_policy_job(status):
    payload = needs("false", "skipped")
    payload["changes"]["outputs"]["instructions_only"] = "true"
    if status:
        payload["instruction-policy"] = {"result": status}
    assert (not gate.failures(payload)) == (status == "success")


def test_reusable_python_suite_feeds_always_reporting_gate():
    workflow = yaml.safe_load((ROOT / ".github/workflows/test.yml").read_text())
    trigger = workflow.get("on", workflow.get(True))
    assert "paths" not in trigger["pull_request"]
    jobs = workflow["jobs"]
    assert jobs["python-tests"]["uses"] == "./.github/workflows/workflow-tests.yml"
    assert jobs["python-tests"]["if"] == "needs.changes.outputs.python == 'true'"
    assert jobs["changes"]["outputs"]["python"] == "${{ steps.impact.outputs.instructions_only != 'true' }}"
    assert {"python-tests", "instruction-policy"} <= set(jobs["test-status"]["needs"])
    assert jobs["instruction-policy"]["if"] == "needs.changes.outputs.instructions_only == 'true'"
    assert jobs["instruction-policy"]["steps"][-1]["run"] == "python -m pytest tests/ci/test_recovery_delegation.py -q"
    assert jobs["test-status"]["if"] == "always()"
    step = jobs["test-status"]["steps"][-1]
    assert step["env"]["TEST_NEEDS_JSON"] == "${{ toJSON(needs) }}"
    assert step["run"] == "python3 scripts/ci/check_test_status.py"
    filters = yaml.safe_load(jobs["changes"]["steps"][1]["with"]["filters"])
    for required in ["src/**", "tests/**", "scripts/**", ".github/**", "specs/**", ".claude/**", "README.md",
                     "pyproject.toml", "pytest.ini", "**/conftest.py", "**/requirements*.txt"]:
        assert required in filters["python"]
    called = yaml.safe_load((ROOT / ".github/workflows/workflow-tests.yml").read_text())
    called_triggers = called.get("on", called.get(True))
    assert "workflow_call" in called_triggers
    assert "pull_request" not in called_triggers
    assert "push" not in called_triggers
    assert "concurrency" not in called
    # tests/ci/test_ci_shard.py checks the shards and their gate.
    assert any(step.get("run") == "python -m pytest tests/ -q"
               for step in called["jobs"]["workflow-tests"]["steps"])
    # The Windows job must keep existing and keep failing (not skipping) without its tools.
    windows = called["jobs"]["windows-tool-tests"]
    assert windows["runs-on"] == "windows-2025" and windows["env"]["PPDS_REQUIRE_WINDOWS_TOOLS"] == "1"
    assert windows["timeout-minutes"] <= 30
    dotnet = next(step for step in windows["steps"] if step.get("uses", "").startswith("actions/setup-dotnet@"))
    assert re.fullmatch(r"actions/setup-dotnet@[0-9a-f]{40}", dotnet["uses"])  # Pinned to a commit.
    assert dotnet["with"] == {"global-json-file": "global.json"}
    command = next(step["run"] for step in windows["steps"] if "pytest" in step.get("run", "") and "-q" in step["run"])
    for target in ("tests/ci/test_inspect_release_assemblies.py",
                   "test_pwsh_needs_pathext_to_launch_a_native_tool_under_the_driver_environment",
                   "test_signer_process_preserves_common_data_without_inheriting_secrets"):
        assert target in command
