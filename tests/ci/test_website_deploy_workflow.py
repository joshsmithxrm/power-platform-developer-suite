"""website-deploy.yml publishes the checked site from main, and does not fail while GitHub Pages is off."""
from pathlib import Path

import yaml

ROOT = Path(__file__).resolve().parents[2]
WORKFLOW = yaml.safe_load((ROOT / ".github/workflows/website-deploy.yml").read_text(encoding="utf-8"))
TRIGGERS = WORKFLOW[True]  # YAML reads the key "on" as true.
BUILD, DEPLOY = WORKFLOW["jobs"]["build"], WORKFLOW["jobs"]["deploy"]


def test_only_main_is_published() -> None:
    assert set(TRIGGERS) == {"push", "workflow_dispatch"}
    assert TRIGGERS["push"]["branches"] == ["main"]
    assert "website/**" in TRIGGERS["push"]["paths"]
    # A manual run can name any branch.
    assert BUILD["if"] == "github.ref == 'refs/heads/main'"
    assert DEPLOY["needs"] == "build"


def test_the_site_is_checked_before_it_is_published() -> None:
    commands = "\n".join(step.get("run", "") for step in BUILD["steps"])
    assert "npm run check" in commands


def test_nothing_is_deployed_while_pages_is_off() -> None:
    assert BUILD["outputs"]["pages"] == "${{ steps.pages.outputs.enabled }}"
    assert DEPLOY["if"] == "needs.build.outputs.pages == 'true'"
    upload = next(s for s in BUILD["steps"] if "upload-pages-artifact" in s.get("uses", ""))
    assert upload["if"] == "steps.pages.outputs.enabled == 'true'"
