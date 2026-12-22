#!/usr/bin/env python3
"""Refuse to release a commit that has not passed Full verification.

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
    result = subprocess.run(["gh", "api", f"repos/{REPOSITORY}/actions/{path}"],
                            capture_output=True, text=True, encoding="utf-8", timeout=60)
    if result.returncode:
        raise RuntimeError(f"GitHub did not return the Full verification results: {result.stderr.strip()}")
    return json.loads(result.stdout)


def every_job_passed(response: object) -> bool:
    """The run's overall result does not show a skipped job, so look at each job's latest attempt."""
    jobs = response.get("jobs") if isinstance(response, dict) else None
    if not isinstance(jobs, list) or response.get("total_count") != len(jobs):
        raise RuntimeError("GitHub returned an unexpected list of jobs")
    results = [job.get("conclusion") for job in jobs if job.get("name") != OPTIONAL_JOB]
    return bool(results) and all(result == "success" for result in results)


def passing_run(commit: str, fetch) -> str | None:
    """Return the link of a run that proves this commit passed, checking every field instead of trusting the query."""
    response = fetch(f"workflows/full-verification.yml/runs?head_sha={commit}&event=workflow_dispatch&per_page=100")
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
                and every_job_passed(fetch(f"runs/{run['id']}/jobs?filter=latest&per_page=100"))):
            return run["html_url"]
    return None


def main(*, fetch=fetch_github) -> int:
    commit = os.environ.get("GITHUB_SHA", "")
    if not re.fullmatch(r"[0-9a-f]{40}", commit):
        print("::error::GITHUB_SHA is not a full commit ID", file=sys.stderr)
        return 1
    try:
        link = passing_run(commit, fetch)
    except (RuntimeError, OSError, ValueError, subprocess.SubprocessError) as error:
        print(f"::error::{error}", file=sys.stderr)
        return 1
    if link is None:
        print(f"::error::Commit {commit} has no passing Full verification run. Start the workflow on a branch or tag at "
              "this commit, wait until it passes, then re-run this release.", file=sys.stderr)
        return 1
    print(f"Full verification passed on {commit}: {link}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
