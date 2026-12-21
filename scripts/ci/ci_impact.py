"""Conservative CI impact overlay for the build.yml / test.yml path flags.

Usage (cwd is the checkout):
    python3 -I -B ci_impact.py --base <40hex> --head <40hex>
        --event pull_request|push [--verified-parent]

--head is the checked-out commit; for pull_request that is GitHub's synthetic
merge, whose first parent must be --base. --verified-parent is the caller's
statement that --base already passed full CI; it only matters for push.

Prints GitHub output lines and exits 0, including on failure:
    FORCE_FULL       true: the caller must turn every path flag on
    DIFFERENTIAL     false: tests/hooks/differential may be skipped
    NATIVE_REQUIRED  false: single-file extraction may be skipped (never VSIX)
    REASON           static code for the log; never contains repository data

Anything not positively recognized forces full CI. Callers must also treat
missing or invalid output as full CI.
"""

import argparse
import os
import re
import subprocess
import sys
from typing import NamedTuple

MAX_GIT_BYTES = 1_000_000
GIT_TIMEOUT_SECONDS = 60

SHA = re.compile(r"[0-9a-f]{40}")
# Plain additions and modifications never carry a similarity score.
RAW_ENTRY = re.compile(rb":([0-7]{6}) ([0-7]{6}) ([0-9a-f]{40}) ([0-9a-f]{40}) ([A-Z])")
NULL_BLOB = b"0" * 40

# (old mode, new mode, status): content edits and additions of regular files.
# Deletions, renames (delete + add), links, submodules and mode changes are not here.
PLAIN_EDITS = {
    (b"100644", b"100644", b"M"),
    (b"000000", b"100644", b"A"),
}

# Byte patterns keep \w ASCII-only. Directories may not contain dots.
DIRS = rb"(?:\w[\w-]*/)*"
NAME = rb"\w[\w-]*"
DOTTED_NAME = NAME + rb"(?:\.[\w-]+)*"

# These Markdown files belong to the website and skill packages. Generated
# library pages include .NET generic arity in their names (e.g. ListResult`1).
AUTHORING_MARKDOWN = (
    rb"website/(?:docs|blog)/" + DIRS + DOTTED_NAME + rb"\.md"
    rb"|website/docs/reference/libraries/" + DIRS + NAME + rb"`[1-9][0-9]*\.md"
    rb"|skills/skills/" + NAME + rb"/(?:SKILL|references/" + DOTTED_NAME + rb")\.md"
)

# Add a project only after confirming the existing path filters cover it.
PROJECT = rb"PPDS\.(?:Cli|Mcp|Query|Auth|Dataverse|Migration|Plugins|Analyzers)"
PACKAGE = rb"(?:" + PROJECT + rb"|PPDS\.Extension)"

FAST_PATH = re.compile(
    b"|".join(
        (
            rb"README\.md",
            rb"CHANGELOG\.md",
            rb"docs/" + DOTTED_NAME + rb"\.md",
            AUTHORING_MARKDOWN,
            # path_kind first rejects specs named in POLICY_SPEC_WORDS.
            rb"specs/" + DOTTED_NAME + rb"\.md",
            rb"src/" + PACKAGE + rb"/(?:README|CHANGELOG)\.md",
            # Other dotted names, such as vitest.config.ts, are deliberately unknown.
            rb"src/PPDS\.Extension/src/" + DIRS + NAME + rb"(?:(?:\.(?:test|spec))?\.ts|\.css)",
        )
    )
)

# Only .cs files are guaranteed to match the existing .NET code filters. Other
# test inputs, such as .json or .sql fixtures, are deliberately unknown.
CSHARP_PATH = re.compile(
    b"|".join(
        (
            rb"src/" + PROJECT + rb"/" + DIRS + DOTTED_NAME + rb"\.cs",
            rb"tests/" + PROJECT + rb"\.Tests/" + DIRS + DOTTED_NAME + rb"\.cs",
        )
    )
)

# Specs for CI gates, agent policy and environment hook safety describe enforced
# behavior, so a spec with any of these words in its name forces full CI.
POLICY_SPEC_WORDS = {
    b"ci",
    b"gate",
    b"gates",
    b"agent",
    b"agents",
    b"claude",
    b"policy",
    b"policies",
    b"hook",
    b"hooks",
    b"safety",
    b"guard",
    b"guards",
    b"enforcement",
    b"workflow",
    b"workflows",
}

# These files look like prose or extension-only source, but .NET tests read them
# from the checkout, so a change can break the .NET suite. The existing .NET path
# filters do not cover them, so they must force full CI:
#   CHANGELOG.md       read by tests/PPDS.Cli.Tests/Preservation/ChangelogTests.cs
#   daemonProtocol.ts  read by tests/PPDS.Cli.Tests/Commands/Serve/Handlers/
#                      RpcMethodHandlerHelloTests.cs
# Entries are lowercase: path_kind compares case-insensitively because differently
# cased paths name the same file on Windows.
DOTNET_TEST_INPUTS = {
    b"src/ppds.dataverse/changelog.md",
    b"src/ppds.extension/src/daemonprotocol.ts",
}

# Dependency, toolchain and build-output names are never ordinary inputs.
BLOCKED_SEGMENTS = {
    b"node_modules",
    b"bin",
    b"obj",
    b"package.json",
    b"package-lock.json",
    b"packages.lock.json",
    b"global.json",
    b"dotnet-tools.json",
}


class Decision(NamedTuple):
    force_full: bool
    differential: bool
    native_required: bool
    reason: str


FAST = Decision(False, False, False, "fast_paths_only")
KNOWN = Decision(False, True, True, "known_csharp_paths")


class ForceFull(Exception):
    """Stop and request full CI for a static reason."""

    def __init__(self, reason: str) -> None:
        super().__init__(reason)
        self.reason = reason


class Parser(argparse.ArgumentParser):
    def error(self, message: str) -> None:
        raise ForceFull("invalid_arguments")


def git(*args: str) -> bytes:
    """Run a local git command, ignoring inherited GIT_* overrides."""
    env = {key: value for key, value in os.environ.items() if not key.startswith("GIT_")}
    env.update(GIT_NO_REPLACE_OBJECTS="1", GIT_NO_LAZY_FETCH="1")
    try:
        output = subprocess.run(
            ("git", *args),
            stdin=subprocess.DEVNULL,
            capture_output=True,
            check=True,
            env=env,
            timeout=GIT_TIMEOUT_SECONDS,
        ).stdout
    except (OSError, subprocess.SubprocessError) as exc:
        raise ForceFull("git_failed") from exc
    if len(output) > MAX_GIT_BYTES:
        raise ForceFull("oversize_output")
    return output


def commit_parents(commit: str) -> list[str]:
    """Read parents from the raw object, so a shallow boundary cannot hide them."""
    header = git("cat-file", "commit", commit).split(b"\n\n", 1)[0]
    prefix = b"parent "
    return [
        line[len(prefix):].decode("ascii")
        for line in header.split(b"\n")
        if line.startswith(prefix)
    ]


def verify_checkout(base: str, head: str, event: str, verified_parent: bool) -> None:
    if not SHA.fullmatch(base) or not SHA.fullmatch(head):
        raise ForceFull("invalid_arguments")
    if event == "push" and not verified_parent:
        raise ForceFull("unverified_parent")
    if git("rev-parse", "--verify", "HEAD^{commit}").strip() != head.encode("ascii"):
        raise ForceFull("head_mismatch")
    parents = commit_parents(head)
    if event == "pull_request":
        if len(parents) != 2 or parents[0] != base:
            raise ForceFull("not_merge_of_base")
    elif parents != [base]:
        raise ForceFull("not_single_child_of_base")


def parse_diff(raw: bytes) -> list[bytes]:
    """Return changed paths from raw -z output, accepting only plain edits."""
    if not raw:
        raise ForceFull("empty_diff")
    fields = raw.split(b"\0")
    if fields.pop() != b"" or len(fields) % 2:
        raise ForceFull("malformed_diff")
    # git() bounds the entire response by bytes and time. Inspect every entry,
    # including the last one in a large change.
    paths = []
    for meta, path in zip(fields[::2], fields[1::2]):
        match = RAW_ENTRY.fullmatch(meta)
        if not match or not path:
            raise ForceFull("malformed_diff")
        old_mode, new_mode, old_blob, new_blob, status = match.groups()
        if (old_mode, new_mode, status) not in PLAIN_EDITS:
            raise ForceFull("non_plain_edit")
        # Only an addition lacks an old blob, and a modification must change the blob.
        if (
            (old_blob == NULL_BLOB) != (status == b"A")
            or new_blob == NULL_BLOB
            or old_blob == new_blob
        ):
            raise ForceFull("malformed_diff")
        paths.append(path)
    return paths


def path_kind(path: bytes) -> str:
    if path.lower() in DOTNET_TEST_INPUTS:
        return "unknown"
    if BLOCKED_SEGMENTS.intersection(path.lower().split(b"/")):
        return "unknown"
    if path.startswith(b"specs/") and POLICY_SPEC_WORDS.intersection(
        re.split(rb"[/._-]+", path.lower())
    ):
        return "unknown"
    if FAST_PATH.fullmatch(path):
        return "fast"
    if CSHARP_PATH.fullmatch(path):
        return "csharp"
    return "unknown"


def classify(raw: bytes) -> Decision:
    kinds = {path_kind(path) for path in parse_diff(raw)}
    if "unknown" in kinds:
        raise ForceFull("unrecognized_path")
    return KNOWN if "csharp" in kinds else FAST


def decide(argv: list[str] | None) -> Decision:
    parser = Parser(add_help=False, allow_abbrev=False)
    parser.add_argument("--base", required=True)
    parser.add_argument("--head", required=True)
    parser.add_argument("--event", required=True, choices=("pull_request", "push"))
    parser.add_argument("--verified-parent", action="store_true")
    args = parser.parse_args(argv)

    verify_checkout(args.base, args.head, args.event, args.verified_parent)
    # --ignore-submodules=none overrides any "ignore" setting in .gitmodules.
    return classify(
        git(
            "diff-tree", "-r", "-z", "--raw", "--no-abbrev", "--no-renames",
            "--ignore-submodules=none", args.base, args.head, "--",
        )
    )


def render(decision: Decision) -> str:
    flags = (
        ("FORCE_FULL", decision.force_full),
        ("DIFFERENTIAL", decision.differential),
        ("NATIVE_REQUIRED", decision.native_required),
    )
    lines = [f"{name}={'true' if value else 'false'}" for name, value in flags]
    return "\n".join([*lines, f"REASON={decision.reason}"]) + "\n"


def main(argv: list[str] | None = None) -> int:
    try:
        decision = decide(argv)
    except ForceFull as exc:
        decision = Decision(True, True, True, exc.reason)
    except Exception:  # Fail safe: an unexpected bug must broaden CI, not narrow it.
        decision = Decision(True, True, True, "internal_error")
    sys.stdout.write(render(decision))
    return 0


if __name__ == "__main__":
    sys.exit(main())
