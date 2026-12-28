"""Dependabot version updates must target the default branch."""
from pathlib import Path

import pytest
import yaml

REPO_ROOT = Path(__file__).resolve().parents[2]
DEPENDABOT_CONFIG = REPO_ROOT / ".github" / "dependabot.yml"


@pytest.mark.parametrize(
    ("ecosystem", "directory"),
    [
        ("nuget", "/"),
        ("github-actions", "/"),
        ("npm", "/src/PPDS.Extension"),
        ("npm", "/website"),
    ],
)
def test_version_updates_target_the_default_branch(ecosystem, directory):
    config = yaml.safe_load(DEPENDABOT_CONFIG.read_text(encoding="utf-8"))
    targets = [
        update.get("target-branch")
        for update in config["updates"]
        if update["package-ecosystem"] == ecosystem
        and update.get("directory") == directory
    ]

    assert targets == [None]

    if ecosystem == "npm":
        package = REPO_ROOT / directory.lstrip("/")
        assert (package / "package.json").is_file()
        assert (package / "package-lock.json").is_file()


def test_package_updates_come_in_one_pull_request_without_majors():
    config = yaml.safe_load(DEPENDABOT_CONFIG.read_text(encoding="utf-8"))
    entries = [entry for entry in config["updates"] if entry["package-ecosystem"] in ("nuget", "npm")]
    assert len(entries) == 3
    for entry in entries:
        assert [group["patterns"] for group in entry["groups"].values()] == [["*"]]
        assert {"dependency-name": "*", "update-types": ["version-update:semver-major"]} in entry["ignore"]
