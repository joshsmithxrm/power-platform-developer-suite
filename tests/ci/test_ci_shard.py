"""The shard selector (tests/ci_shard.py), its gate (scripts/ci/check_python_shards.py) and the jobs of
workflow-tests.yml that they rely on.

Selection is checked with real pytest runs of a small project that holds copies of the selector, of
tests/conftest.py and of tests/ci/conftest.py; each test of its sample records that it ran.
"""
from __future__ import annotations

import copy
import importlib.util
import json
import os
import shutil
import subprocess
import sys
from pathlib import Path

import pytest
import yaml

import ci_shard

ROOT = Path(__file__).resolve().parents[2]
_spec = importlib.util.spec_from_file_location("check_python_shards", ROOT / "scripts/ci/check_python_shards.py")
gate = importlib.util.module_from_spec(_spec)
_spec.loader.exec_module(gate)

COMMIT = "c" * 40
SHARD_VARIABLE = "PPDS_TEST_SHARD"
# Sorts before tests/ci, so pytest collects the sample before it loads tests/ci/conftest.py.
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


@pytest.mark.parametrize("name", ["args_report"])
def test_name_only(name):
    """A cheap test that mentions the name, but cannot ask for the fixture."""


def test_nested_runs_are_not_shards(monkeypatch):
    assert "PPDS_TEST_SHARD" not in os.environ
    monkeypatch.setenv("RAN", os.devnull)
    arguments = ["tests/ci", "tests/agents/test_sample.py::test_args", "-q"]
    assert pytest.main(arguments) == 0
    subprocess.run([sys.executable, "-m", "pytest", *arguments], check=True)
'''
# A shard needs at least one test of tests/ci.
CI_SAMPLE = '''
import os


def test_ci():
    with open(os.environ["RAN"], "a", encoding="utf-8") as stream:
        stream.write("test_ci\\n")
'''


# --- Selector ------------------------------------------------------------------------------------

def make_project(root: Path, sample: str = SAMPLE, ini: str = "", conftest: str = "", ci_sample: str = CI_SAMPLE) -> None:
    """``conftest`` is the text of a conftest.py next to the sample."""
    (root / "tests" / "ci").mkdir(parents=True)
    for name in ("conftest.py", "ci_shard.py", "ci/conftest.py"):
        shutil.copy(ROOT / "tests" / name, root / "tests" / name)
    (root / "tests" / "ci" / "test_in_ci.py").write_text(ci_sample, encoding="utf-8")
    (root / SAMPLE_PATH).parent.mkdir()
    (root / SAMPLE_PATH).write_text(sample, encoding="utf-8")
    (root / SAMPLE_PATH).with_name("conftest.py").write_text(conftest, encoding="utf-8")
    (root / "pytest.ini").write_text("[pytest]\n" + ini, encoding="utf-8")


def run_project(root: Path, shard, extra=(), env=None) -> tuple:
    """(exit code, printed text, names of the tests that ran, receipts written to GITHUB_OUTPUT)."""
    ran, output = root / "ran.txt", root / "output.txt"
    for path in (ran, output):
        path.write_text("", encoding="utf-8")
    full_env = {k: v for k, v in os.environ.items()
                if k not in ("PYTEST_ADDOPTS", SHARD_VARIABLE) and not k.startswith("PPDS_DIFF_")}
    full_env.update({"PPDS_DIFF_REQUIRE": "1", "RAN": str(ran), "GITHUB_OUTPUT": str(output), "GITHUB_SHA": COMMIT})
    if shard is not None:
        full_env[SHARD_VARIABLE] = shard
    full_env.update(env or {})
    result = subprocess.run([sys.executable, "-m", "pytest", "tests/", "-q", *extra], cwd=root, env=full_env,
                            capture_output=True, text=True, timeout=120)
    lines = output.read_text(encoding="utf-8").splitlines()
    assert all(line.startswith("receipt=") for line in lines), lines
    return (result.returncode, result.stdout + result.stderr, ran.read_text(encoding="utf-8").splitlines(),
            [json.loads(line.removeprefix("receipt=")) for line in lines])


def test_three_shards_run_every_test_exactly_once(tmp_path):
    make_project(tmp_path)
    code, text, everything, receipts = run_project(tmp_path, None)
    assert code == 0, text
    assert len(everything) == 8 and receipts == []
    ran, digests = {}, set()
    for shard in ("args", "shell", "rest"):
        code, text, ran[shard], receipts = run_project(tmp_path, shard)
        assert code == 0, text
        assert len(receipts) == 1
        digests.add(receipts[0].pop("partition"))
        assert receipts[0] == {"shard": shard, "commit": COMMIT, "counts": {"args": 2, "shell": 2, "rest": 4},
                               "passed": len(ran[shard]), "platform_skips": 0}
    assert sorted(ran["args"]) == ["test_args", "test_dynamic[args_report]"]
    assert sorted(ran["shell"]) == ["test_dynamic[shell_report]", "test_shell"]
    assert sorted(ran["args"] + ran["shell"] + ran["rest"]) == sorted(everything)
    assert len(digests) == 1 and gate.DIGEST.fullmatch(*digests)

    # The digest covers the whole suite: a test that only another shard runs changes it.
    (tmp_path / SAMPLE_PATH).write_text(SAMPLE + "\n\ndef test_new():\n    pass\n", encoding="utf-8")
    code, text, _, receipts = run_project(tmp_path, "args")
    assert code == 0, text
    assert receipts[0]["partition"] not in digests


@pytest.mark.parametrize("shard, extra, env, message", [
    ("shel", (), {}, "unknown shard"),
    ("", (), {}, "unknown shard"),
    ("args", ("-k", "args"), {}, "a shard is only for"),
    ("args", (), {"PYTEST_ADDOPTS": "-k args"}, "a shard is only for"),
    ("args", (), {"PPDS_DIFF_REQUIRE": "0"}, "needs PPDS_DIFF_REQUIRE=1"),
    ("args", (), {"PPDS_DIFF_SIZE_ARGS": "1"}, "without PPDS_DIFF_SIZE_ARGS"),
    ("shell", (), {"PPDS_DIFF_SEED": "2"}, "without PPDS_DIFF_SEED"),
    ("shell", (), {"PPDS_DIFF_XFAIL": "1"}, "without PPDS_DIFF_XFAIL"),
], ids=["unknown", "empty-name", "narrowed", "narrowed-by-addopts", "oracles-may-skip", "smaller-corpus",
        "other-seed", "excused-failures"])
def test_a_run_that_is_not_the_ci_run_is_refused(tmp_path, shard, extra, env, message):
    make_project(tmp_path)
    code, text, ran, receipts = run_project(tmp_path, shard, extra, env)
    assert code == pytest.ExitCode.USAGE_ERROR and message in text, text
    assert ran == [] and receipts == []


@pytest.mark.parametrize("sample, message", [
    ("def test_only():\n    pass\n", "empty shard"),
    (SAMPLE + "\n\ndef test_both(args_report, shell_report):\n    pass\n", "several shards"),
], ids=["empty-shard", "two-owners"])
def test_a_suite_that_cannot_be_split_is_refused(tmp_path, sample, message):
    make_project(tmp_path, sample)
    code, text, ran, receipts = run_project(tmp_path, "rest")
    assert code == pytest.ExitCode.USAGE_ERROR and message in text, text
    assert ran == [] and receipts == []


@pytest.mark.parametrize("body, message", [
    ("def test_hidden(request):\n    request.getfixturevalue('args_report')\n",
     "args_report was requested in shard rest"),
    ("def test_red():\n    assert False\n", "test_red"),
], ids=["hidden-consumer", "failing-test"])
def test_a_red_shard_leaves_no_receipt(tmp_path, body, message):
    make_project(tmp_path, SAMPLE + "\n\n" + body)
    code, text, _, receipts = run_project(tmp_path, "rest")
    assert code == pytest.ExitCode.TESTS_FAILED and message in text, text
    assert receipts == []


def test_options_from_the_pytest_configuration_are_refused(tmp_path):
    make_project(tmp_path, ini="addopts = -k args\n")
    code, text, ran, receipts = run_project(tmp_path, "args")
    assert code == pytest.ExitCode.USAGE_ERROR and "without addopts" in text, text
    assert ran == [] and receipts == []


@pytest.mark.parametrize("body, conftest, message", [
    ("", "def pytest_collection_modifyitems(items):\n    items.pop()\n", "changed the collected suite"),
    # A plain test with the same id as a parametrized one: the ids are duplicates as soon as they are collected.
    ('\n\nglobals()["test_dynamic[record]"] = lambda: None\n', "", "duplicate test ids"),
], ids=["dropped-test", "duplicate-ids"])
def test_a_suite_that_another_hook_changed_is_refused(tmp_path, body, conftest, message):
    make_project(tmp_path, SAMPLE + body, conftest=conftest)
    code, text, ran, receipts = run_project(tmp_path, "rest")
    assert code == pytest.ExitCode.USAGE_ERROR and message in text, text
    assert ran == [] and receipts == []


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
    code, text, _, receipts = run_project(tmp_path, "rest")
    assert code == pytest.ExitCode.TESTS_FAILED and "differ from the selected tests" in text, text
    assert receipts == []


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
    code, text, _, receipts = run_project(tmp_path, shard)
    assert code == pytest.ExitCode.TESTS_FAILED and "unexpected skip, xfail or xpass" in text, text
    assert receipts == []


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
    code, text, _, receipts = run_project(tmp_path, shard)
    if accepted:
        assert code == 0 and [receipt["platform_skips"] for receipt in receipts] == [1], text
    else:
        assert code == pytest.ExitCode.TESTS_FAILED and "unexpected skip, xfail or xpass" in text, text
        assert receipts == []


def test_a_shard_with_only_platform_skips_fails(tmp_path):
    make_project(tmp_path, "import pytest\n\n\n@pytest.mark.parametrize('name', ['args_report', 'shell_report'])\n"
                           "def test_owned(request, name):\n    pass\n", ci_sample="")
    add_skipped_ci_test(tmp_path, "test_independent_rebuild.py", "Windows UNC path grammar")
    code, text, _, receipts = run_project(tmp_path, "rest")
    assert code == pytest.ExitCode.TESTS_FAILED and "no selected test passed" in text, text
    assert receipts == []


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
    code, text, _, receipts = run_project(tmp_path, "rest")
    assert code == 0 and [receipt["passed"] for receipt in receipts] == [6], text


def test_collect_only_leaves_no_receipt(tmp_path):
    make_project(tmp_path)
    code, text, ran, receipts = run_project(tmp_path, "args", ("--collect-only",))
    assert code == 0, text
    assert ran == [] and receipts == []


@pytest.mark.parametrize("ini, missing", [
    ("norecursedirs = ci\n", ""), ("python_files = test_sample.py\n", ""), ("", "tests/ci"), ("", "tests/ci/conftest.py"),
], ids=["ignored-directory", "ignored-files", "no-directory", "no-conftest"])
def test_a_run_that_does_not_collect_tests_ci_leaves_no_receipt(tmp_path, ini, missing):
    make_project(tmp_path, ini=ini)
    if missing == "tests/ci":
        shutil.rmtree(tmp_path / missing)
    elif missing:
        (tmp_path / missing).unlink()
    code, text, ran, receipts = run_project(tmp_path, "args")
    assert code == pytest.ExitCode.USAGE_ERROR and "no test of tests/ci was collected" in text, text
    assert ran == [] and receipts == []


def add_skipped_module(root: Path, path: str) -> None:
    (root / path).parent.mkdir()
    (root / path).write_text("import pytest\n\npytest.skip('whole module', allow_module_level=True)\n\n\n"
                             "def test_lost():\n    pass\n", encoding="utf-8")


EARLY, LATE = "tests/aaa/test_early.py", "tests/zzz/test_late.py"  # Collected before and after tests/ci.


@pytest.mark.parametrize("shard", ["args", "shell", "rest"])
@pytest.mark.parametrize("path", [EARLY, LATE], ids=["before-ci", "after-ci"])
def test_a_module_that_skips_during_collection_is_refused(tmp_path, shard, path):
    """Its tests are in no shard, so no receipt could show that they are missing."""
    make_project(tmp_path)
    add_skipped_module(tmp_path, path)
    code, text, ran, receipts = run_project(tmp_path, shard)
    assert code == pytest.ExitCode.USAGE_ERROR and f"skipped during collection: {path}" in text, text
    assert ran == [] and receipts == []


def test_an_unsharded_run_may_skip_a_module_during_collection(tmp_path):
    make_project(tmp_path)
    for path in (EARLY, LATE):
        add_skipped_module(tmp_path, path)
    code, text, ran, receipts = run_project(tmp_path, None)
    assert code == 0 and len(ran) == 8, text
    assert receipts == []


# --- The real differential tests -----------------------------------------------------------------

PROBE = """
import json
import sys

import pytest


class Probe:
    def pytest_collection_finish(self, session):
        from ci_shard import shard_of
        with open(sys.argv[2], "w", encoding="utf-8") as stream:
            json.dump([[item.name, shard_of(item)] for item in session.items], stream)


sys.exit(pytest.main([sys.argv[1], "--collect-only", "-q", "-p", "no:cacheprovider"], plugins=[Probe()]))
"""
MODES = ("gate-unlisted", "gate-unknown", "gate-profile-named", "gate-listed", "gate-settings",
         "shakedown", "shakedown-sentinel", "shakedown-noal")
DIFFERENTIAL = {
    "args": [
        *(f"test_argument_oracle_hook_never_passes_a_harmful_vector[{mode}]" for mode in MODES),
        "test_argument_oracle_renders_each_failing_vector_exactly",
        "test_argument_oracle_judges_every_write_path_as_a_write",
        "test_argument_oracle_harness_integrity",
        "test_no_abnormal_hook_exit_lets_a_command_run[args_report]",
    ],
    "shell": [
        *(f"test_statement_oracle_hook_never_passes_a_harmful_text[{mode}]" for mode in MODES),
        "test_statement_oracle_harness_integrity",
        "test_statement_oracle_starts_stand_ins_under_both_shells",
        "test_no_abnormal_hook_exit_lets_a_command_run[shell_report]",
    ],
    "rest": [
        "test_shell_lab_integrity_fails_when_pwsh_does_not_record[records-nothing]",
        "test_shell_lab_integrity_fails_when_pwsh_does_not_record[hangs]",
        "test_timing_long_inputs_are_refused_inside_the_budget",
        "test_timing_texts_are_valid_in_both_shells",
        "test_ordinary_oracle_harness_integrity",
        "test_ordinary_mentions_pass_with_a_listed_environment",
        "test_raw_text_far_above_the_caps_is_answered_in_time",
        "test_ci_cannot_skip_the_differential_oracles",
        "test_no_abnormal_hook_exit_lets_a_command_run[timing_report]",
        "test_no_abnormal_hook_exit_lets_a_command_run[ordinary_report]",
        "test_no_abnormal_hook_exit_lets_a_command_run[raw_report]",
        "test_a_timed_out_text_the_hook_passes_is_not_judged_correct",
        "test_the_exit_tally_sees_a_hook_that_decided_nothing[empty-hook-file]",
        "test_the_exit_tally_sees_a_hook_that_decided_nothing[bare-exit-0]",
        "test_the_exit_tally_sees_a_hook_that_decided_nothing[exit-3]",
        "test_a_mode_tag_alone_excuses_nothing",
    ],
}


def test_the_real_differential_tests_are_in_the_expected_shards(tmp_path):
    """This runs in the ordinary shard, so the split is checked also when the bulk shards are left out."""
    assert {shard: len(names) for shard, names in DIFFERENTIAL.items()} == {**gate.BULK_COUNTS, "rest": 16}
    found = tmp_path / "found.json"
    env = {k: v for k, v in os.environ.items() if k != "PYTEST_ADDOPTS"}
    result = subprocess.run(
        [sys.executable, "-c", PROBE, "tests/hooks/differential/test_hook_differential.py", str(found)],
        cwd=ROOT, env=env, capture_output=True, text=True, timeout=120)
    assert result.returncode == 0, result.stdout + result.stderr
    expected = [[name, shard] for shard, names in DIFFERENTIAL.items() for name in names]
    assert sorted(json.loads(found.read_text(encoding="utf-8"))) == sorted(expected)


# --- Gate ----------------------------------------------------------------------------------------

COUNTS = {"args": 12, "shell": 11, "rest": 1000}


def receipt(owner, /, **changes):
    """The receipt of a green shard; a keyword replaces any of its fields, including ``shard``."""
    skips = 19 if owner == "rest" else 0
    return {"shard": owner, "commit": COMMIT, "partition": "a1" * 32, "counts": dict(COUNTS),
            "passed": COUNTS[owner] - skips, "platform_skips": skips, **changes}


def shard_needs(skip_bulk="false", **receipts):
    """The needs context of a green run; a keyword replaces the receipt of one shard."""
    needs = {"windows-tool-tests": {"result": "success", "outputs": {}}}
    for shard, job in gate.SHARD_JOBS.items():
        if skip_bulk == "true" and shard != "rest":
            needs[job] = {"result": "skipped", "outputs": {}}
        else:
            value = receipts.get(shard, receipt(shard))
            needs[job] = {"result": "success",
                          "outputs": {"receipt": value if isinstance(value, str) else json.dumps(value)}}
    return needs


@pytest.mark.parametrize("skip_bulk, evidence", [("false", "full"), ("true", "reduced")])
def test_the_gate_accepts_a_complete_run(tmp_path, monkeypatch, skip_bulk, evidence):
    output = tmp_path / "output"
    for name, value in {"SHARD_NEEDS_JSON": json.dumps(shard_needs(skip_bulk)), "SKIP_BULK": skip_bulk,
                        "GITHUB_SHA": COMMIT, "GITHUB_OUTPUT": str(output)}.items():
        monkeypatch.setenv(name, value)
    assert gate.main() == 0
    assert output.read_text(encoding="utf-8") == f"evidence={evidence}\n"


@pytest.mark.parametrize("name, value", [
    ("SHARD_NEEDS_JSON", None), ("SHARD_NEEDS_JSON", "{"), ("SHARD_NEEDS_JSON", "[]"), ("SHARD_NEEDS_JSON", "{}"),
    ("SKIP_BULK", None), ("SKIP_BULK", ""), ("SKIP_BULK", "True"), ("GITHUB_SHA", None), ("GITHUB_SHA", ""),
])
def test_the_gate_rejects_missing_or_invalid_input(tmp_path, monkeypatch, name, value):
    output = tmp_path / "output"
    env = {"SHARD_NEEDS_JSON": json.dumps(shard_needs()), "SKIP_BULK": "false", "GITHUB_SHA": COMMIT,
           "GITHUB_OUTPUT": str(output), name: value}
    for key, text in env.items():
        monkeypatch.delenv(key, raising=False) if text is None else monkeypatch.setenv(key, text)
    assert gate.main() == 1
    assert not output.exists()


@pytest.mark.parametrize("skip_bulk", ["false", "true"])
@pytest.mark.parametrize("job", ["workflow-tests", "differential-args", "differential-shell", "windows-tool-tests"])
@pytest.mark.parametrize("result", ["failure", "cancelled", "skipped", "success", None])
def test_every_job_must_end_exactly_as_selected(skip_bulk, job, result):
    needs = shard_needs(skip_bulk)
    expected = needs[job]["result"]
    needs[job]["result"] = result
    assert (gate.problems(needs, skip_bulk, COMMIT) == []) == (result == expected)
    del needs[job]
    assert gate.problems(needs, skip_bulk, COMMIT)


def test_a_job_the_gate_does_not_know_is_rejected():
    needs = {**shard_needs(), "another-shard": {"result": "success", "outputs": {}}}
    assert gate.problems(needs, "false", COMMIT)


@pytest.mark.parametrize("shard", ["args", "shell", "rest"])
@pytest.mark.parametrize("changes", [
    {"shard": "other"}, {"commit": "d" * 40}, {"commit": ""}, {"partition": "b2" * 32}, {"partition": "x"},
    {"partition": None}, {"counts": {}}, {"counts": {"args": 12, "shell": 11}}, {"counts": {**COUNTS, "new": 1}},
    {"counts": {**COUNTS, "args": 11}}, {"counts": {**COUNTS, "shell": 0}}, {"counts": {**COUNTS, "rest": 999}},
    {"passed": 0}, {"passed": 5}, {"passed": True}, {"passed": "12"}, {"platform_skips": 1}, {"extra": 1},
], ids=str)
def test_a_tampered_partial_or_mismatched_receipt_is_rejected(shard, changes):
    assert gate.problems(shard_needs(**{shard: receipt(shard, **changes)}), "false", COMMIT)
    if shard == "rest" and changes != {"partition": "b2" * 32}:
        # Without the bulk shards there is no other digest to compare with, but all else still holds.
        assert gate.problems(shard_needs("true", rest=receipt("rest", **changes)), "true", COMMIT)


@pytest.mark.parametrize("text", ["", "null", "[]", "{", "a1" * 32])
def test_an_unreadable_receipt_is_rejected(text):
    for shard in gate.SHARD_JOBS:
        assert gate.problems(shard_needs(**{shard: text}), "false", COMMIT)


def test_one_receipt_cannot_stand_in_for_another_shard():
    assert gate.problems(shard_needs(shell=receipt("args")), "false", COMMIT)


def test_a_skipped_job_cannot_carry_a_receipt():
    needs = shard_needs("true")
    needs["differential-args"]["outputs"] = {"receipt": json.dumps(receipt("args"))}
    assert gate.problems(needs, "true", COMMIT)


# --- Workflow ------------------------------------------------------------------------------------

def load_workflow() -> dict:
    return yaml.safe_load((ROOT / ".github/workflows/workflow-tests.yml").read_text(encoding="utf-8"))


def workflow_contract(workflow: dict) -> None:
    assert not {"env", "defaults", "concurrency"} & set(workflow)
    triggers = workflow.get("on", workflow.get(True))
    assert set(triggers) == {"workflow_call", "workflow_dispatch"}
    assert not triggers["workflow_dispatch"], "a manual run has no way to leave tests out"
    selection = triggers["workflow_call"]["inputs"]
    assert set(selection) == {"skip_bulk"}
    assert selection["skip_bulk"]["type"] == "boolean" and selection["skip_bulk"]["default"] is False
    evidence = triggers["workflow_call"]["outputs"]["evidence"]["value"]
    assert evidence == "${{ jobs.python-complete.outputs.evidence }}"

    jobs = workflow["jobs"]
    assert set(jobs) == {*gate.SHARD_JOBS.values(), gate.WINDOWS_JOB, "python-complete"}
    setup = jobs["workflow-tests"]["steps"][:-1]
    assert [str(step.get("uses", "")).split("@")[0] for step in setup] == [
        "actions/checkout", "actions/setup-python", "actions/setup-dotnet", ""]
    assert setup[0]["with"] == {"persist-credentials": False}
    assert setup[2]["with"] == {"global-json-file": "global.json"}
    assert setup[3]["run"] == "pip install pytest pyyaml"
    assert not any({"if", "continue-on-error", "env"} & set(step) for step in setup)
    for shard, name in gate.SHARD_JOBS.items():
        job = dict(jobs[name])
        if shard in gate.BULK_COUNTS:
            assert job.pop("if") == "${{ !inputs.skip_bulk }}"
        suite = {key: value for key, value in job.pop("steps")[-1].items() if key != "name"}
        assert job == {"name": name, "runs-on": "ubuntu-latest",
                       "outputs": {"receipt": "${{ steps.suite.outputs.receipt }}"}}
        assert suite == {"id": "suite", "run": ci_shard.RUN, "env": {"PPDS_DIFF_REQUIRE": "1", SHARD_VARIABLE: shard}}
        assert jobs[name]["steps"][:-1] == setup
    assert not {"if", "continue-on-error"} & set(jobs[gate.WINDOWS_JOB])
    assert SHARD_VARIABLE not in json.dumps(jobs[gate.WINDOWS_JOB])

    complete = dict(jobs["python-complete"])
    checkout, check = complete.pop("steps")
    assert complete == {
        "name": "python-complete", "needs": [*gate.SHARD_JOBS.values(), gate.WINDOWS_JOB], "if": "always()",
        "runs-on": "ubuntu-latest", "timeout-minutes": 5,
        "outputs": {"evidence": "${{ steps.complete.outputs.evidence }}"}}
    assert checkout["uses"].startswith("actions/checkout@") and checkout["with"] == {"persist-credentials": False}
    assert check == {
        "name": "Require every selected shard", "id": "complete",
        "env": {"SHARD_NEEDS_JSON": "${{ toJSON(needs) }}", "SKIP_BULK": "${{ inputs.skip_bulk == true }}"},
        "run": "python3 scripts/ci/check_python_shards.py"}


def test_the_selector_and_the_gate_agree_on_the_shards():
    assert set(gate.SHARD_JOBS) == set(ci_shard.SHARDS)
    assert set(gate.BULK_COUNTS) == set(ci_shard.OWNED)


def test_the_workflow_runs_every_shard_under_the_gate():
    workflow_contract(load_workflow())


def job(workflow, name):
    return workflow["jobs"][name]


def suite(workflow, name):
    return job(workflow, name)["steps"][-1]


WEAKENED = {
    "missing-shard": lambda w: w["jobs"].pop("differential-shell"),
    "extra-job": lambda w: w["jobs"].update(extra={}),
    "conditional-ordinary": lambda w: job(w, "workflow-tests").update({"if": "${{ !inputs.skip_bulk }}"}),
    "bulk-never-runs": lambda w: job(w, "differential-args").update({"if": "false"}),
    "softened-shard": lambda w: job(w, "differential-args").update({"continue-on-error": True}),
    "softened-suite": lambda w: suite(w, "differential-shell").update({"continue-on-error": True}),
    "renamed-ordinary": lambda w: job(w, "workflow-tests").update(name="python"),
    "borrowed-receipt": lambda w: job(w, "differential-args")["outputs"].update(receipt="{}"),
    "same-shard-twice": lambda w: suite(w, "differential-shell")["env"].update({SHARD_VARIABLE: "args"}),
    "unsharded-env": lambda w: suite(w, "workflow-tests")["env"].pop(SHARD_VARIABLE),
    "oracles-may-skip": lambda w: suite(w, "differential-args")["env"].update(PPDS_DIFF_REQUIRE="0"),
    "smaller-corpus": lambda w: suite(w, "differential-shell")["env"].update(PPDS_DIFF_SIZE_SHELL="1"),
    "narrowed-suite": lambda w: suite(w, "workflow-tests").update(run="python -m pytest tests/ci -q"),
    "workflow-env": lambda w: w.update(env={"PPDS_DIFF_SIZE_SHELL": "1"}),
    "no-sdk": lambda w: job(w, "differential-args")["steps"].pop(2),
    "default-is-reduced": lambda w: w.get("on", w.get(True))["workflow_call"]["inputs"]["skip_bulk"].update(default=True),
    "manual-reduction": lambda w: w.get("on", w.get(True)).update(workflow_dispatch={"inputs": {"skip_bulk": {}}}),
    "conditional-windows": lambda w: job(w, "windows-tool-tests").update({"if": "false"}),
    "gate-can-be-skipped": lambda w: job(w, "python-complete").pop("if"),
    "gate-ignores-a-shard": lambda w: job(w, "python-complete")["needs"].remove("differential-shell"),
    "softened-gate": lambda w: job(w, "python-complete").update({"continue-on-error": True}),
    "fixed-evidence": lambda w: job(w, "python-complete")["outputs"].update(evidence="full"),
    "gate-does-nothing": lambda w: suite(w, "python-complete").update(run="true"),
}


@pytest.mark.parametrize("name", WEAKENED)
def test_a_weakened_workflow_breaks_the_contract(name):
    workflow = copy.deepcopy(load_workflow())
    WEAKENED[name](workflow)
    with pytest.raises((AssertionError, KeyError, ValueError)):
        workflow_contract(workflow)


def test_the_scheduled_run_checks_the_whole_suite_of_develop():
    workflow = yaml.safe_load((ROOT / ".github/workflows/develop-full-verification.yml").read_text(encoding="utf-8"))
    assert set(workflow.get("on", workflow.get(True))) == {"schedule"}
    assert not {"env", "defaults"} & set(workflow) and set(workflow["jobs"]) == {"full-python-suite"}
    steps = workflow["jobs"]["full-python-suite"]["steps"]
    assert not {"if", "continue-on-error"} & set(workflow["jobs"]["full-python-suite"])
    assert not any({"if", "continue-on-error"} & set(step) for step in steps)
    assert steps[0]["uses"].startswith("actions/checkout@")
    assert steps[0]["with"] == {"ref": "develop", "persist-credentials": False}
    assert steps[1:4] == load_workflow()["jobs"]["workflow-tests"]["steps"][1:4]
    assert steps[4]["env"] == {"PPDS_DIFF_REQUIRE": "1"}  # No shard and no smaller corpus.
    assert steps[4]["run"].splitlines()[-1] == ci_shard.RUN and len(steps) == 5
