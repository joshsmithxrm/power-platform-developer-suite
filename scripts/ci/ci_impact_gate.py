"""Trusted adapter between GitHub events and the change classifier (ci_impact.py).

Build and Test run the copy of this file from the pull request base or the previous push tip,
never the proposed copy. It runs that same revision's classifier and publishes validated step
outputs. Anything missing, ambiguous or invalid selects a full run.
"""
from __future__ import annotations

import http.client
import json
import os
import re
import subprocess
import sys
import tempfile
from pathlib import Path
from urllib.parse import urlencode

CLASSIFIER = "scripts/ci/ci_impact.py"
WORKFLOWS = ("build.yml", "test.yml")
SHA = re.compile(r"[0-9a-f]{40}")
REPORT = re.compile(r"FORCE_FULL=(true|false)\nDIFFERENTIAL=(true|false)\n"
                    r"NATIVE_REQUIRED=(true|false)\nREASON=([a-z][a-z0-9_]{0,99})\n?")
# (force_full, differential, native_required)
FULL = ("true", "true", "true")
KNOWN_CSHARP = ("false", "true", "true")
UNRELATED = ("false", "false", "false")


class Unproven(Exception):
    """The change cannot be classified. The message is the logged reason."""


def git(*arguments: str) -> bytes:
    return subprocess.run(["git", *arguments], check=True, capture_output=True, timeout=15).stdout


def parse(report: str) -> tuple[str, ...]:
    match = REPORT.fullmatch(report)
    if not match or match.groups()[:3] not in (FULL, KNOWN_CSHARP, UNRELATED):
        raise Unproven("invalid_classifier_output")
    return match.groups()


def push_succeeded(workflow: str, repository: str, branch: str, sha: str, token: str) -> bool:
    """Return whether exactly one push run of this workflow exists for the commit, and it passed."""
    query = urlencode({"branch": branch, "event": "push", "head_sha": sha, "per_page": 10})
    # http.client never follows redirects, so the token can only reach api.github.com.
    connection = http.client.HTTPSConnection("api.github.com", timeout=10)
    try:
        connection.request("GET", f"/repos/{repository}/actions/workflows/{workflow}/runs?{query}", headers={
            "Accept": "application/vnd.github+json",
            "Authorization": f"Bearer {token}",
            "User-Agent": "ppds-ci-impact",
            "X-GitHub-Api-Version": "2022-11-28",
        })
        response = connection.getresponse()
        if response.status != 200:
            return False
        payload = json.loads(response.read())
    finally:
        connection.close()
    runs = payload["workflow_runs"]
    if payload["total_count"] != 1 or len(runs) != 1:
        return False
    expected = {"head_sha": sha, "head_branch": branch, "event": "push",
                "status": "completed", "conclusion": "success"}
    return (all(runs[0].get(key) == value for key, value in expected.items())
            and runs[0]["path"].split("@")[0] == f".github/workflows/{workflow}")


def classify(env, token: str) -> tuple[str, ...]:
    event, base, head = env["GITHUB_EVENT_NAME"], env["BASE_SHA"], env["GITHUB_SHA"]
    if event not in ("pull_request", "push") or not (SHA.fullmatch(base) and SHA.fullmatch(head)):
        raise Unproven("invalid_event")
    commit, *parents = git("rev-list", "--parents", "-n", "1", "HEAD").decode().split()
    if commit != head or parents[:1] != [base]:
        raise Unproven("checkout_mismatch")
    arguments = ["--event", event, "--base", base, "--head", head]
    if event == "pull_request":
        if parents[1:] != [env["PR_HEAD_SHA"]]:
            raise Unproven("pull_request_head_mismatch")
    else:
        branch = env["GITHUB_REF"].removeprefix("refs/heads/")
        if not all(push_succeeded(workflow, env["GITHUB_REPOSITORY"], branch, base, token)
                   for workflow in WORKFLOWS):
            raise Unproven("previous_push_not_verified")
        arguments.append("--verified-parent")
    with tempfile.TemporaryDirectory(dir=env["RUNNER_TEMP"]) as directory:
        script = Path(directory, "ci_impact.py")
        script.write_bytes(git("show", f"{base}:{CLASSIFIER}"))
        # The classifier gets neither the token nor the Actions command files.
        result = subprocess.run(
            [sys.executable, "-I", "-B", str(script), *arguments],
            check=True, capture_output=True, text=True, timeout=60,
            env={name: env[name] for name in ("PATH", "HOME", "SYSTEMROOT") if name in env})
    return parse(result.stdout)


def main() -> int:
    env = os.environ
    token = env.pop("GH_TOKEN", "")  # Keep it out of every child process.
    try:
        *decision, reason = classify(env, token)
    except Unproven as error:
        decision, reason = FULL, str(error)
    except Exception as error:  # Any surprise must select a full run, not a partial one.
        print(f"CI impact adapter error: {type(error).__name__}", file=sys.stderr)
        decision, reason = FULL, "adapter_error"

    target = env.get("GITHUB_BASE_REF") or env.get("GITHUB_REF", "").removeprefix("refs/heads/")
    reducible = tuple(decision) == UNRELATED and target == "develop"

    def active(switch: str) -> str:
        return "true" if reducible and env.get(switch) == "true" else "false"

    outputs = {"force_full": decision[0],
               "skip_differential": active("PPDS_FAST_DIFFERENTIAL"),
               "skip_native": active("PPDS_SPLIT_NATIVE")}
    print(f"CI impact: differential={decision[1]} native_required={decision[2]} reason={reason}")
    print("CI impact applied: " + " ".join(f"{name}={value}" for name, value in outputs.items()))
    # The workflow compares these bytes strictly, so never let Windows translate LF to CRLF.
    with open(env["GITHUB_OUTPUT"], "a", encoding="utf-8", newline="\n") as stream:
        stream.write("".join(f"{name}={value}\n" for name, value in outputs.items()))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
