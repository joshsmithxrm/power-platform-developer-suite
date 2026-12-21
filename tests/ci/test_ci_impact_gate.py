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
FULL_RUN = {"force_full": "true", "skip_bulk": "false", "full_except_bulk": "false"}
FILTERED = {"force_full": "false", "skip_bulk": "false", "full_except_bulk": "false"}  # The bulk tests run.
REDUCED = {"force_full": "false", "skip_bulk": "true", "full_except_bulk": "false"}
EXCEPT_BULK = {"force_full": "true", "skip_bulk": "false", "full_except_bulk": "true"}  # Every suite but bulk.

DOC = "docs/guide.md"
AUTHORING = [
    "website/docs/guides/authentication.md",
    "website/docs/reference/libraries/Dataverse/Models/ListResult`1.md",
    "website/blog/2026-01-07-welcome.md",
    "skills/skills/ppds-query/SKILL.md",
    "skills/skills/ppds-query/references/sql-dialect.md",
]
SOURCE = "src/PPDS.Cli/Program.cs"
TRUSTED = {name: (ROOT / name).read_text(encoding="utf-8") for name in (GATE, CLASSIFIER)}


# --- Paths ---------------------------------------------------------------------------------------

@pytest.mark.parametrize("path", [
    "README.md", "CHANGELOG.md", "CONTRIBUTING.md",
    *AUTHORING,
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
    # Only plain website and skill text. Package inputs, tooling and lookalikes stay unknown.
    "website/package.json", "website/docs/_category_.json", "website/docs/queries.mdx", "website/blog/authors.yml",
    "website/docs/node_modules/a/README.md", "website/docs/../README.md", "website/Docs/guide.md",
    "skills/skills/ppds-core/references/candidate-provenance.json", "skills/skills/ppds-core/scripts/check.py",
    "skills/skills/ppds-core/references/../SKILL.md", "skills/skills/ppds-core/SKILL.md.py", "skills/README.md",
    # Unknown and odd names
    "LICENSE", "mystery.bin", "docs/image.png", "docs/guide.md.py", "docs/.hidden.md", "docs/../global.json",
    "docs//guide.md", "docs/a b.md", "docs/guide.md\n", "Docs/guide.md", "/docs/guide.md", "docs/caf\xe9.md",
])
def test_every_other_path_is_full(path):
    assert_full(path, "unrecognized_path")


NOT_BULK_INPUTS = ["tests/ci/test_merge_safeguards.py", "specs/test-gates.md", "src/PPDS.Extension/DEVELOPMENT.md",
                   "scripts/dev.ps1", "scripts/dev-profile.ps1", "scripts/devcontainer.ps1",
                   "src/PPDS.Dataverse/CHANGELOG.md", "src/PPDS.Extension/src/daemonProtocol.ts"]


def test_the_files_that_only_other_checks_read_are_exactly_these():
    assert gate.NOT_BULK_INPUTS == {path.encode() for path in NOT_BULK_INPUTS}


@pytest.mark.parametrize("path", NOT_BULK_INPUTS)
def test_a_file_that_no_bulk_test_reads_leaves_out_only_the_bulk_tests(path):
    for others in ([], [DOC], ["src/PPDS.Extension/src/extension.ts", "tests/PPDS.Cli.Tests/NewTests.cs"],
                   ["specs/test-gates.md", "scripts/dev.ps1"]):
        assert gate.leaves_only_bulk_out([name.encode() for name in (*others, path)])
    for other in (SOURCE, "mystery.bin", "AGENTS.md", "scripts/tool.py", "tests/ci/test_ci_shard.py"):
        assert not gate.leaves_only_bulk_out([path.encode(), other.encode()])


@pytest.mark.parametrize("path", [
    DOC, SOURCE, "specs/ci.md", "Specs/test-gates.md", "specs/test-gates.md\n", "specs/sub/test-gates.md",
    "scripts/Dev.ps1", "scripts/dev.py", "scripts/tool.ps1", "scripts/ppds-dev.ps1", "scripts/ci/dev.ps1",
    "src/PPDS.Extension/development.md", "src/PPDS.Cli/DEVELOPMENT.md", "tests/ci/test_recovery_delegation.py",
    "tests/ci/Test_Merge_Safeguards.py", "tests/test_merge_safeguards.py", "src/ppds.dataverse/changelog.md",
    "src/PPDS.Extension/src/DaemonProtocol.ts",
])
def test_every_other_path_keeps_its_previous_selection(path):
    assert not gate.leaves_only_bulk_out([path.encode()])


def case_variants(path):
    """Other spellings of this path that name the same file on Windows and macOS."""
    name = path.rfind("/") + 1
    return sorted({path.lower(), path.upper(), path.swapcase(), path[:name].upper() + path[name:],
                   path[:name] + path[name:].swapcase(), path[:name] + path[name].swapcase() + path[name + 1:]}
                  - {path})


@pytest.mark.parametrize("path", NOT_BULK_INPUTS)
def test_another_letter_case_of_such_a_file_leaves_nothing_out(path):
    """No variant is unrelated, so none can join an exact entry or unrelated paths and leave out the bulk tests."""
    assert not gate.is_unrelated(path.encode())
    for variant in case_variants(path):
        assert not gate.is_unrelated(variant.encode())
        for others in ([], [DOC], ["src/PPDS.Extension/src/extension.ts", "tests/PPDS.Cli.Tests/NewTests.cs"],
                       NOT_BULK_INPUTS):
            paths = [name.encode() for name in (*others, variant)]
            assert not gate.leaves_only_bulk_out(paths), variant
            with pytest.raises(gate.impact.ForceFull):
                gate.classify(paths)


def test_a_dotnet_test_input_in_another_letter_case_next_to_an_exact_entry_is_full():
    """The exact entry used to admit the variant, which the unrelated Extension pattern matched."""
    for variant in ("src/PPDS.Extension/src/DaemonProtocol.ts", "src/PPDS.Extension/src/daemonprotocol.ts",
                    "src/PPDS.Dataverse/Changelog.md"):
        for others in (["specs/test-gates.md"], ["specs/test-gates.md", DOC, "src/PPDS.Extension/src/extension.ts"],
                       ["scripts/dev.ps1", "src/PPDS.Extension/DEVELOPMENT.md"]):
            paths = [name.encode() for name in (*others, variant)]
            assert not gate.leaves_only_bulk_out(paths)
            with pytest.raises(gate.impact.ForceFull) as caught:
                gate.classify(paths)
            assert caught.value.reason == "dotnet_test_input_changed"


# --- The documentation test module ---------------------------------------------------------------

DOCS_TEST = "tests/ci/test_merge_safeguards.py"
DOCS_TEST_TEXT = (ROOT / DOCS_TEST).read_text(encoding="utf-8")
NEW_TEST = 'def test_new_rule():\n    assert "rule" in section(GATES, "Proof before merge")\n'


def test_the_real_documentation_test_module_is_plain():
    """Its changes leave out the bulk tests only while this holds; otherwise they run everything."""
    assert gate.plain_docs_test((ROOT / DOCS_TEST).read_bytes())


@pytest.mark.parametrize("text", [
    "", '"""Docstring."""\n', "from pathlib import Path\nROOT = Path(__file__).resolve().parents[2]\n",
    'NAME = "text"\nJOINED = ("a"\n          "b")\n', "X = (ROOT / 'docs/a-b/c_d.md').read_text(encoding='utf-8')\n",
    "def helper(document, heading):\n    import os\n    os.system('x')\n", NEW_TEST,
    "def test_body_is_not_run_on_import():\n    @decorator\n    def inner(value=call()):\n        pass\n",
])
def test_plain_forms(text):
    assert gate.plain_docs_test(text.encode())


@pytest.mark.parametrize("text", [
    # Imports and other statements that run code on import
    "import os\n", "import pytest\n", "from pathlib import PurePath\n", "from pathlib import Path as P\n",
    "from pathlib import *\n", "from os import system\n", "print('x')\n", "call()\n", "if True:\n    pass\n",
    "for x in []:\n    pass\n", "with open('x'):\n    pass\n", "try:\n    pass\nexcept Exception:\n    pass\n",
    "class TestThing:\n    pass\n", "del ROOT\n", "global X\n", "assert True\n", "X += 'a'\n",
    # Assignments other than constants, ROOT and Markdown reads
    "ROOT = Path('/')\n", "ROOT = Path(__file__).resolve().parents[3]\n", "ROOT = 'docs'\n",
    "X: str = 'a'\n", "X = Y = 'a'\n", "X, Y = 'a', 'b'\n", "X = b'a'\n", "X = 1\n", "X = f'{ROOT}'\n",
    "X = 'a' + 'b'\n", "X = ['a']\n", "X = call()\n", "X = lambda: 0\n", "X = ROOT\n",
    "pytestmark = 'a'\n", "pytest_plugins = 'a'\n", "collect_ignore = 'a'\n", "__getattr__ = 'a'\n", "lower = 'a'\n",
    "X = (ROOT / 'tests/ci/conftest.py').read_text(encoding='utf-8')\n",
    "X = (ROOT / '/etc/passwd.md').read_text(encoding='utf-8')\n",
    "X = (ROOT / '../outside.md').read_text(encoding='utf-8')\n",
    "X = (ROOT / 'docs/a.md').read_text(encoding='latin-1')\n", "X = (ROOT / 'docs/a.md').read_text()\n",
    "X = (ROOT / 'docs/a.md').read_bytes()\n", "X = (Path('/') / 'docs/a.md').read_text(encoding='utf-8')\n",
    "X = (ROOT / 'docs/a.md').read_text(encoding='utf-8').split()\n",
    "X = (ROOT / 'docs/a.md').read_text(encoding='utf-8', errors='x')\n",
    # Functions that run code on import, request a fixture or act as a pytest hook
    "@decorator\ndef helper():\n    pass\n", "@pytest.mark.parametrize('a', ['b'])\ndef test_a(a):\n    pass\n",
    "def test_a(tmp_path):\n    pass\n", "def test_a(args_report):\n    pass\n", "def test_a(request):\n    pass\n",
    "def helper(a=call()):\n    pass\n", "def helper(*, a):\n    pass\n", "def helper(*a):\n    pass\n",
    "def helper(**a):\n    pass\n", "def helper(a, /):\n    pass\n", "def helper(a: call()):\n    pass\n",
    "def helper() -> call():\n    pass\n", "async def test_a():\n    pass\n",
    "def pytest_generate_tests(metafunc):\n    pass\n", "def pytest_collection_modifyitems(items):\n    pass\n",
    "def setup_module():\n    pass\n", "def teardown_module():\n    pass\n", "def setup_function():\n    pass\n",
    "def __getattr__(name):\n    pass\n", "def _helper():\n    pass\n", "def Helper():\n    pass\n",
    "def testHelper(a):\n    pass\n",
    # What cannot be parsed
    "def (:\n", "X = 'a'\0\n",
])
def test_every_other_form_is_rejected(text):
    assert not gate.plain_docs_test(text.encode())
    assert not gate.plain_docs_test((DOCS_TEST_TEXT + "\n" + text).encode())


def test_undecodable_source_is_rejected():
    assert not gate.plain_docs_test(b'X = "\xff"\n')
    assert not gate.plain_docs_test(b'# -*- coding: unknown-codec -*-\nX = "a"\n')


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
    keys = [pair[0] for pair in pairs]
    assert keys in (list(FULL_RUN), [*FULL_RUN, "instructions_only"])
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
    ({"src/PPDS.Extension/src/daemonProtocol.ts": "//\n"}, EXCEPT_BULK),
    ({SOURCE: "edit\n", "src/PPDS.Dataverse/CHANGELOG.md": "notes\n"}, FULL_RUN),
    ({"specs/test-gates.md": "edit\n"}, EXCEPT_BULK),
    ({DOC: "edit\n", "scripts/dev.ps1": "#\n", "src/PPDS.Extension/DEVELOPMENT.md": "notes\n"}, EXCEPT_BULK),
    ({SOURCE: "edit\n", "specs/test-gates.md": "edit\n"}, FULL_RUN),
    ({"specs/test-gates.md": "edit\n", "mystery.bin": "x\n"}, FULL_RUN),
    ({"specs/test-gates.md": "edit\n", "tests/ci/test_new.py": "#\n"}, FULL_RUN),
    ({"specs/test-gates.md": "edit\n", "scripts/dev.py": "#\n"}, FULL_RUN),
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
        "daemon-protocol", "source-and-dataverse-changelog", "test-gates-spec", "docs-and-dev-files",
        "source-and-test-gates-spec", "spec-and-unknown", "spec-and-ci-test", "spec-and-python-script",
        "deletion", "deleted-source", "rename",
        "rename-across-boundaries", "ci-script", "ci-test", "workflow", "deleted-ci-script", "empty"])
def test_pull_request_to_develop(monkeypatch, tmp_path, changes, expected):
    repo, env = pull_request(tmp_path, changes)
    queried = fake_api(monkeypatch, {})
    assert run_main(monkeypatch, tmp_path, repo, env) == expected
    assert queried == []  # A pull request needs no token and no API call.


@pytest.mark.parametrize("changes, reason", [
    ({"specs/test-gates.md": "edit\n", "src/PPDS.Extension/src/DaemonProtocol.ts": "//\n"}, "dotnet_test_input_changed"),
    ({DOC: "edit\n", "scripts/dev.ps1": "#\n", "src/PPDS.Extension/src/daemonprotocol.ts": "//\n"},
     "dotnet_test_input_changed"),
    ({"src/PPDS.Extension/DEVELOPMENT.md": "notes\n", "src/PPDS.Dataverse/Changelog.md": "notes\n"},
     "dotnet_test_input_changed"),
    ({"specs/test-gates.md": "edit\n", "scripts/Dev.ps1": "#\n"}, "unrecognized_path"),
], ids=["spec-and-protocol", "docs-script-and-protocol", "guide-and-changelog", "spec-and-script"])
def test_another_letter_case_next_to_an_exact_entry_is_full(monkeypatch, tmp_path, capsys, changes, reason):
    repo, env = pull_request(tmp_path, changes)
    assert run_main(monkeypatch, tmp_path, repo, env) == FULL_RUN
    assert f"reason={reason}" in capsys.readouterr().out


def test_pull_request_to_main_is_always_full(monkeypatch, tmp_path):
    repo, env = pull_request(tmp_path, {DOC: "edit\n"}, target="main")
    assert run_main(monkeypatch, tmp_path, repo, env) == FULL_RUN
    (tmp_path / "spec").mkdir()
    repo, env = pull_request(tmp_path / "spec", {"specs/test-gates.md": "edit\n"}, target="main")
    assert run_main(monkeypatch, tmp_path, repo, env) == FULL_RUN


DOCS_BASE = {**TRUSTED, DOCS_TEST: DOCS_TEST_TEXT}
WITH_NEW_TEST = DOCS_TEST_TEXT + "\n\n" + NEW_TEST


@pytest.mark.parametrize("changes, expected", [
    ({DOCS_TEST: WITH_NEW_TEST}, EXCEPT_BULK),
    ({DOCS_TEST: DOCS_TEST_TEXT.replace("Mitigation alone", "Mitigation only")}, EXCEPT_BULK),
    ({DOCS_TEST: WITH_NEW_TEST, "specs/test-gates.md": "edit\n", DOC: "edit\n"}, EXCEPT_BULK),
    ({DOCS_TEST: DOCS_TEST_TEXT + "\nimport os\n"}, FULL_RUN),
    ({DOCS_TEST: DOCS_TEST_TEXT + "\nprint('x')\n"}, FULL_RUN),
    ({DOCS_TEST: DOCS_TEST_TEXT + "\n@decorator\ndef test_x():\n    pass\n"}, FULL_RUN),
    ({DOCS_TEST: DOCS_TEST_TEXT + "\ndef test_x(args_report):\n    pass\n"}, FULL_RUN),
    ({DOCS_TEST: WITH_NEW_TEST, SOURCE: "edit\n"}, FULL_RUN),
    ({DOCS_TEST: WITH_NEW_TEST, "tests/ci/test_other.py": "#\n"}, FULL_RUN),
    ({DOCS_TEST: WITH_NEW_TEST, "tests/ci/conftest.py": "#\n"}, FULL_RUN),
], ids=["new-test", "edited-test", "with-docs", "import", "module-call", "decorator", "bulk-fixture",
        "with-source", "with-other-ci-test", "with-ci-conftest"])
def test_a_change_to_the_documentation_test_module(monkeypatch, tmp_path, changes, expected):
    repo, env = pull_request(tmp_path, changes, DOCS_BASE)
    assert run_main(monkeypatch, tmp_path, repo, env) == expected


@pytest.mark.parametrize("base_files, reason", [
    (TRUSTED, "git_failed"), ({**DOCS_BASE, DOCS_TEST: DOCS_TEST_TEXT + "\nimport os\n"}, "docs_test_not_plain"),
], ids=["added", "base-not-plain"])
def test_the_documentation_test_module_needs_a_plain_base(monkeypatch, tmp_path, capsys, base_files, reason):
    repo, env = pull_request(tmp_path, {DOCS_TEST: WITH_NEW_TEST}, base_files)
    assert run_main(monkeypatch, tmp_path, repo, env) == FULL_RUN
    assert f"reason={reason}" in capsys.readouterr().out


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


@pytest.mark.parametrize("format_flag", ["--name-only", "--raw"])
def test_a_diff_missing_a_whole_record_is_full(monkeypatch, tmp_path, capsys, format_flag):
    repo, env = pull_request(tmp_path, {DOC: "edit\n", SOURCE: "edit\n"})
    real = gate.impact.git

    def truncated(*arguments):
        output = real(*arguments)
        if format_flag in arguments:
            fields = 1 if format_flag == "--name-only" else 2
            return b"\0".join(output.split(b"\0")[:fields]) + b"\0"
        return output

    monkeypatch.setattr(gate.impact, "git", truncated)
    assert run_main(monkeypatch, tmp_path, repo, env) == FULL_RUN
    assert "reason=inconsistent_diff" in capsys.readouterr().out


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


def test_large_pull_request_requires_the_suite_for_the_last_file(monkeypatch, tmp_path, capsys):
    # Git lists all the skill references before src/. A partial file list can miss the CLI edit.
    references = {f"skills/skills/ppds-query/references/page-{i}.md": "text\n" for i in range(1000)}
    repo, env = pull_request(tmp_path, {**references, SOURCE: "edit\n"})
    assert run_main(monkeypatch, tmp_path, repo, {**env, "FILTER_FLAGS": for_test(True, True)}) == FILTERED
    assert run_main(monkeypatch, tmp_path, repo, {**env, "FILTER_FLAGS": for_test(False, False)}) == FULL_RUN
    assert "reason=filter_flags_contradict_diff" in capsys.readouterr().out


# Well-formed results that leave out a suite which the tested files need.
CONTRADICTIONS = {
    "authoring-with-missed-source": ([*AUTHORING, SOURCE], for_test(False, False, False)),
    "authoring-with-missed-extension": ([*AUTHORING, EXTENSION], for_build(False, False)),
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
    # Files that leave out only the bulk tests (NOT_BULK_INPUTS)
    "dev-script-without-python": (["scripts/dev.ps1"], for_test(False, False, False)),
    "dev-profile-without-python": (["scripts/dev-profile.ps1"], for_test(True, True, False)),
    "devcontainer-and-docs-without-python": ([DOC, "scripts/devcontainer.ps1"], for_test(False, False, False)),
    "test-gates-spec-without-python": (["specs/test-gates.md"], for_test(False, False, False)),
    "extension-guide-in-build": (["src/PPDS.Extension/DEVELOPMENT.md"], for_build(False, False)),
    "daemon-protocol-without-extraction": (["src/PPDS.Extension/src/daemonProtocol.ts"], for_test(False, False)),
    "dataverse-changelog-without-extraction": (["src/PPDS.Dataverse/CHANGELOG.md"], for_test(False, False)),
}
# Results that cover the tested files, some with more than they need.
CONSISTENT = {
    "authoring": (AUTHORING, for_test(False, False, False), REDUCED),
    "authoring-in-build": (AUTHORING, for_build(False, False), REDUCED),
    "authoring-and-source": ([*AUTHORING, SOURCE], for_test(True, True), FILTERED),
    "authoring-and-extension": ([*AUTHORING, EXTENSION], for_build(False, True), REDUCED),
    "authoring-and-dotnet-input": ([*AUTHORING, "src/PPDS.Dataverse/CHANGELOG.md"], for_test(False, True), EXCEPT_BULK),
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
    "dev-script": (["scripts/dev.ps1"], for_test(False, False), EXCEPT_BULK),
    "dev-script-in-build": (["scripts/dev.ps1"], for_build(False, False), EXCEPT_BULK),
    "daemon-protocol-in-build": (["src/PPDS.Extension/src/daemonProtocol.ts"], for_build(False, True), EXCEPT_BULK),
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
                 "src/PPDS.Extension/tools/bundle-cli.mjs", "tests/PPDS.LiveTests/Infrastructure/Cleanup.cs",
                 *AUTHORING, *NOT_BULK_INPUTS):
        # Every probe is a path that the adapter accepts.
        assert gate.leaves_only_bulk_out([path.encode()]) or gate.classify([path.encode()])
        for name, patterns in filters.items():
            selected = any(fnmatchcase(path, pattern) for pattern in patterns)
            assert (gate.SELECTED_BY[name].fullmatch(path.encode()) is not None) == selected, (name, path)


# --- Pushes --------------------------------------------------------------------------------------

@pytest.mark.parametrize("change, expected", [
    (DOC, REDUCED), (SOURCE, FILTERED), (GATE, FULL_RUN), ("specs/test-gates.md", EXCEPT_BULK),
    ("scripts/devcontainer.ps1", EXCEPT_BULK),
])
def test_a_push_after_a_green_push_is_classified(monkeypatch, tmp_path, change, expected):
    repo, before = make_repo(tmp_path)
    after = commit(repo, {change: "edit\n"})
    queried = fake_api(monkeypatch, green(before))
    assert run_main(monkeypatch, tmp_path, repo, push_env(before, after)) == expected
    assert queried == ["build.yml", "test.yml"]


@pytest.mark.parametrize("text, expected", [(WITH_NEW_TEST, EXCEPT_BULK), (DOCS_TEST_TEXT + "\nimport os\n", FULL_RUN)])
def test_a_push_of_the_documentation_test_module(monkeypatch, tmp_path, text, expected):
    repo, before = make_repo(tmp_path, DOCS_BASE)
    after = commit(repo, {DOCS_TEST: text})
    fake_api(monkeypatch, green(before))
    assert run_main(monkeypatch, tmp_path, repo, push_env(before, after)) == expected


@pytest.mark.parametrize("change", ["specs/test-gates.md", DOCS_TEST])
def test_a_push_after_an_unverified_push_never_leaves_out_the_bulk_tests(monkeypatch, tmp_path, change):
    repo, before = make_repo(tmp_path, DOCS_BASE)
    after = commit(repo, {change: WITH_NEW_TEST})
    fake_api(monkeypatch, {**green(before), "test.yml": [push_run("test.yml", before, conclusion="cancelled")]})
    assert run_main(monkeypatch, tmp_path, repo, push_env(before, after)) == FULL_RUN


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


# The original #2257 diff edited the guide and added the Claude import.
@pytest.mark.parametrize("changes, pilot", [
    ({"AGENTS.md": "updated", "CLAUDE.md": "@AGENTS.md"}, True),
    ({"AGENTS.md": "updated"}, True),
    ({"CLAUDE.md": "@AGENTS.md"}, True),
    ({"AGENTS.md": "updated", SOURCE: "edit"}, False),
    ({"CLAUDE.md": "@AGENTS.md", "src/PPDS.Extension/src/new.ts": "edit"}, False),
    ({"AGENTS.md": "updated", GATE: "pass"}, False),
    ({"AGENTS.md": None, "CLAUDE.md": "moved"}, False),
    ({"AGENTS.md": "updated", "unknown.file": "new"}, False),
])
def test_root_instruction_pilot(monkeypatch, tmp_path, changes, pilot):
    repo, env = pull_request(tmp_path, changes, {**TRUSTED, "AGENTS.md": "base"})
    result = run_main(monkeypatch, tmp_path, repo, env)
    assert result == ({**FILTERED, "instructions_only": "true"} if pilot else FULL_RUN)
    cli = subprocess.run([sys.executable, "-I", str(ROOT / GATE), "--instruction-pr"],
                         cwd=repo, env={**os.environ, **env}, check=True, capture_output=True, text=True)
    assert cli.stdout.strip() == ("instructions_only=true" if pilot else "")
    if pilot:
        before = env["BASE_SHA"]
        git(repo, "reset", "-q", "--soft", before)
        git(repo, "commit", "-qm", "squash")
        fake_api(monkeypatch, green(before))
        assert run_main(monkeypatch, tmp_path, repo, push_env(before, git(repo, "rev-parse", "HEAD"))) == FULL_RUN


# --- The workflow step ---------------------------------------------------------------------------

def steps(workflow):
    return WORKFLOWS[workflow]["jobs"]["changes"]["steps"]


def run_step(tmp_path, repo, env, raw=False):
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
    return output.read_text(encoding="utf-8") if raw else read_outputs(output)


@pytest.mark.parametrize("changes, expected", [
    ({"AGENTS.md": "rules", "CLAUDE.md": "@AGENTS.md"}, True),
    ({"AGENTS.md": "rules", SOURCE: "code"}, False),
    ({"AGENTS.md": "rules", CLASSIFIER: "bad source"}, False),
])
def test_codeql_workflow_step_uses_the_base_proof(tmp_path, changes, expected):
    if not sys.platform.startswith("linux"):
        pytest.skip("hosted CodeQL classifier uses Linux bash and GNU timeout")
    repo, env = pull_request(tmp_path, changes)
    workflow = yaml.safe_load((ROOT / ".github/workflows/codeql.yml").read_text(encoding="utf-8"))
    step = workflow["jobs"]["instruction-pr"]["steps"][-1]
    output = tmp_path / "codeql-output"
    output.touch()
    subprocess.run(["bash", "-e", "-c", step["run"]], cwd=repo, check=True,
                   env={**os.environ, **env, "GITHUB_OUTPUT": str(output)})
    assert output.read_text() == ("instructions_only=true\n" if expected else "")


def test_the_step_publishes_the_decision_of_the_base_scripts(tmp_path):
    repo, env = pull_request(tmp_path, {DOC: "edit\n"})
    assert run_step(tmp_path, repo, env) == REDUCED


@pytest.mark.parametrize("changes, base_files, expected", [
    ({"specs/test-gates.md": "edit\n"}, None, EXCEPT_BULK),
    ({DOCS_TEST: WITH_NEW_TEST}, DOCS_BASE, EXCEPT_BULK),
    ({DOCS_TEST: DOCS_TEST_TEXT + "\nimport os\n"}, DOCS_BASE, FULL_RUN),
    ({"specs/test-gates.md": "edit\n", SOURCE: "edit\n"}, None, FULL_RUN),
    ({"specs/test-gates.md": "edit\n", "src/PPDS.Extension/src/DaemonProtocol.ts": "//\n"}, None, FULL_RUN),
])
def test_the_step_publishes_full_except_bulk_only_when_proven(tmp_path, changes, base_files, expected):
    repo, env = pull_request(tmp_path, changes, base_files)
    assert run_step(tmp_path, repo, env) == expected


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


VALID = "force_full=false\nskip_bulk=true\nfull_except_bulk=false\n"
EXCEPT = "force_full=true\nskip_bulk=false\nfull_except_bulk=true\n"
# Each exact result that the step publishes. Every result has all three lines.
ACCEPTED = {
    "full": "force_full=true\nskip_bulk=false\nfull_except_bulk=false\n",
    "filtered": "force_full=false\nskip_bulk=false\nfull_except_bulk=false\n",
    "reduced": VALID, "except-bulk": EXCEPT,
    "instruction-only": "force_full=false\nskip_bulk=false\nfull_except_bulk=false\ninstructions_only=true\n",
}
# A base from before full_except_bulk writes only the first two lines, so its first run is full.
LEGACY = {
    "legacy-full": "force_full=true\nskip_bulk=false\n", "legacy-filtered": "force_full=false\nskip_bulk=false\n",
    "legacy-reduced": "force_full=false\nskip_bulk=true\n",
}


def stand_in_gate(text, code):
    return ("import os\nwith open(os.environ['GITHUB_OUTPUT'], 'a', newline='') as stream:\n"
            f"    stream.write({text!r})\nraise SystemExit({code})\n")


@pytest.mark.parametrize("text", ACCEPTED.values(), ids=ACCEPTED)
def test_the_step_publishes_each_exact_result(tmp_path, text):
    repo, env = pull_request(tmp_path, {DOC: "edit\n"}, {**TRUSTED, GATE: stand_in_gate(text, 0)})
    assert run_step(tmp_path, repo, env, raw=True) == text


@pytest.mark.parametrize("text, code", [
    ("", 0), ("skip_bulk=true\n", 0), ("force_full=false\n", 0), ("force_full=true\nskip_bulk=true\n", 0),
    (VALID.replace("true", "True"), 0), (VALID.replace("\n", "\r\n"), 0), (VALID.rstrip("\n"), 0),
    (VALID + "instructions_only=true\n", 0),
    (VALID + "\n", 0), (VALID + "extra=1\n", 0), (VALID + VALID, 0), (VALID, 1),
    # full_except_bulk=true only with force_full=true and skip_bulk=false, in this order, once
    ("force_full=true\nskip_bulk=true\nfull_except_bulk=true\n", 0),
    ("force_full=false\nskip_bulk=false\nfull_except_bulk=true\n", 0),
    ("force_full=false\nskip_bulk=true\nfull_except_bulk=true\n", 0),
    ("force_full=true\nskip_bulk=true\nfull_except_bulk=false\n", 0),
    ("force_full=true\nfull_except_bulk=true\n", 0), ("full_except_bulk=true\n", 0),
    ("force_full=true\nfull_except_bulk=true\nskip_bulk=false\n", 0),
    ("full_except_bulk=true\nforce_full=true\nskip_bulk=false\n", 0),
    (EXCEPT.replace("bulk=true", "bulk=True"), 0), (EXCEPT.replace("=true\n", "=1\n"), 0),
    ("force_full=true\nskip_bulk=false\nfull_except_bulk=\n", 0),
    (VALID + "full_except_bulk=false\n", 0), (ACCEPTED["reduced"] + "full_except_bulk=true\n", 0),
    (LEGACY["legacy-reduced"] + "full_except_bulk=true\n", 0),
    (EXCEPT.replace("\n", "\r\n"), 0), (EXCEPT.rstrip("\n"), 0), (EXCEPT + "\n", 0), (EXCEPT + "extra=1\n", 0),
    (EXCEPT + EXCEPT, 0), (EXCEPT, 1),
])
def test_a_partial_or_malformed_result_is_full(tmp_path, text, code):
    repo, env = pull_request(tmp_path, {DOC: "edit\n"}, {**TRUSTED, GATE: stand_in_gate(text, code)})
    assert run_step(tmp_path, repo, env) == FULL_RUN


@pytest.mark.parametrize("text", LEGACY.values(), ids=LEGACY)
def test_a_legacy_two_line_result_is_full(tmp_path, text):
    repo, env = pull_request(tmp_path, {DOC: "edit\n"}, {**TRUSTED, GATE: stand_in_gate(text, 0)})
    assert run_step(tmp_path, repo, env, raw=True) == ACCEPTED["full"]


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
        **{name: "${{ " + forced + f"steps.filter.outputs.{name}" + " }}" for name in ("code", "extension")},
        "instructions_only": "${{ steps.impact.outputs.instructions_only == 'true' }}",
    }
    manual = "github.event_name == 'workflow_dispatch' && "
    assert WORKFLOWS["test"]["jobs"]["changes"]["outputs"] == {
        "code": "${{ " + manual + "'false' || " + forced + "steps.filter.outputs.code }}",
        "extraction": "${{ " + manual + "'true' || " + forced + "steps.filter.outputs.extraction }}",
        "python": "${{ steps.impact.outputs.instructions_only != 'true' }}",
        "instructions_only": "${{ steps.impact.outputs.instructions_only == 'true' }}",
        # full_except_bulk=true comes only with force_full=true, which selects every other suite.
        "skip_bulk": "${{ steps.impact.outputs.force_full == 'false' && steps.impact.outputs.skip_bulk == 'true'"
                     " || steps.impact.outputs.force_full == 'true' && steps.impact.outputs.full_except_bulk == 'true' }}",
        "full_except_bulk":
            "${{ steps.impact.outputs.force_full == 'true' && steps.impact.outputs.full_except_bulk == 'true' }}",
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
            if name != "changes":
                assert "full_except_bulk" not in json.dumps(job)  # test-status reads it only through needs.
    assert "full_except_bulk" not in json.dumps(WORKFLOWS["build"]["jobs"]["changes"]["outputs"])
