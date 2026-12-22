"""Tests for the tag-driven release check and the release plan's revision guard."""
from __future__ import annotations

import sys
from pathlib import Path

import pytest

yaml = pytest.importorskip("yaml")

REPO_ROOT = Path(__file__).resolve().parents[2]
WORKFLOW_DIR = REPO_ROOT / ".github" / "workflows"
sys.path.insert(0, str(REPO_ROOT / "scripts" / "ci"))

import release_plan as rp  # noqa: E402


def test_no_workflow_uses_pull_request_target():
    """GitHub blocks this event by default in public repositories, so such a workflow would never run."""
    users = []
    for path in sorted(WORKFLOW_DIR.glob("*.yml")):
        workflow = yaml.load(path.read_text(encoding="utf-8"), Loader=yaml.BaseLoader)
        if "pull_request_target" in workflow["on"]:
            users.append(path.name)
    assert users == []


def test_release_plan_rejects_graph_revision_skew(monkeypatch):
    """The CLI refuses a diff/graph revision mismatch."""
    def fake_git(_repo_root, *args, **_kwargs):
        assert args[0] == "rev-parse"
        return "newer-main\n" if args[1] == "HEAD" else "event-merge\n"

    monkeypatch.setattr(rp, "_git", fake_git)
    with pytest.raises(RuntimeError, match="graph revision mismatch"):
        rp.ensure_graph_revision(REPO_ROOT, "event-merge")
