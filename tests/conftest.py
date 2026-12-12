"""Shared test fixtures.

Ensures ``scripts/`` is importable for tests that reference helper modules
by bare name, and ``tests/`` for shared test helpers such as ``hang_bound``
(explicitly, so it holds in every pytest import mode, not only ``prepend``).
"""
from __future__ import annotations

import os
import sys
from pathlib import Path

import pytest

_REPO = Path(__file__).resolve().parent.parent
_SCRIPTS = _REPO / "scripts"
if str(_SCRIPTS) not in sys.path:
    sys.path.insert(0, str(_SCRIPTS))
_TESTS = _REPO / "tests"
if str(_TESTS) not in sys.path:
    sys.path.insert(0, str(_TESTS))


def pytest_configure(config):
    """Offer the run to the timing observer, which applies the full opt-in check."""
    if os.environ.get("GITHUB_JOB") != "workflow-tests":
        return
    try:
        from ppds_pytest_timing import activate

        activate(config)
    except (Exception, pytest.fail.Exception, pytest.skip.Exception):
        # Timing must never affect the verdict; no report means no data.
        # pytest's outcomes are not Exceptions; xfail is a kind of fail.
        pass
