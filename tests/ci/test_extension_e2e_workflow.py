"""Check isolation of the native notebook host test runner."""
from pathlib import Path

REPO_ROOT = Path(__file__).resolve().parents[2]


def test_native_notebook_runner_isolates_application_state_without_overriding_home():
    runner = (REPO_ROOT / "src" / "PPDS.Extension" / "tools" / "run-notebook-host-tests.mjs").read_text(encoding="utf-8")

    assert "XDG_CONFIG_HOME:" in runner
    assert "XDG_CACHE_HOME:" in runner
    assert "XDG_DATA_HOME:" in runner
    assert "'chat.plugins.enabled': false" in runner
    assert "'chat.customizations.migration.enabled': false" in runner
    assert "--user-data-dir=" in runner
    assert "--extensions-dir=" in runner
    assert "--disable-extension=GitHub.copilot-chat" in runner
    assert "\n        HOME:" not in runner
    assert "process.env.HOME =" not in runner
    assert "path.join(artifacts, 'host-run.json')" in runner
    assert "path.join(artifacts, 'vscode-logs')" in runner
