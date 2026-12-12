"""Dependabot version updates must target the integration branch."""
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
    ],
)
def test_version_updates_target_develop(ecosystem, directory):
    config = yaml.safe_load(DEPENDABOT_CONFIG.read_text(encoding="utf-8"))
    targets = [
        update.get("target-branch")
        for update in config["updates"]
        if update["package-ecosystem"] == ecosystem
        and update.get("directory") == directory
    ]

    assert targets == ["develop"]
