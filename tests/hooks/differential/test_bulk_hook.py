"""Regression tests for scheduling the full hook suite."""
from __future__ import annotations

import os
import shutil
import subprocess
import sys
from pathlib import Path

import pytest

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE))

import _harness  # noqa: E402
import differential  # noqa: E402


@pytest.mark.parametrize(("platform", "cpus", "workers"), [
    ("linux", None, None), ("linux", 1, None), ("linux", 2, 4), ("linux", 4, 8),
    ("linux", 6, 8), ("linux", 8, None), ("linux", 64, None), ("win32", 4, None),
])
def test_bulk_hook_worker_limit(monkeypatch, platform, cpus, workers):
    monkeypatch.setattr(sys, "platform", platform)
    monkeypatch.setattr(os, "cpu_count", lambda: cpus)
    assert differential._bulk_hook_workers() == workers


def test_bulk_hook_preserves_every_result_and_exit(tmp_path):
    """Duplicates and abnormal exits count separately, in input order."""
    hook = tmp_path / "shakedown-safety.py"
    shutil.copy(_harness.REPO / ".claude" / "hooks" / _harness.LAUNCHER_NAME, tmp_path)
    hook.write_text(
        "import json, sys\n"
        "code = int(json.load(sys.stdin)['tool_input']['command'])\n"
        "sys.exit(int(sys.argv[1].split('=')[1]) if code == 1 else code)\n",
        encoding="utf-8",
    )
    codes = [1, 2, 0, 3, 1, 1, 2, 3] * 2
    jobs = [("Bash", str(code), "gate-listed") for code in codes]
    sandbox = _harness.Sandbox()
    try:
        _harness.exit_tally(reset=True)
        results = _harness.run_hooks(sandbox, jobs, workers=8, hook=hook)
        tally = _harness.exit_tally(reset=True)
    finally:
        sandbox.cleanup()
    assert [r.code for r in results] == [0 if c == 1 else 2 for c in codes]
    assert tally["runs"] == len(jobs)
    assert tally["by_reason"] == {"the hook ended without a decision": 2, "the hook ended abnormally": 4}
    assert tally["let_through"] == 0


@pytest.mark.parametrize("ci", [True, False])
def test_bulk_hook_ci_order_and_early_failure(tmp_path, ci):
    """Exercise pytest itself, including a dynamic consumer and a deliberately failing test."""
    folder = tmp_path / "tests" / "hooks" / "differential"
    folder.mkdir(parents=True)
    shutil.copy(HERE / "conftest.py", folder)
    trace = "def record(name):\n    with open('ran.txt', 'a') as f: print(name, file=f)\n"
    (folder / "test_hook_differential.py").write_text(
        trace +
        "import pytest\n"
        "@pytest.fixture(scope='module')\n"
        "def report(): record('setup')\n"
        "def test_first(report): record('first')\n"
        "def test_second(request): request.getfixturevalue('report'); record('second')\n",
        encoding="utf-8",
    )
    (tmp_path / "tests" / "test_other.py").write_text(
        trace +
        "def test_one(): record('one'); assert False\n"
        "def test_two(): record('two')\n", encoding="utf-8",
    )
    env = {**os.environ, "GITHUB_ACTIONS": "true" if ci else "false", "PPDS_DIFF_REQUIRE": "1",
           "PYTEST_ADDOPTS": "", "PYTEST_DISABLE_PLUGIN_AUTOLOAD": "1"}
    run = subprocess.run([sys.executable, "-m", "pytest", "tests/", "-q", "--color=no"],
                         cwd=tmp_path, env=env, capture_output=True, text=True, timeout=60)
    out = run.stdout
    assert run.returncode == 1 and "1 failed, 3 passed" in out, out + run.stderr
    ran = (tmp_path / "ran.txt").read_text().splitlines()
    notice = "Failed at test_other.py:3 (call)"
    if ci:
        assert ran == ["one", "two", "setup", "first", "second"]
        assert out.index(notice) < out.index("FAILURES")
    else:
        assert ran == ["setup", "first", "second", "one", "two"]
        assert notice not in out
