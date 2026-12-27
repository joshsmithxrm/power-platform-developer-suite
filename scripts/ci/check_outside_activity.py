#!/usr/bin/env python3
"""List what people outside the project did on GitHub, and wake Claude only when something is new.

    check_outside_activity.py --since 2026-12-26T13:00:00Z   list kinds and links; reads only
    check_outside_activity.py --scheduled                    the workflow: window from the last good run, then wake

The output holds kinds, links and times but no text that outsiders wrote: the workflow's log is
public, and such text could hold workflow commands. For the same reason it never says whether there is
a private report. A list that does not end in COMPLETE is
incomplete, and the exit code is then 1, so a broken check never reads as "nothing new".
"""
from __future__ import annotations

import argparse
import json
import os
import subprocess
import sys
import time
import urllib.error
import urllib.request
from concurrent.futures import ThreadPoolExecutor
from datetime import datetime, timedelta, timezone

SUITE = "joshsmithxrm/power-platform-developer-suite"
REPOSITORIES = (SUITE, "joshsmithxrm/ppds-demo")
WORKFLOW = "outside-activity.yml"
OWN_LOGINS = {"joshsmithxrm", "ppds-agent"}
FIRST_ANSWER_WITHIN = timedelta(days=7)
# Used only until the workflow has succeeded once. Each pull request in the window costs a request,
# and a workflow's token has 1,000 an hour.
FIRST_WINDOW = timedelta(days=3)
# GitHub switches off schedules in a public repository after 60 days without activity. It doesn't
# define activity, so count from the last commit on main and speak up while there is still time.
QUIET_NOTICES = (timedelta(days=45), timedelta(days=52))
RETRY_DELAYS = (5, 20)


class CheckError(RuntimeError):
    """The check is incomplete. The message is safe for a public log."""


def parse_time(value: str) -> datetime:
    parsed = datetime.fromisoformat(value.replace("Z", "+00:00"))
    if parsed.tzinfo is None:
        raise ValueError(f"no time zone in {value!r}")
    return parsed.astimezone(timezone.utc)


def format_time(value: datetime) -> str:
    return value.strftime("%Y-%m-%dT%H:%M:%SZ")


def _get(endpoint: str, token: str | None = None):
    environment = {**os.environ, "GH_TOKEN": token} if token else None
    for delay in (*RETRY_DELAYS, None):
        result = subprocess.run(["gh", "api", endpoint], capture_output=True, text=True, encoding="utf-8",
                                env=environment)
        if result.returncode == 0:
            try:
                return json.loads(result.stdout)
            except ValueError:
                raise CheckError(f"unreadable answer from {endpoint}") from None
        if delay is not None:
            time.sleep(delay)
    raise CheckError(f"no answer from {endpoint}")


def _list(endpoint: str) -> list[dict]:
    separator = "&" if "?" in endpoint else "?"
    rows: list[dict] = []
    page = 1
    while True:
        batch = _get(f"{endpoint}{separator}per_page=100&page={page}")
        if not isinstance(batch, list):
            raise CheckError(f"expected a list from {endpoint}")
        rows.extend(batch)
        if len(batch) < 100:
            return rows
        page += 1


def is_outside(item: dict) -> bool:
    user = item.get("user")
    # GitHub leaves the user out for some deleted accounts: report those.
    return user is None or (user["type"] != "Bot" and user["login"] not in OWN_LOGINS)


def _is_own(item: dict) -> bool:
    return item.get("user") is not None and item["user"]["login"] in OWN_LOGINS


def _line(kind: str, item: dict, when: str) -> str:
    return f"{kind}\t{item['html_url']}\t{when}"


def check_repository(repository: str, since: datetime, now: datetime) -> list[str]:
    root = f"repos/{repository}"
    since_text = format_time(since)
    news = []

    def in_window(value: str) -> bool:
        return parse_time(value) >= since

    updated = _list(f"{root}/issues?state=all&since={since_text}")
    for item in updated:
        if is_outside(item) and in_window(item["created_at"]):
            kind = "NEW PULL REQUEST" if "pull_request" in item else "NEW ISSUE"
            news.append(_line(kind, item, item["created_at"]))

    for path, kind in (("issues/comments", "COMMENT"), ("pulls/comments", "CODE COMMENT")):
        for item in _list(f"{root}/{path}?since={since_text}"):
            if is_outside(item):
                edited = "" if in_window(item["created_at"]) else "EDITED "
                news.append(_line(edited + kind, item, item["updated_at"]))

    pulls = [item["number"] for item in updated if "pull_request" in item]
    with ThreadPoolExecutor(max_workers=6) as pool:
        for reviews in pool.map(lambda number: _list(f"{root}/pulls/{number}/reviews"), pulls):
            for review in reviews:
                # A pending review has no submitted_at.
                submitted = review.get("submitted_at")
                if is_outside(review) and submitted and in_window(submitted):
                    news.append(_line("REVIEW", review, submitted))

    for item in _list(f"{root}/pulls?state=open"):
        # A commit's own date can be older than its push, so look at when the fork was last pushed to.
        fork = item["head"]["repo"]
        if (is_outside(item) and fork and in_window(item["updated_at"]) and in_window(fork["pushed_at"])
                and not in_window(item["created_at"])):
            news.append(_line("NEW COMMITS", item, fork["pushed_at"]))

    for item in _list(f"{root}/issues?state=open"):
        due = parse_time(item["created_at"]) + FIRST_ANSWER_WITHIN
        # Each item becomes overdue in one window only, so it is reported once.
        if is_outside(item) and since <= due < now:
            answers = _list(f"{root}/issues/{item['number']}/comments")
            if "pull_request" in item:
                answers += _list(f"{root}/pulls/{item['number']}/reviews")
            if not any(_is_own(answer) for answer in answers):
                news.append(_line("NO ANSWER FOR 7 DAYS", item, item["created_at"]))

    if _get(root)["has_discussions"]:
        for item in _list(f"{root}/discussions?sort=updated"):
            if not in_window(item["updated_at"]):
                continue
            if is_outside(item) and in_window(item["created_at"]):
                news.append(_line("NEW DISCUSSION", item, item["created_at"]))
            for comment in _list(f"{root}/discussions/{item['number']}/comments"):
                if is_outside(comment) and in_window(comment["updated_at"]):
                    news.append(_line("DISCUSSION COMMENT", comment, comment["updated_at"]))
    return news


def has_private_report(repository: str, since: datetime, token: str) -> bool:
    """Whether someone privately reported a vulnerability since then. Say nothing about it in the log."""
    # This list has cursors instead of page numbers. The newest reports come first, so one page is enough.
    endpoint = f"repos/{repository}/security-advisories?per_page=100&state="
    # A token without the permission gets an empty list, not an error. A closed advisory that was never
    # published is kept in each repository so that a token that can't see it is noticed.
    if not _get(endpoint + "closed", token):
        raise CheckError(f"the token can't see private reports in {repository}")
    return any(parse_time(report["created_at"]) >= since for report in _get(endpoint + "triage", token))


def last_good_start(now: datetime) -> datetime:
    """When the last successful scheduled run started. A failed run leaves the window open."""
    answer = _get(f"repos/{SUITE}/actions/workflows/{WORKFLOW}/runs"
                  "?event=schedule&status=success&branch=main&per_page=100")
    starts = [parse_time(run["run_started_at"]) for run in answer["workflow_runs"]]
    return max(starts, default=now - FIRST_WINDOW)


def quiet_notice_due(since: datetime, now: datetime) -> bool:
    commits = _get(f"repos/{SUITE}/commits?sha=main&per_page=1")
    if not commits:
        raise CheckError("no commits on main")
    last = parse_time(commits[0]["commit"]["committer"]["date"])
    return any(since <= last + age < now for age in QUIET_NOTICES)


def wake_claude() -> bool:
    """Start the scheduled task. Print failures only: a start with nothing listed would give away a private report."""
    url, token = os.environ.get("CLAUDE_WAKE_URL"), os.environ.get("CLAUDE_WAKE_TOKEN")
    if not url or not token:
        print("Claude was not woken: CLAUDE_WAKE_TOKEN is not set.")
        return False
    request = urllib.request.Request(
        url, method="POST", data=b"{}",
        headers={"Authorization": f"Bearer {token}", "Content-Type": "application/json",
                 "anthropic-version": "2023-06-01"})
    for delay in (*RETRY_DELAYS, None):
        try:
            with urllib.request.urlopen(request, timeout=60):
                return True
        except urllib.error.HTTPError as error:
            print(f"Waking Claude failed: HTTP {error.code}")
            # Every accepted call starts a thread, so retry only when the call was surely refused.
            if error.code not in (429, 503) or delay is None:
                return False
        except OSError:
            print("Waking Claude failed: no answer")
            return False
        time.sleep(delay)
    return False


def _set_output(name: str, value: str) -> None:
    if path := os.environ.get("GITHUB_OUTPUT"):
        with open(path, "a", encoding="utf-8") as file:
            file.write(f"{name}={value}\n")


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    window = parser.add_mutually_exclusive_group(required=True)
    window.add_argument("--since", type=parse_time, help="UTC time, such as 2026-12-26T13:00:00Z")
    window.add_argument("--scheduled", action="store_true",
                        help="start at the last successful scheduled run and wake Claude when something is new")
    parser.add_argument("--test-wake", action="store_true", help="wake Claude without checking first")
    options = parser.parse_args(argv)

    if options.test_wake:
        return 0 if wake_claude() else 1

    now = datetime.now(timezone.utc)
    since = options.since
    news: list[str] = []
    private = quiet = failed = False
    try:
        since = since or last_good_start(now)
        print(f"Since {format_time(since)}")
        for repository in REPOSITORIES:
            news += check_repository(repository, since, now)
        quiet = quiet_notice_due(since, now)
        if options.scheduled:
            token = os.environ.get("PRIVATE_REPORTS_TOKEN")
            if not token:
                raise CheckError("PRIVATE_REPORTS_TOKEN is not set")
            # A list, so that a problem in one repository shows whatever the other one holds.
            private = any([has_private_report(repository, since, token) for repository in REPOSITORIES])
    except CheckError as error:
        failed = True
        print(f"INCOMPLETE: {error}")
    except (KeyError, TypeError, ValueError, AttributeError) as error:
        failed = True
        print(f"INCOMPLETE: unexpected answer from GitHub ({type(error).__name__})")

    for line in news:
        print(line)
    if quiet:
        print("QUIET: main has had no commit for weeks; GitHub switches schedules off after 60 days without activity")
    if not failed:
        print(f"COMPLETE: {len(news)} new")

    if options.scheduled:
        # One start covers every reason: the task looks for itself.
        woken = not (failed or news or private or quiet) or wake_claude()
        _set_output("reported", "true" if woken else "false")
        if not woken:
            return 1
    return 1 if failed else 0


if __name__ == "__main__":
    sys.exit(main())
