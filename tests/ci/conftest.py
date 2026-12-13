"""Loads the CI shard selector (tests/ci_shard.py), only when PPDS_TEST_SHARD is set."""
from __future__ import annotations

import os


def pytest_configure(config):
    # pytest calls this as soon as it loads this file. In the full run that is while it collects
    # tests/ci, which is before it calls any pytest_collection_modifyitems hook.
    if "PPDS_TEST_SHARD" in os.environ:
        import ci_shard  # tests/conftest.py puts tests/ on sys.path

        ci_shard.register(config)
