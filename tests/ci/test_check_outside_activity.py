"""Behavior tests for the check that wakes Claude when someone outside the project writes."""
from __future__ import annotations

import base64
import http.client
import io
import json
import os
import shutil
import subprocess
import sys
import urllib.error
from datetime import datetime, timedelta, timezone
from pathlib import Path

import pytest
import yaml

REPO_ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(REPO_ROOT / "scripts" / "ci"))

import check_outside_activity as check  # noqa: E402

NOW = datetime(2026, 12, 26, 12, tzinfo=timezone.utc)
SINCE = NOW - timedelta(days=1)
IN_WINDOW, BEFORE = "2026-12-26T01:00:00Z", "2026-12-20T01:00:00Z"
SUITE = f"repos/{check.SUITE}"


def item(login="visitor", created=IN_WINDOW, updated=IN_WINDOW, kind="User", **fields):
    return {"number": 7, "html_url": "https://github.com/x/7", "user": {"login": login, "type": kind},
            "created_at": created, "updated_at": updated, "title": "SECRET-TITLE", "body": "SECRET-BODY", **fields}


@pytest.fixture
def github(monkeypatch):
    """Answers by endpoint without its query; lists default to empty."""
    answers = {SUITE: {"has_discussions": False}, "repos/joshsmithxrm/ppds-demo": {"has_discussions": False},
               f"{SUITE}/commits": [{"commit": {"committer": {"date": IN_WINDOW}}}],
               f"{SUITE}/actions/workflows/{check.WORKFLOW}/runs": {"workflow_runs": []}}

    def get(endpoint, token=None):
        path, _, query = endpoint.partition("?")
        state = query.partition("state=")[2].partition("&")[0]
        answer = answers.get((path, state), answers.get(path, []))
        if isinstance(answer, Exception):
            raise answer
        return answer

    monkeypatch.setattr(check, "_get", get)
    monkeypatch.setattr(check, "private_reports_token", lambda repository: "PRIVATE-TOKEN")
    return answers


@pytest.fixture
def github_with_real_app(monkeypatch):
    """GitHub without anything new, but with the real way to get a token for private reports."""
    monkeypatch.setattr(check, "last_good_start", lambda now: SINCE)
    monkeypatch.setattr(check, "check_public", lambda since, now: ([], False))
    monkeypatch.setattr(check, "_get", lambda endpoint, token=None: [])


@pytest.fixture
def wakes(monkeypatch):
    calls = []
    monkeypatch.setattr(check, "wake_claude", lambda task: calls.append(task))
    return calls


def kinds(since=SINCE, now=NOW):
    return [line.split("\t")[0] for line in check.check_repository(check.SUITE, since, now)]


@pytest.mark.parametrize("path,entry,expected", [
    ((f"{SUITE}/issues", "all"), item(), "NEW ISSUE"),
    ((f"{SUITE}/issues", "all"), item(pull_request={}), "NEW PULL REQUEST"),
    ((f"{SUITE}/issues", "all"), item(user=None), "NEW ISSUE"),
    (f"{SUITE}/issues/comments", item(), "COMMENT"),
    (f"{SUITE}/issues/comments", item(created=BEFORE), "EDITED COMMENT"),
    (f"{SUITE}/pulls/comments", item(), "CODE COMMENT"),
])
def test_reports_what_outsiders_did(github, path, entry, expected):
    github[path] = [entry]
    assert kinds() == [expected]


@pytest.mark.parametrize("entry", [
    item("joshsmithxrm"), item("ppds-agent"), item("dependabot[bot]", kind="Bot"),
])
def test_leaves_out_the_project_and_bots(github, entry):
    github[(f"{SUITE}/issues", "all")] = github[f"{SUITE}/issues/comments"] = [entry]
    assert kinds() == []


def test_reports_a_review_on_our_own_pull_request(github):
    github[(f"{SUITE}/issues", "all")] = [item("ppds-agent", created=BEFORE, pull_request={})]
    github[f"{SUITE}/pulls/7/reviews"] = [
        item(submitted_at=IN_WINDOW), item(submitted_at=BEFORE), item(submitted_at=None)]
    assert kinds() == ["REVIEW"]


@pytest.mark.parametrize("pushed,updated,expected", [
    (IN_WINDOW, IN_WINDOW, ["NEW COMMITS"]), (BEFORE, IN_WINDOW, []), (IN_WINDOW, BEFORE, []),
])
def test_reports_a_push_to_an_open_outside_pull_request(github, pushed, updated, expected):
    github[f"{SUITE}/pulls"] = [item(created=BEFORE, updated=updated, head={"repo": {"pushed_at": pushed}})]
    assert kinds() == expected


def test_reports_discussions(github):
    github[SUITE] = {"has_discussions": True}
    github[f"{SUITE}/discussions"] = [item()]
    github[f"{SUITE}/discussions/7/comments"] = [item(), item("joshsmithxrm")]
    assert kinds() == ["NEW DISCUSSION", "DISCUSSION COMMENT"]


@pytest.mark.parametrize("answers,expected", [
    ([], ["NO ANSWER FOR 7 DAYS"]),
    ([item("another-visitor", updated=BEFORE)], ["NO ANSWER FOR 7 DAYS"]),
    ([item("ppds-agent")], []),
])
def test_reports_a_missing_first_answer_once(github, answers, expected):
    created = "2026-12-19T06:00:00Z"
    github[(f"{SUITE}/issues", "open")] = [item(created=created, updated=created)]
    github[f"{SUITE}/issues/7/comments"] = answers
    assert kinds() == expected
    assert kinds(NOW, NOW + timedelta(days=1)) == []


def test_window_starts_at_the_last_successful_run(github):
    path = f"{SUITE}/actions/workflows/{check.WORKFLOW}/runs"
    assert check.last_good_start(NOW) == NOW - check.FIRST_WINDOW
    github[path] = {"workflow_runs": [{"run_started_at": BEFORE}, {"run_started_at": IN_WINDOW}]}
    assert check.last_good_start(NOW) == check.parse_time(IN_WINDOW)


def test_nothing_new_wakes_nobody(github, wakes, capsys):
    assert check.main(["--scheduled"]) == 0
    assert wakes == []
    assert capsys.readouterr().out.endswith("COMPLETE: 0 new\n")


def test_news_wakes_claude_and_keeps_outside_text_out_of_the_log(github, wakes, capsys):
    now = check.format_time(datetime.now(timezone.utc))
    github[(f"{SUITE}/issues", "all")] = [item(created=now)]
    assert check.main(["--scheduled"]) == 0
    assert wakes == [check.NEWS_TASK]
    assert "SECRET" not in capsys.readouterr().out


@pytest.mark.parametrize("path,answer", [
    ("repos/joshsmithxrm/ppds-demo", check.CheckError("no answer")),
    (f"{SUITE}/issues/comments", [{}]),
    (f"{SUITE}/issues/comments", {"message": "odd"}),
    (f"{SUITE}/actions/workflows/{check.WORKFLOW}/runs", check.CheckError("no answer")),
])
def test_an_incomplete_check_never_looks_like_nothing_new(github, wakes, capsys, path, answer):
    github[path] = answer
    assert check.main(["--scheduled"]) == 1
    assert wakes == [check.NEWS_TASK]
    output = capsys.readouterr().out
    assert output.splitlines()[-1] == check.FAILURE and "\nCOMPLETE" not in output
    if "/runs" not in path:
        assert check.main(["--since", "2026-12-25T00:00:00Z"]) == 1
        assert "\nINCOMPLETE: " in capsys.readouterr().out


def add_private_report(github):
    now = check.format_time(datetime.now(timezone.utc))
    github[(f"{SUITE}/security-advisories", "triage")] = [{"created_at": now}]


def scheduled_log(capsys, expected):
    assert check.main(["--scheduled"]) == expected
    return capsys.readouterr().out.splitlines()[1:]  # Without the "Since" line, which holds the time.


def test_a_private_report_starts_its_own_task_and_leaves_no_trace_in_the_log(github, wakes, capsys):
    without = scheduled_log(capsys, 0)
    add_private_report(github)
    assert scheduled_log(capsys, 0) == without
    assert wakes == [check.PRIVATE_REPORT_TASK]


def test_public_news_or_a_failed_check_does_not_hide_a_private_report(github, wakes):
    add_private_report(github)
    github[(f"{SUITE}/issues", "all")] = [item(created=check.format_time(datetime.now(timezone.utc)))]
    assert check.main(["--scheduled"]) == 0
    github[f"{SUITE}/issues/comments"] = check.CheckError("no answer")
    assert check.main(["--scheduled"]) == 1
    assert wakes == [check.PRIVATE_REPORT_TASK, check.NEWS_TASK] * 2


def test_a_failed_start_for_a_private_report_looks_like_any_other_failure(github, monkeypatch, capsys, tmp_path):
    monkeypatch.setenv("GITHUB_OUTPUT", str(tmp_path / "output"))
    monkeypatch.setattr(check, "wake_claude", lambda task: "HTTP 500")
    add_private_report(github)
    with_report = scheduled_log(capsys, 1)
    github[(f"{SUITE}/security-advisories", "triage")] = []
    github[f"{SUITE}/issues/comments"] = check.CheckError("no answer")
    assert scheduled_log(capsys, 1) == with_report == [check.FAILURE]
    assert (tmp_path / "output").read_text() == "reported=false\n" * 2


def test_an_old_private_report_wakes_nobody(github, wakes):
    github[(f"{SUITE}/security-advisories", "triage")] = [{"created_at": "2020-01-01T00:00:00Z"}]
    assert check.main(["--scheduled"]) == 0
    assert wakes == []


def test_a_failed_start_for_a_private_report_is_handed_to_the_news_task(github, monkeypatch):
    calls = []
    monkeypatch.setattr(check, "wake_claude", lambda task: calls.append(task) or ("HTTP 500" if len(calls) == 1 else None))
    add_private_report(github)
    assert check.main(["--scheduled"]) == 1
    assert calls == [check.PRIVATE_REPORT_TASK, check.NEWS_TASK]


def app_answers(repository=check.SUITE, permission="read"):
    return [{"id": 5}, {"token": "PRIVATE-TOKEN", "permissions": {"repository_advisories": permission},
                        "repositories": [{"full_name": repository}]}]


@pytest.fixture
def app(monkeypatch):
    """GitHub's answers to the App, in order, and what the App asked."""
    asked, answers = [], app_answers()

    def urlopen(request, timeout):
        answer = answers[len(asked)]
        asked.append(request)
        if isinstance(answer, int):
            raise urllib.error.HTTPError(request.full_url, answer, "no", {}, io.BytesIO(b"SECRET"))
        return io.BytesIO(json.dumps(answer).encode())

    monkeypatch.setattr(check.urllib.request, "urlopen", urlopen)
    monkeypatch.setattr(check.time, "sleep", lambda _: None)
    monkeypatch.setattr(check, "_app_proof", lambda client_id, key, now: f"{client_id}+{key.strip()}")
    monkeypatch.setenv("PRIVATE_REPORTS_CLIENT_ID", "ID")
    monkeypatch.setenv("PRIVATE_REPORTS_KEY", "KEY\n")
    return asked, answers


def test_the_app_asks_for_one_permission_in_one_repository(app):
    asked, _ = app
    assert check.private_reports_token(check.SUITE) == "PRIVATE-TOKEN"
    assert [request.full_url for request in asked] == [
        f"https://api.github.com/{SUITE}/installation", "https://api.github.com/app/installations/5/access_tokens"]
    assert {request.get_header("Authorization") for request in asked} == {"Bearer ID+KEY"}
    assert json.loads(asked[1].data) == {"repositories": ["power-platform-developer-suite"],
                                         "permissions": {"repository_advisories": "read"}}


@pytest.mark.parametrize("answers", [
    [401], [404], [{"id": 5}, 422], [500, 502, 503],
    app_answers(permission=None), app_answers(repository="joshsmithxrm/ppds-demo"),
    [{"id": 5}, {"token": "PRIVATE-TOKEN", "permissions": {"metadata": "read"}, "repositories": []}],
])
def test_an_app_without_the_permission_never_reads_as_no_reports(app, github_with_real_app, wakes, capsys, answers):
    asked, given = app
    given[:] = answers
    assert check.main(["--scheduled"]) == 1
    assert len(asked) == len(answers)
    assert wakes == [check.NEWS_TASK]
    lines = capsys.readouterr().out.splitlines()
    assert lines[1:] == [check.FAILURE]


@pytest.mark.parametrize("name", ["PRIVATE_REPORTS_CLIENT_ID", "PRIVATE_REPORTS_KEY"])
def test_a_missing_key_is_a_failed_check(app, github_with_real_app, wakes, monkeypatch, name):
    monkeypatch.delenv(name)
    assert check.main(["--scheduled"]) == 1
    assert app[0] == [] and wakes == [check.NEWS_TASK]


def test_trouble_at_github_is_retried(app):
    app[1][:] = [502, *app_answers()]
    assert check.private_reports_token(check.SUITE) == "PRIVATE-TOKEN"


@pytest.mark.skipif(os.name == "nt" or not shutil.which("openssl"), reason="needs openssl and /dev/stdin")
def test_the_proof_is_signed_with_the_key(tmp_path):
    key, public = tmp_path / "key.pem", tmp_path / "public.pem"
    subprocess.run(["openssl", "genrsa", "-out", key, "2048"], check=True, capture_output=True)
    subprocess.run(["openssl", "rsa", "-in", key, "-pubout", "-out", public], check=True, capture_output=True)

    def decode(part):
        return base64.urlsafe_b64decode(part + "=" * (-len(part) % 4))

    header, claims, signature = (proof := check._app_proof("ID", key.read_text(), 1000)).split(".")
    assert json.loads(decode(header)) == {"alg": "RS256", "typ": "JWT"}
    assert json.loads(decode(claims)) == {"iat": 940, "exp": 1300, "iss": "ID"}
    (tmp_path / "signature").write_bytes(decode(signature))
    (tmp_path / "text").write_text(proof.rpartition(".")[0])
    subprocess.run(["openssl", "dgst", "-sha256", "-verify", public, "-signature", tmp_path / "signature",
                    tmp_path / "text"], check=True, capture_output=True)
    with pytest.raises(check.CheckError, match="not a usable private key"):
        check._app_proof("ID", "SECRET", 1000)


@pytest.mark.parametrize("reports,drafts,code", [([{}], [], 0), ([], [{}, {}], 0), ([], [], 1)])
def test_the_app_can_be_tried_on_a_test_repository(github, wakes, capsys, reports, drafts, code):
    advisories = "repos/joshsmithxrm/throwaway/security-advisories"
    github[(advisories, "triage")], github[(advisories, "draft")] = reports, drafts
    assert check.main(["--test-private", "joshsmithxrm/throwaway"]) == code
    assert capsys.readouterr().out == (
        f"The App sees there: {len(reports)} private reports, {len(drafts)} draft advisories\n")
    assert wakes == []


def test_the_trial_refuses_the_real_repositories(github, capsys):
    github[(f"{SUITE}/security-advisories", "draft")] = [{}]
    assert check.main(["--test-private", check.SUITE.upper()]) == 1
    assert "sees" not in capsys.readouterr().out


def test_the_private_token_reaches_only_its_own_requests(monkeypatch):
    seen = []
    monkeypatch.setattr(check.subprocess, "run", lambda command, env=None, **_: (
        seen.append((command[2], env and env["GH_TOKEN"])) or subprocess.CompletedProcess(command, 0, "[1]")))
    check._get("public")
    check._get("private", "PRIVATE-TOKEN")
    assert seen == [("public", None), ("private", "PRIVATE-TOKEN")]


def test_a_failed_wake_up_fails_the_run_so_the_news_stays_in_the_window(github, monkeypatch, tmp_path):
    now = check.format_time(datetime.now(timezone.utc))
    github[(f"{SUITE}/issues", "all")] = [item(created=now)]
    monkeypatch.delenv("CLAUDE_WAKE_TOKEN", raising=False)
    monkeypatch.setenv("GITHUB_OUTPUT", str(tmp_path / "output"))
    assert check.main(["--scheduled"]) == 1
    assert (tmp_path / "output").read_text() == "reported=false\n"


@pytest.mark.parametrize("days,expected", [(44, False), (45.5, True), (47, False), (52.5, True), (55, False)])
def test_speaks_up_before_github_switches_the_schedule_off(github, days, expected):
    last = check.format_time(NOW - timedelta(days=days))
    github[f"{SUITE}/commits"] = [{"commit": {"committer": {"date": last}}}]
    assert check.quiet_notice_due(SINCE, NOW) is expected


def test_reads_every_page(monkeypatch):
    pages = {1: [{}] * 100, 2: [{}] * 3}
    monkeypatch.setattr(check, "_get", lambda endpoint: pages[int(endpoint.rsplit("=", 1)[1])])
    assert len(check._list("x?state=all")) == 103


def test_a_request_that_keeps_failing_is_an_error(monkeypatch):
    calls = []
    monkeypatch.setattr(check.time, "sleep", lambda _: None)
    monkeypatch.setattr(check.subprocess, "run", lambda *a, **k: calls.append(a) or subprocess.CompletedProcess(a, 1))
    with pytest.raises(check.CheckError):
        check._get("x")
    assert len(calls) == 3


@pytest.mark.parametrize("codes,expected,calls", [
    ([None], True, 1), ([503, None], True, 2), ([429, 429, 429], False, 3), ([500], False, 1), ([401], False, 1),
])
def test_wakes_once_and_never_prints_the_token(monkeypatch, capsys, codes, expected, calls):
    seen = []

    def urlopen(request, timeout):
        code = codes[len(seen)]
        seen.append(request)
        if code:
            raise urllib.error.HTTPError(request.full_url, code, "no", {}, io.BytesIO(b"TOKEN"))
        return io.BytesIO(b"{}")

    monkeypatch.setattr(check.urllib.request, "urlopen", urlopen)
    monkeypatch.setattr(check.time, "sleep", lambda _: None)
    monkeypatch.setenv("CLAUDE_PRIVATE_WAKE_URL", "https://example.invalid/fire")
    monkeypatch.setenv("CLAUDE_PRIVATE_WAKE_TOKEN", "TOKEN")
    problem = check.wake_claude(check.PRIVATE_REPORT_TASK)
    assert (problem is None) is expected and "TOKEN" not in str(problem)
    assert len(seen) == calls
    assert seen[0].get_header("Authorization") == "Bearer TOKEN"
    assert "TOKEN" not in capsys.readouterr().out


@pytest.mark.parametrize("token,sent", [("TOKEN\n", True), ("TO\nKEN", False)])
def test_a_line_break_in_a_token_never_ends_in_a_traceback(monkeypatch, token, sent):
    seen = []

    class Connection(http.client.HTTPConnection):
        def connect(self):
            seen.append("connected")
            raise ConnectionRefusedError

    # The real urlopen up to the network, because http.client is what refuses the token.
    monkeypatch.setattr(http.client, "HTTPConnection", Connection)
    monkeypatch.setattr(check.urllib.request, "urlopen", check.urllib.request.build_opener(
        check.urllib.request.ProxyHandler({})).open)
    monkeypatch.setenv("CLAUDE_PRIVATE_WAKE_URL", "http://example.invalid/fire")
    monkeypatch.setenv("CLAUDE_PRIVATE_WAKE_TOKEN", token)
    problem = check.wake_claude(check.PRIVATE_REPORT_TASK)
    assert bool(seen) is sent
    assert problem == f"{check.PRIVATE_REPORT_TASK}: {'URLError' if sent else 'ValueError'}"


def test_a_malformed_answer_is_a_failed_start(monkeypatch):
    def urlopen(request, timeout):
        raise http.client.BadStatusLine("odd")

    monkeypatch.setattr(check.urllib.request, "urlopen", urlopen)
    monkeypatch.setenv("CLAUDE_WAKE_URL", "https://example.invalid/fire")
    monkeypatch.setenv("CLAUDE_WAKE_TOKEN", "TOKEN")
    assert check.wake_claude(check.NEWS_TASK) == f"{check.NEWS_TASK}: BadStatusLine"


def test_a_test_start_names_the_task_that_failed(monkeypatch, capsys):
    monkeypatch.setattr(check, "wake_claude", lambda task: f"{task}: HTTP 401" if "PRIVATE" in task else None)
    assert check.main(["--test-wake"]) == 1
    assert capsys.readouterr().out == "CLAUDE_PRIVATE_WAKE: HTTP 401\n"


def test_only_the_job_that_is_tied_to_main_gets_the_tokens():
    text = (REPO_ROOT / ".github" / "workflows" / check.WORKFLOW).read_text(encoding="utf-8")
    jobs = yaml.safe_load(text)["jobs"]
    assert [name for name, job in jobs.items() if "secrets." in str(job)] == ["check"]
    assert jobs["check"]["environment"] == {"name": "outside-activity", "deployment": False}
    assert "github.event_name != 'pull_request'" in jobs["check"]["if"]
    assert "github.ref == 'refs/heads/main'" in jobs["check"]["if"]
