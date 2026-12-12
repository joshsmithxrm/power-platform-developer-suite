"""Tests for the opt-in CI timing observer (``tests/ppds_pytest_timing.py``).

Behaviour is checked through small throwaway suites run in subprocesses with
the real conftest and observer. The child environment is rebuilt each time, so
these tests behave the same when the outer run is itself being observed.

The file name keeps these tests out of automatic collection on purpose: they
would add cases and subprocesses to the very suite being measured. Run them
explicitly, on Linux for full coverage:

    python -m pytest tests/ci/verify_pytest_timing.py -q
"""
from __future__ import annotations

import os
import re
import shutil
import subprocess
import sys
from collections import Counter
from itertools import product
from pathlib import Path
from types import SimpleNamespace

import pytest

import ppds_pytest_timing as timing

TESTS = Path(__file__).resolve().parent.parent
PYTEST = (sys.executable, "-m", "pytest")
OPT_IN = (*PYTEST, "tests/", "-q")
SECRET = "hunter2"
# Statements an observer operation may fail with; pytest's are not Exceptions.
FAULTS = (
    "raise RuntimeError('hunter2')",
    "pytest.fail('hunter2')",
    "pytest.skip('hunter2')",
    "pytest.xfail('hunter2')",
)

linux_only = pytest.mark.skipif(
    not sys.platform.startswith("linux"), reason="the observer only activates on Linux"
)

MIXED = '''
import pytest

@pytest.fixture
def broken():
    raise RuntimeError("hunter2 fixture")

@pytest.fixture
def broken_teardown():
    yield
    raise RuntimeError("hunter2 teardown")

@pytest.mark.parametrize("value", ["hunter2", "x" * 5000])
def test_pass(value):
    print("hunter2 output")

def test_fail():
    assert "hunter2" == "other"

@pytest.mark.skip(reason="hunter2 mark")
def test_skip_mark():
    pass

def test_skip_call():
    pytest.skip("hunter2 call")

@pytest.mark.xfail(reason="hunter2 xfail")
def test_xfail():
    assert False

def test_error(broken):
    pass

def test_teardown_error(broken_teardown):
    pass
'''

SUBTESTS = '''
import unittest

def test_native(subtests):
    for index in range(3):
        with subtests.test("hunter2", index=index):
            assert index != 1

class CaseTest(unittest.TestCase):
    def test_unit(self):
        for index in range(4):
            with self.subTest("hunter2", index=index):
                pass
'''

UNITTEST_SUBTESTS = '''
import unittest

class CaseTest(unittest.TestCase):
    def test_unit(self):
        for index in range(3):
            with self.subTest("hunter2", index=index):
                if index == 0:
                    self.skipTest("hunter2")
                self.assertNotEqual(index, 1)
'''

TWO_TESTS = '''
def test_first():
    pass

def test_second():
    pass
'''

DESELECT = '''
def pytest_collection_modifyitems(config, items):
    dropped = items.pop()
    {notify}
'''

DIFFERENTIAL = '''
import time
import pytest

@pytest.fixture(scope="module")
def args_report():
    time.sleep(0.02)
    return "hunter2"

@pytest.fixture(scope="module")
def shell_report(request):
    return request.getfixturevalue("args_report")

@pytest.fixture(scope="module")
def raw_report():
    raise RuntimeError("hunter2")

@pytest.fixture
def hunter2_fixture():
    return 1

def test_shell(shell_report):
    pass

def test_args(args_report):
    pass

def test_raw(raw_report):
    pass

def test_other(hunter2_fixture):
    pass
'''

SAME_NAME_ELSEWHERE = '''
import pytest

@pytest.fixture
def args_report():
    return 1

def test_unrelated(args_report):
    pass
'''

NESTED = '''
import shutil
import subprocess
import sys
from pathlib import Path

import pytest

HERE = Path(__file__).resolve().parent

@pytest.fixture
def inner(tmp_path):
    tests = tmp_path / "tests"
    tests.mkdir()
    for name in ("conftest.py", "ppds_pytest_timing.py"):
        shutil.copy(HERE / name, tests / name)
    (tests / "test_inner.py").write_text("def test_inner(): pass")
    (tmp_path / "pytest.ini").write_text("[pytest]")
    return tmp_path

def test_subprocess(inner):
    command = [sys.executable, "-m", "pytest", "tests/", "-q"]
    done = subprocess.run(command, cwd=inner, capture_output=True, text=True)
    assert done.returncode == 0
    assert "1 passed" in done.stdout
    assert "ppdst" not in done.stdout

def test_in_process(inner, monkeypatch, capsys):
    monkeypatch.chdir(inner)
    assert pytest.main(["tests/", "-q"]) == 0
    output = capsys.readouterr().out
    assert "1 passed" in output
    assert "ppdst" not in output
'''

REPEATED_SKIPS = '''
import pytest

@pytest.fixture
def skip_teardown():
    yield
    pytest.skip("hunter2 teardown")

@pytest.fixture
def skip_setup(skip_teardown):
    pytest.skip("hunter2 setup")

def test_setup(skip_setup):
    pass

def test_call(skip_teardown):
    pytest.skip("hunter2 call")

@pytest.mark.xfail(reason="hunter2 xfail")
def test_xfail(skip_teardown):
    assert False
'''

UNCOUNTED_SKIP = '''
import pytest
import ppds_pytest_timing

ppds_pytest_timing.SKIP_KINDS = ("setup", "teardown", "xfail")

def test_skip():
    pytest.skip("hunter2")
'''

SABOTAGE = '''
import pytest
import ppds_pytest_timing

def boom(*args):
    {fault}

ppds_pytest_timing.{target} = boom

@pytest.fixture
def broken():
    raise ValueError("fixture failure")

@pytest.fixture
def working():
    return 42

def test_working(working):
    assert working == 42

def test_pass():
    pass

def test_error(broken):
    pass
'''

OVER_BUDGET = '''
import pytest
import ppds_pytest_timing

ppds_pytest_timing.MAX_REPORT_BYTES = 2000

@pytest.mark.parametrize("value", range(100))
def test_many(value):
    pass
'''


# Runs the suite in-process with one activation step broken.
ACTIVATION_DRIVER = '''
import os
import pytest

FAULT = {fault!r}
SENTINEL = {sentinel!r}
NAME = "ppds-timing-observer"
Environ = type(os.environ)
Manager = pytest.PytestPluginManager
set_item = Environ.__setitem__
register = Manager.register
unregister = Manager.unregister
writes = []

def faulty_set_item(self, key, value):
    if key == SENTINEL:
        writes.append(value)
        if FAULT == "write-always-raises":
            raise OSError("hunter2")
        if FAULT == "write-always-ignored":
            return
        if len(writes) == 1 and FAULT == "write-raises":
            raise OSError("hunter2")
        if len(writes) == 1 and FAULT == "write-ignored":
            return
    set_item(self, key, value)

def faulty_register(self, plugin, name=None):
    if name == NAME and FAULT == "register-before-add":
        raise RuntimeError("hunter2")
    result = register(self, plugin, name)
    if name == NAME and FAULT in ("register-after-add", "unregister"):
        raise RuntimeError("hunter2")
    return result

def faulty_unregister(self, plugin=None, name=None):
    if FAULT == "unregister" and self.get_name(plugin) == NAME:
        raise RuntimeError("hunter2")
    return unregister(self, plugin, name)

Environ.__setitem__ = faulty_set_item
Manager.register = faulty_register
Manager.unregister = faulty_unregister
code = pytest.main(["tests/", "-q"])
print("sentinel left:", SENTINEL in os.environ)
raise SystemExit(int(code))
'''


def make_suite(root, files):
    tests = root / "tests"
    tests.mkdir()
    (root / "tmp").mkdir()
    (root / "pytest.ini").write_text("[pytest]\n", encoding="utf-8")
    for name in ("conftest.py", "ppds_pytest_timing.py"):
        shutil.copy(TESTS / name, tests / name)
    for name, source in files.items():
        path = tests / name
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_text(source, encoding="utf-8")
    return root


def run(root, command=OPT_IN, **overrides):
    env = {
        key: value
        for key, value in os.environ.items()
        if not key.startswith(("PYTEST_", "GITHUB_", "PPDS_"))
    }
    env.update(timing.REQUIRED_ENV)
    env.update(PYTEST_DISABLE_PLUGIN_AUTOLOAD="1", TMPDIR=str(root / "tmp"))
    env.update(overrides)
    return subprocess.run(
        command, cwd=root, env=env, capture_output=True, text=True, timeout=120
    )


def report_lines(result):
    return [line for line in result.stdout.splitlines() if line.startswith("ppdst ")]


def rows(result, kind):
    cells = [line.split()[1:] for line in report_lines(result)]
    return [row[1:] for row in cells if row[0] == kind]


def pairs(result, kind):
    (row,) = rows(result, kind)
    return dict(cell.split("=") for cell in row)


def visible(result):
    """Everything pytest itself reported, with elapsed times removed."""
    lines = [
        re.sub(r" in \d+\.\d+s.*", "", line)
        for line in result.stdout.splitlines()
        if line.strip() and not line.startswith("ppdst ")
    ]
    return result.returncode, lines


def assert_private(result):
    text = "\n".join(report_lines(result))
    assert text.isascii()
    assert SECRET not in text
    assert "test_" not in text
    assert ".py" not in text
    assert max(map(len, text.splitlines())) < 200


@pytest.mark.parametrize(
    ("platform", "changes", "args", "expected"),
    [
        ("linux", {}, ("tests/", "-q"), True),
        ("linux", {}, ["tests/", "-q"], True),
        ("win32", {}, ("tests/", "-q"), False),
        ("darwin", {}, ("tests/", "-q"), False),
        ("linux", {"GITHUB_ACTIONS": "false"}, ("tests/", "-q"), False),
        ("linux", {"GITHUB_JOB": "build"}, ("tests/", "-q"), False),
        ("linux", {"PPDS_DIFF_REQUIRE": "0"}, ("tests/", "-q"), False),
        ("linux", {timing.SENTINEL: "1"}, ("tests/", "-q"), False),
        ("linux", {"PYTEST_CURRENT_TEST": ""}, ("tests/", "-q"), False),
        ("linux", {"PYTEST_CURRENT_TEST": "x (call)"}, ("tests/", "-q"), False),
        ("linux", {"PYTEST_ADDOPTS": ""}, ("tests/", "-q"), True),
        ("linux", {"PYTEST_ADDOPTS": "-k smoke"}, ("tests/", "-q"), False),
        ("linux", {}, ("tests", "-q"), False),
        ("linux", {}, ("tests/",), False),
        ("linux", {}, ("-q", "tests/"), False),
        ("linux", {}, ("tests/", "-q", "-x"), False),
    ],
)
def test_opt_in_predicate(platform, changes, args, expected):
    env = {**timing.REQUIRED_ENV, **changes}
    assert timing.should_observe(env, platform, args) is expected


@pytest.mark.parametrize("missing", sorted(timing.REQUIRED_ENV))
def test_every_signal_is_required(missing):
    env = {key: value for key, value in timing.REQUIRED_ENV.items() if key != missing}
    assert not timing.should_observe(env, "linux", timing.REQUIRED_ARGS)


@linux_only
def test_mixed_outcomes_reconcile_without_changing_the_run(tmp_path):
    root = make_suite(tmp_path, {"test_mixed.py": MIXED})
    observed = run(root)
    plain = run(root, GITHUB_JOB="other")

    assert report_lines(plain) == []
    assert visible(observed) == visible(plain)
    assert observed.returncode == 1
    assert pairs(observed, "end") == {"status": "complete", "reasons": "none"}
    assert_private(observed)

    counts = pairs(observed, "P")
    expected = {"passed": 3, "failed": 1, "skipped": 2, "xfailed": 1, "error": 2}
    assert {key: int(counts[key]) for key in expected} == expected
    skips = pairs(observed, "K")
    assert skips == {"setup": "1", "call": "1", "teardown": "0", "xfail": "1"}

    nodes = rows(observed, "N")
    assert len(nodes) == 8
    assert all(re.fullmatch(r"[0-9a-f]{12}", cell) for row in nodes for cell in row[:2])
    assert sorted(row[2] for row in nodes) == sorted(
        ["passed"] * 2 + ["failed"] + ["skipped"] * 2 + ["xfailed"] + ["error"] * 2
    )
    (module,) = rows(observed, "M")
    totals = pairs(observed, "T")
    for index, phase in enumerate(timing.PHASES):
        node_sum = sum(int(row[4 + index]) for row in nodes)
        assert node_sum == int(module[3 + index]) == int(totals[phase])


@linux_only
@pytest.mark.skipif(not timing.BUILTIN_SUBTESTS, reason="needs built-in subtests")
def test_subtests_are_counted_but_not_timed_as_phases(tmp_path):
    result = run(make_suite(tmp_path, {"test_subs.py": SUBTESTS}))

    assert result.returncode == 1
    assert pairs(result, "end")["status"] == "complete"
    nodes = {row[2]: row[-3:] for row in rows(result, "N")}
    assert nodes == {"failed": ["2", "1", "0"], "passed": ["4", "0", "0"]}
    assert pairs(result, "S") == {"passed": "6", "failed": "1", "skipped": "0"}
    assert pairs(result, "P")["subtests"] == "7"
    assert pairs(result, "T")["nodes"] == "2"
    assert_private(result)


@linux_only
def test_known_fixtures_are_attributed_separately_from_the_rest(tmp_path):
    files = {
        "hooks/differential/test_hook_differential.py": DIFFERENTIAL,
        "test_elsewhere.py": SAME_NAME_ELSEWHERE,
    }
    result = run(make_suite(tmp_path, files))

    assert result.returncode == 1
    assert pairs(result, "end")["status"] == "complete"
    fixtures = {row[0]: [int(cell) for cell in row[1:]] for row in rows(result, "F")}
    assert set(fixtures) == {*timing.KNOWN_FIXTURES, "rest"}
    args, shell = fixtures["args_report"], fixtures["shell_report"]
    assert args[0] == shell[0] == fixtures["raw_report"][0] == 1
    assert args[2] >= 15_000
    assert shell[2] == shell[1] - args[1]
    assert fixtures["timing_report"] == fixtures["ordinary_report"] == [0, 0, 0]
    assert fixtures["rest"][0] == 2
    assert len(rows(result, "O")) == 2
    exclusive = sum(values[2] for values in fixtures.values())
    assert int(pairs(result, "T")["fixtures"]) == exclusive
    assert sorted(row[1] for row in rows(result, "M")) == ["-", "differential"]
    assert_private(result)


@linux_only
def test_nested_runs_stay_silent(tmp_path):
    result = run(make_suite(tmp_path, {"test_nested.py": NESTED}))

    assert result.returncode == 0, result.stdout
    assert len(rows(result, "begin")) == len(rows(result, "end")) == 1
    assert pairs(result, "T")["nodes"] == "2"


@linux_only
def test_nested_runs_of_an_unobserved_parent_stay_silent(tmp_path):
    root = make_suite(tmp_path, {"test_nested.py": NESTED})
    command = (*PYTEST, "tests", "-q")
    result = run(root, command=command)

    assert visible(result) == visible(run(root, command=command, GITHUB_JOB="other"))
    assert result.returncode == 0, result.stdout
    assert "2 passed" in result.stdout
    assert report_lines(result) == []


@linux_only
@pytest.mark.parametrize(
    ("statement", "tail", "reports"),
    [
        # The control shows that only the original arguments make the difference.
        ("pass", ("tests/", "-q"), 1),
        ("pass", (), 0),
        ("pass", ("tests", "-q"), 0),
        ("pass", ("tests/", "-q", "-x"), 0),
        ("del sys.orig_argv", ("tests/", "-q"), 0),
    ],
)
def test_original_arguments_must_match(tmp_path, statement, tail, reports):
    driver = (
        "import sys, pytest\n"
        f"{statement}\n"
        "raise SystemExit(int(pytest.main(['tests/', '-q'])))\n"
    )
    root = make_suite(tmp_path, {"test_ok.py": "def test_ok(): pass\n"})
    result = run(root, command=(sys.executable, "-c", driver, *tail))

    assert result.returncode == 0
    assert "1 passed" in result.stdout
    assert len(rows(result, "begin")) == len(rows(result, "end")) == reports


@linux_only
@pytest.mark.parametrize("value", ["", "tests/test_outer.py::test_outer (call)"])
def test_inherited_pytest_context_is_not_observed(tmp_path, value):
    root = make_suite(tmp_path, {"test_ok.py": "def test_ok(): pass\n"})
    result = run(root, PYTEST_CURRENT_TEST=value)

    assert result.returncode == 0
    assert "1 passed" in result.stdout
    assert report_lines(result) == []


@linux_only
def test_sentinel_is_set_for_the_run_and_then_removed(tmp_path):
    check = f"import os\ndef test_set(): assert os.environ[{timing.SENTINEL!r}] == '1'\n"
    driver = (
        "import os, pytest\n"
        "code = pytest.main(['tests/', '-q'])\n"
        f"print('exit', int(code), 'left', {timing.SENTINEL!r} in os.environ)\n"
    )
    root = make_suite(tmp_path, {"test_sentinel.py": check})
    result = run(root, command=(sys.executable, "-c", driver, *timing.REQUIRED_ARGS))

    assert "exit 0 left False" in result.stdout
    assert pairs(result, "end")["status"] == "complete"


@linux_only
@pytest.mark.parametrize(
    ("target", "fault"),
    [
        *product(
            [
                "Observer._record_report",
                "Observer.render",
                "Observer._set_module",
                # Before and after the fixture wrapper yields.
                "Observer._open_fixture",
                "Observer._record_fixture",
            ],
            FAULTS,
        ),
        # Breaks the clock itself, so the kind of fault makes no difference.
        ("time", FAULTS[0]),
    ],
)
def test_observer_failure_keeps_the_verdict(tmp_path, target, fault):
    source = SABOTAGE.format(target=target, fault=fault)
    root = make_suite(tmp_path, {"test_sabotage.py": source})
    observed = run(root)

    assert visible(observed) == visible(run(root, GITHUB_JOB="other"))
    assert observed.returncode == 1
    assert len(rows(observed, "begin")) == 1
    end = pairs(observed, "end")
    assert end["status"] == "disqualified"
    assert "observer-fault" in end["reasons"].split(",")
    assert_private(observed)


@linux_only
@pytest.mark.parametrize("fault", FAULTS)
@pytest.mark.parametrize(
    "prefix", ["", "def activate(config): "], ids=["import", "activate"]
)
def test_failed_activation_is_ignored(tmp_path, prefix, fault):
    files = {
        "ppds_pytest_timing.py": f"import pytest\n{prefix}{fault}\n",
        "test_ok.py": "def test_ok(): pass\n",
    }
    root = make_suite(tmp_path, files)
    result = run(root)

    assert visible(result) == visible(run(root, GITHUB_JOB="other"))
    assert result.returncode == 0
    assert "1 passed" in result.stdout
    assert report_lines(result) == []


@linux_only
@pytest.mark.parametrize("interrupt", ["KeyboardInterrupt", "SystemExit(1)"])
def test_interrupt_during_activation_stops_the_run(tmp_path, interrupt):
    files = {
        "ppds_pytest_timing.py": f"def activate(config): raise {interrupt}\n",
        "test_ok.py": "def test_ok(): pass\n",
    }
    result = run(make_suite(tmp_path, files))

    assert result.returncode != 0
    assert "1 passed" not in result.stdout


@pytest.mark.parametrize("interrupt", [KeyboardInterrupt, SystemExit])
def test_guard_lets_interrupts_through(interrupt):
    def stop():
        raise interrupt

    observer = timing.Observer()
    with pytest.raises(interrupt):
        observer._guard(stop)
    assert observer.faults == 0


@linux_only
def test_over_budget_report_is_reduced_and_disqualified(tmp_path):
    result = run(make_suite(tmp_path, {"test_budget.py": OVER_BUDGET}))

    assert result.returncode == 0
    end = pairs(result, "end")
    assert end == {"status": "disqualified", "reasons": "over-budget"}
    assert rows(result, "N") == []
    assert pairs(result, "T")["nodes"] == "100"
    assert sum(len(line) + 1 for line in report_lines(result)) <= 2000


@linux_only
def test_collection_error_is_disqualified(tmp_path):
    files = {
        "test_bad.py": "raise RuntimeError('hunter2')\n",
        "test_ok.py": "def test_ok(): pass\n",
    }
    result = run(make_suite(tmp_path, files))

    assert result.returncode == 2
    end = pairs(result, "end")
    assert end["status"] == "disqualified"
    assert {"abnormal-exit", "unfinished-nodes"} <= set(end["reasons"].split(","))
    assert pairs(result, "P")["collect-error"] == "1"
    assert_private(result)


@linux_only
def test_different_command_is_not_observed(tmp_path):
    root = make_suite(tmp_path, {"test_ok.py": "def test_ok(): pass\n"})
    result = run(root, command=(*PYTEST, "tests", "-q"))

    assert result.returncode == 0
    assert report_lines(result) == []


@linux_only
@pytest.mark.parametrize("fault", FAULTS)
def test_failing_fallback_report_keeps_the_verdict(tmp_path, fault):
    source = SABOTAGE.format(target="_document", fault=fault)
    root = make_suite(tmp_path, {"test_sabotage.py": source})
    observed = run(root)

    assert visible(observed) == visible(run(root, GITHUB_JOB="other"))
    assert observed.returncode == 1
    assert report_lines(observed) == []


@linux_only
@pytest.mark.parametrize("origin", ["environment", "config"])
def test_additional_options_are_not_observed(tmp_path, origin):
    root = make_suite(tmp_path, {"test_options.py": TWO_TESTS})
    overrides = {}
    if origin == "environment":
        overrides["PYTEST_ADDOPTS"] = "-k test_first"
    else:
        config = "[pytest]\naddopts = -k test_first\n"
        (root / "pytest.ini").write_text(config, encoding="utf-8")
    result = run(root, **overrides)

    assert result.returncode == 0
    assert "1 passed, 1 deselected" in result.stdout
    assert report_lines(result) == []


@linux_only
@pytest.mark.parametrize(
    "notify", ["config.hook.pytest_deselected(items=[dropped])", "pass"]
)
def test_hook_deselection_is_disqualified(tmp_path, notify):
    files = {
        "sub/conftest.py": DESELECT.format(notify=notify),
        "sub/test_select.py": TWO_TESTS,
    }
    root = make_suite(tmp_path, files)
    observed = run(root)

    assert visible(observed) == visible(run(root, GITHUB_JOB="other"))
    assert observed.returncode == 0
    assert "1 passed" in observed.stdout
    end = pairs(observed, "end")
    assert end == {"status": "disqualified", "reasons": "deselected"}


@linux_only
@pytest.mark.skipif(not timing.BUILTIN_SUBTESTS, reason="needs built-in subtests")
def test_unittest_subtest_skips_and_failures_stay_complete(tmp_path):
    root = make_suite(tmp_path, {"test_unit_subs.py": UNITTEST_SUBTESTS})
    observed = run(root)

    assert visible(observed) == visible(run(root, GITHUB_JOB="other"))
    assert observed.returncode == 1
    assert pairs(observed, "end") == {"status": "complete", "reasons": "none"}
    assert pairs(observed, "S") == {"passed": "1", "failed": "1", "skipped": "1"}
    assert_private(observed)


@linux_only
def test_every_skip_event_of_a_node_is_counted(tmp_path):
    root = make_suite(tmp_path, {"test_skips.py": REPEATED_SKIPS})
    observed = run(root)

    assert visible(observed) == visible(run(root, GITHUB_JOB="other"))
    assert observed.returncode == 0
    assert pairs(observed, "end") == {"status": "complete", "reasons": "none"}
    assert sorted(row[3] for row in rows(observed, "N")) == [
        "call+teardown",
        "setup+teardown",
        "xfail+teardown",
    ]
    skips = pairs(observed, "K")
    assert skips == {"setup": "1", "call": "1", "teardown": "3", "xfail": "1"}
    counts = pairs(observed, "P")
    assert (counts["skipped"], counts["xfailed"]) == ("5", "1")
    assert_private(observed)


@linux_only
def test_diverging_skip_categories_are_disqualified(tmp_path):
    result = run(make_suite(tmp_path, {"test_uncounted.py": UNCOUNTED_SKIP}))

    assert result.returncode == 0
    assert pairs(result, "P")["skipped"] == "1"
    end = pairs(result, "end")
    assert end == {"status": "disqualified", "reasons": "skip-mismatch"}


@linux_only
@pytest.mark.parametrize(
    ("fault", "statuses"),
    [
        ("none", ["status=complete"]),
        ("write-raises", []),
        ("write-ignored", []),
        # Both sentinel writes fail, so nested runs must be recognised without it.
        ("write-always-raises", []),
        ("write-always-ignored", []),
        ("register-before-add", []),
        ("register-after-add", []),
        # The observer cannot be removed, so its report must not be usable.
        ("unregister", ["status=disqualified"]),
    ],
)
def test_activation_fault_leaves_no_valid_report(tmp_path, fault, statuses):
    files = {
        "test_fail.py": "def test_fail(): assert False\n",
        # Passes only if the nested subprocess and in-process runs are silent.
        "test_nested.py": NESTED,
    }
    root = make_suite(tmp_path, files)
    driver = ACTIVATION_DRIVER.format(fault=fault, sentinel=timing.SENTINEL)
    command = (sys.executable, "-c", driver, *timing.REQUIRED_ARGS)
    observed = run(root, command=command)

    assert visible(observed) == visible(run(root, command=command, GITHUB_JOB="other"))
    assert observed.returncode == 1
    assert "1 failed, 2 passed" in observed.stdout
    assert "sentinel left: False" in observed.stdout
    assert [row[0] for row in rows(observed, "end")] == statuses
    assert len(rows(observed, "begin")) == len(statuses)


class SubtestReport(SimpleNamespace):
    """Recognised by the observer through its type name."""


SETUP, CALL, TEARDOWN = ((phase, "passed") for phase in timing.PHASES)
SUBTEST = ("subtest", "passed")


@pytest.mark.parametrize(
    ("reports", "valid"),
    [
        ([SETUP, CALL, TEARDOWN], True),
        ([SETUP, ("call", "failed"), TEARDOWN], True),
        ([SETUP, ("call", "skipped"), TEARDOWN], True),
        ([SETUP, CALL, ("teardown", "failed")], True),
        ([("setup", "skipped"), TEARDOWN], True),
        ([("setup", "failed"), TEARDOWN], True),
        ([SETUP, SUBTEST, SUBTEST, CALL, TEARDOWN], True),
        ([CALL, TEARDOWN], False),
        ([SETUP, TEARDOWN], False),
        ([SETUP, CALL], False),
        ([SETUP, SETUP, CALL, TEARDOWN], False),
        ([SETUP, CALL, CALL, TEARDOWN], False),
        ([SETUP, CALL, TEARDOWN, TEARDOWN], False),
        ([CALL, SETUP, TEARDOWN], False),
        ([("setup", "failed"), CALL, TEARDOWN], False),
        ([SETUP, SUBTEST, TEARDOWN], False),
        ([SUBTEST], False),
    ],
)
def test_phase_sequence_is_checked_without_durations(reports, valid):
    observer = timing.Observer()
    for when, outcome in reports:
        report_type = SimpleNamespace
        if when == "subtest":
            report_type, when = SubtestReport, "call"
        observer.pytest_runtest_logreport(
            report_type(
                nodeid="tests/test_x.py::test_x", when=when, outcome=outcome, duration=0
            )
        )

    reasons = observer._disqualifiers(Counter(), 0)
    assert observer.faults == 0
    assert ("phase-sequence" not in reasons) is valid
