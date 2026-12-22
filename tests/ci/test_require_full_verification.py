"""Every release workflow stops unless its exact commit is on main and passed Full verification."""
from __future__ import annotations

import re
from pathlib import Path

import pytest
import yaml

from scripts.ci import require_full_verification as gate

ROOT = Path(__file__).resolve().parents[2]
COMMIT = "a" * 40
COMMAND = "python scripts/ci/require_full_verification.py"
GOOD = {
    "head_sha": COMMIT,
    "path": ".github/workflows/full-verification.yml",
    "event": "workflow_dispatch",
    "status": "completed",
    "conclusion": "success",
    "head_repository": {"full_name": gate.REPOSITORY},
    "html_url": "https://github.com/example/run/1",
    "id": 1,
}
JOBS = [{"name": "dotnet", "conclusion": "success"}, {"name": "report", "conclusion": "skipped"}]


def workflow(name: str) -> dict:
    return yaml.safe_load((ROOT / ".github/workflows" / name).read_text(encoding="utf-8"))


COMPARISON = f"compare/main...{COMMIT}?per_page=1"


def answer(runs, jobs, status="behind"):
    def fetch(path):
        if path == COMPARISON:
            return {"status": status}
        if path == "actions/runs/1/jobs?filter=latest&per_page=100":
            return {"total_count": len(jobs), "jobs": jobs}
        assert path.startswith(f"actions/workflows/full-verification.yml/runs?head_sha={COMMIT}&event=workflow_dispatch&")
        return {"workflow_runs": runs}
    return fetch


def run_gate(monkeypatch, runs, commit=COMMIT, jobs=JOBS) -> int:
    monkeypatch.setenv("GITHUB_SHA", commit)
    return gate.main(fetch=answer(runs, jobs))


def test_a_passing_run_on_the_same_commit_is_accepted(monkeypatch):
    assert run_gate(monkeypatch, [{**GOOD, "conclusion": "failure"}, GOOD]) == 0


@pytest.mark.parametrize("change", [
    {"head_sha": "b" * 40},
    {"path": ".github/workflows/test.yml"},
    {"event": "pull_request"},
    {"event": "schedule"},
    {"status": "in_progress", "conclusion": None},
    {"conclusion": "failure"},
    {"conclusion": "cancelled"},
    {"conclusion": "skipped"},
    {"head_repository": {"full_name": "someone/fork"}},
    {"head_repository": None},
])
def test_any_other_run_is_refused(monkeypatch, capsys, change):
    assert run_gate(monkeypatch, [{**GOOD, **change}]) == 1
    assert "has no passing Full verification run" in capsys.readouterr().err


@pytest.mark.parametrize("jobs", [
    [],
    [{"name": "report", "conclusion": "skipped"}],
    [*JOBS, {"name": "vsix-artifacts", "conclusion": "skipped"}],
    [*JOBS, {"name": "python", "conclusion": "failure"}],
    [*JOBS, {"name": "python", "conclusion": None}],
])
def test_a_green_run_with_a_job_that_did_not_pass_is_refused(monkeypatch, capsys, jobs):
    assert run_gate(monkeypatch, [GOOD], jobs=jobs) == 1
    assert "has no passing Full verification run" in capsys.readouterr().err


def test_an_incomplete_list_of_jobs_is_refused(monkeypatch, capsys):
    def fetch(path):
        if path == COMPARISON:
            return {"status": "identical"}
        return {"total_count": 101, "jobs": JOBS} if path.startswith("actions/runs/") else {"workflow_runs": [GOOD]}
    monkeypatch.setenv("GITHUB_SHA", COMMIT)
    assert gate.main(fetch=fetch) == 1
    assert "unexpected list of jobs" in capsys.readouterr().err


def test_the_only_optional_job_is_the_nightly_report():
    jobs = workflow("full-verification.yml")["jobs"]
    assert [name for name, job in jobs.items() if "if" in job] == [gate.OPTIONAL_JOB]


def test_no_run_is_refused(monkeypatch):
    assert run_gate(monkeypatch, []) == 1


@pytest.mark.parametrize("response", [None, [], {}, {"workflow_runs": None}])
def test_an_unreadable_answer_is_refused(monkeypatch, capsys, response):
    monkeypatch.setenv("GITHUB_SHA", COMMIT)
    assert gate.main(fetch=lambda path: {"status": "behind"} if path == COMPARISON else response) == 1
    assert "unexpected list" in capsys.readouterr().err


@pytest.mark.parametrize("status", ["identical", "behind"])
def test_a_verified_commit_on_main_is_accepted(monkeypatch, status):
    monkeypatch.setenv("GITHUB_SHA", COMMIT)
    assert gate.main(fetch=answer([GOOD], JOBS, status)) == 0


@pytest.mark.parametrize("status", ["ahead", "diverged"])
def test_a_verified_commit_that_is_not_on_main_is_refused(monkeypatch, capsys, status):
    monkeypatch.setenv("GITHUB_SHA", COMMIT)
    assert gate.main(fetch=answer([GOOD], JOBS, status)) == 1
    assert "is not on main" in capsys.readouterr().err


@pytest.mark.parametrize("response", [None, [], {}, {"status": None}, {"status": "new-status"}])
def test_an_unreadable_comparison_is_refused(monkeypatch, capsys, response):
    monkeypatch.setenv("GITHUB_SHA", COMMIT)
    good = answer([GOOD], JOBS)
    assert gate.main(fetch=lambda path: response if path == COMPARISON else good(path)) == 1
    assert "unexpected comparison" in capsys.readouterr().err


def test_a_failed_lookup_is_refused(monkeypatch, capsys):
    def fail(_):
        raise RuntimeError("GitHub did not return the Full verification runs: 503")
    monkeypatch.setenv("GITHUB_SHA", COMMIT)
    assert gate.main(fetch=fail) == 1
    assert "503" in capsys.readouterr().err


@pytest.mark.parametrize("commit", ["", "main", "a" * 39])
def test_a_missing_or_short_commit_is_refused(monkeypatch, capsys, commit):
    assert run_gate(monkeypatch, [{**GOOD, "head_sha": commit}], commit) == 1
    assert "not a full commit ID" in capsys.readouterr().err


def test_a_manual_run_cannot_be_pointed_at_another_commit():
    # The gate relies on this: with an input, the recorded commit could differ from the tested one.
    triggers = workflow("full-verification.yml")[True]
    assert "workflow_dispatch" in triggers and not triggers["workflow_dispatch"]


def ancestors(jobs: dict, name: str) -> set[str]:
    needs = jobs[name].get("needs", [])
    needs = [needs] if isinstance(needs, str) else needs
    return set(needs).union(*(ancestors(jobs, need) for need in needs))


@pytest.mark.parametrize("name,gate_job", [
    ("publish-nuget.yml", "require-full-verification"),
    ("release-cli.yml", "require-full-verification"),
    ("extension-publish.yml", "preflight"),
])
def test_every_release_job_waits_for_the_gate(name, gate_job):
    jobs = workflow(name)["jobs"]
    for job in set(jobs) - {gate_job}:
        assert gate_job in ancestors(jobs, job), (name, job)
    assert "needs" not in jobs[gate_job] and not jobs[gate_job].get("continue-on-error")
    assert jobs[gate_job]["permissions"] == {"contents": "read", "actions": "read"}
    steps = [step for step in jobs[gate_job]["steps"] if step.get("run") == COMMAND]
    assert len(steps) == 1 and not steps[0].get("continue-on-error")
    assert steps[0]["env"] == {"GH_TOKEN": "${{ github.token }}"}
    if name == "extension-publish.yml":
        # Only a dry run, which publishes nothing, may skip the check.
        assert steps[0]["if"] == "github.event_name == 'push' || !inputs.dry_run"
    else:
        assert "if" not in steps[0] and "if" not in jobs[gate_job]


def test_nuget_publish_cannot_run_when_the_gate_stopped_the_build():
    # Without a status function GitHub skips a job whose needed job did not succeed.
    jobs = workflow("publish-nuget.yml")["jobs"]
    assert jobs["publish"]["needs"] == "build-package"
    for name, job in jobs.items():
        condition = str(job.get("if", ""))
        # GitHub ignores case and allows a space before the bracket.
        assert not re.search(r"\b(always|failure|cancelled)\s*\(", condition, re.I), name
