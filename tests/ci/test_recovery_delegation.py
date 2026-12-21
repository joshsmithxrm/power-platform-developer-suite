"""Check the recovery delegation text in the real policy documents."""

import re
from pathlib import Path

import pytest

ROOT = Path(__file__).resolve().parents[2]
POLICY = ROOT / "docs" / "MERGE-POLICY.md"
RULES = ROOT / "docs" / "MAINTAINER-SESSION-RULES.md"
GUIDE = ROOT / "AGENTS.md"
SCOPE = ["joshsmithxrm/power-platform-developer-suite", "develop", "ppds-agent", "approved CI optimization and delivery policy, including their initial changes, the approved pilot and in-scope 2.0 backlog repairs"]


def test_claude_imports_shared_instructions():
    assert (ROOT / "CLAUDE.md").read_text(encoding="utf-8").splitlines()[:1] == ["@AGENTS.md"]
    for link in re.findall(r"\]\(([^ )]+)\)", GUIDE.read_text(encoding="utf-8")):
        target = link.partition("#")[0]
        if target and ":" not in target:
            assert (ROOT / target).is_file(), f"Missing project reference in AGENTS.md: {target}"


@pytest.mark.parametrize(("file", "heading"), [
    ("specs/test-gates.md", "Proof before merge"),
    ("docs/MERGE-POLICY.md", "Who merges"),
    ("docs/MERGE-POLICY.md", "Recovery delegation"),
])
def test_shared_guide_links_to_policy_sections(file, heading):
    fragment = heading.lower().replace(" ", "-")
    assert f"]({file}#{fragment})" in GUIDE.read_text(encoding="utf-8")
    assert f"## {heading}" in (ROOT / file).read_text(encoding="utf-8").splitlines()


@pytest.fixture
def section():
    matches = re.findall(
        r"^## Recovery delegation\n(.*?)(?=^## |\Z)",
        POLICY.read_text(encoding="utf-8"),
        flags=re.M | re.S,
    )
    assert len(matches) == 1
    return matches[0]


def test_scope_is_one_exact_row(section):
    rows = [line for line in section.splitlines() if line.startswith("|")]
    assert len(rows) == 3, "expected a header, a divider and one scope row"
    cells = [cell.strip() for cell in rows[2].strip("|").split("|")]
    assert cells == [f"`{value}`" for value in SCOPE]


@pytest.mark.parametrize(
    "clause",
    [
        "come only from the owner's external grant",
        "missing, unclear, expired, revoked or out of scope, hold that action only",
        "No further owner answer is required on any new head",
        "Each new head needs a fresh independent review of its exact SHA.",
        "recheck the actual base and head live",
        "the host rejects any other head",
        "Keep auto-merge off and do not bypass any gate.",
        "no new code scanning alerts",
        "On red, stop merging other changes until recovery is verified.",
        "unresolved data-loss or security questions",
        "any change to the primary branch, main",
        "any release, tag or publication",
    ],
)
def test_key_rule_is_present(section, clause):
    assert clause in " ".join(section.split())


@pytest.mark.parametrize(
    "clause",
    [
        "Before enabling paired checkpoints, prove that the job selector and required gate",
        "all cumulative changes since the last verified ancestor",
        "including changes from cancelled runs",
        "must fail if any affected job is missing, failed, cancelled or unexpectedly skipped",
        "If coverage is uncertain, the selector must fall back to full checks.",
        "each with its own review and checks",
        "the actual combined tree must pass the union of both changes' affected jobs",
        "A predicted tree or independent green branches alone do not count.",
        "If any of these conditions is not met, use one squash per checkpoint.",
        "Never supersede a suite that is still running on the same ref.",
    ],
)
def test_paired_checkpoints_need_cumulative_proof(section, clause):
    assert clause in " ".join(section.split())


@pytest.mark.parametrize(
    "clause",
    [
        "private communications out of all public output, whether quoted or paraphrased",
        "the approval portion contains only the scope, category, review verdict",
        "Neither record may claim an owner signoff on that head.",
        "This limit applies only to the approval portion.",
        "keeps everything the general rules require",
        "the description, issue and migration information, live evidence",
        "contributor credit with `Co-authored-by` trailers",
        "Existing consent restrictions still apply.",
    ],
)
def test_evidence_limit_keeps_required_content(section, clause):
    assert clause in " ".join(section.split())


@pytest.mark.parametrize(
    ("path", "link"),
    [
        (GUIDE, "docs/MERGE-POLICY.md#recovery-delegation"),
        (RULES, "MERGE-POLICY.md#recovery-delegation"),
    ],
)
def test_document_links_to_policy(path, link):
    assert f"]({link})" in path.read_text(encoding="utf-8")
