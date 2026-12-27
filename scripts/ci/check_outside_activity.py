#!/usr/bin/env python3
"""List what people outside the project did on GitHub, and wake Claude only when something is new.

    check_outside_activity.py --since 2026-12-26T13:00:00Z   list kinds and links; reads only
    check_outside_activity.py --scheduled                    the workflow: window from the last good run, then wake

The output holds kinds, links and times but no text that outsiders wrote: the workflow's log is
public, and such text could hold workflow commands. A private report starts a task of its own, so that
nothing else can hide it, and the log of a scheduled run must not give it away: every failure prints
the same line, whatever its cause. A list that does not end in COMPLETE is
incomplete, and the exit code is then 1, so a broken check never reads as "nothing new".

--test-wake and --test-private show that the tokens and the key work. Run them after each change to one.
"""
from __future__ import annotations

import argparse
import base64
import http.client
import json
import os
import subprocess
import sys
import tempfile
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
# The scheduled tasks: each has an address and a token in the environment, under these prefixes.
NEWS_TASK, PRIVATE_REPORT_TASK = "CLAUDE_WAKE", "CLAUDE_PRIVATE_WAKE"
FAILURE = ("NOT COMPLETE: GitHub or Claude did not answer, or a token or key is missing, has expired or lacks its "
           "permission. Run this check with --since to look closer.")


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


def _app_proof(client_id: str, key: str, now: int) -> str:
    """The signed proof (a JWT) that a request comes from the GitHub App."""
    def encode(data: bytes) -> str:
        return base64.urlsafe_b64encode(data).rstrip(b"=").decode()

    # GitHub allows ten minutes at most, and advises starting a minute early because clocks differ.
    claims = {"iat": now - 60, "exp": now + 300, "iss": client_id}
    text = ".".join(encode(json.dumps(part).encode()) for part in ({"alg": "RS256", "typ": "JWT"}, claims))
    with tempfile.TemporaryDirectory() as folder:
        path = os.path.join(folder, "text")
        with open(path, "w", encoding="ascii") as file:
            file.write(text)
        # The key goes in through standard input, so that it is never written to disk.
        try:
            result = subprocess.run(["openssl", "dgst", "-sha256", "-sign", "/dev/stdin", path],
                                    input=key.encode(), capture_output=True)
        except OSError:
            raise CheckError("openssl can't be started") from None
    if result.returncode != 0:
        raise CheckError("PRIVATE_REPORTS_KEY is not a usable private key")
    return f"{text}.{encode(result.stdout)}"


def _ask_as_app(endpoint: str, proof: str, body: dict | None = None) -> dict:
    # gh can't send this kind of proof.
    request = urllib.request.Request(
        f"https://api.github.com/{endpoint}", data=json.dumps(body).encode() if body else None,
        headers={"Authorization": f"Bearer {proof}", "Accept": "application/vnd.github+json",
                 "Content-Type": "application/json"})
    for delay in (*RETRY_DELAYS, None):
        try:
            with urllib.request.urlopen(request, timeout=60) as response:
                return json.load(response)
        except (OSError, http.client.HTTPException, ValueError) as error:
            # A refusal (an HTTPError) stays a refusal; only GitHub's own trouble may pass.
            refused = isinstance(error, urllib.error.HTTPError) and error.code < 500 and error.code != 429
            if refused or delay is None:
                raise CheckError(f"no answer for the App ({type(error).__name__})") from None
        time.sleep(delay)
    raise CheckError("no answer for the App")


def private_reports_token(repository: str) -> str:
    """A token that surely may read the repository's private reports. It lasts an hour."""
    client_id, key = (os.environ.get(f"PRIVATE_REPORTS_{name}", "").strip() for name in ("CLIENT_ID", "KEY"))
    if not client_id or not key:
        raise CheckError("PRIVATE_REPORTS_CLIENT_ID or PRIVATE_REPORTS_KEY is not set")
    proof = _app_proof(client_id, key + "\n", int(time.time()))
    installation = _ask_as_app(f"repos/{repository}/installation", proof)["id"]
    answer = _ask_as_app(f"app/installations/{installation}/access_tokens", proof, {
        "repositories": [repository.split("/")[1]], "permissions": {"repository_advisories": "read"}})
    # A token without the permission gets an empty list of reports, not an error. So believe the list
    # only if GitHub says that this token has the permission for this repository.
    if (answer["permissions"].get("repository_advisories") != "read"
            or [found["full_name"] for found in answer["repositories"]] != [repository]):
        raise CheckError("the App may not read private reports")
    return answer["token"]


def _advisories(repository: str, state: str, token: str) -> list[dict]:
    # This list has cursors instead of page numbers. The newest come first, so one page is enough.
    found = _get(f"repos/{repository}/security-advisories?per_page=100&state={state}", token)
    if not isinstance(found, list):
        raise CheckError("expected a list of advisories")
    return found


def has_private_report(since: datetime) -> bool:
    """Whether someone privately reported a vulnerability in PPDS since then."""
    reports = _advisories(SUITE, "triage", private_reports_token(SUITE))
    return any(parse_time(report["created_at"]) >= since for report in reports)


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


def wake_claude(task: str) -> str | None:
    """Start a scheduled task. Return what went wrong, for a caller that may show it."""
    # A pasted token can end in a line break.
    url, token = (os.environ.get(f"{task}_{name}", "").strip() for name in ("URL", "TOKEN"))
    if not url or not token:
        return f"{task}_URL or {task}_TOKEN is not set"
    request = urllib.request.Request(
        url, method="POST", data=b"{}",
        headers={"Authorization": f"Bearer {token}", "Content-Type": "application/json",
                 "anthropic-version": "2023-06-01"})
    for delay in (*RETRY_DELAYS, None):
        try:
            with urllib.request.urlopen(request, timeout=60):
                return None
        except urllib.error.HTTPError as error:
            # Every accepted call starts a thread, so retry only when the call was surely refused.
            if error.code not in (429, 503) or delay is None:
                return f"{task}: HTTP {error.code}"
        except (OSError, http.client.HTTPException, ValueError) as error:
            # ValueError: a token that can't be sent. Its text can hold the token, so give the kind only.
            return f"{task}: {type(error).__name__}"
        time.sleep(delay)
    return f"{task}: no answer"


def _set_output(name: str, value: str) -> None:
    if path := os.environ.get("GITHUB_OUTPUT"):
        with open(path, "a", encoding="utf-8") as file:
            file.write(f"{name}={value}\n")


def check_public(since: datetime, now: datetime) -> tuple[list[str], bool]:
    news = [line for repository in REPOSITORIES for line in check_repository(repository, since, now)]
    return news, quiet_notice_due(since, now)


def attempt(step, *arguments):
    """The step's result and None, or None and why it failed. The reason is safe for a public log."""
    try:
        return step(*arguments), None
    except CheckError as error:
        return None, str(error)
    except (KeyError, TypeError, ValueError, AttributeError) as error:
        return None, f"unexpected answer from GitHub ({type(error).__name__})"


def print_public(news: list[str], quiet: bool) -> None:
    for line in news:
        print(line)
    if quiet:
        print("QUIET: main has had no commit for weeks; GitHub switches schedules off after 60 days without activity")


def run_since(since: datetime) -> int:
    """List public activity and say what goes wrong. Private reports are not part of this."""
    print(f"Since {format_time(since)}")
    result, problem = attempt(check_public, since, datetime.now(timezone.utc))
    if problem:
        print(f"INCOMPLETE: {problem}")
        return 1
    print_public(*result)
    print(f"COMPLETE: {len(result[0])} new")
    return 0


def run_scheduled() -> int:
    """List public activity and wake Claude. Keep silent about private reports and the cause of a failure."""
    now = datetime.now(timezone.utc)
    since, problem = attempt(last_good_start, now)
    news: list[str] = []
    quiet = private_failed = False
    if not problem:
        print(f"Since {format_time(since)}")
        # First and on its own, so that a problem with the public part can't hold a private report back.
        private, private_problem = attempt(has_private_report, since)
        if private:
            private_failed = wake_claude(PRIVATE_REPORT_TASK) is not None
        result, problem = attempt(check_public, since, now)
        news, quiet = result or ([], False)
        problem = problem or private_problem
        print_public(news, quiet)
    # The news task also looks into a failed run, a failed start for a private report included.
    woken = not (problem or news or quiet or private_failed) or wake_claude(NEWS_TASK) is None
    reported = woken and not private_failed
    _set_output("reported", "true" if reported else "false")
    if problem or not reported:
        print(FAILURE)
        return 1
    print(f"COMPLETE: {len(news)} new")
    return 0


def run_test_wake() -> int:
    """Start both tasks. This is no check, so the log may say what went wrong."""
    problems = [problem for task in (NEWS_TASK, PRIVATE_REPORT_TASK) if (problem := wake_claude(task))]
    print("\n".join(problems) or "Both tasks were started.")
    return 1 if problems else 0


def run_test_private(repository: str) -> int:
    """Show that the App sees what isn't public, in a repository made for this test."""
    if repository.lower() in (known.lower() for known in REPOSITORIES):
        print("Use a repository made for this test. The log is public and would give away a real report.")
        return 1

    def count() -> dict[str, int]:
        token = private_reports_token(repository)
        return {state: len(_advisories(repository, state, token)) for state in ("triage", "draft")}

    found, problem = attempt(count)
    if problem:
        print(problem)
        return 1
    print(f"The App sees there: {found['triage']} private reports, {found['draft']} draft advisories")
    return 0 if any(found.values()) else 1


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    mode = parser.add_mutually_exclusive_group(required=True)
    mode.add_argument("--since", type=parse_time, help="UTC time, such as 2026-12-26T13:00:00Z")
    mode.add_argument("--scheduled", action="store_true",
                      help="start at the last successful scheduled run and wake Claude when something is new")
    mode.add_argument("--test-wake", action="store_true", help="start both tasks without checking anything")
    mode.add_argument("--test-private", metavar="OWNER/NAME",
                      help="show that the App sees a private report or a draft in a repository made for this test")
    options = parser.parse_args(argv)
    if options.test_wake:
        return run_test_wake()
    if options.test_private:
        return run_test_private(options.test_private)
    return run_scheduled() if options.scheduled else run_since(options.since)


if __name__ == "__main__":
    sys.exit(main())
