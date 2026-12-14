"""Check the published manual gates. These tests cannot establish live permission or proof."""
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
POLICY = (ROOT / "docs/MERGE-POLICY.md").read_text(encoding="utf-8")
GATES = (ROOT / "specs/test-gates.md").read_text(encoding="utf-8")


def section(document, heading):
    marker = f"## {heading}\n"
    assert document.count(marker) == 1
    body = document.split(marker)[1].split("\n## ", 1)[0]
    return " ".join(body.split())


def test_data_integrity_requires_a_verified_fix_before_release():
    safety = section(POLICY, "Decisions and safety")
    assert "Stop affected work and notify the maintainer immediately for wrong data" in safety
    assert "data loss, unguarded writes or wrong-target writes" in safety
    assert "Fix the defect and verify the fix before the affected merge or release." in safety
    assert "Mitigation alone is insufficient." in safety


def test_access_denial_requires_a_target_specific_maintainer_decision():
    safety = section(POLICY, "Decisions and safety")
    assert "A denied request ends that attempt." in safety
    assert "Only the maintainer, informed of the denial, may explicitly authorize" in safety
    assert "a specific alternate route for that one target" in safety
    assert "without that approval and any required external permissions" in safety


def test_grouped_minor_tooling_still_needs_area_tests():
    groups = section(POLICY, "Grouped Dependabot PRs")
    assert "Any minor update in a group requires at least Group B, including tooling" in groups
    assert "even if the classifier reports Group A" in groups
    assert "Group C always takes precedence." in groups
    assert "Run the affected area's tests before independent review." in groups


def test_live_proof_precedes_formal_review_but_allows_safety_inspection():
    proof = section(GATES, "Proof before merge")
    assert proof.count("| P2 |") == 1
    rule = proof.split("| P2 |")[1].split("|", 1)[0]
    assert "reads from or writes to Dataverse, obtain live proof before formal review" in rule
    assert "Inspect untrusted code for safety first." in rule
    assert "neither authorizes access nor counts as formal review" in rule
    assert "Repeat live verification before reviewing a change that affects the evidence" in rule
    assert "leaves review and merge blocked" in rule
