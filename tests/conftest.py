"""Shared test fixtures.

Ensures ``scripts/`` is importable for tests that reference helper modules
by bare name, and ``tests/`` for shared test helpers such as ``hang_bound``
(explicitly, so it holds in every pytest import mode, not only ``prepend``).

Loads the CI shard selector (``tests/ci_shard.py``), only when ``PPDS_TEST_SHARD`` is set.
"""
from __future__ import annotations

import os
import sys
from pathlib import Path

_REPO = Path(__file__).resolve().parent.parent
_SCRIPTS = _REPO / "scripts"
if str(_SCRIPTS) not in sys.path:
    sys.path.insert(0, str(_SCRIPTS))
_TESTS = _REPO / "tests"
if str(_TESTS) not in sys.path:
    sys.path.insert(0, str(_TESTS))


def pytest_configure(config):
    # `pytest tests/` calls this before it collects any module, so the selector sees every one of them.
    if "PPDS_TEST_SHARD" in os.environ:
        import ci_shard

        ci_shard.register(config)
