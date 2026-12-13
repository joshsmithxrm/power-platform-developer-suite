"""Contracts for change-impact classification in Build and Test."""
from fnmatch import fnmatchcase
import importlib.util
import json
import os
import re
import subprocess
import sys
from pathlib import Path
from types import SimpleNamespace

import pytest
import yaml

ROOT = Path(__file__).resolve().parents[2]
GATE = "scripts/ci/ci_impact_gate.py"
CLASSIFIER = "scripts/ci/ci_impact.py"
spec = importlib.util.spec_from_file_location("ci_impact_gate", ROOT / GATE)
gate = importlib.util.module_from_spec(spec)
spec.loader.exec_module(gate)

WORKFLOWS = {name: yaml.safe_load((ROOT / f".github/workflows/{name}.yml").read_text(encoding="utf-8"))
             for name in ("build", "test", "workflow-tests")}
FULL_RUN = {"force_full": "true", "skip_differential": "false", "skip_native": "false"}
NO_REDUCTION = {**FULL_RUN, "force_full": "false"}
FILTER_FLAGS = {"build": ("code", "extension"), "test": ("code", "extraction", "python")}


def report(force, differential, native):
    return f"FORCE_FULL={force}\nDIFFERENTIAL={differential}\nNATIVE_REQUIRED={native}\nREASON=stub"


UNKNOWN = report("true", "true", "true")
CSHARP = report("false", "true", "true")
UNRELATED = report("false", "false", "false")


# --- Helpers -------------------------------------------------------------------------------------

def classifier(text):
    """A stand-in classifier that also rejects leaked credentials and a wrong --verified-parent."""
    return f"""import os, sys
assert not {{"GH_TOKEN", "GITHUB_OUTPUT"}} & set(os.environ)
assert ("--verified-parent" in sys.argv) == ("push" in sys.argv)
print({text!r})
"""


def git(repo, *arguments):
    identity = ["-c", "user.name=test", "-c", "user.email=test@example.invalid", "-c", "commit.gpgsign=false"]
    return subprocess.run(["git", *identity, *arguments], cwd=repo, check=True,
                          capture_output=True, text=True).stdout.strip()


def commit(repo, files):
    for name, text in files.items():
        (repo / name).parent.mkdir(parents=True, exist_ok=True)
        (repo / name).write_text(text, encoding="utf-8")
    git(repo, "add", "-A")
    git(repo, "commit", "-q", "-m", "change")
    return git(repo, "rev-parse", "HEAD")


def merged_repo(tmp_path, base_files, proposed=None):
    """Check out a merge whose proposed side, by default, replaces both CI scripts with a tripwire."""
    repo = tmp_path / "repo"
    repo.mkdir()
    git(repo, "init", "-q", "-b", "develop")
    base = commit(repo, {"README.md": "base", **base_files})
    git(repo, "checkout", "-q", "-b", "feature")
    tripwire = "open('proposed-code-ran', 'w').close()\n"
    head = commit(repo, proposed or {GATE: tripwire, CLASSIFIER: tripwire})
    git(repo, "checkout", "-q", "develop")
    git(repo, "merge", "-q", "--no-ff", "-m", "merge", "feature")
    return repo, base, head, git(repo, "rev-parse", "HEAD")


def trusted(text):
    return {GATE: (ROOT / GATE).read_text(encoding="utf-8"), CLASSIFIER: classifier(text)}


def event_env(event, base, head, merge, target="develop"):
    pull_request = event == "pull_request"
    return {
        "GITHUB_EVENT_NAME": event, "GITHUB_SHA": merge, "GITHUB_REPOSITORY": "owner/repo",
        "GITHUB_REF": "refs/pull/1/merge" if pull_request else f"refs/heads/{target}",
        "GITHUB_BASE_REF": target if pull_request else "",
        "BASE_SHA": base, "PR_HEAD_SHA": head if pull_request else "",
        "GH_TOKEN": "token", "PPDS_FAST_DIFFERENTIAL": "", "PPDS_SPLIT_NATIVE": "",
        "FILTER_OUTCOME": "success", "FILTER_FLAGS": "code=false,extraction=false,python=false",
    }


def read_outputs(path):
    pairs = [line.split("=", 1) for line in path.read_text(encoding="utf-8").splitlines()]
    assert [pair[0] for pair in pairs] == list(FULL_RUN)  # Each output is published exactly once.
    return dict(pairs)


def run_step(tmp_path, repo, env):
    """Run the real workflow script, as Actions would on its Linux runner."""
    if not sys.platform.startswith("linux"):
        # Windows may resolve bash to WSL and timeout to an unrelated timeout.exe.
        pytest.skip("the workflow shell step needs Linux bash, python3 and GNU timeout and cmp")
    output = tmp_path / "output"
    subprocess.run(["bash", "-e", "-c", steps("test")[2]["run"]], cwd=repo, check=True, capture_output=True, env={
        "PATH": os.environ["PATH"], "RUNNER_TEMP": str(tmp_path), "GITHUB_OUTPUT": str(output), **env})
    assert not (repo / "proposed-code-ran").exists()
    return read_outputs(output)


def run_main(monkeypatch, tmp_path, repo, env):
    output = tmp_path / "output"
    for name, value in {**env, "RUNNER_TEMP": str(tmp_path), "GITHUB_OUTPUT": str(output)}.items():
        monkeypatch.setenv(name, value)
    monkeypatch.chdir(repo)
    assert gate.main() == 0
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


def steps(workflow):
    return WORKFLOWS[workflow]["jobs"]["changes"]["steps"]


# A string literal without escapes, a dotted context name, or an operator. Nothing else is supported.
TOKEN = re.compile(r"\s*('[^']*'|[a-z_]+(?:\.[a-z_]+)+|==|!=|&&|\|\|)")
STEP_OUTPUT = re.compile(r"steps\.(?:filter|impact)\.outputs\.[a-z_]+")


def tokenize(expression):
    expression = expression.strip()
    tokens, position = [], 0
    while position < len(expression):
        match = TOKEN.match(expression, position)
        if not match:
            raise ValueError(f"unsupported expression syntax: {expression[position:]!r}")
        tokens.append(match[1])
        position = match.end()
    return tokens


def evaluate(expression, context):
    """Interpret one expression; every operand is checked, even where Actions would short-circuit."""
    tokens = tokenize(expression)

    def accept(*operators):
        return tokens.pop(0) if tokens and tokens[0] in operators else None

    def operand():
        token = tokens.pop(0) if tokens else ""
        if token.startswith("'"):
            return token[1:-1]
        if token in context:
            return context[token]
        if STEP_OUTPUT.fullmatch(token):
            return ""  # Actions renders the output of a skipped step as an empty string.
        raise ValueError(f"expected a string or known context name, got {token!r} in {expression!r}")

    def comparison():
        left = operand()
        operator = accept("==", "!=")
        if not operator:
            return left
        right = operand()
        if not (isinstance(left, str) and isinstance(right, str)):
            raise ValueError(f"only strings can be compared: {expression!r}")
        equal = left.lower() == right.lower()  # Actions ignores case when comparing strings.
        return equal if operator == "==" else not equal

    # As in Actions, && and || return an operand, and only '' and false are falsy here.
    def conjunction():
        value = comparison()
        while accept("&&"):
            right = comparison()
            value = value and right
        return value

    def disjunction():
        value = conjunction()
        while accept("||"):
            right = conjunction()
            value = value or right
        return value

    result = disjunction()
    if tokens:
        raise ValueError(f"unexpected token {tokens[0]!r} in {expression!r}")
    return result


def render(template, context):
    """Render the small subset of Actions expressions these workflows use, rejecting all others."""
    parts = re.split(r"\$\{\{(.*?)\}\}", template)
    if any("${{" in literal for literal in parts[::2]):
        raise ValueError(f"unterminated expression: {template!r}")
    values = [evaluate(expression, context) for expression in parts[1::2]]
    parts[1::2] = [str(value).lower() if isinstance(value, bool) else value for value in values]
    return "".join(parts)


def job_outputs(workflow, event, impact=None, filters=None):
    context = {"github.event_name": event}
    context.update({f"steps.impact.outputs.{name}": value for name, value in (impact or {}).items()})
    context.update({f"steps.filter.outputs.{name}": value for name, value in (filters or {}).items()})
    outputs = WORKFLOWS[workflow]["jobs"]["changes"]["outputs"]
    return {name: render(template, context) for name, template in outputs.items()}


# --- Adapter -------------------------------------------------------------------------------------

@pytest.mark.parametrize("text", [UNKNOWN, CSHARP, UNRELATED])
def test_parser_accepts_only_the_known_decisions(text):
    assert gate.parse(text + "\n")[3] == "stub"


@pytest.mark.parametrize("text", [
    "", "FORCE_FULL=false", UNRELATED + "\nEXTRA=1", UNRELATED + "\n\n", "note\n" + UNRELATED,
    UNRELATED.replace("stub", "Not Snake"), UNRELATED.replace("false", "False"),
    report("false", "false", "true"), report("false", "true", "false"), report("true", "false", "false"),
])
def test_parser_rejects_everything_else(text):
    with pytest.raises(gate.Unproven):
        gate.parse(text)


@pytest.mark.parametrize("target,text,fast,split,expected", [
    ("develop", UNRELATED, "", "", NO_REDUCTION),  # Shadow mode is the default.
    ("develop", UNRELATED, "TRUE", "1", NO_REDUCTION),
    ("develop", UNRELATED, "true", "", {**NO_REDUCTION, "skip_differential": "true"}),
    ("develop", UNRELATED, "", "true", {**NO_REDUCTION, "skip_native": "true"}),
    ("main", UNRELATED, "true", "true", NO_REDUCTION),
    ("develop", CSHARP, "true", "true", NO_REDUCTION),
    ("develop", UNKNOWN, "true", "true", FULL_RUN),
    ("develop", "garbage", "true", "true", FULL_RUN),
])
def test_pull_request_uses_base_code_and_explicit_switches(tmp_path, target, text, fast, split, expected):
    repo, *shas = merged_repo(tmp_path, trusted(text))
    env = event_env("pull_request", *shas, target=target)
    assert run_step(tmp_path, repo, {**env, "PPDS_FAST_DIFFERENTIAL": fast, "PPDS_SPLIT_NATIVE": split}) == expected


@pytest.mark.parametrize("change", [
    {GATE: None}, {CLASSIFIER: None}, {GATE: "raise SystemExit(1)\n"}, {CLASSIFIER: "raise SystemExit(1)\n"},
])
def test_missing_or_broken_base_script_forces_full_run(tmp_path, change):
    files = {name: text for name, text in {**trusted(UNRELATED), **change}.items() if text is not None}
    repo, *shas = merged_repo(tmp_path, files)
    assert run_step(tmp_path, repo, event_env("pull_request", *shas)) == FULL_RUN


@pytest.mark.parametrize("change", [
    {"BASE_SHA": ""}, {"BASE_SHA": "0" * 40}, {"BASE_SHA": "$(touch proposed-code-ran)"},
    {"PR_HEAD_SHA": "1" * 40}, {"GITHUB_SHA": "1" * 40}, {"GITHUB_EVENT_NAME": "schedule"},
])
def test_unproven_event_forces_full_run(tmp_path, change):
    repo, *shas = merged_repo(tmp_path, trusted(UNRELATED))
    assert run_step(tmp_path, repo, {**event_env("pull_request", *shas), **change}) == FULL_RUN


def filter_env(workflow, outcome, flags):
    """Render the path-filter result exactly as the workflow passes it to the classification step."""
    context = {"steps.filter.outcome": outcome}
    context.update({f"steps.filter.outputs.{name}": value for name, value in flags.items()})
    return {name: render(steps(workflow)[2]["env"][name], context) for name in ("FILTER_OUTCOME", "FILTER_FLAGS")}


@pytest.mark.parametrize("workflow,flag", [(name, flag) for name, flags in FILTER_FLAGS.items() for flag in flags])
@pytest.mark.parametrize("outcome,value", [
    ("failure", "false"), ("failure", None), ("cancelled", "false"), ("success", None), ("success", "unknown"),
])
def test_unusable_path_filter_selects_every_suite(tmp_path, workflow, flag, outcome, value):
    flags = {**dict.fromkeys(FILTER_FLAGS[workflow], "false"), flag: value}
    flags = {name: text for name, text in flags.items() if text is not None}
    # Everything else is eligible for both reductions, so only the filter can force the full run.
    repo, *shas = merged_repo(tmp_path, trusted(UNRELATED))
    env = {**event_env("pull_request", *shas), **SWITCHES_ON, **filter_env(workflow, outcome, flags)}
    outputs = run_step(tmp_path, repo, env)
    assert outputs == FULL_RUN
    selected = job_outputs(workflow, "pull_request", outputs, flags)
    assert selected.pop("skip_differential", "false") == "false"
    assert set(selected.values()) == {"true"}


@pytest.mark.parametrize("workflow,values", [
    ("build", ("false", "true")), ("build", ("true", "false")),
    ("test", ("false", "true", "true")), ("test", ("true", "false", "false")),
])
def test_valid_path_filter_keeps_the_proven_decision(tmp_path, workflow, values):
    flags = dict(zip(FILTER_FLAGS[workflow], values))
    repo, *shas = merged_repo(tmp_path, trusted(UNRELATED))
    env = {**event_env("pull_request", *shas), **SWITCHES_ON, **filter_env(workflow, "success", flags)}
    outputs = run_step(tmp_path, repo, env)
    assert outputs == {"force_full": "false", "skip_differential": "true", "skip_native": "true"}
    selected = job_outputs(workflow, "pull_request", outputs, flags)
    assert {name: selected[name] for name in flags} == flags


def adapter(text, code=0):
    """A stand-in trusted adapter that writes this text as its step outputs, then exits."""
    return f"""import os
with open(os.environ["GITHUB_OUTPUT"], "a", encoding="utf-8", newline="") as stream:
    stream.write({text!r})
raise SystemExit({code})
"""


REDUCED = "force_full=false\nskip_differential=true\nskip_native=true\n"


@pytest.mark.parametrize("text,code", [
    ("", 0), ("skip_differential=true\n", 0), ("force_full=false\n", 0),
    ("force_full=false\nskip_differential=true\n", 0),
    (REDUCED.replace("force_full=false", "force_full=true"), 0),
    ("force_full=true\nskip_differential=false\nskip_native=true\n", 0),
    (REDUCED.replace("false", "False"), 0), (REDUCED.replace("\n", "\r\n"), 0),
    (REDUCED.rstrip("\n"), 0), (REDUCED + "\n", 0), (REDUCED + "\0", 0),
    (REDUCED + "extra=1\n", 0), (REDUCED + REDUCED, 0),
    (REDUCED, 1), ("skip_differential=true\n", 1),
])
def test_partial_or_malformed_adapter_outputs_force_full_run(tmp_path, text, code):
    repo, *shas = merged_repo(tmp_path, {GATE: adapter(text, code)})
    assert run_step(tmp_path, repo, event_env("pull_request", *shas)) == FULL_RUN


@pytest.mark.parametrize("outputs", [
    FULL_RUN, NO_REDUCTION, {**NO_REDUCTION, "skip_differential": "true"},
    {**NO_REDUCTION, "skip_native": "true"},
    {**NO_REDUCTION, "skip_differential": "true", "skip_native": "true"},
])
def test_complete_adapter_outputs_are_published_unchanged(tmp_path, outputs):
    text = "".join(f"{name}={value}\n" for name, value in outputs.items())
    repo, *shas = merged_repo(tmp_path, {GATE: adapter(text)})
    assert run_step(tmp_path, repo, event_env("pull_request", *shas)) == outputs


def test_adapter_writes_exact_lf_bytes_on_every_platform(monkeypatch, tmp_path):
    def windows_open(*arguments, newline=None, **options):
        """Apply the Windows default newline translation, so Linux also catches a regression."""
        return open(*arguments, newline="\r\n" if newline is None else newline, **options)

    monkeypatch.setattr(gate, "open", windows_open, raising=False)
    repo, *shas = merged_repo(tmp_path, trusted(UNRELATED))
    run_main(monkeypatch, tmp_path, repo, {**event_env("pull_request", *shas), **SWITCHES_ON})
    written = (tmp_path / "output").read_bytes()
    assert b"\r" not in written and written.endswith(b"\n")
    assert written == b"force_full=false\nskip_differential=true\nskip_native=true\n"


def test_timeout_forces_full_run(monkeypatch, tmp_path):
    repo, *shas = merged_repo(tmp_path, trusted(UNRELATED))

    def expire(command, **_):
        raise subprocess.TimeoutExpired(command, 1)

    monkeypatch.setattr(gate.subprocess, "run", expire)
    assert run_main(monkeypatch, tmp_path, repo, event_env("pull_request", *shas)) == FULL_RUN


def test_pull_request_never_queries_the_api(monkeypatch, tmp_path):
    repo, *shas = merged_repo(tmp_path, trusted(UNRELATED))
    queried = fake_api(monkeypatch, {})
    assert run_main(monkeypatch, tmp_path, repo, event_env("pull_request", *shas)) == NO_REDUCTION
    assert queried == []


def test_push_is_classified_when_previous_push_passed_both_workflows(monkeypatch, tmp_path):
    repo, base, head, merge = merged_repo(tmp_path, trusted(UNRELATED))
    queried = fake_api(monkeypatch, {name: [push_run(name, base)] for name in gate.WORKFLOWS})
    assert run_main(monkeypatch, tmp_path, repo, event_env("push", base, head, merge)) == NO_REDUCTION
    assert queried == ["build.yml", "test.yml"]


@pytest.mark.parametrize("workflow", ["build.yml", "test.yml"])
@pytest.mark.parametrize("found", [
    [], [{}, {}], [{"conclusion": "cancelled"}], [{"conclusion": "failure"}],
    [{"status": "in_progress", "conclusion": None}], [{"head_branch": "main"}],
    [{"event": "workflow_dispatch"}], [{"head_sha": "0" * 40}], [{"path": ".github/workflows/other.yml"}],
])
def test_unverified_previous_push_forces_full_run(monkeypatch, tmp_path, workflow, found):
    repo, base, head, merge = merged_repo(tmp_path, trusted(UNRELATED))
    runs = {name: [push_run(name, base)] for name in gate.WORKFLOWS}
    runs[workflow] = [push_run(workflow, base, **changes) for changes in found]
    fake_api(monkeypatch, runs)
    assert run_main(monkeypatch, tmp_path, repo, event_env("push", base, head, merge)) == FULL_RUN


@pytest.mark.parametrize("status", [302, 403, 500])
def test_api_error_or_redirect_forces_full_run(monkeypatch, tmp_path, status):
    repo, base, head, merge = merged_repo(tmp_path, trusted(UNRELATED))
    fake_api(monkeypatch, {name: [push_run(name, base)] for name in gate.WORKFLOWS}, status)
    assert run_main(monkeypatch, tmp_path, repo, event_env("push", base, head, merge)) == FULL_RUN


# --- Real classifier and adapter -----------------------------------------------------------------

DOCS = "docs/guide.md"
SOURCE = "src/PPDS.Cli/Program.cs"
FIXTURE = "tests/hooks/differential/fixtures/case.json"
SWITCHES_ON = {"PPDS_FAST_DIFFERENTIAL": "true", "PPDS_SPLIT_NATIVE": "true"}


def isolate_git(monkeypatch, directory):
    """Hide the developer's Git configuration and any enclosing repository, such as from a hook."""
    for name in list(os.environ):
        if name.startswith("GIT_"):
            monkeypatch.delenv(name)
    home = directory / "git-home"
    home.mkdir()
    config = home / "empty-config"
    config.write_text("", encoding="utf-8")
    environment = {
        "HOME": str(home), "XDG_CONFIG_HOME": str(home), "GIT_CONFIG_GLOBAL": str(config),
        "GIT_CONFIG_NOSYSTEM": "1", "GIT_ATTR_NOSYSTEM": "1", "GIT_CEILING_DIRECTORIES": str(directory),
    }
    for name, value in environment.items():
        monkeypatch.setenv(name, value)
    return environment


@pytest.fixture(scope="module")
def outer_git(tmp_path_factory):
    """Plant the variables a Git hook would pass on, naming a disposable repository and index."""
    directory = tmp_path_factory.mktemp("outer")
    with pytest.MonkeyPatch.context() as outer:
        isolate_git(outer, directory)
        repo = directory / "outer-repo"
        repo.mkdir()
        git(repo, "init", "-q", "-b", "outer")
        commit(repo, {"outer.txt": "outer"})
        index = directory / "outer-index"
        index.write_bytes((repo / ".git/index").read_bytes())
        inherited = {"GIT_DIR": str(repo / ".git"), "GIT_WORK_TREE": str(repo), "GIT_INDEX_FILE": str(index)}
        for name, value in inherited.items():
            outer.setenv(name, value)
        yield directory, inherited


@pytest.fixture(autouse=True)
def isolated_git(outer_git, monkeypatch, tmp_path):
    """Isolate every test here; depending on outer_git means there are always variables to remove."""
    return isolate_git(monkeypatch, tmp_path)


def test_git_helpers_never_touch_an_inherited_repository(tmp_path, outer_git):
    directory, inherited = outer_git

    def snapshot():
        return {path: path.read_bytes() for path in directory.rglob("*") if path.is_file()}

    def git_dir(repo):
        return Path(git(repo, "rev-parse", "--absolute-git-dir")).resolve()

    before = snapshot()
    assert Path(inherited["GIT_INDEX_FILE"]) in before
    assert not inherited.keys() & os.environ.keys()
    repo, _, head, _ = merged_repo(tmp_path, trusted(UNRELATED))
    git(repo, "checkout", "-q", "--detach", head)
    assert git_dir(repo) == (repo / ".git").resolve()
    assert snapshot() == before
    # Control, read-only: without isolation the same helper would use the inherited repository.
    with pytest.MonkeyPatch.context() as hostile:
        for name, value in inherited.items():
            hostile.setenv(name, value)
        assert git_dir(repo) == Path(inherited["GIT_DIR"]).resolve()


def real_repo(tmp_path, changed):
    """Merge edits to existing files on top of a base holding the real CI scripts."""
    base_files = {name: (ROOT / name).read_text(encoding="utf-8") for name in (GATE, CLASSIFIER)}
    base_files.update(dict.fromkeys((DOCS, SOURCE, FIXTURE), "base\n"))
    return merged_repo(tmp_path, base_files, dict.fromkeys(changed, "changed\n"))


@pytest.mark.parametrize("changed,expected", [
    ([DOCS], {"force_full": "false", "skip_differential": "true", "skip_native": "true"}),
    ([DOCS, SOURCE], NO_REDUCTION),
    ([FIXTURE], FULL_RUN),
], ids=["docs", "docs-and-csharp", "fixture"])
def test_real_classifier_gates_pull_request(tmp_path, isolated_git, changed, expected):
    repo, *shas = real_repo(tmp_path, changed)
    env = {**event_env("pull_request", *shas), **SWITCHES_ON, **isolated_git}
    assert run_step(tmp_path, repo, env) == expected


@pytest.mark.parametrize("conclusion,force_full", [("success", "false"), ("cancelled", "true")])
def test_cancelled_previous_push_overrides_real_fast_classification(
        monkeypatch, tmp_path, isolated_git, conclusion, force_full):
    repo, base, head, _ = real_repo(tmp_path, [DOCS])
    # A squash push adds one ordinary commit to the previous tip, unlike a pull request's synthetic merge.
    git(repo, "checkout", "-q", "--detach", head)
    assert git(repo, "rev-list", "--parents", "-n", "1", "HEAD") == f"{head} {base}"
    runs = {name: [push_run(name, base)] for name in gate.WORKFLOWS}
    runs["test.yml"] = [push_run("test.yml", base, conclusion=conclusion)]
    fake_api(monkeypatch, runs)
    outputs = run_main(monkeypatch, tmp_path, repo, {**event_env("push", base, head, head), **SWITCHES_ON})
    assert outputs["force_full"] == force_full
    if conclusion == "cancelled":
        assert outputs == FULL_RUN


# --- Expression interpreter ----------------------------------------------------------------------

@pytest.mark.parametrize("expression,expected", [
    ("github.ref", "ref"), ("'&& ||'", "&& ||"), ("steps.impact.outputs.missing", ""),
    ("'' || 'b'", "b"), ("'' && 'b'", ""), ("'false' && 'b'", "b"), ("'0' && 'b'", "b"),
    ("'a' == 'A'", "true"), ("'a' != 'a'", "false"), ("'a' == 'b' && 'c'", "false"),
    ("'a' == 'b' || 'c'", "c"), ("'a' || 'b' && ''", "a"),
    ("github.enabled && 'yes' || 'no'", "yes"), ("github.disabled && 'yes' || 'no'", "no"),
])
def test_render_matches_actions_semantics(expression, expected):
    context = {"github.ref": "ref", "github.enabled": True, "github.disabled": False}
    assert render("<${{ " + expression + " }}>", context) == f"<{expected}>"


@pytest.mark.parametrize("expression", [
    "", "true", "1 == 1", "!github.ref", "(github.ref)", "always()", "github['ref']", "github.ref2",
    "github.ref == 'a' == 'b'", "github.ref ==", "github.ref ||", "&& 'a'", "'a' && || 'b'",
    "'a' 'b'", "github.ref 'a'", "'it''s'", "'open", '"a"', "github.ref = 'a'", "github.ref < 'b'",
    "github.ref & 'a'", "github.ref | 'a'", "github.ref and 'a'", "github.ref; 'a'",
    "github.unknown", "steps.other.outputs.code", "'a' || github.unknown", "'' && github.unknown",
    "github.enabled == 'true'", "__import__('os').getcwd()",
])
def test_render_rejects_unsupported_expressions(expression):
    with pytest.raises(ValueError):
        render("${{ " + expression + " }}", {"github.ref": "ref", "github.enabled": True})


@pytest.mark.parametrize("template", ["${{ github.ref", "${{ github.ref }} ${{ 'a'", "${{ github.ref\n }}"])
def test_render_rejects_malformed_templates(template):
    with pytest.raises(ValueError):
        render(template, {"github.ref": "ref"})


# --- Workflow wiring -----------------------------------------------------------------------------

@pytest.mark.parametrize("workflow", ["build", "test"])
def test_only_pushes_are_protected_from_cancellation(workflow):
    concurrency = WORKFLOWS[workflow]["concurrency"]
    assert concurrency["cancel-in-progress"] is True

    def group(event, run_id):
        return render(concurrency["group"], {"github.workflow": workflow, "github.ref": "ref",
                                             "github.event_name": event, "github.run_id": run_id})

    assert group("push", "1") != group("push", "2")
    assert group("pull_request", "1") == group("pull_request", "2")
    assert group("workflow_dispatch", "1") == group("workflow_dispatch", "2")
    assert len({group(event, "1") for event in ("push", "pull_request", "workflow_dispatch")}) == 3


@pytest.mark.parametrize("workflow", ["build", "test"])
def test_changes_job_classifies_with_least_privilege(workflow):
    assert WORKFLOWS[workflow]["permissions"] == {"contents": "read"}
    assert WORKFLOWS[workflow]["jobs"]["changes"]["permissions"] == {
        "contents": "read", "actions": "read"}
    checkout, paths, impact = steps(workflow)
    assert checkout["with"] == {"persist-credentials": False, "fetch-depth": 2}
    assert paths["id"] == "filter" and impact["id"] == "impact"
    # A failed filter must reach the classification step, which itself must not fail silently.
    assert paths["continue-on-error"] is True and "continue-on-error" not in impact
    assert list(yaml.safe_load(paths["with"]["filters"])) == list(FILTER_FLAGS[workflow])
    assert impact["env"]["FILTER_OUTCOME"] == "${{ steps.filter.outcome }}"
    assert impact["env"]["FILTER_FLAGS"] == ",".join(
        "%s=${{ steps.filter.outputs.%s }}" % (name, name) for name in FILTER_FLAGS[workflow])
    assert impact["if"] == "github.event_name != 'workflow_dispatch'"
    assert "${{" not in impact["run"]  # Event values reach the shell only as environment variables.
    assert impact["run"] == steps("test")[2]["run"]
    token = impact["env"]["GH_TOKEN"]
    assert render(token, {"github.event_name": "push", "github.token": "token"}) == "token"
    assert render(token, {"github.event_name": "pull_request", "github.token": "token"}) == ""


def filter_base(workflow, pull_request_base, ref):
    """Render the path filter's base; a push has no pull request, so that context is empty."""
    return render(steps(workflow)[1]["with"]["base"], {
        "github.event.pull_request.base.sha": pull_request_base, "github.ref": ref})


@pytest.mark.parametrize("workflow", ["build", "test"])
def test_path_filter_compares_fixed_commits(workflow):
    paths = steps(workflow)[1]
    assert paths["uses"] == "dorny/paths-filter@v4"
    assert set(paths["with"]) == {"token", "base", "filters"}
    # Omitting the token would restore the action's default and with it the PR file list API.
    assert paths["with"]["token"] == ""
    assert filter_base(workflow, "a" * 40, "refs/pull/1/merge") == "a" * 40
    # The action resolves the pushed branch's own name to github.event.before.
    assert filter_base(workflow, "", "refs/heads/develop") == "refs/heads/develop"


@pytest.mark.parametrize("workflow", ["build", "test"])
def test_path_filter_sees_the_tested_path_after_an_upstream_rename(tmp_path, workflow):
    """The PR edits a file that its base has since renamed, so only the merge has the new path."""
    old, new = "samples/Program.txt", "src/PPDS.Cli/Program.cs"
    lines = [f"line {number}\n" for number in range(20)]
    repo = tmp_path / "repo"
    repo.mkdir()
    git(repo, "init", "-q", "-b", "develop")
    commit(repo, {"README.md": "base", old: "".join(lines)})
    git(repo, "checkout", "-q", "-b", "feature")
    head = commit(repo, {old: "".join(["proposed\n", *lines[1:]])})
    git(repo, "checkout", "-q", "develop")
    (repo / new).parent.mkdir(parents=True)
    git(repo, "mv", old, new)
    base = commit(repo, {})
    git(repo, "merge", "-q", "--no-ff", "-m", "merge", "feature")

    # Use the same history depth as the workflow, so the base must be available without a fetch.
    depth = str(steps(workflow)[0]["with"]["fetch-depth"])
    git(tmp_path, "clone", "-q", "--depth", depth, repo.as_uri(), "checkout")
    checkout = tmp_path / "checkout"
    assert git(checkout, "rev-parse", "HEAD^1") == base

    def changed(directory, revisions):
        return git(directory, "diff", "--no-renames", "--name-only", revisions).splitlines()

    patterns = yaml.safe_load(steps(workflow)[1]["with"]["filters"])["code"]

    def selects_code(paths):
        return any(fnmatchcase(path, pattern) for path in paths for pattern in patterns)

    # A pull request's file list compares the head with the merge base, so it names the old path.
    listed = changed(repo, f"{base}...{head}")
    assert listed == [old] and not selects_code(listed)
    # This is the comparison the action makes without a token, using the workflow's own base.
    tested = changed(checkout, f"{filter_base(workflow, base, 'refs/pull/1/merge')}..HEAD")
    assert tested == [new] and selects_code(tested)


def test_activation_switches_are_repository_variables():
    for name in ("PPDS_FAST_DIFFERENTIAL", "PPDS_SPLIT_NATIVE"):
        assert steps("test")[2]["env"][name] == "${{ vars.%s }}" % name


@pytest.mark.parametrize("event", ["push", "pull_request"])
@pytest.mark.parametrize("force_full", ["true", "", "unknown"])
def test_anything_but_an_explicit_false_selects_every_suite(event, force_full):
    impact = {"force_full": force_full}
    filters = dict.fromkeys(("code", "extension", "extraction", "python"), "false")
    assert job_outputs("build", event, impact, filters) == {"code": "true", "extension": "true"}
    assert job_outputs("test", event, impact, filters) == {
        "code": "true", "extraction": "true", "native": "true", "python": "true", "skip_differential": "false"}


@pytest.mark.parametrize("value", ["true", "false", ""])  # An empty filter output then fails the aggregate.
def test_path_filters_are_unchanged_without_force_full(value):
    filters = dict.fromkeys(("code", "extension", "extraction", "python"), value)
    assert job_outputs("build", "push", NO_REDUCTION, filters) == {"code": value, "extension": value}
    assert job_outputs("test", "push", NO_REDUCTION, filters) == {
        "code": value, "extraction": value, "native": value, "python": value, "skip_differential": "false"}


def test_reductions_affect_only_their_own_flag():
    filters = {"code": "false", "extraction": "true", "python": "true"}
    expected = {**filters, "native": "true", "skip_differential": "false"}
    assert job_outputs("test", "push", {**NO_REDUCTION, "skip_native": "true"}, filters) == {
        **expected, "native": "false"}
    assert job_outputs("test", "push", {**NO_REDUCTION, "skip_differential": "true"}, filters) == {
        **expected, "skip_differential": "true"}


def test_manual_dispatch_is_unchanged():
    assert job_outputs("test", "workflow_dispatch") == {
        "code": "false", "extraction": "true", "native": "true", "python": "true", "skip_differential": "false"}


def test_native_and_vsix_follow_separate_flags():
    jobs = WORKFLOWS["test"]["jobs"]
    assert jobs["single-file-extraction"]["if"] == "needs.changes.outputs.native == 'true'"
    assert jobs["vsix-artifacts"]["if"] == "needs.changes.outputs.extraction == 'true'"


def test_fast_python_suite_omits_only_differential_tests():
    assert WORKFLOWS["test"]["jobs"]["python-tests"]["with"] == {
        "skip_differential": "${{ needs.changes.outputs.skip_differential == 'true' }}"}
    called = WORKFLOWS["workflow-tests"]
    declared = called.get("on", called.get(True))["workflow_call"]["inputs"]["skip_differential"]
    assert declared["type"] == "boolean" and declared["default"] is False
    suites = [step for step in called["jobs"]["workflow-tests"]["steps"] if "-m pytest" in step.get("run", "")]
    assert [(step["if"], step["run"]) for step in suites] == [
        ("${{ !inputs.skip_differential }}", "python -m pytest tests/ -q"),
        ("${{ inputs.skip_differential }}", "python -m pytest tests/ -q --ignore=tests/hooks/differential"),
    ]
    assert all(step["env"] == {"PPDS_DIFF_REQUIRE": "1"} for step in suites)
    assert (ROOT / "tests/hooks/differential").is_dir()
    assert "if" not in called["jobs"]["windows-tool-tests"]
