"""AC-24, AC-25: extension-publish.yml --baseImagesUrl and matrix target set."""
from __future__ import annotations

import re

import yaml

from tests.extension_listing._helpers import REPO_ROOT

WORKFLOW_PATH = REPO_ROOT / ".github" / "workflows" / "extension-publish.yml"

PACK_SCRIPT = REPO_ROOT / "scripts" / "ci" / "pack_extension.sh"
BASE_IMAGES_URL = "https://raw.githubusercontent.com/joshsmithxrm/power-platform-developer-suite/$commit/src/PPDS.Extension/"
HARDCODED_SHA_IN_SOURCE_RE = re.compile(
    r"raw\.githubusercontent\.com/joshsmithxrm/power-platform-developer-suite/[0-9a-f]{40}/"
)


def _load_workflow() -> dict:
    return yaml.safe_load(WORKFLOW_PATH.read_text(encoding="utf-8"))


def test_the_images_come_from_the_released_commit() -> None:
    """AC-24: the script that packages the extension points its images at the commit it is on."""
    script = PACK_SCRIPT.read_text(encoding="utf-8")
    assert "commit=$(git rev-parse HEAD)" in script
    assert f'--baseImagesUrl "{BASE_IMAGES_URL}"' in script
    runs = [step.get("run", "") for step in _load_workflow()["jobs"]["package"]["steps"]]
    assert sum("scripts/ci/pack_extension.sh" in run for run in runs) == 1


def test_no_hardcoded_sha_in_workflow_source() -> None:
    """AC-24 guard: the committed source must not contain a literal 40-hex SHA
    in the baseImagesUrl — that would bypass tag resolution.
    """
    text = WORKFLOW_PATH.read_text(encoding="utf-8") + PACK_SCRIPT.read_text(encoding="utf-8")
    assert not HARDCODED_SHA_IN_SOURCE_RE.search(text), (
        "Found a literal 40-hex commit SHA in the workflow source. "
        "SHA must be resolved at runtime from the release tag."
    )


def test_matrix_targets_exact_set() -> None:
    """AC-25: matrix targets equal exactly the five platform-specific values."""
    workflow = _load_workflow()
    targets = set(workflow["jobs"]["package"]["strategy"]["matrix"]["target"])
    expected = {"win32-x64", "win32-arm64", "linux-x64", "darwin-x64", "darwin-arm64"}
    assert targets == expected, (
        f"Matrix targets {targets} != expected {expected}. "
        "Generic targets are forbidden (breaks self-contained-install claim)."
    )
    assert set(workflow["jobs"]["publish"]["strategy"]["matrix"]["target"]) == expected


# ---------------------------------------------------------------------------
# Negative-case verification for AC-24 (hardcoded SHA detection)
# ---------------------------------------------------------------------------

def test_hardcoded_sha_regex_flags_literal_sha() -> None:
    """Sanity: the HARDCODED_SHA_IN_SOURCE_RE regex actually matches a literal
    40-hex SHA path. Guards against a regex that silently passes.
    """
    bad_sample = (
        "run: npx vsce publish --baseImagesUrl "
        "https://raw.githubusercontent.com/joshsmithxrm/power-platform-developer-suite/"
        "abcdef0123456789abcdef0123456789abcdef01/src/PPDS.Extension/"
    )
    assert HARDCODED_SHA_IN_SOURCE_RE.search(bad_sample), (
        "Regex must detect a 40-hex SHA in a hardcoded baseImagesUrl"
    )
