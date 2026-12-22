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
        ("npm", "/scripts/ci/hosted-signing-artifacts"),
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


def test_nuget_majors_only_group_named_families():
    config = yaml.safe_load(DEPENDABOT_CONFIG.read_text(encoding="utf-8"))
    groups = next(entry["groups"] for entry in config["updates"] if entry["package-ecosystem"] == "nuget")
    major_patterns = {
        pattern for group in groups.values() if "major" in group.get("update-types", ["major"])
        for pattern in group.get("patterns", ["*"])
    }
    assert major_patterns == {
        "Microsoft.Extensions.*", "Microsoft.PowerPlatform.Dataverse.*", "FakeXrmEasy*",
        "Microsoft.Identity.Client", "Microsoft.Identity.Client.Extensions.Msal",
    }
