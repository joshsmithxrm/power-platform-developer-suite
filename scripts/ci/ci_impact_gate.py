"""Decide whether one Build or Test run may leave out work (see specs/test-gates.md).

The changes jobs run the copies of this file and of ci_impact.py from the pull request base or the
previous push tip, never the proposed ones. It writes three step outputs plus instructions_only=true for a proven root instruction PR:

    force_full        true: every suite of the workflow runs, whatever the path filters say
    skip_bulk         true: the args_report and shell_report tests may be left out (never anything else)
    full_except_bulk  true, only with force_full=true and skip_bulk=false: Test may still leave out the
                      bulk tests, and nothing else

Anything missing, ambiguous or unproven gives force_full=true and both others false. So do path filter
results (FILTER_FLAGS) that do not select every suite that the tested diff needs: on a pull request the
filter reads GitHub's file list, which can be stale. The workflow step replaces a missing or malformed
result with the same values.
"""
from __future__ import annotations

import ast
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
    impact.AUTHORING_MARKDOWN,
    rb"specs/" + DOTTED_NAME + rb"\.md",  # Except the specs that SAFETY_SPEC_WORDS names.
    rb"src/(?:" + PROJECT + rb"|PPDS\.Extension)/(?:README|CHANGELOG)\.md",
    EXTENSION + DIRS + NAME + rb"(?:(?:\.(?:test|spec|e2e|d))*\.ts|\.css)",
    EXTENSION + rb"tools/" + DIRS + DOTTED_NAME + rb"\.mjs",
    EXTENSION + rb"package(?:-lock)?\.json",
    rb"tests/(?:" + PROJECT + rb"\.(?:Daemon|Differential)?Tests|PPDS\.LiveTests)/" + DIRS + DOTTED_NAME + rb"\.cs",
)))
SAFETY_SPEC_WORDS = impact.POLICY_SPEC_WORDS | {b"shakedown", b"differential", b"launcher"}
BLOCKED_SEGMENTS = {b"node_modules", b"bin", b"obj"}

# This module only checks published documents. Each bulk shard imports it while it collects the
# suite, so a change to it may leave out the bulk tests only while plain_docs_test accepts both
# revisions. Its tests then cannot run in a bulk shard, and importing it only reads Markdown files.
DOCS_TEST = b"tests/ci/test_merge_safeguards.py"
# Exact files that no bulk test reads, but that some other check reads without a path filter naming
# it. A change to them selects every suite except the bulk tests (full_except_bulk). Never a pattern.
NOT_BULK_INPUTS = frozenset({
    DOCS_TEST,
    b"specs/test-gates.md",
    b"src/PPDS.Extension/DEVELOPMENT.md",
    b"scripts/dev.ps1",
    b"scripts/dev-profile.ps1",
    b"scripts/devcontainer.ps1",
    b"src/PPDS.Dataverse/CHANGELOG.md",  # .NET tests read these two (impact.DOTNET_TEST_INPUTS).
    b"src/PPDS.Extension/src/daemonProtocol.ts",
})
# On Windows and macOS another letter case names the same file. No such name is unrelated, so a variant
# never leaves anything out, even next to an exact entry (see is_unrelated).
NOT_BULK_NAMES = frozenset(path.lower() for path in NOT_BULK_INPUTS)
FULL_EXCEPT_BULK = (True, False, True, "full_except_bulk")

# The names in FILTER_FLAGS, in order: first build.yml, then test.yml.
FLAG_SETS = (("code", "extension"), ("code", "extraction", "python"))
# What the path filters of both workflows select, for the paths that classify or leaves_only_bulk_out
# accept. A test compares the two. The root CHANGELOG.md is in no filter.
SELECTED_BY = {
    "code": re.compile(rb".*\.cs"),
    "extension": re.compile(rb"src/PPDS\.Extension/.*"),
    "extraction": re.compile(rb"(?:src|tests/PPDS\.Cli\.Tests)/.*"),
    "python": re.compile(rb"(?:src|tests|docs|specs|scripts)/.*|(?:README|CONTRIBUTING)\.md"),
}


def is_unrelated(path: bytes) -> bool:
    """Whether a changed file is proven not to be an input of the bulk tests."""
    lowered = path.lower()
    if lowered in NOT_BULK_NAMES:  # Some other check reads it, so never unrelated, in any letter case.
        return False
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


def leaves_only_bulk_out(paths: list[bytes]) -> bool:
    """Whether some path is in NOT_BULK_INPUTS and every other one is unrelated."""
    return (any(path in NOT_BULK_INPUTS for path in paths)
            and all(path in NOT_BULK_INPUTS or is_unrelated(path) for path in paths))


# The only forms that a top-level statement of DOCS_TEST may take (plain_statement).
PLAIN_IMPORT = ast.dump(ast.parse("from pathlib import Path").body[0])
PLAIN_ROOT = ast.dump(ast.parse("ROOT = Path(__file__).resolve().parents[2]").body[0])
CONSTANT_NAME = re.compile(r"[A-Z][A-Z0-9_]*")
HELPER_NAME = re.compile(r"[a-z][a-z0-9_]*")
DOC_PATH = re.compile(r"[\w-]+(?:/[\w-]+)*\.md", re.ASCII)


def doc_read(value: ast.expr) -> bool:
    """Whether this is (ROOT / "<path>.md").read_text(encoding="utf-8")."""
    path = getattr(getattr(getattr(value, "func", None), "value", None), "right", None)
    if not (isinstance(path, ast.Constant) and type(path.value) is str and DOC_PATH.fullmatch(path.value)):
        return False
    expected = ast.parse(f"(ROOT / {path.value!r}).read_text(encoding='utf-8')", mode="eval").body
    return ast.dump(value) == ast.dump(expected)


def plain_statement(node: ast.stmt) -> bool:
    """Whether importing this top-level statement of DOCS_TEST at most reads a Markdown file."""
    if isinstance(node, ast.Expr):
        return isinstance(node.value, ast.Constant) and type(node.value.value) is str
    if isinstance(node, ast.ImportFrom):
        return ast.dump(node) == PLAIN_IMPORT
    if isinstance(node, ast.Assign):
        target, value = node.targets[0], node.value
        return ast.dump(node) == PLAIN_ROOT or (
            len(node.targets) == 1 and isinstance(target, ast.Name) and target.id != "ROOT"
            and CONSTANT_NAME.fullmatch(target.id) is not None
            and (isinstance(value, ast.Constant) and type(value.value) is str or doc_read(value)))
    if not isinstance(node, ast.FunctionDef):
        return False
    # A body runs only when its test runs, and its test never runs in a bulk shard. Decorators,
    # defaults and annotations run on import, and a parameter of a test requests a fixture.
    arguments = node.args
    if (node.decorator_list or node.returns or getattr(node, "type_params", None) or arguments.posonlyargs
            or arguments.vararg or arguments.kwonlyargs or arguments.kwarg or arguments.defaults
            or any(argument.annotation for argument in arguments.args)):
        return False
    if node.name.startswith("test"):
        return not arguments.args
    return HELPER_NAME.fullmatch(node.name) is not None and not node.name.startswith(("pytest", "setup", "teardown"))


def plain_docs_test(source: bytes) -> bool:
    """Whether every top-level statement of this revision of DOCS_TEST is plain. Bytes keep any
    encoding declaration, as on import."""
    try:
        module = ast.parse(source)
    except (SyntaxError, ValueError, LookupError):
        return False
    return all(plain_statement(node) for node in module.body)


def check_filter_flags(text: str, paths: list[bytes]) -> None:
    """ForceFull unless the path filters selected at least what these paths, accepted by classify, need."""
    pairs = [item.partition("=") for item in text.split(",")]
    if (tuple(name for name, _, _ in pairs) not in FLAG_SETS
            or any(value not in ("true", "false") for _, _, value in pairs)):
        raise impact.ForceFull("invalid_filter_flags")
    for name, _, value in pairs:
        if value == "false" and any(SELECTED_BY[name].fullmatch(path) for path in paths):
            raise impact.ForceFull("filter_flags_contradict_diff")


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


def verified_paths(env, token: str) -> list[bytes]:
    """Return the complete plain-file diff for the checked-out event, or raise ForceFull."""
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
    if any(name.lower().startswith(SELECTION_INPUTS) and name != DOCS_TEST for name in names):
        raise impact.ForceFull("selection_input_changed")
    # parse_diff raises ForceFull for a deletion, rename, link, submodule or mode change.
    paths = impact.parse_diff(impact.git(*diff, "--raw", "--no-abbrev", base, head, "--"))
    # Even a prefix ending at a complete raw record must not narrow the run.
    if names != [*paths, b""]:
        raise impact.ForceFull("inconsistent_diff")
    return paths


def instruction_pr(env, paths: list[bytes]) -> bool:
    return env["GITHUB_EVENT_NAME"] == "pull_request" and bool(paths) and all(
        path in (b"AGENTS.md", b"CLAUDE.md") for path in paths
    )


def decide(env, token: str) -> tuple[bool, bool, bool, str]:
    paths = verified_paths(env, token)
    if instruction_pr(env, paths):
        check_filter_flags(env.get("FILTER_FLAGS", ""), paths)
        return False, False, False, "instruction_pr"
    if leaves_only_bulk_out(paths):
        if DOCS_TEST in paths and not all(
                plain_docs_test(impact.git("cat-file", "blob", f"{commit}:{DOCS_TEST.decode()}"))
                for commit in (env["BASE_SHA"], env["GITHUB_SHA"])):
            raise impact.ForceFull("docs_test_not_plain")
        check_filter_flags(env.get("FILTER_FLAGS", ""), paths)
        return FULL_EXCEPT_BULK
    skip_bulk, reason = classify(paths)
    check_filter_flags(env.get("FILTER_FLAGS", ""), paths)
    return False, skip_bulk, False, reason


def main() -> int:
    env = os.environ
    token = env.pop("GH_TOKEN", "")  # Keep it out of every child process.
    try:
        force_full, skip_bulk, except_bulk, reason = decide(env, token)
    except impact.ForceFull as error:
        force_full, skip_bulk, except_bulk, reason = True, False, False, error.reason
    except Exception as error:  # Any surprise must select a full run, not a partial one.
        print(f"CI impact adapter error: {type(error).__name__}", file=sys.stderr)
        force_full, skip_bulk, except_bulk, reason = True, False, False, "adapter_error"
    lines = [f"force_full={str(force_full).lower()}", f"skip_bulk={str(skip_bulk).lower()}",
             f"full_except_bulk={str(except_bulk).lower()}"]
    if reason == "instruction_pr":
        lines.append("instructions_only=true")
    print(f"CI impact: {' '.join(lines)} reason={reason}")
    # The workflow compares these bytes strictly, so never let Windows translate LF to CRLF.
    with open(env["GITHUB_OUTPUT"], "a", encoding="utf-8", newline="\n") as stream:
        stream.write("\n".join(lines) + "\n")
    return 0


if __name__ == "__main__":
    if sys.argv[1:] == ["--instruction-pr"]:
        try:
            if instruction_pr(os.environ, verified_paths(os.environ, "")):
                print("instructions_only=true")
        except impact.ForceFull:
            pass  # CodeQL scans unless it receives explicit proof.
    else:
        raise SystemExit(main())
