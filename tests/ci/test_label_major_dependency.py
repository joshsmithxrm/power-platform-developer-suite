"""Behavior tests for shared-classifier dependency labeling."""
from __future__ import annotations

import json
import runpy
import subprocess
import sys
from pathlib import Path
from unittest.mock import patch

import pytest
import yaml

REPO_ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(REPO_ROOT / "scripts" / "ci"))

WORKFLOW_PATH = REPO_ROOT / ".github" / "workflows" / "dependabot-label.yml"

import label_major_dependency as labeler  # noqa: E402


REPO = "joshsmithxrm/power-platform-developer-suite"
PULLS = f"repos/{REPO}/pulls"
LABEL = {"name": "status:needs-evaluation"}


def make_pr(**fields):
    return {
        "number": 1, "state": "open",
        "user": {"login": "dependabot[bot]", "type": "Bot", "id": 49699333},
        "head": {"ref": "dependabot/nuget/example", "sha": "a" * 40,
                 "repo": {"full_name": REPO}},
        "base": {"ref": "develop", "sha": "b" * 40, "repo": {"full_name": REPO}},
        "title": "Bump example from 1 to 2", "body": "", "changed_files": 1,
        "labels": [{"name": "dependencies"}],
        **fields,
    }


def run(*responses, expected=0):
    """Provide exactly the expected REST responses. No live gh commands."""
    replies = [r if isinstance(r, Exception) else json.dumps(r) for r in responses]
    with patch.object(labeler, "_run_gh", side_effect=replies) as gh:
        assert labeler.main() == expected
    assert gh.call_count == len(replies)
    calls = [call.args[0] for call in gh.call_args_list]
    assert calls[0] == [
        "api", "--paginate", "--slurp",
        f"{PULLS}?state=open&sort=created&direction=asc&per_page=100",
    ]
    return calls


FILES = [[{"filename": "Directory.Packages.props"}]]


@pytest.mark.parametrize("title,branch,path", [
    ("ci: bump actions/setup-dotnet from 5 to 6", "dependabot/github_actions/setup-dotnet",
     ".github/workflows/build.yml"),
    ("deps(extension): bump vscode-jsonrpc from 8.2.1 to 9.0.1",
     "dependabot/npm_and_yarn/vscode-jsonrpc", "src/PPDS.Extension/package.json"),
    ("Update internal dependency", "dependabot/nuget/example", "Directory.Packages.props"),
])
def test_major_and_unknown_add_only_evaluation_label(title, branch, path):
    pr = make_pr(title=title)
    pr["head"]["ref"] = branch
    after = {**pr, "labels": [LABEL, *pr["labels"]]}
    calls = run([[pr]], pr, [[{"filename": path}]], pr, "", after)
    assert calls[1:] == [
        ["api", f"{PULLS}/1"],
        ["api", "--paginate", "--slurp", f"{PULLS}/1/files?per_page=100"],
        ["api", f"{PULLS}/1"],
        ["api", "--method", "POST", f"repos/{REPO}/issues/1/labels",
         "--field", "labels[]=status:needs-evaluation", "--silent"],
        ["api", f"{PULLS}/1"],
    ]


def test_minor_removes_only_stale_evaluation_label():
    after = make_pr(title="Bump example from 1.0 to 1.1")
    pr = {**after, "labels": [*after["labels"], LABEL]}
    calls = run([[pr]], pr, FILES, pr, "", after)
    assert calls[4] == ["api", "--method", "DELETE",
                        f"repos/{REPO}/issues/1/labels/status%3Aneeds-evaluation", "--silent"]


def test_no_writes_for_correct_labels_across_all_pages():
    humans = [make_pr(number=n, user={"login": "alice"}) for n in range(2, 102)]
    major = make_pr(labels=[LABEL], changed_files=101)
    minor = make_pr(number=102, title="Bump example from 1.0 to 1.1")
    files = [{"filename": f"{i}.cs"} for i in range(101)]
    calls = run([humans, [major, minor]], major, [files[:100], files[100:]], major,
                minor, FILES, minor)
    assert all("--method" not in call for call in calls)


def test_no_authority_from_dependencies_label_or_branch_or_bot_alias():
    fork = make_pr(number=1)
    fork["head"]["repo"]["full_name"] = "someone/fork"
    run([[fork, make_pr(number=2, user={"login": "app/dependabot"}),
          make_pr(number=3, user={"login": "alice"}), make_pr(number=4, state="closed")]])
    run([[]])


@pytest.mark.parametrize("bad", [
    [], {}, [[], [make_pr()]], [[make_pr(), make_pr()]],
    [[make_pr(number=0)]], [[make_pr(number=True)]],
    [[make_pr(user={"login": "dependabot[bot]", "type": "User", "id": 49699333})]],
    [[make_pr(user={"login": "dependabot[bot]", "type": "Bot", "id": 42})]],
    [[make_pr(head=None)]],
])
def test_invalid_inventory_fails_before_any_write(bad):
    run(bad, expected=2)


@pytest.mark.parametrize("edit", [
    {"number": 2}, {"state": "closed"}, {"user": {"login": "alice"}},
    {"title": "changed"}, {"body": "changed"}, {"labels": [LABEL]},
    {"head": {**make_pr()["head"], "sha": "c" * 40}},
    {"base": {**make_pr()["base"], "sha": "c" * 40}},
    {"head": {**make_pr()["head"], "repo": {"full_name": "owner/fork"}}},
    {"base": {**make_pr()["base"], "repo": {"full_name": "owner/fork"}}},
])
def test_race_before_mutation_fails_closed(edit):
    pr = make_pr()
    calls = run([[pr]], pr, FILES, {**pr, **edit}, expected=2)
    assert all("--method" not in call for call in calls)


def test_inventory_head_is_pinned():
    pr = make_pr()
    moved = make_pr()
    moved["head"]["sha"] = "c" * 40
    run([[pr]], moved, expected=2)


@pytest.mark.parametrize("files", [[], [[]], FILES, [[*FILES[0], *FILES[0]]]])
def test_incomplete_or_duplicate_files_fail_closed(files):
    pr = make_pr(changed_files=2)
    run([[pr]], pr, files, expected=2)


def test_unconfirmed_write_does_not_report_success():
    pr = make_pr()
    run([[pr]], pr, FILES, pr, "", pr, expected=2)


def test_rebase_during_write_is_reported_without_compensating_write():
    pr = make_pr()
    moved = make_pr(labels=[*pr["labels"], LABEL])
    moved["head"]["sha"] = "c" * 40
    calls = run([[pr]], pr, FILES, pr, "", moved, expected=2)
    assert sum("--method" in call for call in calls) == 1


@pytest.mark.parametrize("event,repo,args", [
    ("pull_request", REPO, []), ("schedule", "owner/fork", []),
    ("schedule", REPO, ["--pr", "1"]),
])
def test_refuses_other_cli_invocations(monkeypatch, event, repo, args):
    monkeypatch.setenv("GITHUB_EVENT_NAME", event)
    monkeypatch.setenv("GITHUB_REPOSITORY", repo)
    monkeypatch.setattr(sys, "argv", ["label_major_dependency.py", *args])
    with patch.object(subprocess, "run") as gh, pytest.raises(SystemExit, match="scheduled"):
        runpy.run_path(labeler.__file__, run_name="__main__")
    gh.assert_not_called()


def test_404_without_confirmed_absence_fails():
    pr = make_pr(labels=[LABEL], title="Bump example from 1.0 to 1.1")
    failure = labeler.GitHubCliError(["api"], 1, "gh: Not Found (HTTP 404)")
    run([[pr]], pr, FILES, pr, failure, pr, expected=2)


def test_failed_write_is_reported_and_does_not_starve_later_prs(capsys):
    pr, other = make_pr(), make_pr(number=2, labels=[LABEL])
    denied = labeler.GitHubCliError(["api"], 1, "denied (HTTP 403)")
    run([[pr, other]], pr, FILES, pr, denied, other, FILES, other, expected=2)
    output = capsys.readouterr()
    assert "#1" in output.err and "403" in output.err
    assert "#2: unchanged" in output.out


class TestApplyEvaluationLabel:
    def test_uses_issues_rest_endpoint_with_existing_issues_permission(self):
        with patch.object(labeler, "_run_gh", return_value="") as run_gh:
            labeler.apply_evaluation_label(42)
        run_gh.assert_called_once_with([
            "api", "--method", "POST",
            f"repos/{REPO}/issues/42/labels",
            "--field", "labels[]=status:needs-evaluation",
            "--silent",
        ])

    def test_removes_label_through_issues_rest_endpoint(self):
        with patch.object(labeler, "_run_gh", return_value="") as run_gh:
            labeler.remove_evaluation_label(42)
        run_gh.assert_called_once_with([
            "api", "--method", "DELETE",
            f"repos/{REPO}/issues/42/labels/status%3Aneeds-evaluation",
            "--silent",
        ])

    def test_remove_is_idempotent_when_rest_reports_verified_404(self):
        already_absent = labeler.GitHubCliError(
            ["api", "--method", "DELETE"],
            1,
            "gh: Label does not exist (HTTP 404)",
        )
        with patch.object(labeler, "_run_gh", side_effect=already_absent):
            labeler.remove_evaluation_label(42)

    @pytest.mark.parametrize("status", [401, 403, 422, 429, 500])
    def test_remove_surfaces_non_404_rest_failures(self, status: int):
        failure = labeler.GitHubCliError(
            ["api", "--method", "DELETE"],
            1,
            f"gh: request failed (HTTP {status})",
        )
        with patch.object(labeler, "_run_gh", side_effect=failure), \
             pytest.raises(labeler.GitHubCliError) as error:
            labeler.remove_evaluation_label(42)

        assert error.value.http_status == status

    def test_remove_surfaces_ambiguous_not_found_without_http_status(self):
        failure = labeler.GitHubCliError(
            ["api", "--method", "DELETE"],
            1,
            "gh: Label does not exist",
        )
        with patch.object(labeler, "_run_gh", side_effect=failure), \
             pytest.raises(labeler.GitHubCliError) as error:
            labeler.remove_evaluation_label(42)

        assert error.value.http_status is None

    def test_run_gh_preserves_verified_http_status(self):
        failure = subprocess.CalledProcessError(
            1,
            ["gh", "api"],
            stderr="gh: Label does not exist (HTTP 404)\n",
        )
        with patch.object(subprocess, "run", side_effect=failure), \
             pytest.raises(labeler.GitHubCliError) as error:
            labeler._run_gh(["api", "--method", "DELETE"])

        assert error.value.http_status == 404
        assert error.value.stderr == "gh: Label does not exist (HTTP 404)"

    def test_label_mutations_do_not_use_graphql_pr_edit(self):
        with patch.object(labeler, "_run_gh", return_value="") as run_gh:
            labeler.apply_evaluation_label(42)
            labeler.remove_evaluation_label(42)

        for call in run_gh.call_args_list:
            assert call.args[0][0] == "api"
            assert "pr" not in call.args[0]
            assert "edit" not in call.args[0]


class TestWorkflowSecurityContract:
    @staticmethod
    def _workflow() -> dict:
        return yaml.load(
            WORKFLOW_PATH.read_text(encoding="utf-8"),
            Loader=yaml.BaseLoader,
        )

    def test_scheduled_only_with_existing_permissions(self):
        workflow = self._workflow()
        assert workflow["on"] == {"schedule": [{"cron": "37 0,12 * * *"}]}
        assert workflow["permissions"] == {
            "contents": "read", "issues": "write", "pull-requests": "write",
        }
        assert workflow["concurrency"]["cancel-in-progress"] == "false"

    def test_only_default_branch_code_gets_token(self):
        job = self._workflow()["jobs"]["label-major-updates"]
        assert job["if"] == (
            f"github.repository == '{REPO}' && "
            "github.ref == format('refs/heads/{0}', github.event.repository.default_branch)"
        )
        checkout, setup, reconcile = job["steps"]
        assert checkout["uses"].startswith("actions/checkout@")
        assert checkout["with"] == {
            "ref": "${{ github.sha }}", "persist-credentials": "false",
        }
        assert setup["uses"].startswith("actions/setup-python@")
        assert reconcile["run"] == "python scripts/ci/label_major_dependency.py"
        assert reconcile["env"] == {"GH_TOKEN": "${{ secrets.GITHUB_TOKEN }}"}
