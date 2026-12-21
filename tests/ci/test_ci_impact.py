"""Tests for scripts/ci/ci_impact.py using in-memory diffs and temporary git repos."""

import importlib.util
import os
import subprocess
import sys
from pathlib import Path

import pytest

SCRIPT = Path(__file__).resolve().parents[2] / "scripts" / "ci" / "ci_impact.py"
_spec = importlib.util.spec_from_file_location("ci_impact", SCRIPT)
ci_impact = importlib.util.module_from_spec(_spec)
_spec.loader.exec_module(ci_impact)

FULL = ("true", "true", "true")
KNOWN = ("false", "true", "true")
FAST = ("false", "false", "false")

DOC = "docs/guide.md"
EXTENSION = "src/PPDS.Extension/src/app.ts"
CSHARP = "src/PPDS.Cli/Program.cs"
PROPS = "Directory.Build.props"


def run_cli(cwd, *args):
    """Run the CLI as the workflow will; return (flags, reason)."""
    result = subprocess.run(
        [sys.executable, "-I", "-B", str(SCRIPT), *args],
        cwd=cwd, capture_output=True, text=True, timeout=60,
    )
    assert result.returncode == 0
    assert result.stderr == ""
    rows = [line.split("=", 1) for line in result.stdout.splitlines()]
    assert [row[0] for row in rows] == [
        "FORCE_FULL", "DIFFERENTIAL", "NATIVE_REQUIRED", "REASON",
    ]
    values = [row[1] for row in rows]
    return tuple(values[:3]), values[3]


class Repo:
    def __init__(self, root):
        self.path = root / "repo"
        self.path.mkdir()
        config = root / "gitconfig"
        config.write_text("")
        self.env = {k: v for k, v in os.environ.items() if not k.startswith("GIT_")}
        self.env.update(
            GIT_CONFIG_GLOBAL=str(config), GIT_CONFIG_NOSYSTEM="1",
            GIT_AUTHOR_NAME="t", GIT_AUTHOR_EMAIL="t@example.invalid",
            GIT_COMMITTER_NAME="t", GIT_COMMITTER_EMAIL="t@example.invalid",
        )
        self.git("init", "-q")
        self.base = self.commit(
            {"README.md": "readme\n", DOC: "guide\n", EXTENSION: "app\n",
             CSHARP: "program\n", PROPS: "<Project />\n"}
        )

    def git(self, *args):
        return subprocess.run(
            ["git", *args], cwd=self.path, env=self.env, check=True,
            capture_output=True, text=True, timeout=60,
        ).stdout.strip()

    def commit(self, files):
        """Commit the index plus the given files; None deletes a file."""
        for name, content in files.items():
            if content is None:
                self.git("rm", "-q", "--", name)
                continue
            target = self.path / name
            target.parent.mkdir(parents=True, exist_ok=True)
            target.write_text(content)
            self.git("add", "--", name)
        self.git("commit", "-q", "--allow-empty", "-m", "change")
        return self.git("rev-parse", "HEAD")

    def set_index(self, mode, sha, name):
        self.git("update-index", "--add", "--cacheinfo", f"{mode},{sha},{name}")

    def merge(self, base, tip):
        """Check out a merge shaped like GitHub's refs/pull/N/merge."""
        self.git("checkout", "-q", "-f", "--detach", base)
        self.git("merge", "-q", "--no-ff", "-m", "merge", tip)
        return self.git("rev-parse", "HEAD")

    def pull_request(self, files):
        return self.merge(self.base, self.commit(files))

    def impact(self, base, head, event="pull_request", *extra):
        return run_cli(self.path, "--base", base, "--head", head, "--event", event, *extra)


@pytest.fixture
def repo(tmp_path):
    return Repo(tmp_path)


ZERO_BLOB = b"0" * 40
OLD_BLOB = b"ce013625030ba8dba906f756967f9e9ca394464a"
NEW_BLOB = b"3b18e512dba79e4c8300dd08aeb37f8e728b8dad"


def entry(path=b"docs/guide.md", old=b"100644", new=b"100644", status=b"M",
          old_blob=OLD_BLOB, new_blob=NEW_BLOB):
    return b":%s %s %s %s %s\0%s\0" % (old, new, old_blob, new_blob, status, path)


def addition(path=b"docs/guide.md", status=b"A", old_blob=ZERO_BLOB, new_blob=NEW_BLOB):
    return entry(path, old=b"000000", status=status, old_blob=old_blob, new_blob=new_blob)


# Path classification


@pytest.mark.parametrize("path", [
    b"README.md",
    b"CHANGELOG.md",
    b"docs/guide.md",
    b"docs/release-1.2.md",
    b"website/docs/guides/authentication.md",
    b"website/docs/reference/libraries/Dataverse/Models/ListResult`1.md",
    b"website/blog/2026-01-07-welcome.md",
    b"skills/skills/ppds-query/SKILL.md",
    b"skills/skills/ppds-query/references/sql-dialect.md",
    b"src/PPDS.Extension/src/extension.ts",
    b"src/PPDS.Extension/src/panels/styles/main.css",
    b"src/PPDS.Extension/src/__tests__/fixtures/sample.ts",
    b"src/PPDS.Extension/src/panels/query.test.ts",
    b"src/PPDS.Extension/README.md",
    b"src/PPDS.Extension/CHANGELOG.md",
    b"specs/query-engine.md",
    b"specs/release-1.2.md",
    b"specs/environment-variables.md",
])
def test_fast_paths(path):
    assert ci_impact.path_kind(path) == "fast"


@pytest.mark.parametrize("path", [
    b"src/PPDS.Cli/Program.cs",
    b"src/PPDS.Query/Parsing/Parser.Select.cs",
    b"src/PPDS.Mcp/Tools/QueryTool.cs",
    b"tests/PPDS.Cli.Tests/Commands/QueryTests.cs",
    b"tests/PPDS.Cli.Tests/Fixtures/SampleCommand.cs",
])
def test_known_csharp_paths(path):
    assert ci_impact.path_kind(path) == "csharp"


@pytest.mark.parametrize("project", [
    b"Cli", b"Mcp", b"Query", b"Auth", b"Dataverse", b"Migration", b"Plugins", b"Analyzers",
])
def test_every_csharp_project(project):
    for path in (b"src/PPDS.%s/Core/Thing.cs", b"tests/PPDS.%s.Tests/Core/ThingTests.cs"):
        assert ci_impact.path_kind(path % project) == "csharp"
    assert ci_impact.path_kind(b"src/PPDS.%s/README.md" % project) == "fast"
    # ChangelogTests.cs reads the Dataverse changelog, so it is not just prose.
    changelog_kind = "unknown" if project == b"Dataverse" else "fast"
    assert ci_impact.path_kind(b"src/PPDS.%s/CHANGELOG.md" % project) == changelog_kind


@pytest.mark.parametrize("path", [
    # CI, dependencies, toolchain and shared build inputs
    b".github/workflows/build.yml",
    b"scripts/ci/ci_impact.py",
    b"tests/ci/test_ci_impact.py",
    b"tests/hooks/differential/test_case.py",
    b"Directory.Build.props",
    b"Directory.Packages.props",
    b"global.json",
    b"src/PPDS.Cli/PPDS.Cli.csproj",
    b"src/PPDS.Cli/packages.lock.json",
    b"src/PPDS.Extension/package.json",
    b"src/PPDS.Extension/package-lock.json",
    b"src/PPDS.Extension/vitest.config.ts",
    b"src/PPDS.Extension/src/vitest.config.ts",
    b"src/PPDS.Extension/src/node_modules/dep/index.ts",
    b"src/PPDS.Extension/src/data.json",
    b"tests/PPDS.Cli.Tests/Fixtures/global.json",
    b"tests/PPDS.Cli.Tests/settings.json",
    b"src/PPDS.Cli/obj/Generated.cs",
    b"src/PPDS.Unlisted/Thing.cs",
    b"src/PPDS.Extension/Thing.cs",
    b"tests/PPDS.Extension.Tests/ThingTests.cs",
    b"tests/PPDS.Unlisted.Tests/ThingTests.cs",
    # Fixture inputs do not match the .NET code filters
    b"tests/PPDS.Cli.Tests/Fixtures/output.json",
    b"tests/PPDS.Query.Tests/TestData/joins/left.sql",
    b"tests/PPDS.Mcp.Tests/Fixtures/response.json",
    b"tests/PPDS.Migration.Tests/TestData/schema.xml",
    b"tests/PPDS.Migration.Tests/TestData/rows.csv",
    b"tests/PPDS.Auth.Tests/Fixtures/token.txt",
    # Markdown outside the recognized prose locations
    b"CLAUDE.md",
    b"src/README.md",
    b"src/PPDS.Unlisted/README.md",
    b"src/PPDS.CliX/README.md",
    b"src/PPDSxCli/README.md",
    b"src/PPDS.Cli/readme.md",
    b"src/PPDS.Cli/NOTES.md",
    b"src/PPDS.Cli/Commands/README.md",
    b"src/PPDS.Cli/README.md\n",
    b"src/PPDS.Analyzers/AnalyzerReleases.Shipped.md",
    b"src/PPDS.Extension/CLAUDE.md",
    b"tests/PPDS.Cli.Tests/README.md",
    b"specs/nested/query.md",
    b"specs/query.json",
    b"specs/.hidden.md",
    b"specs/../README.md",
    b"website/docs/../README.md",
    b"website/docs/guides/setup.mdx",
    b"website/blog/authors.yml",
    b"website/blog/draft`1.md",
    b"skills/skills/ppds-core/references/candidate-provenance.json",
    b"skills/skills/ppds-core/scripts/notes.md",
    # Specs describing enforced CI, agent or hook behavior
    b"specs/ci-gate.md",
    b"specs/CI.md",
    b"specs/merge_gates.md",
    b"specs/agent-policy.md",
    b"specs/AGENTS.md",
    b"specs/environment-hook-safety.md",
    b"specs/env.hooks.md",
    b"specs/workflow-enforcement.md",
    # Lookalikes, escapes and odd names
    b"docs/nested/guide.md",
    b"docs/guide.md.py",
    b"Docs/guide.md",
    b"README.md/evil.py",
    b"other/README.md",
    b"docs/../global.md",
    b"docs//guide.md",
    b"docs/.hidden.md",
    b"docs/-flag.md",
    b"docs/a b.md",
    b"docs/a\\b.md",
    b"docs/guide.md\n",
    b"docs/a\nFORCE_FULL=false.md",
    b"docs/caf\xc3\xa9.md",
    b"docs/\xff.md",
    b"/docs/guide.md",
    b"./docs/guide.md",
    b"src/PPDS.Extension/src/../package.ts",
    b"src/PPDS.ExtensionX/src/app.ts",
    b"src/PPDSxExtension/src/app.ts",
])
def test_unknown_paths(path):
    assert ci_impact.path_kind(path) == "unknown"


@pytest.mark.parametrize("others", [
    (),
    (b"docs/guide.md",),
    (b"src/PPDS.Cli/Program.cs",),
    (b"docs/guide.md", b"src/PPDS.Cli/Program.cs"),
], ids=["alone", "with_docs", "with_csharp", "with_both"])
@pytest.mark.parametrize("path", [
    b"src/PPDS.Dataverse/CHANGELOG.md",
    b"src/PPDS.Extension/src/daemonProtocol.ts",
    # Case aliases name the same files on Windows
    b"src/ppds.dataverse/changelog.md",
    b"src/PPDS.Extension/src/DaemonProtocol.ts",
    b"src/PPDS.Extension/src/daemonprotocol.ts",
])
def test_dotnet_test_inputs_force_full(path, others):
    assert ci_impact.path_kind(path) == "unknown"
    raw = b"".join(entry(path=name) for name in (path, *others))
    with pytest.raises(ci_impact.ForceFull) as caught:
        ci_impact.classify(raw)
    assert caught.value.reason == "unrecognized_path"


# Raw diff parsing


@pytest.mark.parametrize("raw, reason", [
    (b"", "empty_diff"),
    (b"garbage", "malformed_diff"),
    (entry()[:-1], "malformed_diff"),
    (entry(path=b""), "malformed_diff"),
    (b"not a raw entry\0docs/guide.md\0", "malformed_diff"),
    (entry(status=b"R100") + b"docs/new.md\0", "malformed_diff"),
    (entry(new=b"000000", status=b"D"), "non_plain_edit"),
    (entry(new=b"120000", status=b"T"), "non_plain_edit"),
    (entry(new=b"100755"), "non_plain_edit"),
    (entry(old=b"000000", new=b"160000", status=b"A"), "non_plain_edit"),
    (entry(status=b"M999"), "malformed_diff"),
    (addition(status=b"A999"), "malformed_diff"),
    (entry(old_blob=ZERO_BLOB), "malformed_diff"),
    (entry(new_blob=ZERO_BLOB), "malformed_diff"),
    (entry(old_blob=ZERO_BLOB, new_blob=ZERO_BLOB), "malformed_diff"),
    (entry(new_blob=OLD_BLOB), "malformed_diff"),
    (addition(old_blob=OLD_BLOB), "malformed_diff"),
    (addition(new_blob=ZERO_BLOB), "malformed_diff"),
    (entry() + entry(path=b"mystery.bin"), "unrecognized_path"),
])
def test_rejected_diffs(raw, reason):
    with pytest.raises(ci_impact.ForceFull) as caught:
        ci_impact.classify(raw)
    assert caught.value.reason == reason


@pytest.mark.parametrize("raw, paths, decision", [
    (entry(), [b"docs/guide.md"], ci_impact.FAST),
    (addition(), [b"docs/guide.md"], ci_impact.FAST),
    (
        addition(path=b"src/PPDS.Auth/Token.cs") + entry(path=b"src/PPDS.Auth/CHANGELOG.md"),
        [b"src/PPDS.Auth/Token.cs", b"src/PPDS.Auth/CHANGELOG.md"],
        ci_impact.KNOWN,
    ),
])
def test_accepted_diffs(raw, paths, decision):
    assert ci_impact.parse_diff(raw) == paths
    assert ci_impact.classify(raw) == decision


def test_large_diff_inspects_every_record_within_the_byte_budget():
    docs = b"".join(addition(b"docs/page-%04d.md" % i) for i in range(1000))
    assert ci_impact.classify(docs) == ci_impact.FAST
    assert ci_impact.classify(docs + addition(b"website/docs/new.md")) == ci_impact.FAST
    assert ci_impact.classify(docs + entry(b"src/PPDS.Cli/Program.cs")) == ci_impact.KNOWN
    for last, reason in (
        (entry(b"Directory.Build.props"), "unrecognized_path"),
        (entry(new=b"100755"), "non_plain_edit"),
        (entry()[:-1], "malformed_diff"),
    ):
        with pytest.raises(ci_impact.ForceFull) as caught:
            ci_impact.classify(docs + last)
        assert caught.value.reason == reason


def test_oversize_git_output(repo, monkeypatch):
    monkeypatch.chdir(repo.path)
    monkeypatch.setattr(ci_impact, "MAX_GIT_BYTES", 10)
    with pytest.raises(ci_impact.ForceFull) as caught:
        ci_impact.git("rev-parse", "HEAD")
    assert caught.value.reason == "oversize_output"


def test_unexpected_error_forces_full(monkeypatch, capsys):
    def broken(argv):
        raise RuntimeError("private detail")

    monkeypatch.setattr(ci_impact, "decide", broken)
    assert ci_impact.main([]) == 0
    assert capsys.readouterr().out == (
        "FORCE_FULL=true\nDIFFERENTIAL=true\nNATIVE_REQUIRED=true\nREASON=internal_error\n"
    )


# Pull requests


@pytest.mark.parametrize("files, expected", [
    ({DOC: "edit\n", "docs/new.md": "new\n"}, FAST),
    ({EXTENSION: "edit\n", "README.md": "edit\n"}, FAST),
    ({CSHARP: "edit\n"}, KNOWN),
    ({CSHARP: "edit\n", DOC: "edit\n", EXTENSION: "edit\n"}, KNOWN),
    ({EXTENSION: "edit\n", "src/PPDS.Extension/CHANGELOG.md": "notes\n"}, FAST),
    ({CSHARP: "edit\n", "src/PPDS.Cli/CHANGELOG.md": "notes\n",
      "src/PPDS.Cli/README.md": "notes\n", "specs/query-engine.md": "spec\n"}, KNOWN),
    ({"tests/PPDS.Auth.Tests/TokenTests.cs": "test\n"}, KNOWN),
    ({CSHARP: "edit\n", "tests/PPDS.Cli.Tests/Fixtures/output.json": "{}\n"}, FULL),
    ({EXTENSION: "edit\n", "src/PPDS.Extension/CHANGELOG.md": "notes\n",
      "src/PPDS.Extension/package.json": "{}\n"}, FULL),
    ({EXTENSION: "edit\n", "specs/ci-gate.md": "spec\n"}, FULL),
    ({"src/PPDS.Dataverse/CHANGELOG.md": "notes\n"}, FULL),
    ({"src/PPDS.Dataverse/CHANGELOG.md": "notes\n", DOC: "edit\n"}, FULL),
    ({"src/PPDS.Dataverse/CHANGELOG.md": "notes\n", CSHARP: "edit\n"}, FULL),
    ({"src/PPDS.Extension/src/daemonProtocol.ts": "edit\n"}, FULL),
    ({"src/PPDS.Extension/src/daemonProtocol.ts": "edit\n", DOC: "edit\n"}, FULL),
    ({"src/PPDS.Extension/src/daemonProtocol.ts": "edit\n", CSHARP: "edit\n"}, FULL),
    ({PROPS: "<Project></Project>\n"}, FULL),
    ({DOC: "edit\n", "mystery.bin": "x\n"}, FULL),
    ({}, FULL),
])
def test_pull_request(repo, files, expected):
    head = repo.pull_request(files)
    assert repo.impact(repo.base, head)[0] == expected


def test_pull_request_with_advanced_and_stale_base(repo):
    tip = repo.commit({DOC: "edit\n"})
    repo.git("checkout", "-q", "--detach", repo.base)
    new_base = repo.commit({PROPS: "<Project></Project>\n"})
    head = repo.merge(new_base, tip)
    assert repo.impact(new_base, head) == (FAST, "fast_paths_only")
    assert repo.impact(repo.base, head) == (FULL, "not_merge_of_base")
    assert repo.impact(tip, head) == (FULL, "not_merge_of_base")


def test_pull_request_requires_checked_out_merge(repo):
    tip = repo.commit({DOC: "edit\n"})
    assert repo.impact(repo.base, tip) == (FULL, "not_merge_of_base")
    repo.merge(repo.base, tip)
    assert repo.impact(repo.base, tip) == (FULL, "head_mismatch")


def test_missing_base_object(repo, tmp_path):
    head = repo.pull_request({DOC: "edit\n"})
    repo.git("branch", "pr-merge")
    shallow = tmp_path / "shallow"
    repo.git("clone", "-q", "--depth", "1", "--branch", "pr-merge",
             repo.path.as_uri(), str(shallow))
    result = run_cli(shallow, "--base", repo.base, "--head", head, "--event", "pull_request")
    assert result == (FULL, "git_failed")


@pytest.mark.parametrize("files", [
    {DOC: None},
    {DOC: None, "docs/renamed.md": "guide\n"},
    {CSHARP: None, "docs/program.md": "program\n"},
])
def test_deletions_and_renames(repo, files):
    head = repo.pull_request(files)
    assert repo.impact(repo.base, head) == (FULL, "non_plain_edit")


@pytest.mark.parametrize("mode, name", [
    ("120000", "docs/link.md"),
    ("120000", DOC),
    ("100755", DOC),
    ("160000", "docs/module.md"),
])
def test_links_submodules_and_mode_changes(repo, mode, name):
    sha = repo.base if mode == "160000" else repo.git("rev-parse", "HEAD:README.md")
    repo.set_index(mode, sha, name)
    head = repo.pull_request({})
    assert repo.impact(repo.base, head) == (FULL, "non_plain_edit")


def test_gitmodules_cannot_hide_submodule_change(repo):
    repo.set_index("160000", repo.base, "docs/module.md")
    base = repo.commit({
        ".gitmodules": '[submodule "m"]\n\tpath = docs/module.md\n\turl = ./m\n\tignore = all\n'
    })
    repo.set_index("160000", base, "docs/module.md")
    head = repo.merge(base, repo.commit({DOC: "edit\n"}))
    assert repo.impact(base, head) == (FULL, "non_plain_edit")


# Pushes


def test_push_needs_verified_parent(repo):
    head = repo.commit({DOC: "edit\n"})
    assert repo.impact(repo.base, head, "push") == (FULL, "unverified_parent")
    assert repo.impact(repo.base, head, "push", "--verified-parent") == (
        FAST, "fast_paths_only",
    )


def test_push_parent_must_be_immediate_and_single(repo):
    middle = repo.commit({DOC: "one\n"})
    head = repo.commit({DOC: "two\n"})
    for base in (repo.base, "0" * 40):
        assert repo.impact(base, head, "push", "--verified-parent") == (
            FULL, "not_single_child_of_base",
        )
    merged = repo.merge(repo.base, middle)
    assert repo.impact(repo.base, merged, "push", "--verified-parent") == (
        FULL, "not_single_child_of_base",
    )


# Command line


@pytest.mark.parametrize("args", [
    (),
    ("--help",),
    ("--base", "a" * 40, "--head", "b" * 40),
    ("--base", "a" * 40, "--head", "b" * 40, "--event", "release"),
    ("--base", "A" * 40, "--head", "b" * 40, "--event", "pull_request"),
    ("--base", "a" * 39, "--head", "b" * 40, "--event", "pull_request"),
    ("--base", "main", "--head", "HEAD", "--event", "pull_request"),
    ("--base", "a" * 40, "--head", "b" * 40, "--event", "push", "--verified"),
])
def test_invalid_arguments(tmp_path, args):
    assert run_cli(tmp_path, *args) == (FULL, "invalid_arguments")


def test_outside_repository_forces_full(tmp_path):
    args = ("--base", "a" * 40, "--head", "b" * 40, "--event", "pull_request")
    assert run_cli(tmp_path, *args)[0] == FULL


def test_checkout_modules_are_not_imported(repo):
    head = repo.pull_request({DOC: "edit\n"})
    for name in ("argparse.py", "subprocess.py", "typing.py"):
        (repo.path / name).write_text("raise SystemExit(9)\n")
    assert repo.impact(repo.base, head)[0] == FAST
