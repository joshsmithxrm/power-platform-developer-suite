#!/usr/bin/env python3
"""Apply the manual-evaluation label using the shared dependency classifier."""
from __future__ import annotations

import json
import os
import re
import subprocess
import sys
from pathlib import Path
from urllib.parse import quote

REPO_ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(REPO_ROOT / "scripts" / "dependabot"))

try:
    import classify  # noqa: E402  (path manipulation above is intentional)
except ImportError as e:  # pragma: no cover — only hits in broken layouts
    raise SystemExit(
        f"error: cannot import scripts/dependabot/classify.py: {e}\n"
        "Major dependency labeling depends on the repository classifier."
    )


REPOSITORY = "joshsmithxrm/power-platform-developer-suite"
EVALUATION_LABEL = "status:needs-evaluation"
_HTTP_STATUS_RE = re.compile(r"\(HTTP (?P<status>[1-5][0-9]{2})\)\s*$")


class GitHubCliError(RuntimeError):
    """A failed gh command with a verified HTTP status when one was reported."""

    def __init__(self, command: list[str], returncode: int, stderr: str):
        self.command = command
        self.returncode = returncode
        self.stderr = stderr
        status_match = _HTTP_STATUS_RE.search(stderr)
        self.http_status = (
            int(status_match.group("status")) if status_match is not None else None
        )
        # Never echo response bodies or untrusted workflow commands.
        super().__init__(f"gh {' '.join(command)} failed (exit {returncode}, HTTP {self.http_status})")


def _run_gh(args: list[str]) -> str:
    try:
        out = subprocess.run(
            ["gh", *args], capture_output=True, text=True, check=True,
        )
    except FileNotFoundError as e:
        raise RuntimeError(f"gh CLI not available: {e}") from e
    except subprocess.CalledProcessError as e:
        raise GitHubCliError(args, e.returncode, e.stderr.strip()) from e
    return out.stdout


def _list_all(endpoint: str) -> list[dict]:
    """Follow GitHub's next links and validate every page before processing it."""
    separator = "&" if "?" in endpoint else "?"
    pages = json.loads(_run_gh([
        "api", "--paginate", "--slurp",
        f"repos/{REPOSITORY}/{endpoint}{separator}per_page=100",
    ]))
    if not isinstance(pages, list) or not pages:
        raise RuntimeError("missing API pages")
    rows = []
    for i, page in enumerate(pages):
        if (not isinstance(page, list) or len(page) > 100
                or (i < len(pages) - 1 and len(page) != 100)
                or any(not isinstance(item, dict) for item in page)):
            raise RuntimeError("invalid or incomplete API page")
        rows.extend(page)
    return rows


def _revision(pr: dict) -> tuple[str, str] | None:
    """Authorize with REST identity and repository metadata, never branch text or labels."""
    user = pr["user"]
    if pr["state"] != "open" or user is None or user["login"] != "dependabot[bot]":
        return None
    if user["type"] != "Bot" or type(user["id"]) is not int or user["id"] != 49699333:
        raise RuntimeError("unverified Dependabot identity")
    head, base = pr["head"], pr["base"]
    if any(side["repo"]["full_name"] != REPOSITORY for side in (head, base)):
        return None
    if not all(re.fullmatch("[0-9a-f]{40}", side["sha"]) for side in (head, base)):
        raise RuntimeError("invalid PR revision")
    return head["sha"], base["sha"]


def _candidates() -> dict[int, tuple[str, str]]:
    pulls = _list_all("pulls?state=open&sort=created&direction=asc")
    seen = set()
    candidates = {}
    for pr in pulls:
        number = pr["number"]
        if type(number) is not int or number <= 0 or number in seen:
            raise RuntimeError("invalid or duplicate PR number in open pulls")
        seen.add(number)
        if revision := _revision(pr):
            candidates[number] = revision
    return candidates


def _read_pr(number: int, revision: tuple[str, str]) -> dict:
    pr = json.loads(_run_gh(["api", f"repos/{REPOSITORY}/pulls/{number}"]))
    if (type(pr["number"]) is not int or pr["number"] != number
            or _revision(pr) != revision):
        raise RuntimeError("PR identity, state or revision changed")
    if not isinstance(pr["labels"], list):
        raise RuntimeError("invalid PR labels")
    names = [item["name"] for item in pr["labels"]]
    if (type(pr["changed_files"]) is not int or pr["changed_files"] < 0
            or not all(isinstance(s, str) and s for s in
                       [pr["title"], pr["head"]["ref"], pr["base"]["ref"], *names])
            or (pr["body"] is not None and not isinstance(pr["body"], str))):
        raise RuntimeError("invalid PR metadata")
    names = [name.lower() for name in names]
    if len(names) != len(set(names)):
        raise RuntimeError("duplicate PR labels")
    return {
        "number": number, "title": pr["title"], "body": pr["body"],
        "headRefName": pr["head"]["ref"], "baseRefName": pr["base"]["ref"],
        "changedFiles": pr["changed_files"],
        "labels": [{"name": name} for name in sorted(names)],
    }


def apply_evaluation_label(pr_number: int) -> None:
    """Idempotently apply the workflow-owned evaluation label."""
    _run_gh([
        "api", "--method", "POST",
        f"repos/{REPOSITORY}/issues/{pr_number}/labels",
        "--field", f"labels[]={EVALUATION_LABEL}",
        "--silent",
    ])


def remove_evaluation_label(pr_number: int) -> None:
    """Remove the workflow-owned evaluation label after reclassification."""
    encoded_label = quote(EVALUATION_LABEL, safe="")
    try:
        _run_gh([
            "api", "--method", "DELETE",
            f"repos/{REPOSITORY}/issues/{pr_number}/labels/{encoded_label}",
            "--silent",
        ])
    except GitHubCliError as e:
        # Another actor may already have removed the label.
        # The caller verifies the absent state with a fresh read even on 404.
        if e.http_status != 404:
            raise


def reconcile(number: int, revision: tuple[str, str]) -> str:
    pr = _read_pr(number, revision)
    paths = [item["filename"] for item in _list_all(f"pulls/{number}/files")]
    if (len(paths) != pr["changedFiles"] or len(set(paths)) != len(paths)
            or not all(isinstance(path, str) and path for path in paths)):
        raise RuntimeError("incomplete or invalid PR file list")
    classification = classify.classify_pr({**pr, "files": [{"path": p} for p in paths]})
    required = classify.requires_major_evaluation(classification)
    label = {"name": EVALUATION_LABEL}

    # Label writes cannot be conditional on a commit. Bracket the mutation
    # with fresh reads and leave any conflicting changes for the next run.
    if _read_pr(number, revision) != pr:
        raise RuntimeError("PR metadata changed before labeling")
    if required == (label in pr["labels"]):
        return "unchanged"
    if required:
        apply_evaluation_label(number)
        pr["labels"].append(label)
        pr["labels"].sort(key=lambda item: item["name"])
    else:
        remove_evaluation_label(number)
        pr["labels"].remove(label)
    if _read_pr(number, revision) != pr:
        raise RuntimeError("PR or label changed during labeling")
    action = "added" if required else "removed"
    return f"{action} ({classification.update_type} {classification.ecosystem})"


def main() -> int:
    errors = (RuntimeError, ValueError, KeyError, TypeError)
    try:
        candidates = _candidates()
    except errors as e:
        print(f"error listing open PRs: {e}", file=sys.stderr)
        return 2

    print(f"Found {len(candidates)} open Dependabot PRs")
    result = 0
    for number, revision in candidates.items():
        try:
            print(f"#{number}: {reconcile(number, revision)}")
        except errors as e:
            print(f"error reconciling #{number}: {e}", file=sys.stderr)
            result = 2
    return result


if __name__ == "__main__":
    # Reject local calls, including invocations of the old single-PR CLI.
    if (len(sys.argv) != 1 or os.environ.get("GITHUB_EVENT_NAME") != "schedule"
            or os.environ.get("GITHUB_REPOSITORY") != REPOSITORY):
        sys.exit("Run only in the scheduled PPDS workflow without arguments.")
    sys.exit(main())
