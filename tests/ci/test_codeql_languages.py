"""CodeQL scans both shipped languages: the C# code and the extension's TypeScript."""
from __future__ import annotations

from pathlib import Path

import yaml

ROOT = Path(__file__).resolve().parents[2]


def load(path: str) -> dict:
    return yaml.safe_load((ROOT / path).read_text(encoding="utf-8"))


def test_typescript_scan_covers_the_extension_source_with_security_queries():
    config = load(".github/codeql/codeql-typescript-config.yml")
    assert config["paths"] == ["src/PPDS.Extension"]
    assert config["queries"] == [{"uses": "security-extended"}]
    # Source directories must not be excluded; only tests, build output and dependencies are.
    assert not any(entry.startswith("src/PPDS.Extension/src") for entry in config["paths-ignore"])
    assert config["paths-ignore"] == [
        "src/PPDS.Extension/e2e/**", "**/__tests__/**", "**/*.test.ts", "**/*.test.mjs",
        "src/PPDS.Extension/dist/**", "**/node_modules/**"]
