"""Offline checks on workflow triggers, concurrency and the coverage upload."""
from pathlib import Path

import pytest
import yaml

REPO_ROOT = Path(__file__).resolve().parents[2]


def load_workflow(name):
    return yaml.safe_load((REPO_ROOT / ".github/workflows" / name).read_text(encoding="utf-8"))


def event_key(workflow):
    return "on" if "on" in workflow else True  # YAML 1.1 parses unquoted on as True.


@pytest.mark.parametrize("name,events", [
    ("credential-store-interop.yml", ("push", "pull_request")),
    ("reference-cache-trust.yml", ("pull_request",)),
    ("marketplace-listing-gate.yml", ("push",)),
])
def test_path_scoped_checks_run_on_main(name, events):
    workflow = load_workflow(name)
    triggers = workflow[event_key(workflow)]
    for event in events:
        assert triggers[event]["branches"] == ["main"]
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
    assert step["if"] == "runner.os == 'Windows' && github.ref_name == 'main'"
