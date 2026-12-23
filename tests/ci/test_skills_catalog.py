"""The catalog at the repository root is what users install the skills from."""
import json
from pathlib import Path
import re

ROOT = Path(__file__).resolve().parents[2]


def test_the_catalog_installs_the_skills_folder_at_one_published_commit():
    catalog = json.loads((ROOT / ".claude-plugin/marketplace.json").read_text(encoding="utf-8"))
    package = json.loads((ROOT / "skills/.claude-plugin/plugin.json").read_text(encoding="utf-8"))

    # Existing users have ppds@ppds-skills. Under another name they would get the skills twice.
    assert catalog["name"] == "ppds-skills"
    (plugin,) = catalog["plugins"]
    assert plugin["name"] == package["name"] == "ppds"
    # Without a commit, every merge into skills/ would be published. The version comes from the package at that commit.
    assert "version" not in plugin
    source = plugin["source"]
    sha = source.pop("sha")
    assert source == {
        "source": "git-subdir",
        "url": "https://github.com/joshsmithxrm/power-platform-developer-suite.git",
        "path": "skills",
    }
    assert re.fullmatch(r"[0-9a-f]{40}", sha) and set(sha) != {"0"}, "put in the commit on main to publish"
