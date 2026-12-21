"""Check the extension manifest without installing packages or running their scripts."""

import json
from pathlib import Path


def test_extension_install_has_no_lifecycle_scripts():
    manifest = Path(__file__).resolve().parents[1] / "src" / "PPDS.Extension" / "package.json"
    scripts = json.loads(manifest.read_text(encoding="utf-8"))["scripts"]
    # A wrapper can change Git settings without mentioning Git in the manifest.
    install_events = {
        "preinstall", "install", "postinstall", "prepublish",
        "preprepare", "prepare", "postprepare", "dependencies",
    }
    automatic = sorted(install_events.intersection(scripts))
    assert not automatic, f"Keep extension setup explicit. Found {automatic}"


def test_extension_lint_requires_contributions_and_eslint():
    manifest = Path(__file__).resolve().parents[1] / "src" / "PPDS.Extension" / "package.json"
    lint = json.loads(manifest.read_text(encoding="utf-8"))["scripts"]["lint"]
    # Both commands must succeed even in a checkout with no Git hooks.
    steps = [command.split() for command in lint.split("&&")]
    assert ["node", "../../scripts/docs-gen/lint-extension-contributions.js", "--package-json", "package.json"] in steps
    assert ["eslint", "src"] in steps
