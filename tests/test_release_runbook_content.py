"""The release runbook says what the maintainer has to know before pushing a tag (docs/maintainers/runbooks/release.md)."""
from __future__ import annotations

import re
import subprocess
import shutil
from pathlib import Path

import pytest
import yaml

from scripts.ci.verify_nuget_handoff import RELEASES

ROOT = Path(__file__).resolve().parents[1]
RUNBOOK = (ROOT / "docs/maintainers/runbooks/release.md").read_text(encoding="utf-8")
REFERENCE = (ROOT / "docs/maintainers/RELEASE.md").read_text(encoding="utf-8")


def tag_block() -> str:
    blocks = [block for block in re.findall(r"```bash\n(.+?)```", RUNBOOK, re.DOTALL) if "git tag " in block]
    assert len(blocks) == 1
    return blocks[0]


def test_the_reference_names_every_package_of_every_release_tag():
    table = REFERENCE.split("## Tags and versions", 1)[1].split("\n\n- ", 1)[0]
    for prefix, packages in RELEASES.items():
        row = next(line for line in table.splitlines() if line.startswith(f"| `{prefix}") and "publish-nuget.yml" in line)
        assert set(re.findall(r"PPDS\.\w+", row)) == set(packages)


def test_the_documented_tags_are_the_ones_that_start_a_workflow():
    documented = set(re.findall(r"^\| `([A-Za-z-]*v)\d", REFERENCE, re.MULTILINE))
    started = set()
    for name in ("publish-nuget.yml", "release-cli.yml", "extension-publish.yml"):
        workflow = yaml.safe_load((ROOT / ".github/workflows" / name).read_text(encoding="utf-8"))
        started |= {tag.removesuffix("*") for tag in workflow[True]["push"]["tags"] if not tag.startswith("!")}
    assert documented == started == {"v", "Plugins-v"}


def test_a_stable_release_needs_a_security_review():
    assert "cannot proceed without a security review" in RUNBOOK
    assert "docs/qa/security-review" in RUNBOOK
    assert "Patches and pre-releases are\n   exempt" in RUNBOOK


def test_the_next_version_section_is_opened():
    assert "Open the next version" in RUNBOOK and "`## [X.Y.Z] - Unreleased`" in RUNBOOK


def test_a_release_needs_the_maintainers_approval_and_a_stopped_upload_is_continued():
    assert "Every tag and every publication needs the maintainer's explicit approval, given for that release" in RUNBOOK
    assert "- the tags and their commit" in RUNBOOK and "The approval covers only what the request names" in RUNBOOK
    assert "No tag is pushed before the approval and before Full verification has\npassed on the commit" in RUNBOOK
    assert "gh run rerun <run-id> --failed" in RUNBOOK


@pytest.fixture
def checkout(tmp_path):
    def git(*args, cwd=None):
        return subprocess.run(["git", *args], cwd=cwd, check=True, capture_output=True, text=True).stdout.strip()
    origin, work = tmp_path / "origin.git", tmp_path / "work"
    git("init", "-q", "--bare", "-b", "main", str(origin))
    git("init", "-q", "-b", "main", str(work))
    git("config", "user.email", "test@example.invalid", cwd=work)
    git("config", "user.name", "Test", cwd=work)
    git("config", "commit.gpgsign", "false", cwd=work)
    git("config", "tag.gpgsign", "false", cwd=work)
    git("remote", "add", "origin", origin.as_posix(), cwd=work)
    commits = {}
    check = work / "scripts/ci/check_changelog_entry.py"
    check.parent.mkdir(parents=True)
    shutil.copy(ROOT / "scripts/ci/check_changelog_entry.py", check)
    # The newest commit has no date: only the changelog of the commit that gets the tag counts.
    for name, heading in (("release", "## [2.0.0] - 2027-01-10"), ("newer", "## [2.0.0] - Unreleased")):
        (work / "src/PPDS.Extension").mkdir(parents=True, exist_ok=True)
        (work / "src/PPDS.Extension/CHANGELOG.md").write_text(f"# Changelog\n\n{heading}\n\nNothing changed.\n", encoding="utf-8")
        (work / "CHANGELOG.md").write_text(f"# Changelog\n\n{heading}\n\n- **Breaking:** x.\n", encoding="utf-8")
        git("add", "-A", cwd=work)
        git("commit", "-q", "-m", name, cwd=work)
        commits[name] = git("rev-parse", "HEAD", cwd=work)
    git("push", "-q", "origin", "main", cwd=work)
    git("commit", "-q", "--allow-empty", "-m", "not on main", cwd=work)
    commits["unmerged"] = git("rev-parse", "HEAD", cwd=work)

    def push(tag, commit, url=origin.as_posix()):
        script = (tag_block().replace("<verified-PPDS-origin-url>", url)
                  .replace("<release-commit-full-sha>", commits[commit]).replace("<approved-tag-name>", tag))
        bash = shutil.which("bash")
        assert bash, "Git Bash is required to run the documented block"
        result = subprocess.run([bash, "--noprofile", "--norc", "-c", script], cwd=work, capture_output=True, text=True, timeout=60)
        tags = dict(reversed(line.split("\t")) for line in git("ls-remote", "--refs", "--tags", str(origin)).splitlines())
        return result.returncode, tags
    return push, commits


@pytest.mark.parametrize("tag", ["v2.0.0", "v2.0.0-rc.1", "Plugins-v3.1.1"])
def test_the_tag_block_pushes_the_reviewed_commit_also_when_main_has_moved_on(checkout, tag):
    push, commits = checkout
    assert push(tag, "release") == (0, {f"refs/tags/{tag}": commits["release"]})


def test_the_tag_block_creates_no_tag_when_the_changelog_of_the_commit_does_not_fit(checkout):
    push, commits = checkout
    assert push("v2.0.0", "newer") == (1, {})  # no date
    assert push("v2.0.1", "release") == (1, {})  # no section
    # No tag was left behind in the checkout either, so the right commit can still be tagged.
    assert push("v2.0.0", "release") == (0, {"refs/tags/v2.0.0": commits["release"]})
    assert push("v2.0.0-rc.1", "newer")[0] == 0
    # PPDS.Plugins has a version and a changelog of its own.
    assert push("Plugins-v3.1.1", "newer")[0] == 0


def test_a_stop_at_the_changelog_check_is_explained_under_the_name_of_its_step():
    for name in ("publish-nuget.yml", "release-cli.yml", "extension-publish.yml"):
        workflow = yaml.safe_load((ROOT / ".github/workflows" / name).read_text(encoding="utf-8"))
        step = next(s for s in workflow["jobs"]["preflight" if name == "extension-publish.yml" else "require-full-verification"]["steps"]
                    if "check_changelog_entry.py" in s.get("run", ""))
        assert f'**The release stopped at "{step["name"]}".**' in RUNBOOK.replace("\n", " ")


def test_the_tag_block_refuses_a_commit_outside_main_an_old_tag_name_and_another_repository(checkout):
    push, commits = checkout
    assert push("v2.0.0", "unmerged") == (1, {})
    for name in ("Cli-v2.0.0", "v2", "v2.0", "v2.0.0.1", "v2.0.0-", "vnext", "Extension-v2.0.0"):
        assert push(name, "release") == (1, {})
    assert push("v2.0.0", "release", url="https://example.invalid/other.git") == (1, {})
    assert push("v2.0.0", "release")[0] == 0
    # The tag exists now, so it cannot be moved to another commit.
    assert push("v2.0.0", "newer") == (1, {"refs/tags/v2.0.0": commits["release"]})
