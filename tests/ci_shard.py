"""Run one of three disjoint shards that together are the whole Python suite (CI only).

``PPDS_TEST_SHARD`` unset: this plugin is not loaded and the full suite runs. Set to ``args``,
``shell`` or ``rest``: the consumers of ``args_report``, the consumers of ``shell_report``, or every
other test. A new test therefore always belongs to exactly one shard.

A shard is refused (a usage error) unless the run is the CI command itself, without extra options
from the environment or the pytest configuration, no other hook changes the collected suite, and the
workflow runs all three shards under one gate (``workflow_problems``). A green shard that finished
every selected test writes a digest of the whole partition to ``GITHUB_OUTPUT``; the gate requires the
same digest from all three runners.

Loaded by ``tests/ci/conftest.py``. A run that never collects ``tests/ci`` is not split and leaves no
receipt, so the gate fails.
"""
from __future__ import annotations

import hashlib
import json
import os
from pathlib import Path

import pytest

REPO = Path(__file__).resolve().parent.parent
WORKFLOW = REPO / ".github" / "workflows" / "workflow-tests.yml"
VARIABLE = "PPDS_TEST_SHARD"
PYTEST_ARGS = ("tests/", "-q")
RUN = "python -m pytest tests/ -q"
# Shard -> the expensive fixture whose consumers it runs. "rest" takes every other test.
OWNED = {"args": "args_report", "shell": "shell_report"}
SHARDS = (*OWNED, "rest")

# The only accepted gate job. It carries the required check name.
GATE = {
    "name": "workflow-tests",
    "if": "always()",
    "needs": ["workflow-tests"],
    "runs-on": "ubuntu-latest",
    "timeout-minutes": 5,
    "steps": [{
        "name": "Require every shard",
        "env": {
            "SHARDS_RESULT": "${{ needs.workflow-tests.result }}",
            "SHARD_ARGS": "${{ needs.workflow-tests.outputs.args }}",
            "SHARD_SHELL": "${{ needs.workflow-tests.outputs.shell }}",
            "SHARD_REST": "${{ needs.workflow-tests.outputs.rest }}",
        },
        "run": (
            '[[ "$SHARDS_RESULT" == success ]] || { echo "::error::A Python shard did not succeed."; exit 1; }\n'
            '[[ "$SHARD_ARGS" =~ ^[0-9a-f]{64}$ ]] || { echo "::error::Shard args left no receipt."; exit 1; }\n'
            '[[ "$SHARD_SHELL" == "$SHARD_ARGS" && "$SHARD_REST" == "$SHARD_ARGS" ]] || '
            '{ echo "::error::The shards did not split the same suite."; exit 1; }\n'
        ),
    }],
}


def workflow_problems(workflow: dict) -> list:
    """The parts of the shard contract that a parsed workflow-tests.yml breaks (empty: it holds)."""
    jobs = workflow.get("jobs") or {}
    job = jobs.get("workflow-tests") or {}
    steps = job.get("steps") or []
    position = next((i for i, step in enumerate(steps) if step.get("run") == RUN), -1)
    suite = {k: v for k, v in steps[position].items() if k != "name"} if position >= 0 else {}
    uses = [str(step.get("uses", "")) for step in steps]
    checkout = next((i for i, use in enumerate(uses) if use.startswith("actions/checkout@")), -1)
    sdk = next((i for i, step in enumerate(steps) if uses[i].startswith("actions/setup-dotnet@")
                and step.get("with") == {"global-json-file": "global.json"}), -1)
    contract = {
        "the workflow sets no env or defaults": not {"env", "defaults"} & set(workflow),
        "job workflow-tests has only the reviewed keys":
            set(job) == {"name", "runs-on", "strategy", "outputs", "steps"},
        "the shards run on Ubuntu": job.get("runs-on") == "ubuntu-latest",
        "checkout, then the SDK that global.json pins, come before the suite":
            -1 < checkout < sdk < position,
        "a shard does not carry the required check name":
            job.get("name") == "workflow-tests (${{ matrix.shard }})",
        "the matrix is exactly the three shards, without fail-fast":
            job.get("strategy") == {"fail-fast": False, "matrix": {"shard": list(SHARDS)}},
        "each shard has its own output":
            job.get("outputs") == {s: "${{ steps.suite.outputs.shard_" + s + " }}" for s in SHARDS},
        "the suite step runs the exact command with the exact environment":
            suite == {"id": "suite", "run": RUN,
                      "env": {"PPDS_DIFF_REQUIRE": "1", VARIABLE: "${{ matrix.shard }}"}},
        "no step up to the suite is conditional or allowed to fail":
            not any({"if", "continue-on-error"} & set(step) for step in steps[:position + 1]),
        f"{VARIABLE} is set in one place only": json.dumps(workflow).count(VARIABLE) == 1,
        "job python-complete is exactly the reviewed gate": jobs.get("python-complete") == GATE,
    }
    return [rule for rule, holds in contract.items() if not holds]


def shard_of(item) -> str:
    """The one shard a test belongs to: by the fixtures it needs, directly or through another fixture,
    or by a parameter naming a fixture it asks for with ``request.getfixturevalue``."""
    names = set(getattr(item, "fixturenames", ()))
    callspec = getattr(item, "callspec", None)
    if callspec is not None:
        names.update(value for value in callspec.params.values() if isinstance(value, str))
    owners = [shard for shard, fixture in OWNED.items() if fixture in names]
    if len(owners) > 1:
        raise pytest.UsageError(f"{item.nodeid} needs the fixtures of several shards: {owners}")
    return owners[0] if owners else "rest"


def _refusal(requested, config) -> str:
    """Why this run may not be a shard, or an empty string."""
    if requested not in SHARDS:
        return f"unknown shard {requested!r}, expected one of {SHARDS}"
    args = tuple(config.invocation_params.args)
    if (args not in (PYTEST_ARGS, (*PYTEST_ARGS, "--collect-only"))
            or os.environ.get("PYTEST_ADDOPTS") or config.getini("addopts")
            or Path(config.invocation_params.dir).resolve() != REPO):
        return (f"a shard is only for `{RUN}` at the repository root, without PYTEST_ADDOPTS and "
                "without addopts in the pytest configuration")
    if os.environ.get("PPDS_DIFF_REQUIRE") != "1":
        return "a shard needs PPDS_DIFF_REQUIRE=1"
    import yaml
    broken = workflow_problems(yaml.safe_load(WORKFLOW.read_text(encoding="utf-8")))
    return f"{WORKFLOW.name} breaks the shard contract: {'; '.join(broken)}" if broken else ""


def _say(config, line: str) -> None:
    terminal = config.pluginmanager.get_plugin("terminalreporter")
    if terminal is not None:
        terminal.write_line(line)


def register(config) -> None:
    """Make this pytest run the shard that the environment names.

    The variable is removed at once, so no process and no nested pytest run that a test starts
    inherits it. The plugin name makes a second registration in the same run an error.
    """
    config.pluginmanager.register(Shard(os.environ.pop(VARIABLE)), "ci-shard")


class Shard:
    """The plugin of one sharded pytest run. All state is here, so it belongs to that run only."""

    def __init__(self, requested: str):
        self.requested = requested
        self.selected: list = []  # ids of the tests this shard has to run
        self.finished: list = []  # ids of the tests that ran to the end of their teardown
        self.digest = ""  # of the whole partition

    @pytest.hookimpl(wrapper=True, tryfirst=True)
    def pytest_collection_modifyitems(self, config, items):
        """Split the suite after all other hooks, and refuse it when one of them changed it."""
        refusal = _refusal(self.requested, config)
        if refusal:
            raise pytest.UsageError(f"{VARIABLE}: {refusal}")
        collected = sorted(item.nodeid for item in items)
        result = yield
        if sorted(item.nodeid for item in items) != collected:
            raise pytest.UsageError(f"{VARIABLE}: another hook changed the collected suite")
        if len(set(collected)) != len(collected):
            raise pytest.UsageError(f"{VARIABLE}: the collected suite has duplicate test ids")
        split = [(shard_of(item), item) for item in items]
        counts = {shard: sum(owner == shard for owner, _ in split) for shard in SHARDS}
        if not all(counts.values()):
            raise pytest.UsageError(f"{VARIABLE}: empty shard in {counts}")
        partition = "\n".join(sorted(f"{owner}\t{item.nodeid}" for owner, item in split))
        self.digest = hashlib.sha256(partition.encode("utf-8", "backslashreplace")).hexdigest()
        items[:] = [item for owner, item in split if owner == self.requested]
        self.selected = [item.nodeid for item in items]
        config.hook.pytest_deselected(items=[item for owner, item in split if owner != self.requested])
        _say(config, f"shard {self.requested}: {len(items)} of {len(split)} tests {counts} "
                     f"partition {self.digest}")
        return result

    @pytest.hookimpl(tryfirst=True)
    def pytest_fixture_setup(self, fixturedef):
        """Fail a consumer that ``shard_of`` could not see, instead of running the oracle in a wrong shard."""
        name = fixturedef.argname
        if name in OWNED.values() and OWNED.get(self.requested) != name:
            pytest.fail(f"{name} was requested in shard {self.requested}: name it as a fixture argument or "
                        "as a test parameter so that tests/ci_shard.py can place this test", pytrace=False)

    def pytest_runtest_logreport(self, report):
        if report.when == "teardown":
            self.finished.append(report.nodeid)

    @pytest.hookimpl(trylast=True)
    def pytest_sessionfinish(self, session):
        """Write the receipt of a green shard, or fail it when it did not finish exactly its selection
        (for example after ``pytest.exit(returncode=0)``)."""
        if session.exitstatus != 0 or session.config.option.collectonly:
            return
        if not self.selected or sorted(self.finished) != sorted(self.selected):
            session.exitstatus = pytest.ExitCode.TESTS_FAILED
            _say(session.config, f"shard {self.requested}: the finished tests ({len(self.finished)}) "
                                 f"differ from the selected tests ({len(self.selected)})")
            return
        output = os.environ.get("GITHUB_OUTPUT")
        if output:
            with open(output, "a", encoding="utf-8") as stream:
                stream.write(f"shard_{self.requested}={self.digest}\n")
