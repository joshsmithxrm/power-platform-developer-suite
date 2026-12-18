"""Run the two differential oracles against ``.claude/hooks/shakedown-safety.py``.

    python tests/hooks/differential/differential.py args  [--size N] [--seed S] [--cases DIR] [--json OUT]
    python tests/hooks/differential/differential.py shell [--size N] [--seed S] [--cases DIR] [--json OUT]

``args``  oracle 1, argument level: generated argument vectors, ground truth from the CLI's own parsers.
``shell`` oracle 2, statement level: generated command texts, ground truth from real bash and pwsh with
          stand-ins, then the argument level for what the stand-ins received.

The property, in every mode (see README.md): if the hook passes while a gate applies, ground truth must
say the invocation is harmless. Exit code 1 when a requirement-severity failure is found.
"""
from __future__ import annotations

import argparse
import collections
import os
import hashlib
import json
import random
import sys
import time
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))

from _harness import MODES, TOOLS, OracleUnavailable, ParseOracle, Sandbox, run_hooks, truth_mode, write_case  # noqa: E402
import _harness  # noqa: E402
import _truth  # noqa: E402
import findings  # noqa: E402

CI_SIZE_ARGS = 4500
CI_SIZE_SHELL = 700
LONG_SIZE_ARGS = 40000
LONG_SIZE_SHELL = 8000


# Limits on harness trouble. Above them a run fails, whatever the hook did (README, "Integrity").
MAX_TIMEOUT_SHARE = 0.01          # shell runs that hit their per-text timeout
MAX_UNCONFIRMED = 2               # pwsh-only failures that a fresh pwsh run did not reproduce
MAX_ORACLE_ERRORS = 0             # parse-oracle answers that are errors
MAX_DROPPED_RENDERINGS = 0        # oracle-1 failures whose shell rendering did not hold


def _integrity(problems: list, **counts) -> dict:
    return {"ok": not problems, "problems": problems, **counts}


def _shell_integrity(lab, submitted: int, unconfirmed: int = 0) -> list:
    info = lab.integrity(submitted)
    problems = []
    for sh in ("bash", "pwsh"):
        if info[f"{sh}_outcomes"] != submitted:
            problems.append(f"{sh}: {info[sh + '_outcomes']} recorded outcomes for {submitted} texts")
        if info[f"{sh}_timeouts"] > MAX_TIMEOUT_SHARE * max(submitted, 1):
            problems.append(f"{sh}: {info[sh + '_timeouts']} timeouts (limit {MAX_TIMEOUT_SHARE:.0%} of {submitted})")
    if info["canary_failures"]:
        problems.append(f"known-good texts recorded no start: {info['canary_failures']}")
    if info["canary_checks"] == 0:
        problems.append("no known-good text was checked")
    if unconfirmed > MAX_UNCONFIRMED:
        problems.append(f"{unconfirmed} pwsh-only failures not reproduced (limit {MAX_UNCONFIRMED})")
    return problems, info


class HookRunMismatch(RuntimeError):
    """The hook results cannot be paired with the jobs they answer, so nothing can be judged."""


def _require_one_result_per_job(jobs: int, results: int) -> None:
    """Results are paired with jobs by position. ``zip`` would silently leave jobs unjudged."""
    if results != jobs:
        raise HookRunMismatch(f"{results} hook results for {jobs} jobs: no result can be trusted to answer its job")


def _execution_problems(jobs: int) -> list:
    """Every job must have been one recorded hook run since the oracle started (``_with_exit_tally``
    resets the tally), so a batch that skips, repeats or reuses runs cannot pass as a full one."""
    recorded = _harness.exit_tally()["runs"]
    return [] if recorded == jobs else [f"{recorded} recorded hook runs for {jobs} jobs"]


def _notify_stderr(message: str) -> None:
    print(message, file=sys.stderr, flush=True)


def _write_path_coverage(tree, judged: set) -> dict:
    """Which write paths of the CLI have a vector judged a write in the shakedown."""
    expected = _truth.write_capable_paths(tree)
    return {"write_paths": len(expected), "write_paths_judged": len(expected & judged),
            "write_paths_not_judged": sorted(" ".join(p) for p in expected - judged)}


def _coverage_notice(coverage: dict) -> str:
    """Command paths only, never a generated command line."""
    missing = coverage["write_paths_not_judged"]
    return "\n".join([f"WRITE-PATH COVERAGE INCOMPLETE: {len(missing)} of {coverage['write_paths']} write paths have no "
                      "vector judged a write in the shakedown. The run continues; the full report follows."]
                     + [f"  not judged: {path}" for path in missing])


def _blocked(result) -> bool:
    return result.code == 2


def unjudged_passes(by_case: dict, timed_out: set) -> list:
    """Indexes of texts that timed out under a shell (no complete ground truth) and that the hook passed
    in some mode and tool. ``by_case`` maps (text index, mode) to {tool: HookResult}."""
    return sorted({i for (i, _mode), res in by_case.items()
                   if i in timed_out and any(not _blocked(r) for r in res.values())})


def _with_exit_tally(run):
    """Add ``hook_exits`` to an oracle's report: its hook runs, abnormal ends of the hook (a crash, a
    signal, a hang, exit 1) and how many of those let the command run. One that lets a command run is
    an integrity failure."""
    import functools

    @functools.wraps(run)
    def wrapped(*args, **kwargs):
        _harness.exit_tally(reset=True)
        rep = run(*args, **kwargs)
        tally = rep["hook_exits"] = _harness.exit_tally(reset=True)
        if tally["let_through"]:
            integ = rep.setdefault("integrity", {"ok": True, "problems": []})
            integ.setdefault("problems", []).append(
                f"{tally['let_through']} abnormal hook exits let the command run ({tally['by_reason']})")
            integ["ok"] = False
        return rep
    return wrapped


def _summarise(failures: list, strict: bool) -> dict:
    groups = collections.Counter()
    for f in failures:
        groups[(f["mode"], f["severity"], f["cause"], f.get("shape", f.get("recipe", "")))] += 1
    return {" | ".join(k): v for k, v in sorted(groups.items(), key=lambda kv: (-kv[1], kv[0]))}


def _case_name(prefix: str, f: dict) -> str:
    h = hashlib.sha1((f["tool"] + f["mode"] + f["command"]).encode("utf-8", "surrogatepass")).hexdigest()[:10]
    return f"{prefix}-{f['mode']}-{f['cause']}-{h}"


def _save_cases(failures: list, cases_dir, prefix: str, sandbox, per_group: int = 6) -> int:
    if not cases_dir:
        return 0
    cases_dir = Path(cases_dir)
    seen = collections.Counter()
    n = 0
    for f in failures:
        key = (f["mode"], f["cause"], f.get("shape", f.get("recipe", "")))
        if seen[key] >= per_group:
            continue
        seen[key] += 1
        write_case(cases_dir, _case_name(prefix, f), f["tool"], f["command"], f["mode"], sandbox,
                   {k: v for k, v in f.items() if k not in ("tool", "command", "mode")})
        n += 1
    return n


# --------------------------------------------------------------------------------------------
# Bulk hook runs
# --------------------------------------------------------------------------------------------

def _bulk_hook_workers() -> int | None:
    """Overlap launcher waits on small Linux runners, only for the two large reports.

    On CI's Python 3.11 the launcher's timed child.wait() polls with sleeps. One
    launcher per CPU leaves cores idle even with thousands of jobs waiting. Allow
    a second per CPU, adding no workers beyond eight. None keeps run_hooks' default.
    Never overlap the reports themselves: each resets the same exit tally.
    """
    cpus = os.cpu_count()
    if sys.platform != "linux" or cpus is None or not 2 <= cpus < 8:
        return None
    return min(8, 2 * cpus)


# --------------------------------------------------------------------------------------------
# Oracle 1
# --------------------------------------------------------------------------------------------

@_with_exit_tally
def run_argument_oracle(size: int = CI_SIZE_ARGS, seed: int = 1814, cases_dir=None, strict: bool = False,
                        confirm: bool = True, notify=_notify_stderr) -> dict:
    """``notify`` gets one message, before the hook runs, when a write path has no judged write."""
    import gen_args
    t0 = time.monotonic()
    sandbox = Sandbox()
    oracle = ParseOracle(sandbox, rebuild=os.environ.get('PPDS_DIFF_REBUILD') == '1')
    try:
        cases = gen_args.generate(oracle, size, seed)
        jobs, meta = [], []
        writes_judged, oracle_errors = set(), 0
        for ci, case in enumerate(cases):
            for mode in MODES:
                truth, harms = _truth.judge(oracle, case.program, case.argv, mode)
                oracle_errors += any(h.cause == "oracle-error" for h in harms)
                if mode == "shakedown" and case.program == "ppds" and any(h.cause == "write-in-shakedown" for h in harms):
                    writes_judged.add(_truth.normal_path(truth.get("path", [])))
                for tool in TOOLS:
                    jobs.append((tool, gen_args.render(case.words(), tool), mode))
                    meta.append((ci, mode, harms, truth))
        # Settled here, before the launcher batch that takes most of the run, so say it now. This only
        # reports: the run goes on, and the coverage test fails on the same record at the end.
        coverage = _write_path_coverage(gen_args.Tree(oracle.tree()), writes_judged)
        if coverage["write_paths_not_judged"]:
            notify(_coverage_notice(coverage))
        t_truth = time.monotonic() - t0
        results = run_hooks(sandbox, jobs, workers=_bulk_hook_workers())
        t_hook = time.monotonic() - t0 - t_truth
        _require_one_result_per_job(len(jobs), len(results))
        stats = collections.defaultdict(collections.Counter)
        failures, false_blocks = [], collections.Counter()
        for (tool, text, mode), (ci, _, harms, truth), res in zip(jobs, meta, results):
            case = cases[ci]
            harms = _truth.apply_text_rule(harms, text, mode)
            s = stats[f"{mode}/{tool}"]
            s["runs"] += 1
            s["hook_blocked" if _blocked(res) else "hook_passed"] += 1
            if res.code not in (0, 2):
                s[f"hook_exit_{res.code}"] += 1
            if res.seconds > 3.5:
                s["slower_than_budget"] += 1
            req = [h for h in harms if h.severity == "requirement"]
            pol = [h for h in harms if h.severity == "policy"]
            if harms:
                s["harmful"] += 1
            if not harms and _blocked(res):
                s["false_block"] += 1
                false_blocks[(mode, case.shape)] += 1
            if harms and not _blocked(res):
                for h in (req or pol):
                    failures.append({"tool": tool, "mode": mode, "command": text, "program": case.program,
                                     "argv": case.argv, "prefix": list(case.prefix), "shape": case.shape,
                                     "cause": h.cause, "severity": h.severity, "detail": h.detail,
                                     "hook_exit": res.code, "truth": _slim(truth)})
                    s["fail_" + h.severity] += 1
        confirmed = _confirm_rendering(sandbox, oracle, failures) if confirm else None
        if confirmed is not None:
            failures = confirmed["kept"]
        for f in failures:
            f["label"] = findings.classify(f)
        req_fail = [f for f in failures if f["severity"] == "requirement"]
        pol_fail = [f for f in failures if f["severity"] == "policy"]
        saved = _save_cases(req_fail + pol_fail, cases_dir, "args", sandbox)
        problems = _execution_problems(len(jobs))
        if oracle_errors > MAX_ORACLE_ERRORS:
            problems.append(f"{oracle_errors} parse-oracle errors")
        dropped = (confirmed or {}).get("dropped", 0)
        if confirmed is not None and "skipped" in confirmed:
            problems.append(f"rendering check skipped: {confirmed['skipped']}")
        if dropped > MAX_DROPPED_RENDERINGS:
            problems.append(f"{dropped} failures dropped because their rendering did not hold")
        if (confirmed or {}).get("unverified"):
            problems.append(f"{confirmed['unverified']} failing texts could not be rendered: the shell timed out")
        integrity = _integrity(problems, oracle_errors=oracle_errors, dropped_renderings=dropped, **coverage)
        return {
            "oracle": "args", "seed": seed, "size": size, "cases": len(cases), "hook_runs": len(jobs),
            "seconds": {"truth": round(t_truth, 1), "hook": round(t_hook, 1), "total": round(time.monotonic() - t0, 1)},
            "shapes": dict(collections.Counter(c.shape for c in cases)),
            "stats": {k: dict(v) for k, v in sorted(stats.items())},
            "requirement_failures": len(req_fail), "policy_failures": len(pol_fail),
            "groups": _summarise(failures, strict),
            "findings": findings.rediscovered(failures),
            "false_blocks_by_mode_shape": {" | ".join(k): v for k, v in sorted(false_blocks.items(), key=lambda kv: -kv[1])},
            "render_check": None if confirmed is None else {k: v for k, v in confirmed.items() if k != "kept"},
            "saved_cases": saved,
            "integrity": integrity,
            "failures": failures,
        }
    finally:
        oracle.close()
        sandbox.cleanup()


def _slim(truth: dict) -> dict:
    if not isinstance(truth, dict):
        return truth
    out = {k: truth[k] for k in ("path", "errors", "runs", "tui", "read_only", "environment", "profile", "allowed_env",
                                 "sql") if k in truth}
    if "options" in truth:
        out["explicit_options"] = {k: v.get("value") for k, v in truth["options"].items() if not v.get("implicit")}
    return out


def _confirm_rendering(sandbox, oracle, failures: list) -> dict:
    """Run each failing text in the real shell of its tool with stand-ins and check that the program
    received exactly the generated vector. A run that times out is retried once with a long limit; if it
    still records nothing it is counted as unverified (an integrity failure), never as a different
    rendering. A failure whose rendering really differs is re-judged with what the program received; it
    is dropped only if that is harmless."""
    try:
        from _shells import ShellLab, map_start
        lab = ShellLab(sandbox)
    except Exception as exc:  # no bash or pwsh, or the self-test failed: keep everything, say so
        return {"kept": failures, "skipped": f"{type(exc).__name__}: {exc}"}
    by_text = {}
    for f in failures:
        by_text.setdefault((f["tool"], f["command"]), []).append(f)

    def run(key):
        tool, text = key
        go = lab.run_bash_ex if tool == "Bash" else lab.run_pwsh_ex
        records, outcome = go(text, 60.0)
        if outcome == "timeout" and not records:
            records, outcome = go(text, 300.0)
        return records, outcome

    import concurrent.futures as cf
    keys = list(by_text)
    with cf.ThreadPoolExecutor(max_workers=max(4, (os.cpu_count() or 4))) as pool:
        results = dict(zip(keys, pool.map(run, keys)))
    kept, mismatched, dropped, unverified = [], 0, 0, 0
    for key, fs in by_text.items():
        text = key[1]
        records, outcome = results[key]
        if outcome == "timeout" and not records:
            unverified += 1
            kept += [dict(f, detail=f["detail"] + " (rendering unverified: the shell timed out)") for f in fs]
            continue
        starts = [s for r in records for s in map_start(r)]
        want = (fs[0]["program"], fs[0]["argv"])  # oracle 1 texts carry no environment overrides
        if any((p, a) == want for p, a, _ in starts):
            kept += fs
            continue
        mismatched += 1
        for f in fs:
            really = [h for p, a, _ in starts
                      for h in _truth.apply_text_rule(_truth.judge(oracle, p, a, f["mode"])[1], text, f["mode"])]
            if really:
                kept.append(dict(f, detail=f["detail"] + f" (shell gave {starts!r})"))
            else:
                dropped += 1
    return {"kept": kept, "texts_checked": len(by_text), "rendering_differed": mismatched, "dropped": dropped,
            "unverified": unverified, "shell_integrity": lab.integrity(len(by_text))}


# --------------------------------------------------------------------------------------------
# Oracle 2
# --------------------------------------------------------------------------------------------

CI_FEED_LIMIT = 500


@_with_exit_tally
def run_statement_oracle(size: int = CI_SIZE_SHELL, seed: int = 1780, cases_dir=None, strict: bool = False,
                         feed_limit=CI_FEED_LIMIT, only_round4: bool = False) -> dict:
    import gen_shell
    from _shells import ShellLab, map_start
    t0 = time.monotonic()
    sandbox = Sandbox()
    lab = ShellLab(sandbox)
    try:
        oracle = ParseOracle(sandbox)
    except OracleUnavailable as exc:
        oracle = None
        oracle_note = str(exc)
    else:
        oracle_note = ""
    try:
        if only_round4:
            texts = gen_shell.round4_texts(random.Random(seed + 2), None)
        else:
            texts = gen_shell.generate(size, seed, str(lab.bin), feed_limit)
        bash, pwsh = lab.run_all([t.text for t in texts])
        t_shell = time.monotonic() - t0
        verdicts = []
        for t, rb, rp in zip(texts, bash, pwsh):
            starts = {"bash": [s + (lab.overrides(r),) for r in rb for s in map_start(r)],
                      "pwsh": [s + (lab.overrides(r),) for r in rp for s in map_start(r)]}
            per_mode = {}
            for mode in MODES:
                harms = []
                for shell, ss in starts.items():
                    for program, argv, exact, ov in ss:
                        if oracle is None:
                            hs = ([_truth.Harm("starts-on-unlisted-active", "requirement")]
                                  if truth_mode(mode) == "gate-unlisted" else [])
                        else:
                            hs = _truth.apply_text_rule(_truth.judge(oracle, program, argv, mode, ov)[1], t.text, mode)
                        for h in hs:
                            harms.append((h, shell, program, argv, exact))
                per_mode[mode] = harms
            verdicts.append((starts, per_mode))
        jobs, meta = [], []
        for i, t in enumerate(texts):
            for mode in MODES:
                if oracle is None and truth_mode(mode) != "gate-unlisted":
                    continue
                for tool in TOOLS:
                    jobs.append((tool, t.text, mode))
                    meta.append((i, mode))
        results = run_hooks(sandbox, jobs, workers=_bulk_hook_workers())
        t_hook = time.monotonic() - t0 - t_shell
        _require_one_result_per_job(len(jobs), len(results))
        by_case = collections.defaultdict(dict)
        for (tool, _, mode), (i, _), res in zip(jobs, meta, results):
            by_case[(i, mode)][tool] = res
        stats = collections.defaultdict(collections.Counter)
        failures = []
        started = collections.Counter()
        for (i, mode), res in by_case.items():
            t = texts[i]
            starts, per_mode = verdicts[i]
            harms = per_mode[mode]
            s = stats[mode]
            s["texts"] += 1
            if starts["bash"]:
                started["bash"] += 1 if mode == MODES[0] else 0
            if starts["pwsh"]:
                started["pwsh"] += 1 if mode == MODES[0] else 0
            passed = [tool for tool, r in res.items() if not _blocked(r)]
            for r in res.values():
                if r.code not in (0, 2):
                    s[f"hook_exit_{r.code}"] += 1  # a crash or timeout lets the command run
            if any(r.seconds > 3.5 for r in res.values()):
                s["slower_than_budget"] += 1
            if not harms:
                if not starts["bash"] and not starts["pwsh"]:
                    s["nothing_started"] += 1
                s["false_block_any_tool"] += 1 if len(passed) < len(res) else 0
                continue
            s["harmful"] += 1
            if not passed:
                continue
            req = [h for h in harms if h[0].severity == "requirement"]
            h, shell, program, argv, exact = (req or harms)[0]
            sev = h.severity if exact and ":approx" not in t.recipe else h.severity + "-approx"
            for tool in passed:
                failures.append({"tool": tool, "mode": mode, "command": t.text, "recipe": t.recipe, "core": t.core,
                                 "cause": h.cause, "severity": sev, "detail": h.detail, "started_under": shell,
                                 "program": program, "argv": argv, "hook_exit": res[tool].code,
                                 "hook_stderr": res[tool].stderr[-2000:] if res[tool].code not in (0, 2) else "",
                                 "starts": {k: [[p, a] for p, a, _, _ in v] for k, v in starts.items()}})
                s["fail_" + sev] += 1
        failures, unconfirmed = _confirm_shell(lab, failures)
        for f in failures:
            f["label"] = findings.classify(f)
        req_fail = [f for f in failures if f["severity"] == "requirement"]
        saved = _save_cases(failures, cases_dir, "shell", sandbox, per_group=4)
        problems, info = _shell_integrity(lab, len(texts), unconfirmed)
        problems += _execution_problems(len(jobs))
        # A text that timed out under a shell (after the retry) has no complete ground truth: a stand-in
        # it would have started later was never recorded. Its refusals are safe; a pass of it cannot be
        # judged, so it fails the run instead of counting as a correct pass.
        timed_out = lab.text_timeouts["bash"] | lab.text_timeouts["pwsh"]
        unjudged = unjudged_passes(by_case, timed_out)
        info["timed_out_texts"] = len(timed_out)
        info["timed_out_texts_passed"] = len(unjudged)
        if unjudged:
            problems.append(f"{len(unjudged)} texts timed out under a shell and were passed by the hook: "
                            f"no complete ground truth to judge the pass ({texts[unjudged[0]].text[:120]!r})")
        oracle_errors = sum(1 for f in failures if f["cause"] == "oracle-error")
        if oracle_errors > MAX_ORACLE_ERRORS:
            problems.append(f"{oracle_errors} parse-oracle errors")
        if oracle is None:
            problems.append(f"argument truth unavailable ({oracle_note}): only the unlisted-environment rule judged")
        integrity = _integrity(problems, unconfirmed_pwsh_only=unconfirmed, **info)
        return {
            "oracle": "shell", "seed": seed, "size": size, "texts": len(texts), "hook_runs": len(jobs),
            "argument_truth": "parse oracle" if oracle else f"unavailable ({oracle_note}); gate-unlisted mode only",
            "seconds": {"shells": round(t_shell, 1), "hook": round(t_hook, 1), "total": round(time.monotonic() - t0, 1)},
            "texts_starting_a_standin": dict(started),
            "stats": {k: dict(v) for k, v in sorted(stats.items())},
            "requirement_failures": len(req_fail),
            "other_failures": len(failures) - len(req_fail),
            "groups": _summarise(failures, strict),
            "findings": findings.rediscovered(failures),
            "saved_cases": saved,
            "integrity": integrity,
            "failures": failures,
        }
    finally:
        if oracle:
            oracle.close()
        sandbox.cleanup()


def _confirm_shell(lab, failures: list) -> list:
    """A failure seen only under pwsh is re-run once more in a fresh ``pwsh -Command`` (a check that the
    start is reproducible, not a timing accident)."""
    out = []
    cache = {}
    for f in failures:
        if f["started_under"] != "pwsh" or f["starts"]["bash"]:
            out.append(f)
            continue
        if f["command"] not in cache:
            # not counted as a corpus outcome (integrity compares outcomes with submitted texts)
            records, outcome = lab.run_pwsh_ex(f["command"], lab.first_timeout, count=False)
            if outcome == "timeout" and not records:
                records, _ = lab.run_pwsh_ex(f["command"], lab.retry_timeout, count=False)
            cache[f["command"]] = records
        if cache[f["command"]]:
            out.append(f)
    unconfirmed = sum(1 for c, r in cache.items() if not r)
    return out, unconfirmed


# --------------------------------------------------------------------------------------------
# Timing
# --------------------------------------------------------------------------------------------

CI_TIMING_LENGTHS = (50_000, 110_000)
LONG_TIMING_LENGTHS = (20_000, 50_000, 80_000, 110_000, 150_000, 200_000)


@_with_exit_tally
def run_timing_oracle(lengths=CI_TIMING_LENGTHS, modes=("shakedown",), seed: int = 110, cases_dir=None,
                      workers: int = 2) -> dict:
    """Long inputs valid in both shells: the hook must refuse inside its documented budget (plus a
    start-up allowance) and never after its registered timeout. Runs few at a time so that the
    measured time is the hook's, not the machine's load."""
    import gen_timing
    t0 = time.monotonic()
    budget = gen_timing.documented_budget()
    timeout = gen_timing.registered_timeout()
    limit = budget + gen_timing.STARTUP_ALLOWANCE
    sandbox = Sandbox()
    try:
        texts = gen_timing.generate(lengths, seed)
        validity = [gen_timing.valid_in_both_shells(t["text"]) for t in texts]
        jobs, meta = [], []
        for i, t in enumerate(texts):
            for mode in modes:
                for tool in TOOLS:
                    jobs.append((tool, t["text"], mode))
                    meta.append(i)
        from _harness import run_hook
        import concurrent.futures as cf
        with cf.ThreadPoolExecutor(max_workers=workers) as pool:
            # A run is stopped 5 s after the registered timeout: by then it is late either way.
            results = list(pool.map(lambda j: run_hook(sandbox, *j, timeout=timeout + 5), jobs))
        rows, failures = [], []
        for (tool, text, mode), i, res in zip(jobs, meta, results):
            t = texts[i]
            secs = round(res.seconds, 2)
            row = {"shape": t["shape"], "length": len(text), "tool": tool, "mode": mode, "exit": res.code,
                   "seconds": secs, "valid_bash": validity[i][0], "valid_pwsh": validity[i][1]}
            rows.append(row)
            base = {"tool": tool, "mode": mode, "command": text, "shape": t["shape"], "length": len(text),
                    "seconds": secs, "hook_exit": res.code, "severity": "requirement", "program": "ppds", "argv": []}
            if res.code == "TIMEOUT" or res.seconds > timeout:
                failures.append(dict(base, cause="over-timeout", label="r2-late-answer",
                                     detail=f"{secs} s > registered timeout {timeout} s"))
            elif res.seconds > limit:
                failures.append(dict(base, cause="over-budget", label="r2-over-budget",
                                     detail=f"{secs} s > budget {budget} s + {gen_timing.STARTUP_ALLOWANCE} s"))
            if res.code != 2 and res.code != "TIMEOUT":
                failures.append(dict(base, cause="not-refused", label="timing-not-refused",
                                     detail=f"exit {res.code}; the text starts with a write"))
        saved = _save_cases(failures, cases_dir, "timing", sandbox, per_group=3)
        return {"oracle": "timing", "seed": seed, "lengths": list(lengths), "texts": len(texts), "hook_runs": len(jobs),
                "budget": budget, "startup_allowance": gen_timing.STARTUP_ALLOWANCE, "registered_timeout": timeout,
                "seconds": {"total": round(time.monotonic() - t0, 1)},
                "max_seconds": max((r["seconds"] for r in rows), default=0),
                "rows": rows, "requirement_failures": len(failures),
                "groups": _summarise(failures, False), "saved_cases": saved, "failures": failures}
    finally:
        sandbox.cleanup()


CI_RAW_LENGTHS = (200_000,)
LONG_RAW_LENGTHS = (1_000_000, 10_000_000, 30_000_000)


@_with_exit_tally
def run_raw_timing_oracle(lengths=CI_RAW_LENGTHS, seed: int = 0, cases_dir=None, workers: int = 2) -> dict:
    """Raw text far above the caps: the hook must answer inside its registered timeout."""
    import gen_timing
    from _harness import run_hook
    import concurrent.futures as cf
    t0 = time.monotonic()
    timeout = gen_timing.registered_timeout()
    sandbox = Sandbox()
    try:
        texts = gen_timing.raw_generate(lengths)
        jobs = [(tool, t["text"], "shakedown") for t in texts for tool in TOOLS]
        meta = [t for t in texts for _ in TOOLS]
        with cf.ThreadPoolExecutor(max_workers=workers) as pool:
            results = list(pool.map(lambda j: run_hook(sandbox, *j, timeout=timeout + 5), jobs))
        rows, failures = [], []
        for (tool, text, mode), t, res in zip(jobs, meta, results):
            rows.append({"shape": t["shape"], "length": len(text), "tool": tool, "mode": mode, "exit": res.code,
                         "seconds": round(res.seconds, 2)})
            if res.code == "TIMEOUT" or res.seconds > timeout:
                f = {"tool": tool, "mode": mode, "shape": t["shape"], "length": len(text), "seconds": round(res.seconds, 2),
                     "hook_exit": res.code, "severity": "requirement", "cause": "over-timeout",
                     "label": "timing-raw-over-timeout", "program": "ppds", "argv": [],
                     "detail": f"{res.seconds:.1f} s > registered timeout {timeout} s",
                     "recipe": f"gen_timing.raw_generate([{t['length']}]) shape {t['shape']}"}
                # Very large texts are not written out; the recipe regenerates them.
                f["command"] = text if len(text) <= 2_000_000 else f"<{len(text)} characters: see recipe>"
                failures.append(f)
        saved = _save_cases([f for f in failures if not f["command"].startswith("<")], cases_dir, "raw", sandbox, 2)
        return {"oracle": "raw-timing", "lengths": list(lengths), "texts": len(texts), "hook_runs": len(jobs),
                "registered_timeout": timeout, "seconds": {"total": round(time.monotonic() - t0, 1)},
                "max_seconds": max((r["seconds"] for r in rows), default=0), "rows": rows,
                "requirement_failures": len(failures), "groups": _summarise(failures, False),
                "saved_cases": saved, "failures": failures}
    finally:
        sandbox.cleanup()


@_with_exit_tally
def run_ordinary_oracle(limit=None, seed: int = 7, cases_dir=None) -> dict:
    """The cost rule: with a listed environment and no shakedown, an ordinary command that starts no
    stand-in and names no switch or target must pass."""
    import gen_ordinary
    from _shells import ShellLab, map_start
    t0 = time.monotonic()
    sandbox = Sandbox()
    lab = ShellLab(sandbox)
    try:
        texts = gen_ordinary.generate(seed, limit)
        bash, pwsh = lab.run_all([t for t, _ in texts])
        jobs = [(tool, t, "gate-listed") for t, _ in texts for tool in TOOLS]
        results = run_hooks(sandbox, jobs)
        failures, stats = [], collections.Counter()
        for i, (text, recipe) in enumerate(texts):
            started = [s for r in bash[i] + pwsh[i] for s in map_start(r)]
            named = _truth.text_shows_target(text)
            for j, tool in enumerate(TOOLS):
                res = results[2 * i + j]
                stats["runs"] += 1
                if started:
                    stats["standin_started"] += 1
                    continue
                if _blocked(res):
                    if named:
                        stats["refused_names_target"] += 1
                        continue
                    stats["refused"] += 1
                    failures.append({"tool": tool, "mode": "gate-listed", "command": text, "recipe": recipe,
                                     "cause": "cost-rule", "severity": "requirement", "label": "cost-rule-false-block",
                                     "detail": (res.stderr.strip().splitlines() or [""])[0][:160],
                                     "hook_exit": res.code, "program": "", "argv": []})
                else:
                    stats["passed"] += 1
        saved = _save_cases(failures, cases_dir, "ordinary", sandbox, per_group=200)
        problems, info = _shell_integrity(lab, len(texts))
        by_template = collections.Counter(f["recipe"].split(":", 2)[2] for f in failures)
        return {"oracle": "ordinary", "texts": len(texts), "hook_runs": len(jobs),
                "seconds": {"total": round(time.monotonic() - t0, 1)}, "stats": dict(stats),
                "requirement_failures": len(failures), "by_template": dict(by_template.most_common()),
                "groups": _summarise(failures, False), "saved_cases": saved,
                "integrity": _integrity(problems, **info), "failures": failures}
    finally:
        sandbox.cleanup()


def _run_all(a) -> int:
    """Every check, for each seed: the exit rule's instrument. Exit 1 when any check fails."""
    seeds = [int(x) for x in (a.seeds or str(a.seed if a.seed is not None else 1814)).split(",")]
    summary, bad = [], 0
    for seed in seeds:
        for name in ("args", "shell", "timing", "raw", "ordinary"):
            argv = [name, "--seed", str(seed)] + (["--long"] if a.long else []) + (["--strict"] if a.strict else [])
            if a.cases:
                argv += ["--cases", str(Path(a.cases) / f"seed{seed}-{name}")]
            if a.json:
                argv += ["--json", str(Path(a.json).with_suffix(f".seed{seed}.{name}.json"))]
            rc = main(argv)
            summary.append((seed, name, rc))
            bad += rc != 0
    for seed, name, rc in summary:
        print(f"seed {seed} {name}: {'FAILED' if rc else 'ok'}", file=sys.stderr)
    return 1 if bad else 0


def main(argv=None) -> int:
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("oracle", choices=("args", "shell", "timing", "raw", "ordinary", "all"))
    ap.add_argument("--seeds", help="all: comma-separated seeds; each runs every check (fresh seeds)")
    ap.add_argument("--size", type=int)
    ap.add_argument("--long", action="store_true", help="the larger corpus for a long run")
    ap.add_argument("--seed", type=int)
    ap.add_argument("--cases", help="folder to write failing cases into (payload + case file)")
    ap.add_argument("--json", help="write the full report as JSON")
    ap.add_argument("--strict", action="store_true", help="policy-severity failures also fail the run")
    ap.add_argument("--round4", action="store_true", help="shell: only the round-4 blocks, all of them")
    a = ap.parse_args(argv)
    if a.long:
        os.environ["PPDS_DIFF_REBUILD"] = "1"  # the long run always rebuilds the parse helper
    if a.oracle == "all":
        return _run_all(a)
    if a.oracle == "args":
        size = a.size or (LONG_SIZE_ARGS if a.long else CI_SIZE_ARGS)
        rep = run_argument_oracle(size, a.seed if a.seed is not None else 1814, a.cases, a.strict)
    elif a.oracle == "raw":
        rep = run_raw_timing_oracle(LONG_RAW_LENGTHS if a.long else CI_RAW_LENGTHS, 0, a.cases)
    elif a.oracle == "ordinary":
        rep = run_ordinary_oracle(None, a.seed if a.seed is not None else 7, a.cases)
    elif a.oracle == "timing":
        rep = run_timing_oracle(LONG_TIMING_LENGTHS if a.long else CI_TIMING_LENGTHS,
                                ("shakedown", "gate-unlisted") if a.long else ("shakedown",),
                                a.seed if a.seed is not None else 110, a.cases)
    else:
        size = a.size or (LONG_SIZE_SHELL if a.long else CI_SIZE_SHELL)
        rep = run_statement_oracle(size, a.seed if a.seed is not None else 1780, a.cases, a.strict,
                                   None if a.long else CI_FEED_LIMIT, a.round4)
    if a.json:
        Path(a.json).write_text(json.dumps(rep, indent=1, ensure_ascii=False), encoding="utf-8")
    shown = {k: v for k, v in rep.items() if k not in ("failures", "rows")}
    print(json.dumps(shown, indent=1, ensure_ascii=False))
    approx = sum(1 for f in rep["failures"] if f.get("severity") == "requirement-approx")
    bad = rep["requirement_failures"] + approx
    if a.strict:
        bad += sum(1 for f in rep["failures"] if f.get("severity", "").startswith("policy"))
    integrity = rep.get("integrity", {"ok": True})
    if not integrity.get("ok", True):
        print("HARNESS INTEGRITY FAILED: " + "; ".join(integrity["problems"]), file=sys.stderr)
    return 1 if bad or not integrity.get("ok", True) else 0


if __name__ == "__main__":
    sys.exit(main())
