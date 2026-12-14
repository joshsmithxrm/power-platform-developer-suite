"""Tells the CI shard selector (tests/ci_shard.py) that the tests of this directory were collected."""
from __future__ import annotations


def pytest_itemcollected(item):
    # pytest calls this hook of a conftest.py only for the tests below its directory.
    shard = item.config.pluginmanager.get_plugin("ci-shard")
    if shard is not None:
        shard.ci_collected = True
