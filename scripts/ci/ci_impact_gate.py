"""Decide whether one Build or Test run may leave out work (see specs/test-gates.md).

The changes jobs run the copies of this file and of ci_impact.py from the pull request base or the
previous push tip, never the proposed ones. It writes two step outputs:

    force_full  true: every suite of the workflow runs, whatever the path filters say
    skip_bulk   true: the args_report and shell_report tests may be left out (never anything else)

Anything missing, ambiguous or unproven gives force_full=true and skip_bulk=false. The workflow step
replaces a missing or malformed result with the same values.
"""
from __future__ import annotations

import http.client
import importlib.util
import json
import os
import re
import sys
from pathlib import Path
from urllib.parse import urlencode

_spec = importlib.util.spec_from_file_location("trusted_ci_impact", Path(__file__).with_name("ci_impact.py"))
impact = importlib.util.module_from_spec(_spec)
_spec.loader.exec_module(impact)

TARGET = "develop"
WORKFLOWS = ("build.yml", "test.yml")

# A change to what selects or runs the checks runs all of them.
SELECTION_INPUTS = (b".github/", b"scripts/ci/", b"tests/ci/", b"tests/ci_shard.py", b"tests/conftest.py")

# Byte patterns keep \w ASCII-only. Directories may not contain dots.
DIRS = rb"(?:\w[\w-]*/)*"
NAME = rb"\w[\w-]*"
DOTTED_NAME = NAME + rb"(?:\.[\w-]+)*"
PROJECT = rb"PPDS\.(?:Analyzers|Auth|Cli|Dataverse|Mcp|Migration|Plugins|Query)"
EXTENSION = rb"src/PPDS\.Extension/"

# The bulk tests read the hook, its launcher and settings, their own harness, and the CLI and MCP
# server that ParseOracle builds from src/. Nothing below is an input of any of those. Add an entry
# only with that proof, and only if the path filters select every other suite that reads it. Product
# C# source keeps the bulk tests; every path that is neither selects every suite (see classify).
UNRELATED = re.compile(b"|".join((
    rb"(?:README|CHANGELOG|CONTRIBUTING)\.md",
    rb"docs/" + DIRS + DOTTED_NAME + rb"\.md",
    rb"specs/" + DOTTED_NAME + rb"\.md",  # Except the specs that SAFETY_SPEC_WORDS names.
    rb"src/(?:" + PROJECT + rb"|PPDS\.Extension)/(?:README|CHANGELOG)\.md",
    EXTENSION + DIRS + NAME + rb"(?:(?:\.(?:test|spec|e2e|d))*\.ts|\.css)",
    EXTENSION + rb"tools/" + DIRS + DOTTED_NAME + rb"\.mjs",
    EXTENSION + rb"package(?:-lock)?\.json",
    rb"tests/(?:" + PROJECT + rb"\.(?:Daemon|Differential)?Tests|PPDS\.LiveTests)/" + DIRS + DOTTED_NAME + rb"\.cs",
)))
SAFETY_SPEC_WORDS = impact.POLICY_SPEC_WORDS | {b"shakedown", b"differential", b"launcher"}
BLOCKED_SEGMENTS = {b"node_modules", b"bin", b"obj"}


def is_unrelated(path: bytes) -> bool:
    """Whether a changed file is proven not to be an input of the bulk tests."""
    lowered = path.lower()
    if BLOCKED_SEGMENTS.intersection(lowered.split(b"/")):
        return False
    if path.startswith(b"specs/") and SAFETY_SPEC_WORDS.intersection(re.split(rb"[/._-]+", lowered)):
        return False
    return UNRELATED.fullmatch(path) is not None


def classify(paths: list[bytes]) -> tuple[bool, str]:
    """(skip_bulk, reason) when the path filters cover every path, else ForceFull."""
    # .NET tests read these files, but the .NET path filters do not name them.
    if any(path.lower() in impact.DOTNET_TEST_INPUTS for path in paths):
        raise impact.ForceFull("dotnet_test_input_changed")
    if all(is_unrelated(path) for path in paths):
        return True, "unrelated_paths_only"
    if all(is_unrelated(path) or impact.path_kind(path) == "csharp" for path in paths):
        return False, "known_product_source"
    raise impact.ForceFull("unrecognized_path")


def push_succeeded(workflow: str, repository: str, sha: str, token: str) -> bool:
    """Whether exactly one push run of this workflow exists for the commit on develop, and it passed."""
    query = urlencode({"branch": TARGET, "event": "push", "head_sha": sha, "per_page": 10})
    # http.client never follows redirects, so the token can only reach api.github.com.
    connection = http.client.HTTPSConnection("api.github.com", timeout=10)
    try:
        connection.request("GET", f"/repos/{repository}/actions/workflows/{workflow}/runs?{query}", headers={
            "Accept": "application/vnd.github+json",
            "Authorization": f"Bearer {token}",
            "User-Agent": "ci-impact-gate",
            "X-GitHub-Api-Version": "2022-11-28",
        })
        response = connection.getresponse()
        if response.status != 200:
            return False
        payload = json.loads(response.read())
    finally:
        connection.close()
    runs = payload["workflow_runs"]
    if payload["total_count"] != 1 or len(runs) != 1:
        return False
    expected = {"head_sha": sha, "head_branch": TARGET, "event": "push",
                "status": "completed", "conclusion": "success"}
    return (all(runs[0].get(key) == value for key, value in expected.items())
            and runs[0]["path"].split("@")[0] == f".github/workflows/{workflow}")


def decide(env, token: str) -> tuple[bool, str]:
    """(skip_bulk, reason) when the path filters may decide, else ForceFull."""
    event, base, head = env["GITHUB_EVENT_NAME"], env["BASE_SHA"], env["GITHUB_SHA"]
    if event not in ("pull_request", "push"):
        raise impact.ForceFull("unsupported_event")
    target = env["GITHUB_BASE_REF"] if event == "pull_request" else env["GITHUB_REF"].removeprefix("refs/heads/")
    if target != TARGET:
        raise impact.ForceFull("target_not_develop")

    # A pull request is GitHub's merge of the base and the head; a push is one child of the previous tip.
    impact.verify_checkout(base, head, event, verified_parent=True)
    if event == "pull_request":
        if impact.commit_parents(head)[1] != env["PR_HEAD_SHA"]:
            raise impact.ForceFull("pull_request_head_mismatch")
    elif not all(push_succeeded(workflow, env["GITHUB_REPOSITORY"], base, token) for workflow in WORKFLOWS):
        # The previous push was cancelled, failed or is still running, so what it changed is untested.
        raise impact.ForceFull("previous_push_not_verified")

    # --ignore-submodules=none overrides any "ignore" setting in .gitmodules.
    diff = ("diff-tree", "-r", "-z", "--no-renames", "--ignore-submodules=none")
    names = impact.git(*diff, "--name-only", base, head, "--").split(b"\0")
    if any(name.lower().startswith(SELECTION_INPUTS) for name in names):
        raise impact.ForceFull("selection_input_changed")
    # parse_diff raises ForceFull for a deletion, rename, link, submodule or mode change.
    return classify(impact.parse_diff(impact.git(*diff, "--raw", "--no-abbrev", base, head, "--")))


def main() -> int:
    env = os.environ
    token = env.pop("GH_TOKEN", "")  # Keep it out of every child process.
    force_full = False
    try:
        skip_bulk, reason = decide(env, token)
    except impact.ForceFull as error:
        force_full, skip_bulk, reason = True, False, error.reason
    except Exception as error:  # Any surprise must select a full run, not a partial one.
        print(f"CI impact adapter error: {type(error).__name__}", file=sys.stderr)
        force_full, skip_bulk, reason = True, False, "adapter_error"
    lines = [f"force_full={str(force_full).lower()}", f"skip_bulk={str(skip_bulk).lower()}"]
    print(f"CI impact: {' '.join(lines)} reason={reason}")
    # The workflow compares these bytes strictly, so never let Windows translate LF to CRLF.
    with open(env["GITHUB_OUTPUT"], "a", encoding="utf-8", newline="\n") as stream:
        stream.write("\n".join(lines) + "\n")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
