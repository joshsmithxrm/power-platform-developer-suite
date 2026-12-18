"""Schedule the slow reports together after ordinary CI tests and surface failures and skips."""
from __future__ import annotations

import os
import re
from pathlib import Path

_SKIPS = []
_ORACLE_MODULE = Path(__file__).with_name("test_hook_differential.py")


def pytest_configure(config):
    if os.environ.get("GITHUB_ACTIONS") == "true" and os.environ.get("PPDS_DIFF_REQUIRE") == "1":
        # A directory conftest's own logreport hook sees only tests below it.
        # Register for this session so failures elsewhere are visible too.
        config.pluginmanager.register(_CiSchedule(), "ppds-oracle-schedule")


class _CiSchedule:
    def pytest_collection_modifyitems(self, items):
        # Stable partition: preserve every item, module fixture reuse, and the order
        # within the oracle module (including its dynamically requested fixtures).
        items.sort(key=lambda item: item.path == _ORACLE_MODULE)

    def pytest_runtest_logreport(self, report):
        if not report.failed:
            return
        # Under -q the traceback can be tens of minutes away. Print only a
        # test source location, never parameters, captured output or payloads.
        path, line, _ = report.location
        name = Path(path).name
        if re.fullmatch(r"[A-Za-z0-9_.-]+\.py", name) and isinstance(line, int):
            print(f"\nFailed at {name}:{line + 1} ({report.when}).", flush=True)


def pytest_runtest_logreport(report):
    if report.skipped and "hooks/differential" in report.nodeid.replace("\\\\", "/"):
        reason = report.longrepr[2] if isinstance(report.longrepr, tuple) else str(report.longrepr)
        _SKIPS.append((report.nodeid.split("::", 1)[-1], reason))


def pytest_terminal_summary(terminalreporter):
    if not _SKIPS:
        return
    tr = terminalreporter
    tr.write_sep("!", "DIFFERENTIAL HOOK ORACLES SKIPPED (these did not check the hook)", red=True, bold=True)
    for name, reason in _SKIPS:
        tr.write_line(f"SKIPPED {name}: {reason}", red=True)
    tr.write_line("Set PPDS_DIFF_REQUIRE=1 to make a missing tool a failure.", red=True)
