"""Check real documentation entry points and the executable minimal example."""
from __future__ import annotations

import json
from pathlib import Path
import re
import subprocess
import sys

import pytest
from hang_bound import CHILD_PROCESS_HANG_BOUND_SECONDS  # tests/conftest.py puts tests/ on sys.path

ROOT = Path(__file__).resolve().parents[2]
POLICY = ROOT / "docs/CONTRIBUTOR-LIFECYCLE.md"


@pytest.mark.parametrize("relative", [
    "CONTRIBUTING.md", "docs/MERGE-POLICY.md",
    "docs/runbooks/release.md",
])
def test_entry_points_resolve_to_the_single_shared_policy(relative):
    source = ROOT / relative
    links = re.findall(r"\]\(([^)]*CONTRIBUTOR-LIFECYCLE\.md)\)", source.read_text(encoding="utf-8"))
    assert len(links) == 1
    assert (source.parent / links[0]).resolve(strict=True) == POLICY.resolve(strict=True)


def test_merge_checklist_exposes_routes_and_shared_policy_reference():
    policy = (ROOT / "docs/MERGE-POLICY.md").read_text(encoding="utf-8")
    assert policy.count("## Maintainer merge checklist\n") == 1
    section = policy.split("## Maintainer merge checklist\n", 1)[1].split("\n## ", 1)[0]
    assert "](CONTRIBUTOR-LIFECYCLE.md)" in section
    assert len(re.findall(r"^- \[ \]", section, re.MULTILINE)) == 4
    assert "No external contribution" in section
    assert "Original contributor PR" in section
    assert "Work incorporated elsewhere" in section


def test_pr_template_is_contributor_facing():
    template = (ROOT / ".github/pull_request_template.md").read_text(encoding="utf-8")
    assert template.count("## Testing\n") == 1
    assert "## Contributor provenance" not in template
    assert "CONTRIBUTOR-LIFECYCLE" not in template
    assert "## Live run" not in template
    assert "## Review record" not in template


@pytest.mark.parametrize(("source", "target", "heading"), [
    ("CONTRIBUTING.md", "specs/test-gates.md", "Proof before merge"),
    ("CONTRIBUTING.md", "docs/MERGE-POLICY.md", "Who merges"),
    ("CONTRIBUTING.md", "docs/MERGE-POLICY.md", "Maintainer merge checklist"),
    ("docs/MERGE-POLICY.md", "specs/test-gates.md", "Proof before merge"),
    ("specs/test-gates.md", "docs/MERGE-POLICY.md", "Maintainer merge checklist"),
    ("specs/test-gates.md", "docs/MERGE-POLICY.md", "Decisions and safety"),
])
def test_maintainer_evidence_links_resolve(source, target, heading):
    path = ROOT / source
    anchor = heading.lower().replace(" ", "-")
    links = re.findall(r"\]\(([^)#]+)#" + re.escape(anchor) + r"\)", path.read_text(encoding="utf-8"))
    assert (ROOT / target).resolve(strict=True) in {(path.parent / link).resolve(strict=True) for link in links}
    assert (ROOT / target).read_text(encoding="utf-8").splitlines().count("## " + heading) == 1


def test_documented_no_contribution_example_runs_without_other_evidence(tmp_path):
    match = re.search(r"```json\n(.+?)\n```", POLICY.read_text(encoding="utf-8"), re.DOTALL)
    assert match is not None
    record = json.loads(match[1])
    assert record == {"schema_version": 1, "mode": "none", "reason": "No external contribution is incorporated."}
    path = tmp_path / "record.json"
    path.write_text(json.dumps(record), encoding="utf-8")
    result = subprocess.run(
        [sys.executable, str(ROOT / "scripts/ci/check_contributor_provenance.py"),
         "--record", str(path), "--stage", "plan"],
        cwd=tmp_path, stdin=subprocess.DEVNULL, capture_output=True, text=True, timeout=CHILD_PROCESS_HANG_BOUND_SECONDS, check=False,
    )
    assert result.returncode == 0, result.stderr
    output = json.loads(result.stdout)
    assert output["valid"] is True
