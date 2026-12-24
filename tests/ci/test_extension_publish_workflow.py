"""Tests for extension-publish.yml workflow configuration (AC-14).

Verifies that the workflow triggers on Extension-v* tag pushes and
infers the release channel from the tag version's odd/even minor
convention.

Run with: python -m pytest tests/ci/test_extension_publish_workflow.py -v
"""
from __future__ import annotations

from pathlib import Path

import pytest
import yaml

REPO_ROOT = Path(__file__).resolve().parents[2]
WORKFLOW_PATH = REPO_ROOT / ".github" / "workflows" / "extension-publish.yml"


@pytest.fixture(scope="module")
def workflow() -> dict:
    """Parse the workflow YAML once per module."""
    if not WORKFLOW_PATH.exists():
        pytest.fail(f"extension-publish.yml not found at {WORKFLOW_PATH}")
    return yaml.safe_load(WORKFLOW_PATH.read_text(encoding="utf-8"))


def test_tag_push_trigger(workflow: dict) -> None:
    """AC-14: Workflow triggers on push of Extension-v* tags."""
    on = workflow.get("on") or workflow.get(True)
    assert "push" in on, "Workflow must have a push trigger"
    push = on["push"]
    assert "tags" in push, "Push trigger must filter on tags"
    tags = push["tags"]
    assert any("Extension-v" in t for t in tags), (
        f"Push tags filter must include Extension-v* pattern, got: {tags}"
    )


def test_no_release_trigger(workflow: dict) -> None:
    """The release:published trigger is removed in favor of direct tag push."""
    on = workflow.get("on") or workflow.get(True)
    assert "release" not in on, (
        "release trigger should be removed — replaced by push:tags:Extension-v*"
    )


def test_workflow_dispatch_still_available(workflow: dict) -> None:
    """Manual dispatch keeps dry-run and channel inputs. The VSIX verifier checks channel parity."""
    on = workflow.get("on") or workflow.get(True)
    assert "workflow_dispatch" in on, "workflow_dispatch trigger must be preserved"
    inputs = on["workflow_dispatch"].get("inputs", {})
    assert "dry_run" in inputs, "dry_run input must be preserved"
    assert "channel" in inputs, "channel input must be preserved"


def test_publish_conditions_allow_push_events(workflow: dict) -> None:
    """Publish steps must fire on push events (not just release/dispatch)."""
    workflow_text = WORKFLOW_PATH.read_text(encoding="utf-8")
    assert "github.event_name == 'push'" in workflow_text, (
        "Publish step conditions must allow push events"
    )


def test_channel_inference_from_tag_version(workflow: dict) -> None:
    """AC-14: Channel is inferred from tag version — odd minor = pre-release,
    even minor = stable. The workflow must contain the MINOR % 2 arithmetic."""
    workflow_text = WORKFLOW_PATH.read_text(encoding="utf-8")
    assert "MINOR % 2" in workflow_text, (
        "Channel determination must use MINOR % 2 to infer odd/even convention"
    )
    assert "Extension-v" in workflow_text and "sed" in workflow_text, (
        "Channel determination must parse minor version from Extension-v* tag"
    )


def test_publish_checkout_fetches_full_history_and_tags(workflow: dict) -> None:
    """MinVer must be able to see the shared v* tag."""
    steps = workflow["jobs"]["package"]["steps"]
    checkout = next(step for step in steps if step.get("name") == "Checkout code")
    checkout_with = checkout.get("with", {})
    assert checkout_with.get("fetch-depth") == 0, (
        "Extension publish checkout must fetch full history for MinVer"
    )
    assert checkout_with.get("fetch-tags") is True, (
        "Extension publish checkout must fetch tags for MinVer"
    )


def test_bundle_is_pinned_to_co_release_cli_version(workflow: dict) -> None:
    """The release must find the shared v* tag on its commit and verify the bundle."""
    steps = workflow["jobs"]["package"]["steps"]
    resolve_cli = next(step for step in steps if step.get("id") == "resolve-cli")
    resolve_run = resolve_cli.get("run", "")
    assert "verify_release_inputs.py resolve-cli" in resolve_run
    assert "steps.resolve-tag.outputs.sha" in resolve_run

    bundle = next(step for step in steps if str(step.get("name", "")).startswith("Bundle CLI"))
    bundle_run = bundle.get("run", "")
    assert "--expected-version" in bundle_run
    assert "steps.resolve-cli.outputs.version" in bundle_run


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
