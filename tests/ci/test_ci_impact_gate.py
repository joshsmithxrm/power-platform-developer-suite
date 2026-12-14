"""The trusted change classifier of Build and Test (scripts/ci/ci_impact_gate.py) and its wiring.

Temporary Git repositories stand in for GitHub's merge commits and pushes, and a fake connection for
its API. Nothing here uses the network.
"""
from __future__ import annotations

import importlib.util
import json
import os
import subprocess
import sys
from fnmatch import fnmatchcase
from pathlib import Path
from types import SimpleNamespace

import pytest
import yaml

ROOT = Path(__file__).resolve().parents[2]
GATE = "scripts/ci/ci_impact_gate.py"
CLASSIFIER = "scripts/ci/ci_impact.py"
_spec = importlib.util.spec_from_file_location("ci_impact_gate", ROOT / GATE)
gate = importlib.util.module_from_spec(_spec)
_spec.loader.exec_module(gate)

WORKFLOWS = {name: yaml.safe_load((ROOT / f".github/workflows/{name}.yml").read_text(encoding="utf-8"))
             for name in ("build", "test")}
FULL_RUN = {"force_full": "true", "skip_bulk": "false"}
FILTERED = {"force_full": "false", "skip_bulk": "false"}  # The path filters decide; the bulk tests run.
REDUCED = {"force_full": "false", "skip_bulk": "true"}

DOC = "docs/guide.md"
SOURCE = "src/PPDS.Cli/Program.cs"
TRUSTED = {name: (ROOT / name).read_text(encoding="utf-8") for name in (GATE, CLASSIFIER)}


# --- Paths ---------------------------------------------------------------------------------------

@pytest.mark.parametrize("path", [
    "README.md", "CHANGELOG.md", "CONTRIBUTING.md",
    "docs/guide.md", "docs/runbooks/release.md", "docs/releases/v1.5.0.md", "specs/query-engine.md",
    "src/PPDS.Cli/CHANGELOG.md", "src/PPDS.Dataverse/README.md", "src/PPDS.Extension/README.md",
    "src/PPDS.Extension/src/extension.ts", "src/PPDS.Extension/src/panels/styles/main.css", "src/PPDS.Extension/src/__tests__/panels/query.test.ts",
    "src/PPDS.Extension/e2e/panel.spec.ts", "src/PPDS.Extension/tools/bundle-cli.mjs",
    "src/PPDS.Extension/package.json", "src/PPDS.Extension/package-lock.json",
    "tests/PPDS.Cli.Tests/Commands/QueryTests.cs", "tests/PPDS.Cli.DaemonTests/FixtureTests.cs",
    "tests/PPDS.Query.DifferentialTests/ValueTests.cs", "tests/PPDS.LiveTests/Infrastructure/Cleanup.cs",
])
def test_paths_that_the_bulk_tests_cannot_read(path):
    assert gate.classify([path.encode()]) == (True, "unrelated_paths_only")


def assert_full(path, reason):
    """The path selects every suite, alone and next to paths that would not."""
    for others in ([], [DOC], [SOURCE], [DOC, SOURCE]):
        with pytest.raises(gate.impact.ForceFull) as caught:
            gate.classify([name.encode() for name in (*others, path)])
        assert caught.value.reason == reason


PROJECTS = ["Analyzers", "Auth", "Cli", "Dataverse", "Mcp", "Migration", "Plugins", "Query"]


@pytest.mark.parametrize("project", PROJECTS)
def test_product_source_uses_the_path_filters_and_keeps_the_bulk_tests(project):
    for name in ("Thing.cs", "Core/Thing.Parts.cs"):
        path = f"src/PPDS.{project}/{name}".encode()
        for paths in ([path], [path, DOC.encode()], [b"src/PPDS.Extension/package.json", path]):
            assert gate.classify(paths) == (False, "known_product_source")


@pytest.mark.parametrize("project", PROJECTS)
def test_every_other_product_file_is_full(project):
    for name in (f"PPDS.{project}.csproj", "packages.lock.json", "Build.props", "Data/table.json", "obj/Generated.cs"):
        assert_full(f"src/PPDS.{project}/{name}", "unrecognized_path")


@pytest.mark.parametrize("path", [
    "src/PPDS.Dataverse/CHANGELOG.md", "src/PPDS.Extension/src/daemonProtocol.ts",
    # On Windows these name the same files.
    "src/ppds.dataverse/changelog.md", "src/PPDS.Dataverse/Changelog.md",
    "src/PPDS.Extension/src/DaemonProtocol.ts", "SRC/PPDS.EXTENSION/SRC/DAEMONPROTOCOL.TS",
])
def test_a_file_that_only_dotnet_tests_read_is_full(path):
    """No .NET path filter names these files, so without a full run the tests that read them would not run."""
    assert_full(path, "dotnet_test_input_changed")


@pytest.mark.parametrize("path", [
    # The hook, its launcher and settings, and the harness
    ".claude/hooks/shakedown-safety.py", ".claude/hooks/shakedown-safety-launcher.py", ".claude/settings.json",
    ".claude/skills/guide.md", "tests/hooks/differential/README.md", "tests/hooks/differential/read_paths.json",
    "tests/hooks/differential/ParseOracle/Program.cs", "tests/hooks/test_shakedown_safety_launcher.py",
    # Build inputs
    "PPDS.sln", "global.json", "NuGet.config", ".editorconfig", "Directory.Build.props", "Directory.Build.targets",
    "Directory.Packages.props", "package.json", "package-lock.json",
    # C# outside the known projects
    "src/Shared/Guard.cs", "src/PPDS.Shared/Thing.cs", "src/PPDS.CliX/Thing.cs", "src/ppds.cli/Thing.cs",
    "src/PPDS.Cli/Thing.CS", "src/PPDS.Cli/../Thing.cs", "src/PPDS.Cli/Thing.cs\n",
    # Python, CI and workflows
    "pytest.ini", "tests/conftest.py", "tests/ci_shard.py", "tests/ci/test_ci_shard.py", "scripts/tool.py",
    "scripts/ci/ci_impact_gate.py", ".github/workflows/test.yml",
    # Agent rules, and specs about safety or CI
    "AGENTS.md", "CLAUDE.md", "src/PPDS.Extension/CLAUDE.md", "specs/test-gates.md", "specs/ci.md",
    "specs/shakedown-guard.md", "specs/environment-hook-safety.md", "specs/differential-tests.md",
    # Extension configuration, generated files and other types
    "src/PPDS.Extension/vitest.config.ts", "src/PPDS.Extension/tsconfig.json", "src/PPDS.Extension/esbuild.js",
    "src/PPDS.Extension/src/data.json", "src/PPDS.Extension/node_modules/dep/index.ts",
    "src/PPDS.Extension/bin/tool.ts", "src/PPDS.Extension/.vscode/tasks.ts", "src/PPDS.Extension/src/package.json",
    "src/PPDS.Extension/Thing.cs", "src/PPDS.ExtensionX/src/app.ts",
    "tests/PPDS.Cli.Tests/PPDS.Cli.Tests.csproj", "tests/PPDS.Cli.Tests/Fixtures/output.json",
    "tests/PPDS.Cli.Tests/obj/Generated.cs", "tests/PPDS.Unlisted.Tests/ThingTests.cs", "tests/fixtures/Probe/Probe.cs",
    "src/PPDS.Analyzers/AnalyzerReleases.Shipped.md", "src/PPDS.Cli/Templates/query.md",
    # Unknown and odd names
    "LICENSE", "mystery.bin", "docs/image.png", "docs/guide.md.py", "docs/.hidden.md", "docs/../global.json",
    "docs//guide.md", "docs/a b.md", "docs/guide.md\n", "Docs/guide.md", "/docs/guide.md", "docs/caf\xe9.md",
])
def test_every_other_path_is_full(path):
    assert_full(path, "unrecognized_path")


# --- Repositories and events ---------------------------------------------------------------------

@pytest.fixture(autouse=True)
def isolated_git(monkeypatch, tmp_path):
    """Hide the developer's Git configuration and any enclosing repository, such as from a hook."""
    for name in [name for name in os.environ if name.startswith("GIT_")]:
        monkeypatch.delenv(name)
    config = tmp_path / "empty-gitconfig"
    config.write_text("", encoding="utf-8")
    environment = {"GIT_CONFIG_GLOBAL": str(config), "GIT_CONFIG_NOSYSTEM": "1",
                   "GIT_CEILING_DIRECTORIES": str(tmp_path)}
    for name, value in environment.items():
        monkeypatch.setenv(name, value)


def git(repo, *arguments):
    identity = ["-c", "user.name=test", "-c", "user.email=test@example.invalid", "-c", "commit.gpgsign=false",
                "-c", "core.autocrlf=false"]
    return subprocess.run(["git", *identity, *arguments], cwd=repo, check=True,
                          capture_output=True, text=True).stdout.strip()


def commit(repo, files):
    """Commit these files; None deletes one."""
    for name, text in files.items():
        if text is None:
            (repo / name).unlink()
            continue
        (repo / name).parent.mkdir(parents=True, exist_ok=True)
        (repo / name).write_text(text, encoding="utf-8")
    git(repo, "add", "-A")
    git(repo, "commit", "-q", "--allow-empty", "-m", "change")
    return git(repo, "rev-parse", "HEAD")


def make_repo(tmp_path, base_files=None):
    repo = tmp_path / "repo"
    repo.mkdir()
    git(repo, "init", "-q", "-b", "develop")
    base = commit(repo, {"README.md": "base\n", DOC: "base\n", SOURCE: "base\n",
                         **(TRUSTED if base_files is None else base_files)})
    return repo, base


def pull_request(tmp_path, changes, base_files=None, target="develop"):
    """(repository, event environment) with GitHub's merge of these changes checked out."""
    repo, base = make_repo(tmp_path, base_files)
    git(repo, "checkout", "-q", "-b", "feature")
    head = commit(repo, changes)
    git(repo, "checkout", "-q", "develop")
    git(repo, "merge", "-q", "--no-ff", "-m", "merge", "feature")
    return repo, {
        "GITHUB_EVENT_NAME": "pull_request", "GITHUB_SHA": git(repo, "rev-parse", "HEAD"),
        "GITHUB_REPOSITORY": "owner/repo", "GITHUB_REF": "refs/pull/1/merge", "GITHUB_BASE_REF": target,
        "BASE_SHA": base, "PR_HEAD_SHA": head, "GH_TOKEN": "",
    }


def push_env(before, after, branch="develop"):
    return {"GITHUB_EVENT_NAME": "push", "GITHUB_SHA": after, "GITHUB_REPOSITORY": "owner/repo",
            "GITHUB_REF": f"refs/heads/{branch}", "GITHUB_BASE_REF": "", "BASE_SHA": before, "PR_HEAD_SHA": "",
            "GH_TOKEN": "token"}


def read_outputs(path):
    pairs = [line.split("=", 1) for line in path.read_text(encoding="utf-8").splitlines()]
    assert [pair[0] for pair in pairs] == list(FULL_RUN)  # Each output is published exactly once.
    return dict(pairs)


def run_main(monkeypatch, tmp_path, repo, env):
    """Unless ``env`` says otherwise, the path filters selected every suite. None removes a variable."""
    output = tmp_path / "output"
    output.unlink(missing_ok=True)
    for name, value in {"FILTER_FLAGS": "code=true,extraction=true,python=true", **env,
                        "GITHUB_OUTPUT": str(output)}.items():
        monkeypatch.delenv(name, raising=False) if value is None else monkeypatch.setenv(name, value)
    monkeypatch.chdir(repo)
    assert gate.main() == 0
    assert "GH_TOKEN" not in os.environ
    return read_outputs(output)


def fake_api(monkeypatch, runs, status=200):
    """Serve workflow runs by file name and record which workflows were queried."""
    queried = []

    class Connection:
        def __init__(self, host, timeout):
            assert host == "api.github.com" and timeout

        def request(self, method, path, headers):
            assert method == "GET" and headers["Authorization"] == "Bearer token"
            self.workflow = path.split("/")[6]
            queried.append(self.workflow)

        def getresponse(self):
            found = runs[self.workflow]
            body = json.dumps({"total_count": len(found), "workflow_runs": found}).encode()
            return SimpleNamespace(status=status, read=lambda: body)

        def close(self):
            pass

    monkeypatch.setattr(gate.http.client, "HTTPSConnection", Connection)
    return queried


def push_run(workflow, sha, **changes):
    return {"head_sha": sha, "head_branch": "develop", "event": "push", "status": "completed",
            "conclusion": "success", "path": f".github/workflows/{workflow}", **changes}


def green(sha):
    return {name: [push_run(name, sha)] for name in gate.WORKFLOWS}


# --- Pull requests -------------------------------------------------------------------------------

@pytest.mark.parametrize("changes, expected", [
    ({DOC: "edit\n"}, REDUCED),
    ({DOC: "edit\n", "src/PPDS.Extension/package-lock.json": "{}\n", "tests/PPDS.Cli.Tests/NewTests.cs": "//\n"}, REDUCED),
    ({SOURCE: "edit\n"}, FILTERED),
    ({DOC: "edit\n", SOURCE: "edit\n"}, FILTERED),
    ({"src/PPDS.Extension/src/extension.ts": "//\n"}, REDUCED),
    ({DOC: "edit\n", "mystery.bin": "x\n"}, FULL_RUN),
    ({SOURCE: "edit\n", "src/PPDS.Cli/PPDS.Cli.csproj": "<Project />\n"}, FULL_RUN),
    ({"src/PPDS.Extension/src/daemonProtocol.ts": "//\n"}, FULL_RUN),
    ({SOURCE: "edit\n", "src/PPDS.Dataverse/CHANGELOG.md": "notes\n"}, FULL_RUN),
    ({DOC: None}, FULL_RUN),
    ({DOC: "edit\n", SOURCE: None}, FULL_RUN),
    ({DOC: None, "docs/renamed.md": "base\n"}, FULL_RUN),
    ({SOURCE: None, "docs/program.md": "base\n"}, FULL_RUN),
    ({DOC: "edit\n", "scripts/ci/new.py": "#\n"}, FULL_RUN),
    ({DOC: "edit\n", "tests/ci/test_new.py": "#\n"}, FULL_RUN),
    ({DOC: "edit\n", ".github/workflows/new.yml": "#\n"}, FULL_RUN),
    ({CLASSIFIER: None}, FULL_RUN),
    ({}, FULL_RUN),
], ids=["docs", "several-unrelated", "source", "docs-and-source", "extension", "unknown", "source-and-build-file",
        "daemon-protocol", "source-and-dataverse-changelog", "deletion", "deleted-source", "rename",
        "rename-across-boundaries", "ci-script", "ci-test", "workflow", "deleted-ci-script", "empty"])
def test_pull_request_to_develop(monkeypatch, tmp_path, changes, expected):
    repo, env = pull_request(tmp_path, changes)
    queried = fake_api(monkeypatch, {})
    assert run_main(monkeypatch, tmp_path, repo, env) == expected
    assert queried == []  # A pull request needs no token and no API call.


def test_pull_request_to_main_is_always_full(monkeypatch, tmp_path):
    repo, env = pull_request(tmp_path, {DOC: "edit\n"}, target="main")
    assert run_main(monkeypatch, tmp_path, repo, env) == FULL_RUN


@pytest.mark.parametrize("change", [
    {"BASE_SHA": ""}, {"BASE_SHA": "0" * 40}, {"PR_HEAD_SHA": "1" * 40}, {"PR_HEAD_SHA": ""},
    {"GITHUB_SHA": "1" * 40}, {"GITHUB_EVENT_NAME": "schedule"}, {"GITHUB_EVENT_NAME": "workflow_dispatch"},
    {"GITHUB_EVENT_NAME": "push", "GITHUB_REF": "refs/heads/develop"},
])
def test_an_unproven_event_is_full(monkeypatch, tmp_path, change):
    repo, env = pull_request(tmp_path, {DOC: "edit\n"})
    assert run_main(monkeypatch, tmp_path, repo, {**env, **change}) == FULL_RUN


def test_a_base_that_moved_after_the_event_is_full(monkeypatch, tmp_path):
    repo, env = pull_request(tmp_path, {DOC: "edit\n"})
    git(repo, "checkout", "-q", "--detach", env["BASE_SHA"])
    newer = commit(repo, {SOURCE: "newer\n"})
    git(repo, "merge", "-q", "--no-ff", "-m", "merge", env["PR_HEAD_SHA"])
    env["GITHUB_SHA"] = git(repo, "rev-parse", "HEAD")
    assert run_main(monkeypatch, tmp_path, repo, env) == FULL_RUN
    assert run_main(monkeypatch, tmp_path, repo, {**env, "BASE_SHA": newer}) == REDUCED


@pytest.mark.parametrize("raw", [b"", b"garbage", b":100644 100644 M\0docs/guide.md\0"])
def test_a_malformed_diff_is_full(monkeypatch, tmp_path, raw):
    repo, env = pull_request(tmp_path, {DOC: "edit\n"})
    real = gate.impact.git
    monkeypatch.setattr(gate.impact, "git", lambda *arguments: raw if "--raw" in arguments else real(*arguments))
    assert run_main(monkeypatch, tmp_path, repo, env) == FULL_RUN


def test_a_timeout_is_full(monkeypatch, tmp_path):
    repo, env = pull_request(tmp_path, {DOC: "edit\n"})

    def expire(command, **_):
        raise subprocess.TimeoutExpired(command, 1)

    monkeypatch.setattr(gate.impact.subprocess, "run", expire)
    assert run_main(monkeypatch, tmp_path, repo, env) == FULL_RUN


def test_an_unexpected_error_is_full(monkeypatch, tmp_path):
    repo, env = pull_request(tmp_path, {DOC: "edit\n"})
    monkeypatch.setattr(gate, "is_unrelated", lambda path: 1 / 0)
    assert run_main(monkeypatch, tmp_path, repo, env) == FULL_RUN


# --- Path filter results -------------------------------------------------------------------------

CLI_TEST = "tests/PPDS.Cli.Tests/Commands/QueryTests.cs"
AUTH_TEST = "tests/PPDS.Auth.Tests/TokenTests.cs"
EXTENSION = "src/PPDS.Extension/src/extension.ts"
ROOT_CHANGELOG = "CHANGELOG.md"


def for_build(code, extension):
    return f"code={code},extension={extension}".lower()


def for_test(code, extraction, python=True):
    return f"code={code},extraction={extraction},python={python}".lower()


# Well-formed results that leave out a suite which the tested files need.
CONTRADICTIONS = {
    "cli-test-as-docs": ([CLI_TEST], for_test(False, False)),
    "cli-test-without-native": ([CLI_TEST], for_test(True, False)),
    "cli-test-without-dotnet": ([CLI_TEST], for_test(False, True)),
    "cli-test-without-python": ([CLI_TEST], for_test(True, True, False)),
    "cli-test-in-build": ([CLI_TEST], for_build(False, False)),
    "other-test-project": ([AUTH_TEST], for_test(False, False)),
    "source-as-docs": ([SOURCE], for_test(False, False)),
    "source-without-native": ([SOURCE], for_test(True, False)),
    "source-in-build": ([SOURCE], for_build(False, True)),
    "extension-as-docs": ([EXTENSION], for_test(False, False)),
    "extension-in-build": ([EXTENSION], for_build(False, False)),
    "package-readme": (["src/PPDS.Cli/README.md"], for_test(False, False)),
    "docs-without-python": ([DOC], for_test(False, False, False)),
    "docs-and-cli-test": ([DOC, CLI_TEST], for_test(False, False)),
    "changelog-and-docs": ([ROOT_CHANGELOG, DOC], for_test(False, False, False)),
    "source-and-extension-in-build": ([SOURCE, EXTENSION], for_build(True, False)),
    "extension-and-cli-test-in-build": ([EXTENSION, CLI_TEST], for_build(False, True)),
}
# Results that cover the tested files, some with more than they need.
CONSISTENT = {
    "docs": ([DOC], for_test(False, False), REDUCED),
    "docs-in-build": ([DOC], for_build(False, False), REDUCED),
    "docs-with-more": ([DOC], for_test(True, True), REDUCED),
    "root-changelog": ([ROOT_CHANGELOG], for_test(False, False, False), REDUCED),
    "root-changelog-in-build": ([ROOT_CHANGELOG], for_build(False, False), REDUCED),
    "cli-test": ([CLI_TEST], for_test(True, True), REDUCED),
    "cli-test-in-build": ([CLI_TEST], for_build(True, False), REDUCED),
    "other-test-project": ([AUTH_TEST], for_test(True, False), REDUCED),
    "extension": ([EXTENSION], for_test(False, True), REDUCED),
    "extension-in-build": ([EXTENSION], for_build(False, True), REDUCED),
    "source": ([SOURCE], for_test(True, True), FILTERED),
    "source-and-extension-in-build": ([SOURCE, EXTENSION], for_build(True, True), FILTERED),
}


@pytest.mark.parametrize("paths, flags", CONTRADICTIONS.values(), ids=CONTRADICTIONS)
def test_filter_results_that_contradict_the_tested_commit_are_full(monkeypatch, tmp_path, capsys, paths, flags):
    """GitHub's file list of a pull request can be stale; the tested commit cannot."""
    repo, env = pull_request(tmp_path, {path: "edit\n" for path in paths})
    assert run_main(monkeypatch, tmp_path, repo, {**env, "FILTER_FLAGS": flags}) == FULL_RUN
    assert "reason=filter_flags_contradict_diff" in capsys.readouterr().out


@pytest.mark.parametrize("paths, flags, expected", CONSISTENT.values(), ids=CONSISTENT)
def test_filter_results_that_cover_the_tested_commit_are_used(monkeypatch, tmp_path, paths, flags, expected):
    repo, env = pull_request(tmp_path, {path: "edit\n" for path in paths})
    assert run_main(monkeypatch, tmp_path, repo, {**env, "FILTER_FLAGS": flags}) == expected


@pytest.mark.parametrize("flags", [
    None, "", "code=true", "extension=true,code=true", "code=true,extension=true,python=true",
    "code=true,extraction=true", "code=true,extraction=true,python=", "code=True,extension=true",
    "code=true,extension=true,", "code=true, extension=true", "code=true,extension=true\n", "code=true=true,extension=true",
])
def test_missing_or_malformed_filter_results_are_full(monkeypatch, tmp_path, capsys, flags):
    repo, env = pull_request(tmp_path, {DOC: "edit\n"})
    assert run_main(monkeypatch, tmp_path, repo, {**env, "FILTER_FLAGS": flags}) == FULL_RUN
    assert "reason=invalid_filter_flags" in capsys.readouterr().out


@pytest.mark.parametrize("workflow", ["build", "test"])
def test_the_adapter_expects_what_the_path_filters_select(workflow):
    filters = yaml.safe_load(steps(workflow)[1]["with"]["filters"])
    assert tuple(filters) == FILTER_FLAGS[workflow] and FILTER_FLAGS[workflow] in gate.FLAG_SETS
    for path in (DOC, SOURCE, CLI_TEST, AUTH_TEST, EXTENSION, ROOT_CHANGELOG, "README.md", "CONTRIBUTING.md",
                 "specs/query-engine.md", "src/PPDS.Cli/CHANGELOG.md", "src/PPDS.Extension/package.json",
                 "src/PPDS.Extension/tools/bundle-cli.mjs", "tests/PPDS.LiveTests/Infrastructure/Cleanup.cs"):
        gate.classify([path.encode()])  # Every probe is a path that the adapter accepts.
        for name, patterns in filters.items():
            selected = any(fnmatchcase(path, pattern) for pattern in patterns)
            assert (gate.SELECTED_BY[name].fullmatch(path.encode()) is not None) == selected, (name, path)


# --- Pushes --------------------------------------------------------------------------------------

@pytest.mark.parametrize("change, expected", [(DOC, REDUCED), (SOURCE, FILTERED), (GATE, FULL_RUN)])
def test_a_push_after_a_green_push_is_classified(monkeypatch, tmp_path, change, expected):
    repo, before = make_repo(tmp_path)
    after = commit(repo, {change: "edit\n"})
    queried = fake_api(monkeypatch, green(before))
    assert run_main(monkeypatch, tmp_path, repo, push_env(before, after)) == expected
    assert queried == ["build.yml", "test.yml"]


@pytest.mark.parametrize("mode, name", [
    ("100755", DOC), ("100755", SOURCE), ("100755", "docs/new.md"), ("120000", DOC), ("120000", "docs/link.md"),
    ("160000", "docs/module.md"),
])
def test_a_link_submodule_or_mode_change_is_full(monkeypatch, tmp_path, capsys, mode, name):
    repo, before = make_repo(tmp_path)
    entry = before if mode == "160000" else git(repo, "rev-parse", f"HEAD:{DOC}")
    git(repo, "update-index", "--add", "--cacheinfo", f"{mode},{entry},{name}")  # Also works on Windows.
    git(repo, "commit", "-q", "-m", "change")
    fake_api(monkeypatch, green(before))
    assert run_main(monkeypatch, tmp_path, repo, push_env(before, git(repo, "rev-parse", "HEAD"))) == FULL_RUN
    assert "reason=non_plain_edit" in capsys.readouterr().out


@pytest.mark.parametrize("workflow", ["build.yml", "test.yml"])
@pytest.mark.parametrize("found", [
    [], [{}, {}], [{"conclusion": "cancelled"}], [{"conclusion": "failure"}], [{"conclusion": "skipped"}],
    [{"status": "in_progress", "conclusion": None}], [{"head_branch": "main"}],
    [{"event": "workflow_dispatch"}], [{"event": "pull_request"}], [{"head_sha": "0" * 40}],
    [{"path": ".github/workflows/other.yml"}],
])
def test_a_push_after_an_unverified_push_is_full(monkeypatch, tmp_path, workflow, found):
    """The commit of a cancelled, failed or missing run is then covered by the full run of its child."""
    repo, before = make_repo(tmp_path)
    after = commit(repo, {DOC: "edit\n"})
    runs = {**green(before), workflow: [push_run(workflow, before, **changes) for changes in found]}
    fake_api(monkeypatch, runs)
    assert run_main(monkeypatch, tmp_path, repo, push_env(before, after)) == FULL_RUN


@pytest.mark.parametrize("status", [302, 403, 500])
def test_an_api_error_or_redirect_is_full(monkeypatch, tmp_path, status):
    repo, before = make_repo(tmp_path)
    after = commit(repo, {DOC: "edit\n"})
    fake_api(monkeypatch, green(before), status)
    assert run_main(monkeypatch, tmp_path, repo, push_env(before, after)) == FULL_RUN


def test_a_relevant_change_before_a_cancelled_push_is_not_lost(monkeypatch, tmp_path):
    """green -> source change (cancelled by the next push) -> docs: the docs push must run everything."""
    repo, _ = make_repo(tmp_path)
    cancelled = commit(repo, {SOURCE: "edit\n"})
    docs = commit(repo, {DOC: "edit\n"})
    fake_api(monkeypatch, {name: [push_run(name, cancelled, conclusion="cancelled")] for name in gate.WORKFLOWS})
    assert run_main(monkeypatch, tmp_path, repo, push_env(cancelled, docs)) == FULL_RUN


@pytest.mark.parametrize("shape", ["several-commits", "merge", "force", "new-branch"])
def test_a_push_that_is_not_one_child_of_the_previous_tip_is_full(monkeypatch, tmp_path, shape):
    repo, base = make_repo(tmp_path)
    before, after = base, commit(repo, {DOC: "one\n"})
    if shape == "several-commits":
        after = commit(repo, {DOC: "two\n"})
    elif shape == "merge":
        git(repo, "checkout", "-q", "--detach", base)
        git(repo, "merge", "-q", "--no-ff", "-m", "merge", after)
        after = git(repo, "rev-parse", "HEAD")
    elif shape == "force":
        before = after
        git(repo, "checkout", "-q", "--detach", base)
        after = commit(repo, {DOC: "other\n"})
    else:
        before = "0" * 40
    fake_api(monkeypatch, green(before))
    assert run_main(monkeypatch, tmp_path, repo, push_env(before, after)) == FULL_RUN


def test_a_push_to_main_is_always_full(monkeypatch, tmp_path):
    repo, before = make_repo(tmp_path)
    after = commit(repo, {DOC: "edit\n"})
    fake_api(monkeypatch, green(before))
    assert run_main(monkeypatch, tmp_path, repo, push_env(before, after, "main")) == FULL_RUN


# --- The workflow step ---------------------------------------------------------------------------

def steps(workflow):
    return WORKFLOWS[workflow]["jobs"]["changes"]["steps"]


def run_step(tmp_path, repo, env):
    """Run the real workflow script, as Actions would on its Linux runner."""
    if not sys.platform.startswith("linux"):
        # Windows may resolve bash to WSL and timeout to an unrelated timeout.exe.
        pytest.skip("the workflow step needs Linux bash, python3 and GNU timeout and cmp")
    output = tmp_path / "step-output"
    isolation = {name: value for name, value in os.environ.items() if name.startswith("GIT_")}
    subprocess.run(["bash", "-e", "-c", steps("test")[2]["run"]], cwd=repo, check=True, capture_output=True, env={
        **isolation, "PATH": os.environ["PATH"], "RUNNER_TEMP": str(tmp_path), "GITHUB_OUTPUT": str(output),
        "FILTER_OUTCOME": "success", "FILTER_FLAGS": "code=false,extraction=false,python=true", **env})
    assert not (repo / "proposed-code-ran").exists()
    return read_outputs(output)


def test_the_step_publishes_the_decision_of_the_base_scripts(tmp_path):
    repo, env = pull_request(tmp_path, {DOC: "edit\n"})
    assert run_step(tmp_path, repo, env) == REDUCED


@pytest.mark.parametrize("paths, flags", CONTRADICTIONS.values(), ids=CONTRADICTIONS)
def test_the_step_rejects_filter_results_that_contradict_the_tested_commit(tmp_path, paths, flags):
    repo, env = pull_request(tmp_path, {path: "edit\n" for path in paths})
    assert run_step(tmp_path, repo, {**env, "FILTER_FLAGS": flags}) == FULL_RUN


@pytest.mark.parametrize("paths, flags, expected", CONSISTENT.values(), ids=CONSISTENT)
def test_the_step_uses_filter_results_that_cover_the_tested_commit(tmp_path, paths, flags, expected):
    repo, env = pull_request(tmp_path, {path: "edit\n" for path in paths})
    assert run_step(tmp_path, repo, {**env, "FILTER_FLAGS": flags}) == expected


def test_the_step_never_runs_the_proposed_scripts(tmp_path):
    tripwire = "open('proposed-code-ran', 'w').close()\n"
    repo, env = pull_request(tmp_path, {GATE: tripwire, CLASSIFIER: tripwire, "json.py": tripwire})
    assert run_step(tmp_path, repo, env) == FULL_RUN


@pytest.mark.parametrize("base_files", [
    {}, {GATE: TRUSTED[GATE]}, {CLASSIFIER: TRUSTED[CLASSIFIER]},
    {**TRUSTED, GATE: "raise SystemExit(1)\n"}, {**TRUSTED, CLASSIFIER: "raise SystemExit(1)\n"},
], ids=["older-base", "no-classifier", "no-gate", "broken-gate", "broken-classifier"])
def test_a_base_without_working_scripts_is_full(tmp_path, base_files):
    repo, env = pull_request(tmp_path, {DOC: "edit\n"}, base_files)
    assert run_step(tmp_path, repo, env) == FULL_RUN


@pytest.mark.parametrize("change", [
    {"BASE_SHA": ""}, {"BASE_SHA": "0" * 40}, {"BASE_SHA": "$(touch proposed-code-ran)"},
    {"FILTER_OUTCOME": "failure"}, {"FILTER_OUTCOME": "cancelled"}, {"FILTER_OUTCOME": ""},
    {"FILTER_FLAGS": ""}, {"FILTER_FLAGS": "code=,extraction=false,python=true"},
    {"FILTER_FLAGS": "code=false,extraction=false,python=unknown"}, {"FILTER_FLAGS": "code=false,extension="},
])
def test_an_unusable_base_or_path_filter_is_full(tmp_path, change):
    repo, env = pull_request(tmp_path, {DOC: "edit\n"})
    assert run_step(tmp_path, repo, {**env, **change}) == FULL_RUN


VALID = "force_full=false\nskip_bulk=true\n"


@pytest.mark.parametrize("text, code", [
    ("", 0), ("skip_bulk=true\n", 0), ("force_full=false\n", 0), ("force_full=true\nskip_bulk=true\n", 0),
    (VALID.replace("true", "True"), 0), (VALID.replace("\n", "\r\n"), 0), (VALID.rstrip("\n"), 0),
    (VALID + "\n", 0), (VALID + "extra=1\n", 0), (VALID + VALID, 0), (VALID, 1),
])
def test_a_partial_or_malformed_result_is_full(tmp_path, text, code):
    stand_in = ("import os\nwith open(os.environ['GITHUB_OUTPUT'], 'a', newline='') as stream:\n"
                f"    stream.write({text!r})\nraise SystemExit({code})\n")
    repo, env = pull_request(tmp_path, {DOC: "edit\n"}, {**TRUSTED, GATE: stand_in})
    assert run_step(tmp_path, repo, env) == FULL_RUN


# --- Workflow wiring -----------------------------------------------------------------------------

FILTER_FLAGS = {"build": ("code", "extension"), "test": ("code", "extraction", "python")}


@pytest.mark.parametrize("workflow", ["build", "test"])
def test_the_changes_job_classifies_with_read_only_permissions(workflow):
    job = WORKFLOWS[workflow]["jobs"]["changes"]
    assert job["permissions"] == {"contents": "read", "pull-requests": "read", "actions": "read"}
    checkout, paths, impact = job["steps"]
    assert checkout["with"] == {"persist-credentials": False, "fetch-depth": 2}
    assert paths["id"] == "filter" and impact["id"] == "impact"
    # A failed filter must reach the classification step, which itself must not fail silently.
    assert paths["continue-on-error"] is True and "continue-on-error" not in impact
    assert impact["env"] == {
        "BASE_SHA": "${{ github.event.pull_request.base.sha || github.event.before }}",
        "PR_HEAD_SHA": "${{ github.event.pull_request.head.sha }}",
        "FILTER_OUTCOME": "${{ steps.filter.outcome }}",
        "FILTER_FLAGS": ",".join("%s=${{ steps.filter.outputs.%s }}" % (name, name) for name in FILTER_FLAGS[workflow]),
        "GH_TOKEN": "${{ github.event_name == 'push' && github.token || '' }}",
    }
    assert "${{" not in impact["run"]  # Event values reach the shell only as environment variables.
    assert impact["run"] == steps("test")[2]["run"]
    assert "vars." not in json.dumps(WORKFLOWS[workflow])  # No repository variable takes part in the selection.


def test_only_an_explicit_result_can_leave_work_out():
    forced = "steps.impact.outputs.force_full != 'false' && 'true' || "
    assert WORKFLOWS["build"]["jobs"]["changes"]["outputs"] == {
        name: "${{ " + forced + f"steps.filter.outputs.{name}" + " }}" for name in ("code", "extension")}
    manual = "github.event_name == 'workflow_dispatch' && "
    assert WORKFLOWS["test"]["jobs"]["changes"]["outputs"] == {
        "code": "${{ " + manual + "'false' || " + forced + "steps.filter.outputs.code }}",
        "extraction": "${{ " + manual + "'true' || " + forced + "steps.filter.outputs.extraction }}",
        "python": "true",  # Every run needs the Python suite; only its bulk tests can be left out.
        "skip_bulk": "${{ steps.impact.outputs.force_full == 'false' && steps.impact.outputs.skip_bulk == 'true' }}",
    }
    assert steps("test")[2]["if"] == steps("test")[1]["if"] == "github.event_name != 'workflow_dispatch'"
    assert "if" not in steps("build")[1] and "if" not in steps("build")[2]
    assert WORKFLOWS["test"]["jobs"]["python-tests"] == {
        "name": "Python tests", "needs": "changes", "if": "needs.changes.outputs.python == 'true'",
        "with": {"skip_bulk": "${{ needs.changes.outputs.skip_bulk == 'true' }}"},
        "uses": "./.github/workflows/workflow-tests.yml",
    }


def test_nothing_but_the_python_job_reads_the_bulk_selection():
    for workflow in WORKFLOWS.values():
        for name, job in workflow["jobs"].items():
            if name not in ("changes", "python-tests"):
                assert "skip_bulk" not in json.dumps(job)
