"""Run the authoring workflow's actual selector against local Git histories."""
from __future__ import annotations

import os
from pathlib import Path
import subprocess

import pytest
import yaml

ROOT = Path(__file__).resolve().parents[2]
WORKFLOW = yaml.safe_load((ROOT / ".github/workflows/authoring.yml").read_text(encoding="utf-8"))
JOBS = WORKFLOW["jobs"]
SELECT = next(step for step in JOBS["changes"]["steps"] if step.get("id") == "select")
BASH = "C:/Program Files/Git/bin/bash.exe" if os.name == "nt" else "/bin/bash"
BOTH = {"website", "skills"}


def test_every_event_reaches_the_selector_and_only_explicit_false_skips_a_package():
    triggers = WORKFLOW.get("on", WORKFLOW.get(True))
    assert triggers == {event: {"branches": ["develop", "main"]} for event in ("push", "pull_request")}
    checkout, selector = JOBS["changes"]["steps"]
    assert checkout["uses"].startswith("actions/checkout@")
    assert checkout["with"] == {
        "persist-credentials": False,
        "fetch-depth": "${{ github.event_name == 'push' && '0' || '2' }}",
    }
    assert selector["shell"] == "bash"
    assert selector["env"] == {
        "BASE_SHA": "${{ github.event.pull_request.base.sha || github.event.before }}",
        "PR_HEAD_SHA": "${{ github.event.pull_request.head.sha }}",
    }
    for package in BOTH:
        assert JOBS["changes"]["outputs"][package] == "${{ steps.select.outputs." + package + " }}"
        assert JOBS[package]["needs"] == "changes"
        assert JOBS[package]["if"] == (
            "${{ !cancelled() && (needs.changes.result != 'success' || needs.changes.outputs."
            + package + " != 'false') }}"
        )
    assert JOBS["website"]["runs-on"] == "ubuntu-latest"
    assert JOBS["skills"]["runs-on"] == "${{ matrix.os }}"
    assert JOBS["skills"]["strategy"]["matrix"]["os"] == ["ubuntu-24.04", "windows-latest"]


def git(*args: str) -> str:
    return subprocess.check_output(["git", *args], text=True).strip()


def commit(*paths: str) -> str:
    for name in paths:
        path = Path(name)
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_text("fixture\n", encoding="utf-8")
    git("add", "-A")
    git("commit", "-qm", "fixture")
    return git("rev-parse", "HEAD")


@pytest.fixture
def base(tmp_path, monkeypatch):
    monkeypatch.chdir(tmp_path)
    monkeypatch.setenv("GIT_CONFIG_GLOBAL", os.devnull)
    monkeypatch.setenv("GIT_CONFIG_NOSYSTEM", "1")
    git("init", "-q", "-b", "main")
    git("config", "user.name", "Test")
    git("config", "user.email", "test@example.invalid")
    return commit("README.md")


def selected(base: str, event: str = "push", pr_head: str = "", tested: str | None = None) -> set[str]:
    output = Path(".git/outputs")
    output.write_text("", encoding="utf-8")
    env = {
        **os.environ, "GITHUB_EVENT_NAME": event, "GITHUB_OUTPUT": str(output),
        "GITHUB_SHA": git("rev-parse", "HEAD") if tested is None else tested,
        "BASE_SHA": base, "PR_HEAD_SHA": pr_head,
    }
    subprocess.run([BASH, "--noprofile", "--norc", "-eo", "pipefail", "-c", SELECT["run"]],
                   env=env, check=True, timeout=30)
    flags = dict(line.split("=") for line in output.read_text(encoding="utf-8").splitlines())
    return {package for package in BOTH if flags.get(package) != "false"}


@pytest.mark.parametrize(("paths", "expected"), [
    (["website/docs/start.md"], {"website"}),
    ([".nvmrc"], {"website"}),
    (["skills/evals/example.py"], {"skills"}),
    (["docs/guide.md"], set()),
    (["src/Example.cs"], set()),
    (["website/page.md", "skills/skill.md"], BOTH),
    ([".gitattributes"], BOTH),
    ([".github/workflows/authoring.yml"], BOTH),
])
def test_push_selects_only_affected_packages(base, paths, expected):
    commit(*paths)
    assert selected(base) == expected


@pytest.mark.parametrize("package", sorted(BOTH))
def test_last_path_in_a_large_multicommit_push_is_checked(base, package):
    commit(f"{package}/last.md")
    commit(*(f"docs/{i}.md" for i in range(350)))
    assert selected(base) == {package}


def test_merge_compares_the_tested_tree_with_its_first_parent(base):
    git("switch", "-qc", "topic")
    head = commit("skills/readme.md")
    git("switch", "-q", "main")
    parent = commit("website/readme.md")
    git("merge", "-q", "--no-edit", "topic")
    assert selected(parent, "pull_request", head) == {"skills"}
    assert selected(base, "pull_request", head) == BOTH
    assert selected(parent, "pull_request", base) == BOTH
    assert selected(parent, "pull_request", "") == BOTH


def test_move_out_of_a_package_still_selects_it(base):
    before = commit("skills/example.md")
    git("mv", "skills/example.md", "example.md")
    commit()
    assert selected(before) == {"skills"}


def test_incomplete_comparisons_run_both_packages(base):
    commit("src/Example.cs")
    for invalid in ("", "0" * 40, "a" * 40, "HEAD"):
        assert selected(invalid) == BOTH
    assert selected(base, tested=base) == BOTH
    assert selected(base, event="pull_request") == BOTH
    assert selected(base, event="") == BOTH
