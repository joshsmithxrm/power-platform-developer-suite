"""Fast tests of the bulk oracles' own checks: the early write-path notice and the hook-run counts.

They need no .NET SDK, no bash or pwsh, and start no hook: the parse helper, the shell lab and
``run_hooks`` are replaced, and the real ``run_argument_oracle`` / ``run_statement_oracle`` run on top.
"""
from __future__ import annotations

import os
import subprocess
import sys
import textwrap
from pathlib import Path
from types import SimpleNamespace

import pytest

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE))

import _harness  # noqa: E402
import _shells  # noqa: E402
import differential  # noqa: E402
import gen_args  # noqa: E402
import gen_shell  # noqa: E402
import test_hook_differential as suite  # noqa: E402

DELETE, SUBGRID = ["data", "delete"], ["forms", "add-subgrid"]
RAW = "zz-raw-argument"  # in every generated command line, so a leaked one is recognisable
JOBS_PER_INPUT = len(_harness.MODES) * len(_harness.TOOLS)


def _replace_slow_parts(monkeypatch, events: list, accepted: list, extra_results: int, extra_recorded: int) -> None:
    """``accepted``: the command paths whose vector the parser runs. ``extra_*``: how many more (or,
    negative, fewer) results are returned and runs are recorded than there are jobs."""
    oracle = SimpleNamespace(
        tree=lambda: [{"path": p, "has_action": True} for p in (DELETE, SUBGRID)],
        cli=lambda argv: {"path": argv[:2], "options": {}, "runs": argv[:2] in accepted},
        close=lambda: None)

    def run_hooks(sandbox, jobs, **_options):  # any keyword: the oracles may pass workers and the like
        events.append("hook batch")
        for _ in range(len(jobs) + extra_recorded):
            _harness._tally(2, "")
        return [_harness.HookResult(2, 0.0, "")] * (len(jobs) + extra_results)

    monkeypatch.setattr(differential, "Sandbox", lambda: SimpleNamespace(cleanup=lambda: None))
    monkeypatch.setattr(differential, "ParseOracle", lambda sandbox, **_options: oracle)
    monkeypatch.setattr(differential, "run_hooks", run_hooks)


def _run_args(monkeypatch, accepted=(DELETE, SUBGRID), extra_results=0, extra_recorded=0) -> tuple:
    events = []
    _replace_slow_parts(monkeypatch, events, list(accepted), extra_results, extra_recorded)
    monkeypatch.setattr(gen_args, "generate",
                        lambda *_: [gen_args.Case("ppds", [*p, RAW], "path") for p in (DELETE, SUBGRID)])
    return differential.run_argument_oracle(2, 1, confirm=False, notify=events.append), events


def _run_shell(monkeypatch, extra_results=0, extra_recorded=0) -> tuple:
    events = []
    _replace_slow_parts(monkeypatch, events, [], extra_results, extra_recorded)
    lab = SimpleNamespace(
        bin="", text_timeouts={"bash": set(), "pwsh": set()},
        run_all=lambda texts: ([[] for _ in texts], [[] for _ in texts]),
        integrity=lambda submitted: {"bash_outcomes": submitted, "pwsh_outcomes": submitted, "bash_timeouts": 0,
                                     "pwsh_timeouts": 0, "canary_failures": [], "canary_checks": 1})
    monkeypatch.setattr(_shells, "ShellLab", lambda sandbox: lab)
    monkeypatch.setattr(gen_shell, "generate",
                        lambda *_: [SimpleNamespace(text=f"echo {RAW}", recipe="fake", core="") for _ in range(2)])
    return differential.run_statement_oracle(2, 1), events


BOTH_ORACLES = pytest.mark.parametrize("run", [_run_args, _run_shell], ids=["args", "shell"])


def test_a_missing_write_path_is_named_before_the_hook_batch_and_the_run_completes(monkeypatch):
    rep, events = _run_args(monkeypatch, accepted=[DELETE])
    assert len(events) == 2 and events[1] == "hook batch", events
    notice = events[0]
    assert "1 of 2 write paths" in notice and "not judged: forms add-subgrid" in notice, notice
    assert "data delete" not in notice and RAW not in notice, notice
    # Nothing is cut short, and the final verdict is still the coverage test's, on the same record.
    assert rep["cases"] == 2 and rep["hook_runs"] == rep["hook_exits"]["runs"] == 2 * JOBS_PER_INPUT, rep
    integ = rep["integrity"]
    assert (integ["write_paths"], integ["write_paths_judged"]) == (2, 1), integ
    assert integ["write_paths_not_judged"] == ["forms add-subgrid"] and integ["ok"], integ
    with pytest.raises(AssertionError, match="forms add-subgrid"):
        suite.test_argument_oracle_judges_every_write_path_as_a_write(rep)


def test_full_write_path_coverage_gives_no_notice(monkeypatch):
    rep, events = _run_args(monkeypatch)
    assert events == ["hook batch"]
    suite.test_argument_oracle_judges_every_write_path_as_a_write(rep)


def test_the_default_notice_goes_to_stderr(capsys):
    differential._notify_stderr("notice")
    out, err = capsys.readouterr()
    assert (out, err) == ("", "notice\n")


def test_the_notice_reaches_the_pytest_log_at_once_despite_capture(tmp_path):
    """A real pytest run with default capture, using the suite's own ``args_report`` fixture. The run is
    killed right after the notice: whatever is in its output was written then, not in a final summary."""
    probe = tmp_path / "test_probe.py"
    probe.write_text(textwrap.dedent(f"""\
        import os
        import sys
        sys.path.insert(0, {str(HERE)!r})
        import differential
        import test_hook_differential as suite
        from test_hook_differential import args_report

        def run(*args, notify, **kwargs):
            print("ordinary output", flush=True)
            notify("EARLY NOTICE")
            os._exit(3)

        suite.build_oracle = lambda: None
        differential.run_argument_oracle = run

        def test_probe(args_report):
            pass
        """), encoding="utf-8")
    env = {k: v for k, v in os.environ.items() if k != "PYTEST_ADDOPTS"}
    r = subprocess.run([sys.executable, "-m", "pytest", "-q", "-p", "no:cacheprovider", str(probe)],
                       cwd=str(tmp_path), env=env, capture_output=True, text=True, timeout=120)
    assert r.returncode == 3, r.stdout + r.stderr
    assert "EARLY NOTICE" in r.stderr.splitlines(), r.stderr
    assert "ordinary output" not in r.stdout + r.stderr  # capture was on


@BOTH_ORACLES
def test_one_result_and_one_recorded_run_per_job_is_accepted(monkeypatch, run):
    rep, _ = run(monkeypatch)
    assert rep["hook_runs"] == rep["hook_exits"]["runs"] == 2 * JOBS_PER_INPUT, rep
    assert rep["integrity"]["ok"], rep["integrity"]["problems"]


@BOTH_ORACLES
@pytest.mark.parametrize("extra", [-1, 1], ids=["missing", "extra"])
def test_a_missing_or_extra_hook_result_stops_the_judging(monkeypatch, run, extra):
    jobs = 2 * JOBS_PER_INPUT
    with pytest.raises(differential.HookRunMismatch, match=f"^{jobs + extra} hook results for {jobs} jobs") as caught:
        run(monkeypatch, extra_results=extra)
    assert RAW not in str(caught.value)


@BOTH_ORACLES
@pytest.mark.parametrize("extra", [-1, 1], ids=["too-few", "too-many"])
def test_a_wrong_recorded_run_count_fails_integrity(monkeypatch, run, extra):
    rep, _ = run(monkeypatch, extra_recorded=extra)
    jobs = 2 * JOBS_PER_INPUT
    assert not rep["integrity"]["ok"]
    assert rep["integrity"]["problems"] == [f"{jobs + extra} recorded hook runs for {jobs} jobs"]
    assert rep["hook_runs"] == jobs and rep["hook_exits"]["runs"] == jobs + extra, rep
