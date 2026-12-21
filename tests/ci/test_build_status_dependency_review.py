"""Behavior and path selection of the required Build aggregate."""
from __future__ import annotations

from fnmatch import fnmatchcase
import os
import re
import subprocess
from pathlib import Path

import pytest
import yaml

ROOT = Path(__file__).resolve().parents[2]
BASH = Path("C:/Program Files/Git/bin/bash.exe") if os.name == "nt" else Path("/bin/bash")


def jobs() -> dict:
    return yaml.safe_load((ROOT / ".github/workflows/build.yml").read_text(encoding="utf-8"))["jobs"]


def run_gate(
    event: str, review: str, others: str = "success", *, code: str = "true",
    extension: str = "true", instructions_only: str = "false", results: dict | None = None, classifier: str = "success",
) -> subprocess.CompletedProcess:
    """Run the real gate script with the workflow expressions filled in."""
    step = next(step for step in jobs()["build-status"]["steps"] if step.get("name") == "Check build status")
    values = {"github.event_name": event, "needs.dependency-review.result": review, "needs.changes.result": classifier,
              "needs.changes.outputs.instructions_only": instructions_only, "needs.changes.outputs.code": code, "needs.changes.outputs.extension": extension}
    values.update({f"needs.{name}.result": value for name, value in (results or {}).items()})
    rendered = re.sub(r"\$\{\{([^}]*)\}\}", lambda match: values.get(match.group(1).strip(), others), step["run"])
    assert "${{" not in rendered
    assert BASH.is_file(), "Bash is required; the gate's behaviour must not silently skip"
    env = {**os.environ, **{key: values[expr.removeprefix("${{ ").removesuffix(" }}")]
                           for key, expr in step["env"].items()}}
    return subprocess.run([str(BASH), "--noprofile", "--norc", "-e", "-c", rendered],
                          env=env, stdin=subprocess.DEVNULL, capture_output=True, text=True, timeout=30, check=False)


def test_dependency_review_is_wired_into_the_required_gate():
    review, gate = jobs()["dependency-review"], jobs()["build-status"]
    assert review["if"] == "github.event_name == 'pull_request'"
    assert "continue-on-error" not in review and all("continue-on-error" not in step for step in review["steps"])
    action = next(step for step in review["steps"] if step.get("uses", "").startswith("actions/dependency-review-action@"))
    assert action["with"]["fail-on-severity"] == "high"
    assert "dependency-review" in gate["needs"] and gate["if"] == "always()"


def test_pull_request_passes_when_dependency_review_succeeded():
    result = run_gate("pull_request", "success")
    assert result.returncode == 0, result.stdout + result.stderr


@pytest.mark.parametrize("review", ["failure", "cancelled", "skipped", ""])
def test_pull_request_is_blocked_unless_dependency_review_succeeded(review):
    result = run_gate("pull_request", review)
    assert result.returncode == 1
    assert "Dependency review did not succeed on a pull request" in result.stdout


def test_instruction_pilot_reports_why_product_jobs_skipped():
    result = run_gate("pull_request", "success", "skipped", code="false", extension="false", instructions_only="true")
    assert result.returncode == 0, result.stdout + result.stderr
    assert "dependency-review: success" in result.stdout
    for job in ("build", "extension", "extension-node22", "extension-e2e"):
        assert f"{job}: skipped (root instruction PR; product suite selected=false)" in result.stdout


def test_push_passes_with_dependency_review_skipped_by_design():
    result = run_gate("push", "skipped")
    assert result.returncode == 0, result.stdout + result.stderr


@pytest.mark.parametrize("review", ["failure", "cancelled", "success", ""])
def test_push_rejects_any_other_dependency_review_result(review):
    result = run_gate("push", review)
    assert result.returncode == 1
    assert "unexpected result on a push" in result.stdout


@pytest.mark.parametrize("event", ["workflow_dispatch", "pull_request_target", "merge_group", "schedule", ""])
@pytest.mark.parametrize("review", ["success", "skipped", "failure"])
def test_an_event_without_a_rule_fails_closed(event, review):
    result = run_gate(event, review)
    assert result.returncode == 1
    assert "No dependency review rule for event" in result.stdout


@pytest.mark.parametrize("event,review", [("pull_request", "success"), ("push", "skipped")])
def test_a_failed_build_still_blocks_when_dependency_review_is_satisfied(event, review):
    result = run_gate(event, review, others="failure")
    assert result.returncode == 1
    assert "Build failed" in result.stdout


@pytest.mark.parametrize("code,extension,compiled,units,e2e", [
    ("false", "false", "skipped", "skipped", "skipped"),
    ("true", "false", "success", "success", "skipped"),
    ("false", "true", "skipped", "success", "success"),
    ("true", "true", "success", "success", "success"),
    ("false", "false", "success", "success", "success"),
])
def test_build_accepts_valid_job_selection(code, extension, compiled, units, e2e):
    results = {"build": compiled, "extension": units, "extension-node22": units, "extension-e2e": e2e}
    result = run_gate("pull_request", "success", code=code, extension=extension, results=results)
    assert result.returncode == 0, result.stdout + result.stderr


@pytest.mark.parametrize("code,extension,job", [
    ("true", "false", "build"),
    ("true", "false", "extension"),
    ("false", "true", "extension"),
    ("true", "false", "extension-node22"),
    ("false", "true", "extension-node22"),
    ("false", "true", "extension-e2e"),
])
def test_a_selected_job_cannot_skip(code, extension, job):
    result = run_gate("pull_request", "success", code=code, extension=extension, results={job: "skipped"})
    assert result.returncode == 1
    assert f"{job} selected=true result=skipped" in result.stdout


@pytest.mark.parametrize("job", ["build", "extension", "extension-node22", "extension-e2e"])
@pytest.mark.parametrize("bad", ["failure", "cancelled", ""])
def test_even_an_unselected_job_cannot_fail_or_disappear(job, bad):
    result = run_gate("push", "skipped", code="false", extension="false", results={job: bad})
    assert result.returncode == 1
    assert f"{job} selected=false result={bad}" in result.stdout


@pytest.mark.parametrize("code,extension", [("", "false"), ("false", ""), ("x", "true"), ("true", "False")])
def test_build_rejects_invalid_selections(code, extension):
    result = run_gate("push", "skipped", code=code, extension=extension)
    assert result.returncode == 1
    assert "invalid path classification" in result.stdout


def test_classification_failure_blocks_build():
    result = run_gate("pull_request", "success", classifier="failure")
    assert result.returncode == 1
    assert "Changes detection failed" in result.stdout


@pytest.mark.parametrize("path,dotnet,extension", [
    ("Directory.Build.props", True, False), ("Directory.Packages.props", True, False),
    ("tests/Directory.Build.props", True, False), ("src/PPDS.Cli/Build.targets", True, False),
    ("global.json", True, False), ("NuGet.config", True, False), ("nuget.config", True, False),
    (".editorconfig", True, False), ("PPDS.sln", True, False),
    ("src/PPDS.Cli/Program.cs", True, False), ("src/PPDS.Auth/PPDS.Auth.csproj", True, False),
    (".github/workflows/build.yml", True, True),
    ("src/PPDS.Extension/src/extension.ts", False, True), ("package-lock.json", False, True),
    ("docs/guide.md", False, False),
])
def test_source_path_selects_the_intended_jobs(path, dotnet, extension):
    workflow_jobs = jobs()
    changes = workflow_jobs["changes"]
    step = next(step for step in changes["steps"] if step.get("id") == "filter")
    filters = yaml.safe_load(step["with"]["filters"])
    # The path filters decide only after an explicit force_full=false; anything else selects every job.
    assert changes["outputs"] == {
        name: "${{ steps.impact.outputs.force_full != 'false' && 'true' || steps.filter.outputs." + name + " }}"
        for name in ("code", "extension")} | {"instructions_only": "${{ steps.impact.outputs.instructions_only == 'true' }}"}
    assert {name: any(fnmatchcase(path, glob) for glob in globs) for name, globs in filters.items()} == {
        "code": dotnet, "extension": extension}
    code_if = "needs.changes.outputs.code == 'true'"
    extension_if = "needs.changes.outputs.extension == 'true'"
    assert workflow_jobs["build"]["if"] == code_if
    assert workflow_jobs["extension-e2e"]["if"] == extension_if
    for unit_job in ("extension", "extension-node22"):
        assert workflow_jobs[unit_job]["if"] == f"{code_if} || {extension_if}"
