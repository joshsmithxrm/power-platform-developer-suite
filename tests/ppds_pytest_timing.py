"""Timing observer for the outer ``workflow-tests`` CI pytest run.

``tests/conftest.py`` calls :func:`activate`; every other invocation is left
alone. The observer prints one bounded ASCII report in the terminal summary and
never changes outcomes: its own errors are swallowed, counted, and reported as
``status=disqualified``. A report without an ``end status=complete`` row must
not be used as evidence.

Nested runs are recognised by a process-wide latch, an inherited sentinel,
``PYTEST_CURRENT_TEST`` and the interpreter's original arguments. A subprocess
started during collection, when ``PYTEST_CURRENT_TEST`` is absent, relies on the
inherited sentinel. Its silence is therefore not guaranteed if the environment
is scrubbed, or if the parent was ineligible or could never write the sentinel.

Rows start with ``ppdst``; durations are integer microseconds:

* ``N`` node, ``M`` module: pytest's setup/call/teardown durations.
* ``F`` known fixtures versus ``rest``; ``O`` the slowest parts of ``rest``.
  Fixture time is already inside the phases, so never add it to them. Only the
  exclusive column is additive, because inclusive times may nest.
* ``S`` subtests, ``K`` skip events, ``T`` totals, ``P`` pytest's own counts.
  ``N`` lists all skip events of a node in order, for example ``call+teardown``.

Node, module and fixture names appear only as truncated SHA-256 digests, which
are stable between runs, or as the fixed labels below.
"""
from __future__ import annotations

import hashlib
import os
import sys
import time
from collections import Counter
from contextlib import suppress
from dataclasses import dataclass, field

import pytest

SENTINEL = "PPDS_PYTEST_TIMING_ACTIVE"
REQUIRED_ARGS = ("tests/", "-q")
REQUIRED_ENV = {
    "GITHUB_ACTIONS": "true",
    "GITHUB_JOB": "workflow-tests",
    "PPDS_DIFF_REQUIRE": "1",
}

# The contract is under 1,000,000 bytes; keep slack for terminal newlines.
MAX_REPORT_BYTES = 990_000
MAX_FIXTURE_ROWS = 100

DIFF_MODULE = "tests/hooks/differential/test_hook_differential.py"
KNOWN_FIXTURES = (
    "args_report",
    "shell_report",
    "timing_report",
    "raw_report",
    "ordinary_report",
)

PHASES = ("setup", "call", "teardown")
OUTCOMES = ("passed", "xpassed", "xfailed", "skipped", "failed", "error")
SEVERITY = ("unfinished", *OUTCOMES)
SKIP_KINDS = (*PHASES, "xfail")

# Since pytest 9, a passing test that contains failed subtests may count as
# failed. This depends on the kind of subtest, so pytest's verdict decides.
BUILTIN_SUBTESTS = getattr(pytest, "version_tuple", (0,)) >= (9,)

# pytest's outcomes are not Exceptions; xfail is a kind of fail.
SWALLOWED = (Exception, pytest.fail.Exception, pytest.skip.Exception)

# Keeps nested in-process runs silent, independently of the environment.
_latched = False


def should_observe(environ, platform, args, addopts=()):
    """Return whether this is the outer, dedicated CI invocation.

    ``args`` omits options added by the environment or the config file, so any
    such option is rejected separately. ``PYTEST_CURRENT_TEST``, even if empty,
    means that a test of another pytest run started this one.
    """
    return (
        platform.startswith("linux")
        and SENTINEL not in environ
        and "PYTEST_CURRENT_TEST" not in environ
        and all(environ.get(key) == value for key, value in REQUIRED_ENV.items())
        and tuple(args) == REQUIRED_ARGS
        and not environ.get("PYTEST_ADDOPTS", "").strip()
        and not addopts
    )


def _has_required_command():
    """Return whether this interpreter itself was started with the CI arguments.

    This rejects eligible in-process runs inside any other command.
    """
    command = getattr(sys, "orig_argv", ())
    return tuple(command[-len(REQUIRED_ARGS) :]) == REQUIRED_ARGS


def _mark_active():
    """Set the sentinel that nested runs inherit; return whether it took effect."""
    os.environ[SENTINEL] = "1"
    return os.environ.get(SENTINEL) == "1"


def _release():
    """Let later runs activate again, once the outer session is over."""
    global _latched
    # Activation requires the sentinel to be absent, so removal restores it.
    with suppress(*SWALLOWED):
        os.environ.pop(SENTINEL, None)
    _latched = False


def activate(config):
    """Register the observer if this run opted in and nested runs are silenced."""
    global _latched
    args = config.invocation_params.args
    if (
        _latched
        or not _has_required_command()
        or not should_observe(os.environ, sys.platform, args, config.getini("addopts"))
    ):
        return
    # Nested runs stay blocked until the session ends, even if a step below fails.
    _latched = True
    config.add_cleanup(_release)

    marked = False
    with suppress(*SWALLOWED):
        marked = _mark_active()
    if not marked:
        # This run stays unobserved; the retry only silences nested subprocesses.
        with suppress(*SWALLOWED):
            _mark_active()
        return

    observer = Observer()
    try:
        config.pluginmanager.register(observer, "ppds-timing-observer")
    except BaseException:
        # It may be partly registered. Should removal fail too, the fault
        # disqualifies its report. The caller decides what to swallow.
        observer.faults += 1
        with suppress(*SWALLOWED):
            config.pluginmanager.unregister(observer)
        raise


def _digest(text):
    return hashlib.sha256(text.encode("utf-8", "backslashreplace")).hexdigest()[:12]


def _module_path(nodeid):
    return nodeid.partition("::")[0]


def _is_subtest(report):
    # Matches pytest 9's SubtestReport and the pytest-subtests SubTestReport.
    return type(report).__name__.lower() == "subtestreport"


def _row(*cells):
    return " ".join(["ppdst", *map(str, cells)])


def _pairs(kind, values):
    return _row(kind, *(f"{key}={value}" for key, value in values.items()))


def _document(rows, reasons):
    status = "disqualified" if reasons else "complete"
    end = _row("end", f"status={status}", f"reasons={','.join(reasons) or 'none'}")
    return "\n".join([_row("begin", "v1", "unit=us"), *rows, end])


def _phase_sums(nodes):
    return [sum(node.times[index] for node in nodes) for index in range(len(PHASES))]


def _pytest_counts(stats):
    """Count the terminal reporter's own records, independently of the observer."""
    counts = Counter()
    for category, entries in stats.items():
        for entry in entries:
            when = getattr(entry, "when", None)
            if when == "collect":
                counts[f"collect-{category}"] += 1
            elif when in PHASES:
                counts["subtests" if _is_subtest(entry) else category] += 1
    return counts


@dataclass
class Node:
    module: str
    outcome: str = "unfinished"
    skips: list = field(default_factory=list)
    finished: bool = False
    phases: list = field(default_factory=list)
    times: list = field(default_factory=lambda: [0] * len(PHASES))
    subtests: dict = field(
        default_factory=lambda: {"passed": 0, "failed": 0, "skipped": 0}
    )

    def has_valid_phases(self):
        """Each phase is reported once, in order; only a passed setup has a call."""
        whens = tuple(when for when, _ in self.phases)
        if self.phases and self.phases[0] == ("setup", "passed"):
            return whens == PHASES
        return whens == ("setup", "teardown")


def _category(report):
    """Mirror pytest's terminal category; passing setup/teardown has none.

    Parents failed only by their subtests are handled when rendering.
    """
    if hasattr(report, "wasxfail") and report.outcome != "failed":
        return "xfailed" if report.outcome == "skipped" else "xpassed"
    if report.when != "call":
        return {"passed": "", "failed": "error", "skipped": "skipped"}[report.outcome]
    return report.outcome


class Observer:
    """Pytest plugin that records timings and prints the report once."""

    def __init__(self):
        self.started = time.perf_counter_ns()
        self.faults = 0
        self.session = None
        self.items = 0
        self.deselected = 0
        self.nodes = {}
        self.outcomes = Counter()
        # Each value is [count, inclusive, exclusive].
        self.fixtures = {label: [0, 0, 0] for label in (*KNOWN_FIXTURES, "rest")}
        self.rest = {}
        self._module = ""
        self._frames = []

    def _guard(self, action, *args):
        try:
            return action(*args)
        except SWALLOWED:
            self.faults += 1
            return None

    # Hooks

    def pytest_collection_finish(self, session):
        self.session = session

    def pytest_itemcollected(self):
        # Compared with the final count to catch items dropped without notice.
        self.items += 1

    def pytest_deselected(self, items):
        self._guard(self._record_deselected, items)

    def pytest_runtest_logstart(self, nodeid):
        self._guard(self._set_module, nodeid)

    def pytest_runtest_logreport(self, report):
        self._guard(self._record_report, report)

    @pytest.hookimpl(hookwrapper=True, tryfirst=True)
    def pytest_fixture_setup(self, fixturedef):
        # pytest has no "fixture set up" event, so this needs a wrapper. It never
        # reads or replaces the outcome, and pluggy re-raises fixture errors.
        # Everything around the single yield is guarded, so it is always reached.
        frame = self._guard(self._open_fixture)
        yield
        if frame is not None:
            self._guard(self._record_fixture, fixturedef, frame)

    def pytest_terminal_summary(self, terminalreporter, exitstatus):
        text = self._guard(self.render, terminalreporter, exitstatus)
        if text is None:
            text = self._guard(_document, [], ["observer-fault"])
        if text is not None:
            self._guard(terminalreporter.write_line, text)

    # Recording

    def _record_deselected(self, items):
        self.deselected += len(items)

    def _set_module(self, nodeid):
        self._module = _module_path(nodeid)

    def _open_fixture(self):
        frame = [time.perf_counter_ns(), 0]
        self._frames.append(frame)
        return frame

    def _record_report(self, report):
        node_id = _digest(report.nodeid)
        node = self.nodes.get(node_id)
        if node is None:
            node = self.nodes[node_id] = Node(_digest(_module_path(report.nodeid)))
        if _is_subtest(report):
            # The parent's call phase already contains the subtest's duration.
            node.subtests[report.outcome] += 1
            return
        node.phases.append((report.when, report.outcome))
        node.times[PHASES.index(report.when)] += max(0, round(report.duration * 1e6))
        node.finished = node.finished or report.when == "teardown"
        category = _category(report)
        if not category:
            return
        # index() rejects unknown categories, so only fixed words are printed.
        if SEVERITY.index(category) > SEVERITY.index(node.outcome):
            node.outcome = category
        self.outcomes[category] += 1
        if category == "skipped":
            node.skips.append(report.when)
        elif category == "xfailed":
            node.skips.append("xfail")

    def _record_fixture(self, fixturedef, frame):
        # Pop first, so a later error cannot leave a stale frame behind.
        self._frames.pop()
        inclusive = (time.perf_counter_ns() - frame[0]) // 1000
        exclusive = max(0, inclusive - frame[1])
        if self._frames:
            self._frames[-1][1] += inclusive
        name = fixturedef.argname
        if self._module == DIFF_MODULE and name in KNOWN_FIXTURES:
            targets = [self.fixtures[name]]
        else:
            key = (_digest(name), _digest(self._module))
            targets = [self.fixtures["rest"], self.rest.setdefault(key, [0, 0, 0])]
        for target in targets:
            target[0] += 1
            target[1] += inclusive
            target[2] += exclusive

    # Reporting

    def _adopt_subtest_failures(self, stats):
        """Recount passing parents that pytest itself filed under "failed".

        A parent without an observed failed subtest is left alone, so that an
        unexplained verdict still surfaces as a count mismatch.
        """
        if not BUILTIN_SUBTESTS:
            return
        for entry in stats.get("failed", ()):
            if getattr(entry, "when", None) != "call" or _is_subtest(entry):
                continue
            if entry.outcome != "passed":
                continue
            node = self.nodes.get(_digest(entry.nodeid))
            if node is None or not node.subtests["failed"]:
                continue
            self.outcomes[_category(entry)] -= 1
            self.outcomes["failed"] += 1
            # A teardown error still outranks the failure.
            node.outcome = max(node.outcome, "failed", key=SEVERITY.index)

    def render(self, terminalreporter, exitstatus):
        self._adopt_subtest_failures(terminalreporter.stats)
        counts = _pytest_counts(terminalreporter.stats)
        reasons = self._disqualifiers(counts, exitstatus)
        summary = self._summary_rows(counts)
        text = _document([*self._detail_rows(), *summary], reasons)
        if len(text) + 1 > MAX_REPORT_BYTES:
            text = _document(summary, [*reasons, "over-budget"])
        return text

    def _subtest_totals(self):
        totals = Counter()
        for node in self.nodes.values():
            totals.update(node.subtests)
        return totals

    def _skip_totals(self):
        events = Counter(kind for node in self.nodes.values() for kind in node.skips)
        return {kind: events[kind] for kind in SKIP_KINDS}

    def _disqualifiers(self, counts, exitstatus):
        finished = sum(node.finished for node in self.nodes.values())
        collected = getattr(self.session, "testscollected", -1)
        checks = {
            "observer-fault": self.faults > 0,
            "abnormal-exit": int(exitstatus) not in (0, 1),
            "deselected": self.deselected > 0 or self.items != collected,
            "unfinished-nodes": not finished == len(self.nodes) == collected,
            "phase-sequence": not all(
                node.has_valid_phases() for node in self.nodes.values()
            ),
            "count-mismatch": (
                any(counts[name] != self.outcomes[name] for name in OUTCOMES)
                or counts["subtests"] != sum(self._subtest_totals().values())
            ),
            "skip-mismatch": (
                sum(self._skip_totals().values())
                != counts["skipped"] + counts["xfailed"]
            ),
        }
        return [reason for reason, failed in checks.items() if failed]

    def _detail_rows(self):
        rows = [
            _row("#", "N node module outcome skip", *PHASES, "sub_pass sub_fail sub_skip")
        ]
        modules = {}
        for node_id, node in self.nodes.items():
            modules.setdefault(node.module, []).append(node)
            skip = "+".join(node.skips) or "-"
            cells = (node.module, node.outcome, skip, *node.times)
            rows.append(_row("N", node_id, *cells, *node.subtests.values()))

        rows.append(_row("#", "M module label nodes", *PHASES))
        known_module = _digest(DIFF_MODULE)
        for module, nodes in modules.items():
            label = "differential" if module == known_module else "-"
            rows.append(_row("M", module, label, len(nodes), *_phase_sums(nodes)))

        rows.append(_row("#", "O fixture module count inclusive exclusive"))
        slowest = sorted(self.rest.items(), key=lambda entry: -entry[1][2])
        for key, values in slowest[:MAX_FIXTURE_ROWS]:
            rows.append(_row("O", *key, *values))
        rows.append(_row("#", f"O omitted={max(0, len(slowest) - MAX_FIXTURE_ROWS)}"))
        return rows

    def _summary_rows(self, counts):
        nodes = self.nodes.values()
        totals = {
            "nodes": len(nodes),
            **dict(zip(PHASES, _phase_sums(nodes))),
            "fixtures": sum(values[2] for values in self.fixtures.values()),
            "wall": (time.perf_counter_ns() - self.started) // 1000,
        }
        pytest_keys = (*OUTCOMES, "subtests", "collect-skipped", "collect-error")
        return [
            _row("#", "F label count inclusive exclusive"),
            *(_row("F", label, *values) for label, values in self.fixtures.items()),
            _pairs("S", self._subtest_totals()),
            _pairs("K", self._skip_totals()),
            _pairs("T", totals),
            _pairs("P", {key: counts[key] for key in pytest_keys}),
        ]
