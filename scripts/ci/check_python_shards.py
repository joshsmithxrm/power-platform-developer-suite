"""Fail-closed gate over the jobs of workflow-tests.yml.

Every Python shard that had to run must have succeeded and left a receipt (tests/ci_shard.py), and all
receipts must describe the same partition of the same commit. Without the bulk shards, the receipt of
the ordinary shard still has to show that exactly the known bulk tests were left out.

Writes ``evidence=full`` or ``evidence=reduced``, which test-status compares with the selection.
"""
from __future__ import annotations

import json
import os
import re
import sys

SHARD_JOBS = {"rest": "workflow-tests", "args": "differential-args", "shell": "differential-shell"}
WINDOWS_JOB = "windows-tool-tests"
# The consumers of args_report and shell_report. tests/ci/test_ci_shard.py lists them by name.
BULK_COUNTS = {"args": 12, "shell": 11}
# The Windows-only tests that skip on the Ubuntu runner (tests/ci_shard.py lists their reasons).
PLATFORM_SKIPS = {"rest": 19, "args": 0, "shell": 0}
DIGEST = re.compile(r"[0-9a-f]{64}")
FIELDS = {"shard", "commit", "partition", "counts", "passed", "platform_skips"}


def receipt_problem(shard: str, text, commit: str) -> str:
    """Why this is not the receipt of a complete shard, or an empty string."""
    try:
        receipt = json.loads(text)
    except (TypeError, ValueError):
        return "missing or unreadable receipt"
    if not isinstance(receipt, dict) or set(receipt) != FIELDS:
        return "malformed receipt"
    if receipt["shard"] != shard:
        return f"receipt of another shard ({receipt['shard']!r})"
    if not commit or receipt["commit"] != commit:
        return "receipt of another commit"
    if not isinstance(receipt["partition"], str) or not DIGEST.fullmatch(receipt["partition"]):
        return "invalid partition digest"
    counts, passed, skips = receipt["counts"], receipt["passed"], receipt["platform_skips"]
    if not isinstance(counts, dict) or set(counts) != set(SHARD_JOBS):
        return "unknown or missing shard in the partition"
    if any(type(value) is not int for value in (*counts.values(), passed, skips)):
        return "invalid counts"
    if any(counts[name] != expected for name, expected in BULK_COUNTS.items()):
        return f"the bulk tests are not the known ones ({counts}, expected {BULK_COUNTS})"
    if skips != PLATFORM_SKIPS[shard]:
        return f"{skips} platform skips, expected {PLATFORM_SKIPS[shard]}"
    if passed <= 0 or passed + skips != counts[shard]:
        return f"incomplete: {passed} passed and {skips} skipped of {counts[shard]}"
    return ""


def problems(needs: dict, skip_bulk: str, commit: str) -> list[str]:
    if skip_bulk not in ("true", "false"):
        return [f"invalid bulk selection ({skip_bulk!r})"]
    expected = {*SHARD_JOBS.values(), WINDOWS_JOB}
    if set(needs) != expected:
        return [f"unexpected set of jobs: {sorted(set(needs) ^ expected)}"]
    errors, partitions = [], set()
    if needs[WINDOWS_JOB].get("result") != "success":
        errors.append(f"{WINDOWS_JOB}: did not succeed ({needs[WINDOWS_JOB].get('result')})")
    for shard, job in SHARD_JOBS.items():
        result, outputs = needs[job].get("result"), needs[job].get("outputs") or {}
        if skip_bulk == "true" and shard in BULK_COUNTS:
            if result != "skipped" or outputs.get("receipt"):
                errors.append(f"{job}: was not selected, but did not skip ({result})")
        elif result != "success":
            errors.append(f"{job}: required shard did not succeed ({result})")
        elif problem := receipt_problem(shard, outputs.get("receipt"), commit):
            errors.append(f"{job}: {problem}")
        else:
            receipt = json.loads(outputs["receipt"])
            partitions.add((receipt["partition"], receipt["counts"]["rest"]))
    if len(partitions) > 1:
        errors.append("the shards did not split the same suite")
    return errors


def main() -> int:
    try:
        skip_bulk = os.environ["SKIP_BULK"]
        errors = problems(json.loads(os.environ["SHARD_NEEDS_JSON"]), skip_bulk, os.environ["GITHUB_SHA"])
        output = os.environ["GITHUB_OUTPUT"]
    except (KeyError, ValueError, TypeError, AttributeError) as error:
        errors = [f"invalid input: {type(error).__name__}: {error}"]
    if errors:
        print("\n".join(f"::error::{error}" for error in errors))
        return 1
    evidence = "reduced" if skip_bulk == "true" else "full"
    with open(output, "a", encoding="utf-8", newline="\n") as stream:
        stream.write(f"evidence={evidence}\n")
    print(f"Python suite complete: {evidence}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
