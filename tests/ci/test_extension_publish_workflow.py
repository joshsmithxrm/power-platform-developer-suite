"""Tests for extension-publish.yml: the shared tag publishes the extension, with the version of that tag.

Run with: python -m pytest tests/ci/test_extension_publish_workflow.py -v
"""
from __future__ import annotations

import json
from pathlib import Path

import pytest
import yaml

REPO_ROOT = Path(__file__).resolve().parents[2]
WORKFLOW_PATH = REPO_ROOT / ".github" / "workflows" / "extension-publish.yml"
PACK_SCRIPT = REPO_ROOT / "scripts" / "ci" / "pack_extension.sh"


@pytest.fixture(scope="module")
def workflow() -> dict:
    """Parse the workflow YAML once per module."""
    if not WORKFLOW_PATH.exists():
        pytest.fail(f"extension-publish.yml not found at {WORKFLOW_PATH}")
    return yaml.safe_load(WORKFLOW_PATH.read_text(encoding="utf-8"))


def test_the_shared_tag_publishes_the_extension_and_a_candidate_does_not(workflow: dict) -> None:
    """One tag for the whole release (docs/VERSIONING.md, 1.1). GitHub applies the patterns in order."""
    on = workflow.get("on") or workflow.get(True)
    assert set(on) == {"push", "workflow_dispatch"}
    assert on["push"] == {"tags": ["v*", "!v*-*"]}
    assert set(on["workflow_dispatch"]["inputs"]) == {"dry_run"}


def test_the_version_comes_from_the_tag_only() -> None:
    """The repository holds no version of the extension, so a release needs no commit that changes it."""
    extension = REPO_ROOT / "src/PPDS.Extension"
    package = json.loads((extension / "package.json").read_text(encoding="utf-8"))
    lock = json.loads((extension / "package-lock.json").read_text(encoding="utf-8"))
    assert package["version"] == lock["version"] == lock["packages"][""]["version"] == "0.0.0"
    script = PACK_SCRIPT.read_text(encoding="utf-8")
    assert "verify_release_inputs.py extension-version --tag" in script
    assert '--expected-version "$version"' in script
    assert 'vsce package "$version" --no-update-package-json' in script
    assert "--pre-release" not in script + WORKFLOW_PATH.read_text(encoding="utf-8")


def test_the_release_is_rehearsed_with_the_script_that_makes_it(workflow: dict) -> None:
    full = yaml.safe_load((WORKFLOW_PATH.parent / "full-verification.yml").read_text(encoding="utf-8"))["jobs"]
    rehearsal = full["extension-release-rehearsal"]
    assert rehearsal["permissions"] == {"contents": "read"} and "environment" not in rehearsal
    assert "extension-release-rehearsal" in full["report"]["needs"]
    package = workflow["jobs"]["package"]
    command = rehearsal["steps"][-1]["run"]
    assert f"for target in {' '.join(package['strategy']['matrix']['target'])}; do" in command
    assert 'bash scripts/ci/pack_extension.sh v999.0.0 "$target"' in command
    # Several platforms are packaged from one folder, so each starts without the CLI of the one before.
    script = PACK_SCRIPT.read_text(encoding="utf-8")
    assert script.index("rm -rf bin") < script.index("npm run bundle:cli")
    assert rehearsal["runs-on"] == package["runs-on"]
    runs = [step.get("run", "") for step in package["steps"]]
    assert [run for run in runs if "vsce" in run or "bundle:cli" in run] == []
    assert 'bash scripts/ci/pack_extension.sh "$GITHUB_REF_NAME" "${{ matrix.target }}"' in runs


def test_publish_checkout_fetches_full_history_and_tags(workflow: dict) -> None:
    """MinVer must be able to see the release tag."""
    steps = workflow["jobs"]["package"]["steps"]
    checkout = next(step for step in steps if step.get("name") == "Checkout code")
    checkout_with = checkout.get("with", {})
    assert checkout_with.get("fetch-depth") == 0, (
        "Extension publish checkout must fetch full history for MinVer"
    )
    assert checkout_with.get("fetch-tags") is True, (
        "Extension publish checkout must fetch tags for MinVer"
    )


def test_only_the_publish_job_can_publish(workflow: dict) -> None:
    """Building and testing run without a publishing identity; the job that has one runs no package scripts."""
    text = WORKFLOW_PATH.read_text(encoding="utf-8")
    assert "secrets." not in text and "VSCE_PAT" not in text
    holders = [name for name, job in workflow["jobs"].items() if "id-token" in (job.get("permissions") or {})]
    assert holders == ["publish"]
    publish = workflow["jobs"]["publish"]
    assert publish["permissions"] == {"contents": "read", "id-token": "write"}
    runs = [step["run"] for step in publish["steps"] if "run" in step]
    assert [run for run in runs if run.startswith("npm ")] == ["npm ci --ignore-scripts"]
    assert "--oidc" in runs[-1]
    # A failed upload must not cancel the other platforms halfway.
    assert publish["strategy"]["fail-fast"] is False


def test_release_builds_restore_no_shared_cache(workflow: dict) -> None:
    """A release tag could otherwise restore files saved by an ordinary branch build."""
    for job in workflow["jobs"].values():
        for step in job["steps"]:
            assert not step.get("uses", "").startswith("actions/cache")
            if step.get("uses", "").startswith("actions/setup-node@"):
                assert "cache" not in step["with"]
                assert step["with"]["package-manager-cache"] is False


def test_every_job_with_a_publishing_identity_uses_the_release_environment() -> None:
    """The release environment accepts release tags only, so a branch cannot reach a publishing identity.

    GitHub Pages also needs an identity. NuGet and the Marketplace accept only the release environment,
    so the one from github-pages is worth nothing there. That job runs GitHub's deploy action and no script.
    """
    checked = []
    for path in sorted(WORKFLOW_PATH.parent.glob("*.yml")):
        loaded = yaml.safe_load(path.read_text(encoding="utf-8"))
        for name, job in loaded["jobs"].items():
            if (path.name, name) == ("website-deploy.yml", "deploy"):
                assert job["environment"]["name"] == "github-pages"
                assert [step.get("uses") for step in job["steps"]] == ["actions/deploy-pages@v5"]
            elif "id-token" in (job.get("permissions") or {}):
                assert job.get("environment") == "release", (path.name, name)
                checked.append((path.name, name))
    assert checked == [
        ("extension-publish.yml", "publish"),
        ("publish-nuget.yml", "publish"),
    ]
