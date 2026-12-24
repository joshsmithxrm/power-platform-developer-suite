"""The catalog at the repository root is what users install the skills from."""
import json
import os
from pathlib import Path
import re
import subprocess

import pytest

ROOT = Path(__file__).resolve().parents[2]
CATALOG = ".claude-plugin/marketplace.json"
PACKAGE = "skills/.claude-plugin/plugin.json"
# In a pull request, HEAD also contains the commits of its branch, and a squash merge leaves those behind.
PUBLISHED = "origin/main" if os.environ.get("GITHUB_ACTIONS") else "HEAD"


def git(*args: str) -> subprocess.CompletedProcess:
    return subprocess.run(["git", *args], cwd=ROOT, capture_output=True, text=True, encoding="utf-8")


def version_at(commit: str) -> str:
    package = git("show", f"{commit}:{PACKAGE}")
    assert package.returncode == 0, package.stderr
    return json.loads(package.stdout)["version"]


def check_commit(sha: str, published: str = PUBLISHED) -> None:
    assert re.fullmatch(r"[0-9a-f]{40}", sha) and set(sha) != {"0"}, "put in the commit on main to publish"
    if git("rev-parse", "--is-shallow-repository").stdout.strip() == "true":
        pytest.skip("a shallow clone cannot tell; the python job of test.yml has the whole history")
    assert git("merge-base", "--is-ancestor", sha, published).returncode == 0, f"{sha} is not on main"

    before = git("show", f"{published}:{CATALOG}")
    sha_before = json.loads(before.stdout)["plugins"][0]["source"]["sha"] if before.returncode == 0 else None
    if sha != sha_before:
        # 0.1.2 is the last version of the old repository.
        version_before = version_at(sha_before) if sha_before else "0.1.2"
        assert version_at(sha) != version_before, f"users who have {version_before} would not get the update"


def test_the_catalog_installs_the_skills_folder_at_one_published_commit():
    catalog = json.loads((ROOT / CATALOG).read_text(encoding="utf-8"))

    # Existing users have ppds@ppds-skills. Under another name they would get the skills twice.
    assert catalog["name"] == "ppds-skills"
    (plugin,) = catalog["plugins"]
    assert plugin["name"] == "ppds"
    # Without a commit, every merge into skills/ would be published. The version comes from the package at that commit.
    assert "version" not in plugin
    source = plugin["source"]
    sha = source.pop("sha")
    assert source == {
        "source": "git-subdir",
        "url": "https://github.com/joshsmithxrm/power-platform-developer-suite.git",
        "path": "skills",
    }
    check_commit(sha)
