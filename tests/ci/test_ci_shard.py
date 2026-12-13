"""The shard selector (tests/ci_shard.py) and the workflow contract it relies on.

Selection is checked with real pytest runs of a small project that holds copies of the selector, of
tests/conftest.py and of tests/ci/conftest.py; each test of its sample records that it ran.
"""
from __future__ import annotations

import copy
import json
import os
import re
import shutil
import subprocess
import sys
from pathlib import Path

import pytest
import yaml

import ci_shard

ROOT = Path(__file__).resolve().parents[2]
WORKFLOW = ".github/workflows/workflow-tests.yml"
SHARD_VARIABLE = "PPDS_TEST_SHARD"
# Sorts before tests/ci, so pytest collects the sample before it loads the selector.
SAMPLE_PATH = "tests/agents/test_sample.py"

SAMPLE = '''
import os
import subprocess
import sys

import pytest


@pytest.fixture(autouse=True)
def record(request):
    with open(os.environ["RAN"], "a", encoding="utf-8") as stream:
        stream.write(request.node.name + "\\n")


@pytest.fixture(scope="module")
def args_report():
    return "args"


@pytest.fixture(scope="module")
def shell_report():
    return "shell"


@pytest.fixture
def through_another_fixture(shell_report):
    return shell_report


def test_args(args_report):
    assert args_report == "args"


def test_shell(through_another_fixture):
    assert through_another_fixture == "shell"


@pytest.mark.parametrize("report", ["args_report", "shell_report", "record"])
def test_dynamic(request, report):
    request.getfixturevalue(report)


def test_nested_runs_are_not_shards(monkeypatch):
    assert "PPDS_TEST_SHARD" not in os.environ
    monkeypatch.setenv("RAN", os.devnull)
    arguments = ["tests/ci", "tests/agents/test_sample.py::test_args", "-q"]
    assert pytest.main(arguments) == 0
    subprocess.run([sys.executable, "-m", "pytest", *arguments], check=True)
'''


def load_workflow() -> dict:
    return yaml.safe_load((ROOT / WORKFLOW).read_text(encoding="utf-8"))


def shard_job(workflow: dict) -> dict:
    return workflow["jobs"]["workflow-tests"]


def gate_job(workflow: dict) -> dict:
    return workflow["jobs"]["python-complete"]


def suite_step(workflow: dict) -> dict:
    return next(s for s in shard_job(workflow)["steps"] if s.get("run") == "python -m pytest tests/ -q")


def is_sdk_step(step: dict) -> bool:
    return step.get("uses", "").startswith("actions/setup-dotnet@")


def sdk_step(workflow: dict) -> dict:
    return next(s for s in shard_job(workflow)["steps"] if is_sdk_step(s))


def sharded_workflow() -> dict:
    """The real workflow with the shard matrix and the gate (also when it does not have them yet)."""
    workflow = load_workflow()
    shard_job(workflow).update({
        "name": "workflow-tests (${{ matrix.shard }})",
        "strategy": {"fail-fast": False, "matrix": {"shard": ["args", "shell", "rest"]}},
        "outputs": {"args": "${{ steps.suite.outputs.shard_args }}",
                    "shell": "${{ steps.suite.outputs.shard_shell }}",
                    "rest": "${{ steps.suite.outputs.shard_rest }}"},
    })
    suite_step(workflow).update({
        "id": "suite", "env": {"PPDS_DIFF_REQUIRE": "1", SHARD_VARIABLE: "${{ matrix.shard }}"}})
    workflow["jobs"]["python-complete"] = copy.deepcopy(ci_shard.GATE)
    return workflow


def make_project(root: Path, sample: str = SAMPLE, workflow: dict | None = None, ini: str = "",
                 conftest: str = "") -> None:
    """``conftest`` is the text of a conftest.py next to the sample."""
    (root / "tests" / "ci").mkdir(parents=True)
    for name in ("conftest.py", "ci_shard.py", "ci/conftest.py"):
        shutil.copy(ROOT / "tests" / name, root / "tests" / name)
    (root / SAMPLE_PATH).parent.mkdir()
    (root / SAMPLE_PATH).write_text(sample, encoding="utf-8")
    (root / SAMPLE_PATH).with_name("conftest.py").write_text(conftest, encoding="utf-8")
    (root / "pytest.ini").write_text("[pytest]\n" + ini, encoding="utf-8")
    (root / WORKFLOW).parent.mkdir(parents=True)
    (root / WORKFLOW).write_text(yaml.safe_dump(workflow or sharded_workflow()), encoding="utf-8")


def run_project(root: Path, shard, extra=(), env=None) -> tuple:
    """(exit code, printed text, names of the tests that ran, lines written to GITHUB_OUTPUT)."""
    ran, output = root / "ran.txt", root / "output.txt"
    for path in (ran, output):
        path.write_text("", encoding="utf-8")
    full_env = {k: v for k, v in os.environ.items() if k not in ("PYTEST_ADDOPTS", SHARD_VARIABLE)}
    full_env.update({"PPDS_DIFF_REQUIRE": "1", "RAN": str(ran), "GITHUB_OUTPUT": str(output)})
    if shard is not None:
        full_env[SHARD_VARIABLE] = shard
    full_env.update(env or {})
    result = subprocess.run([sys.executable, "-m", "pytest", "tests/", "-q", *extra], cwd=root, env=full_env,
                            capture_output=True, text=True, timeout=120)
    return (result.returncode, result.stdout + result.stderr, ran.read_text(encoding="utf-8").splitlines(),
            output.read_text(encoding="utf-8").splitlines())


def test_three_shards_run_every_test_exactly_once(tmp_path):
    make_project(tmp_path)
    code, text, everything, receipt = run_project(tmp_path, None)
    assert code == 0, text
    assert len(everything) == 6 and receipt == []
    ran, digests = {}, set()
    for shard in ("args", "shell", "rest"):
        code, text, ran[shard], receipt = run_project(tmp_path, shard)
        assert code == 0, text
        assert len(receipt) == 1, receipt
        match = re.fullmatch(rf"shard_{shard}=([0-9a-f]{{64}})", receipt[0])
        assert match, receipt
        digests.add(match.group(1))
    assert sorted(ran["args"]) == ["test_args", "test_dynamic[args_report]"]
    assert sorted(ran["shell"]) == ["test_dynamic[shell_report]", "test_shell"]
    assert sorted(ran["args"] + ran["shell"] + ran["rest"]) == sorted(everything)
    assert len(digests) == 1

    # The digest covers the whole suite: a test that only another shard runs changes it.
    sample = tmp_path / SAMPLE_PATH
    sample.write_text(SAMPLE + "\n\ndef test_new():\n    pass\n", encoding="utf-8")
    code, text, _, receipt = run_project(tmp_path, "args")
    assert code == 0, text
    assert receipt and receipt[0].split("=")[1] not in digests


@pytest.mark.parametrize("shard, extra, env, message", [
    ("shel", (), {}, "unknown shard"),
    ("", (), {}, "unknown shard"),
    ("args", ("-k", "args"), {}, "a shard is only for"),
    ("args", (), {"PYTEST_ADDOPTS": "-k args"}, "a shard is only for"),
    ("args", (), {"PPDS_DIFF_REQUIRE": "0"}, "needs PPDS_DIFF_REQUIRE=1"),
], ids=["unknown", "empty-name", "narrowed", "narrowed-by-addopts", "oracles-may-skip"])
def test_a_run_that_is_not_the_ci_run_is_refused(tmp_path, shard, extra, env, message):
    make_project(tmp_path)
    code, text, ran, receipt = run_project(tmp_path, shard, extra, env)
    assert code == pytest.ExitCode.USAGE_ERROR and message in text, text
    assert ran == [] and receipt == []


@pytest.mark.parametrize("sample, with_gate, message", [
    ("def test_only():\n    pass\n", True, "empty shard"),
    (SAMPLE + "\n\ndef test_both(args_report, shell_report):\n    pass\n", True, "several shards"),
    (SAMPLE, False, "python-complete"),
], ids=["empty-shard", "two-owners", "workflow-without-gate"])
def test_a_suite_or_workflow_that_cannot_be_split_is_refused(tmp_path, sample, with_gate, message):
    workflow = sharded_workflow()
    if not with_gate:
        del workflow["jobs"]["python-complete"]
    make_project(tmp_path, sample, workflow)
    code, text, ran, receipt = run_project(tmp_path, "rest")
    assert code == pytest.ExitCode.USAGE_ERROR and message in text, text
    assert ran == [] and receipt == []


@pytest.mark.parametrize("body, message", [
    ("def test_hidden(request):\n    request.getfixturevalue('args_report')\n",
     "args_report was requested in shard rest"),
    ("def test_red():\n    assert False\n", "test_red"),
], ids=["hidden-consumer", "failing-test"])
def test_a_red_shard_leaves_no_receipt(tmp_path, body, message):
    make_project(tmp_path, SAMPLE + "\n\n" + body)
    code, text, _, receipt = run_project(tmp_path, "rest")
    assert code == pytest.ExitCode.TESTS_FAILED and message in text, text
    assert receipt == []


def test_options_from_the_pytest_configuration_are_refused(tmp_path):
    make_project(tmp_path, ini="addopts = -k args\n")
    code, text, ran, receipt = run_project(tmp_path, "args")
    assert code == pytest.ExitCode.USAGE_ERROR and "without addopts" in text, text
    assert ran == [] and receipt == []


@pytest.mark.parametrize("body, conftest, message", [
    ("", "def pytest_collection_modifyitems(items):\n    items.pop()\n", "changed the collected suite"),
    # A plain test with the same id as a parametrized one: the ids are duplicates as soon as they are collected.
    ('\n\nglobals()["test_dynamic[record]"] = lambda: None\n', "", "duplicate test ids"),
], ids=["dropped-test", "duplicate-ids"])
def test_a_suite_that_another_hook_changed_is_refused(tmp_path, body, conftest, message):
    make_project(tmp_path, SAMPLE + body, conftest=conftest)
    code, text, ran, receipt = run_project(tmp_path, "rest")
    assert code == pytest.ExitCode.USAGE_ERROR and message in text, text
    assert ran == [] and receipt == []


@pytest.mark.parametrize("body, conftest", [
    ("\n\ndef test_exit():\n    pytest.exit('early', returncode=0)\n", ""),
    ("", "def pytest_collection_finish(session):\n    session.items.pop()\n"),
    # Every test is green and torn down, but no report says that its call passed.
    ("", "import pytest\n\n\n@pytest.hookimpl(wrapper=True)\ndef pytest_runtest_makereport():\n"
         "    report = yield\n    if report.when == 'call':\n        report.when = 'setup'\n"
         "    return report\n"),
], ids=["early-exit-zero", "dropped-after-the-split", "no-successful-call"])
def test_a_shard_that_does_not_finish_its_selection_fails(tmp_path, body, conftest):
    make_project(tmp_path, SAMPLE + body, conftest=conftest)
    code, text, _, receipt = run_project(tmp_path, "rest")
    assert code == pytest.ExitCode.TESTS_FAILED and "differ from the selected tests" in text, text
    assert receipt == []


@pytest.mark.parametrize("shard, body", [
    ("args", "@pytest.fixture(scope='module')\ndef args_report():\n    pytest.skip('no oracle')\n"),
    ("args", "def test_partial(args_report):\n    pytest.skip('part')\n"),
    # An accepted reason, but not in the file it belongs to.
    ("rest", "def test_skip():\n    pytest.skip('Windows UNC path grammar')\n"),
    ("rest", "def test_subtest(subtests):\n    with subtests.test('part'):\n        pytest.skip('part')\n"),
    ("rest", "@pytest.mark.xfail\ndef test_xfail():\n    assert False\n"),
    ("rest", "@pytest.mark.xfail\ndef test_xpass():\n    pass\n"),
], ids=["whole-expensive-fixture", "partial", "rest", "subtest", "xfail", "xpass"])
def test_a_shard_with_an_unexpected_skip_fails(tmp_path, shard, body):
    make_project(tmp_path, SAMPLE + "\n\n" + body)
    code, text, _, receipt = run_project(tmp_path, shard)
    assert code == pytest.ExitCode.TESTS_FAILED and "unexpected skip, xfail or xpass" in text, text
    assert receipt == []


def add_skipped_ci_test(root: Path, name: str, reason: str, fixture: str = "") -> None:
    (root / "tests" / "ci" / name).write_text(
        f"import pytest\n\n\n@pytest.mark.skip(reason={reason!r})\ndef test_windows({fixture}):\n    pass\n",
        encoding="utf-8")


@pytest.mark.parametrize("shard, name, reason, fixture, accepted", [
    ("rest", "test_independent_rebuild.py", "Windows UNC path grammar", "", True),
    ("rest", "test_independent_rebuild.py", "another reason", "", False),
    ("rest", "test_unlisted.py", "Windows UNC path grammar", "", False),
    ("args", "test_independent_rebuild.py", "Windows UNC path grammar", "args_report", False),
], ids=["listed", "other-reason", "other-file", "oracle-shard"])
def test_only_a_listed_platform_skip_of_rest_is_accepted(tmp_path, shard, name, reason, fixture, accepted):
    make_project(tmp_path)
    add_skipped_ci_test(tmp_path, name, reason, fixture)
    code, text, _, receipt = run_project(tmp_path, shard)
    if accepted:
        assert code == 0 and len(receipt) == 1, text
    else:
        assert code == pytest.ExitCode.TESTS_FAILED and "unexpected skip, xfail or xpass" in text, text
        assert receipt == []


def test_a_shard_with_only_platform_skips_fails(tmp_path):
    make_project(tmp_path, "import pytest\n\n\n@pytest.mark.parametrize('name', ['args_report', 'shell_report'])\n"
                           "def test_owned(name):\n    pass\n")
    add_skipped_ci_test(tmp_path, "test_independent_rebuild.py", "Windows UNC path grammar")
    code, text, _, receipt = run_project(tmp_path, "rest")
    assert code == pytest.ExitCode.TESTS_FAILED and "no selected test passed" in text, text
    assert receipt == []


def test_passing_subtests_do_not_count_as_calls(tmp_path):
    make_project(tmp_path, SAMPLE + '''

def test_native(subtests):
    for number in range(3):
        with subtests.test("part", number=number):
            pass


import unittest


class TestUnittest(unittest.TestCase):
    def test_parts(self):
        for number in range(3):
            with self.subTest(number=number):
                pass
''')
    code, text, _, receipt = run_project(tmp_path, "rest")
    assert code == 0 and len(receipt) == 1, text


def test_collect_only_leaves_no_receipt(tmp_path):
    make_project(tmp_path)
    code, text, ran, receipt = run_project(tmp_path, "args", ("--collect-only",))
    assert code == 0, text
    assert ran == [] and receipt == []


def test_a_run_that_does_not_collect_tests_ci_leaves_no_receipt(tmp_path):
    """The selector is then never loaded. The run itself is green, but the gate fails without receipts."""
    make_project(tmp_path, "def test_only():\n    pass\n", ini="norecursedirs = ci\n")
    code, text, _, receipt = run_project(tmp_path, "args")
    assert code == 0, text
    assert receipt == []


PROBE = """
import json
import sys

import pytest


class Probe:
    def pytest_collection_finish(self, session):
        from ci_shard import shard_of
        with open(sys.argv[2], "w", encoding="utf-8") as stream:
            json.dump({item.name: shard_of(item) for item in session.items}, stream)


sys.exit(pytest.main([sys.argv[1], "--collect-only", "-q", "-p", "no:cacheprovider"], plugins=[Probe()]))
"""


def test_the_real_oracle_tests_are_in_the_expected_shards(tmp_path):
    found = tmp_path / "found.json"
    env = {k: v for k, v in os.environ.items() if k != "PYTEST_ADDOPTS"}
    result = subprocess.run(
        [sys.executable, "-c", PROBE, "tests/hooks/differential/test_hook_differential.py", str(found)],
        cwd=ROOT, env=env, capture_output=True, text=True, timeout=120)
    assert result.returncode == 0, result.stdout + result.stderr
    shards = json.loads(found.read_text(encoding="utf-8"))
    expected = {
        "test_argument_oracle_hook_never_passes_a_harmful_vector[shakedown]": "args",
        "test_argument_oracle_renders_each_failing_vector_exactly": "args",
        "test_argument_oracle_judges_every_write_path_as_a_write": "args",
        "test_argument_oracle_harness_integrity": "args",
        "test_no_abnormal_hook_exit_lets_a_command_run[args_report]": "args",
        "test_statement_oracle_hook_never_passes_a_harmful_text[shakedown]": "shell",
        "test_statement_oracle_harness_integrity": "shell",
        "test_statement_oracle_starts_stand_ins_under_both_shells": "shell",
        "test_no_abnormal_hook_exit_lets_a_command_run[shell_report]": "shell",
        "test_no_abnormal_hook_exit_lets_a_command_run[timing_report]": "rest",
        "test_timing_texts_are_valid_in_both_shells": "rest",
        "test_ci_cannot_skip_the_differential_oracles": "rest",
    }
    assert {name: shards.get(name) for name in expected} == expected


def test_the_workflow_runs_the_whole_suite_or_every_shard_under_the_gate():
    """One full run without any shard setting, or three exhaustive shards under one required gate."""
    workflow = load_workflow()
    if ("strategy" in shard_job(workflow) or "python-complete" in workflow["jobs"]
            or SHARD_VARIABLE in json.dumps(workflow)):
        assert ci_shard.workflow_problems(workflow) == []


WEAKENED = {
    "missing-shard": lambda w: shard_job(w)["strategy"]["matrix"]["shard"].remove("shell"),
    "excluded-shard": lambda w: shard_job(w)["strategy"]["matrix"].update(exclude=[{"shard": "shell"}]),
    "fail-fast": lambda w: shard_job(w)["strategy"].update({"fail-fast": True}),
    "no-matrix": lambda w: shard_job(w).pop("strategy"),
    "missing-output": lambda w: shard_job(w)["outputs"].pop("shell"),
    "borrowed-output": lambda w: shard_job(w)["outputs"].update(shell="${{ steps.suite.outputs.shard_args }}"),
    "shard-has-required-name": lambda w: shard_job(w).update(name="workflow-tests"),
    "conditional-shard-job": lambda w: shard_job(w).update({"if": "false"}),
    "softened-shard-job": lambda w: shard_job(w).update({"continue-on-error": True}),
    "job-env": lambda w: shard_job(w).update(env={"PPDS_DIFF_SIZE_SHELL": "1"}),
    "workflow-env": lambda w: w.update(env={"PPDS_DIFF_SIZE_SHELL": "1"}),
    "oracles-may-skip": lambda w: suite_step(w)["env"].update(PPDS_DIFF_REQUIRE="0"),
    "fixed-shard": lambda w: suite_step(w)["env"].update({SHARD_VARIABLE: "args"}),
    "smaller-corpus": lambda w: suite_step(w)["env"].update(PPDS_DIFF_SIZE_SHELL="1"),
    "softened-suite": lambda w: suite_step(w).update({"continue-on-error": True}),
    "narrowed-suite": lambda w: suite_step(w).update(run="python -m pytest tests/ci -q"),
    "conditional-setup": lambda w: shard_job(w)["steps"][0].update({"if": "matrix.shard == 'args'"}),
    "not-ubuntu": lambda w: shard_job(w).update({"runs-on": "windows-latest"}),
    "no-sdk": lambda w: shard_job(w)["steps"].remove(sdk_step(w)),
    "unpinned-sdk": lambda w: sdk_step(w).update({"with": {"dotnet-version": "10.x"}}),
    "sdk-after-suite": lambda w: shard_job(w)["steps"].sort(key=is_sdk_step),
    "sdk-before-checkout": lambda w: shard_job(w)["steps"].sort(key=lambda step: not is_sdk_step(step)),
    "shard-set-elsewhere": lambda w: w["jobs"]["windows-tool-tests"]["env"].update({SHARD_VARIABLE: "args"}),
    "no-gate": lambda w: w["jobs"].pop("python-complete"),
    "gate-can-be-skipped": lambda w: gate_job(w).pop("if"),
    "gate-without-needs": lambda w: gate_job(w).pop("needs"),
    "softened-gate": lambda w: gate_job(w).update({"continue-on-error": True}),
    "renamed-gate": lambda w: gate_job(w).update(name="python-complete"),
    "softened-gate-step": lambda w: gate_job(w)["steps"][0].update({"continue-on-error": True}),
    "gate-ignores-result": lambda w: gate_job(w)["steps"][0]["env"].update(SHARDS_RESULT="success"),
    "gate-does-nothing": lambda w: gate_job(w)["steps"][0].update(run="true"),
}


@pytest.mark.parametrize("name", WEAKENED)
def test_a_weakened_shard_workflow_breaks_the_contract(name):
    workflow = sharded_workflow()
    assert ci_shard.workflow_problems(workflow) == []
    WEAKENED[name](workflow)
    assert ci_shard.workflow_problems(workflow)


@pytest.mark.skipif(os.name == "nt" or not shutil.which("bash"), reason="the gate script runs in Linux bash")
def test_the_gate_passes_only_three_successful_matching_shards():
    script = ci_shard.GATE["steps"][0]["run"]

    def gate(result, args, shell, rest):
        env = {**os.environ, "SHARDS_RESULT": result, "SHARD_ARGS": args, "SHARD_SHELL": shell, "SHARD_REST": rest}
        return subprocess.run(["bash", "-e", "-c", script], env=env, capture_output=True, timeout=60).returncode

    good, other = "a1" * 32, "b2" * 32
    assert gate("success", good, good, good) == 0
    for result in ("failure", "cancelled", "skipped", ""):
        assert gate(result, good, good, good) == 1, result
    for digests in (("", good, good), (good, "", good), (good, good, ""), ("", "", ""), ("x", "x", "x"),
                    (other, good, good), (good, other, good), (good, good, other)):
        assert gate("success", *digests) == 1, digests
