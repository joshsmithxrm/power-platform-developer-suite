#!/usr/bin/env python3
"""Refuse to release a commit that is not on ``main`` or has not passed Full verification.

GitHub compares the commit with ``main`` as it is now, so a commit that has since been followed by others still counts.

Only a manually started run of the workflow counts. It takes no inputs, so the commit GitHub records for the run is the
commit it tested. A pull request run tests a temporary merge commit, and a run that another workflow called is recorded
under that workflow.
"""
from __future__ import annotations

import json
import os
import re
import subprocess
import sys

REPOSITORY = "joshsmithxrm/power-platform-developer-suite"
WORKFLOW = ".github/workflows/full-verification.yml"
# Only this job may be skipped. It files an issue after a failed night.
OPTIONAL_JOB = "report"


def fetch_github(path: str) -> object:
    result = subprocess.run(["gh", "api", f"repos/{REPOSITORY}/{path}"],
                            capture_output=True, text=True, encoding="utf-8", timeout=60)
    if result.returncode:
        raise RuntimeError(f"GitHub did not answer {path}: {result.stderr.strip()}")
    return json.loads(result.stdout)


def is_on_main(commit: str, fetch) -> bool:
    """``behind`` means that ``main`` has this commit and newer ones."""
    response = fetch(f"compare/main...{commit}?per_page=1")
    status = response.get("status") if isinstance(response, dict) else None
    if status not in {"identical", "behind", "ahead", "diverged"}:
        raise RuntimeError("GitHub returned an unexpected comparison with main")
    return status in {"identical", "behind"}


def every_job_passed(response: object) -> bool:
    """The run's overall result does not show a skipped job, so look at each job's latest attempt."""
    jobs = response.get("jobs") if isinstance(response, dict) else None
    if not isinstance(jobs, list) or response.get("total_count") != len(jobs):
        raise RuntimeError("GitHub returned an unexpected list of jobs")
    results = [job.get("conclusion") for job in jobs if job.get("name") != OPTIONAL_JOB]
    return bool(results) and all(result == "success" for result in results)


def passing_run(commit: str, fetch) -> str | None:
    """Return the link of a run that proves this commit passed, checking every field instead of trusting the query."""
    response = fetch(f"actions/workflows/full-verification.yml/runs?head_sha={commit}&event=workflow_dispatch&per_page=100")
    runs = response.get("workflow_runs") if isinstance(response, dict) else None
    if not isinstance(runs, list):
        raise RuntimeError("GitHub returned an unexpected list of runs")
    for run in runs:
        if (run.get("head_sha") == commit
                and run.get("path") == WORKFLOW
                and run.get("event") == "workflow_dispatch"
                and run.get("status") == "completed"
                and run.get("conclusion") == "success"
                and (run.get("head_repository") or {}).get("full_name") == REPOSITORY
                and every_job_passed(fetch(f"actions/runs/{run['id']}/jobs?filter=latest&per_page=100"))):
            return run["html_url"]
    return None


def main(*, fetch=fetch_github) -> int:
    commit = os.environ.get("GITHUB_SHA", "")
    if not re.fullmatch(r"[0-9a-f]{40}", commit):
        print("::error::GITHUB_SHA is not a full commit ID", file=sys.stderr)
        return 1
    try:
        if not is_on_main(commit, fetch):
            print(f"::error::Commit {commit} is not on main. Releases are made from main only.", file=sys.stderr)
            return 1
        link = passing_run(commit, fetch)
    except (RuntimeError, OSError, ValueError, subprocess.SubprocessError) as error:
        print(f"::error::{error}", file=sys.stderr)
        return 1
    if link is None:
        print(f"::error::Commit {commit} has no passing Full verification run. Start the workflow on a branch or tag at "
              "this commit, wait until it passes, then re-run this release.", file=sys.stderr)
        return 1
    print(f"Commit {commit} is on main, and Full verification passed on it: {link}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
