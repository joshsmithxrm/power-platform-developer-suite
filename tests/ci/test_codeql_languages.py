"""CodeQL scans both shipped languages: the C# code and the extension's TypeScript."""
from __future__ import annotations

from pathlib import Path

import yaml

ROOT = Path(__file__).resolve().parents[2]


def load(path: str) -> dict:
    return yaml.safe_load((ROOT / path).read_text(encoding="utf-8"))


def test_both_languages_are_analysed_with_their_own_configuration():
    workflow = load(".github/workflows/codeql.yml")
    job = workflow["jobs"]["analyze"]
    legs = {leg["language"]: leg for leg in job["strategy"]["matrix"]["include"]}
    assert set(legs) == {"csharp", "javascript-typescript"}
    assert job["strategy"]["fail-fast"] is False  # One language failing must not hide the other's result.
    # The check names are "Analyze C#" and "Analyze TypeScript", and each leg has its own configuration.
    assert job["name"] == "Analyze ${{ matrix.name }}"
    assert legs["csharp"] == {
        "language": "csharp", "name": "C#", "config": "./.github/codeql/codeql-config.yml", "timeout": 45}
    assert legs["javascript-typescript"] == {
        "language": "javascript-typescript", "name": "TypeScript",
        "config": "./.github/codeql/codeql-typescript-config.yml", "timeout": 10}
    for leg in legs.values():
        assert (ROOT / leg["config"]).is_file(), leg["config"]
    assert load(legs["csharp"]["config"])["queries"] == [{"uses": "security-and-quality"}]

    steps = {step["name"]: step for step in job["steps"]}
    assert steps["Initialize CodeQL"]["with"] == {
        "languages": "${{ matrix.language }}", "config-file": "${{ matrix.config }}"}
    assert steps["Perform CodeQL Analysis"]["with"]["category"] == "/language:${{ matrix.language }}"
    assert steps["Checkout repository"]["with"]["persist-credentials"] is False
    # Only the C# leg builds; neither the analysis nor the upload is conditional or optional.
    for name in ("Setup .NET SDK", "Build solution"):
        assert steps[name]["if"] == "matrix.language == 'csharp'"
    for name in ("Initialize CodeQL", "Perform CodeQL Analysis"):
        assert "if" not in steps[name] and "continue-on-error" not in steps[name]


def test_scans_run_unless_the_instruction_only_proof_succeeds():
    """PRs need results on their final head, including root-only dependency edits."""
    workflow = load(".github/workflows/codeql.yml")
    triggers = workflow.get("on", workflow.get(True))
    # No paths, paths-ignore, branches-ignore or types: every opened, pushed or reopened pull request to either branch.
    assert triggers["pull_request"] == {"branches": ["main", "develop"]}
    proof = workflow["jobs"]["instruction-pr"]
    assert proof["if"] == "github.event_name == 'pull_request' && github.base_ref == 'develop'"
    assert proof["permissions"] == {"contents": "read"}
    job = workflow["jobs"]["analyze"]
    assert job["needs"] == "instruction-pr"
    assert job["if"] == ("${{ !cancelled() && (needs.instruction-pr.result != 'success' || "
                         "needs.instruction-pr.outputs.instructions_only != 'true') }}")
    assert "continue-on-error" not in job
    assert set(job["strategy"]["matrix"]) == {"include"}


def test_each_branch_keeps_its_own_code_scanning_baseline():
    """PRs are compared with their base branch's latest analysis; a paths list of everything the C# build
    compiles (docs-gen projects, Directory.*.props, global.json, NuGet.config...) would go stale."""
    workflow = load(".github/workflows/codeql.yml")
    triggers = workflow.get("on", workflow.get(True))
    assert triggers["push"] == {"branches": ["main", "develop"]}
    # The weekly and the manual run have no path filter, so both legs always run there.
    assert triggers["schedule"] == [{"cron": "0 9 * * 1"}]
    assert "workflow_dispatch" in triggers


def test_a_new_push_cancels_only_the_same_pull_requests_older_run():
    """The run a push starts is for the new head, so cancelling the older one never leaves the head
    without a result. Runs for main, the schedule and manual runs each have a group of their own and
    are never cancelled, nor replaced while pending."""
    workflow = load(".github/workflows/codeql.yml")
    assert "concurrency" not in workflow["jobs"]["analyze"]
    assert workflow["concurrency"] == {
        "group": "${{ github.event_name == 'pull_request' && format('codeql-pr-{0}', github.event.pull_request.number)"
                 " || format('codeql-run-{0}', github.run_id) }}",
        "cancel-in-progress": "${{ github.event_name == 'pull_request' }}",
    }


def test_each_leg_has_a_timeout_well_above_its_longest_recent_run():
    """Measured 2026-11-18 to 2026-11-24: C# longest 21 min of 119 runs, TypeScript longest 88 s of 48.
    Bound a stalled analysis so the current head can be retried."""
    job = load(".github/workflows/codeql.yml")["jobs"]["analyze"]
    assert job["timeout-minutes"] == "${{ matrix.timeout }}"
    legs = {leg["language"]: leg for leg in job["strategy"]["matrix"]["include"]}
    longest_minutes = {"csharp": 21, "javascript-typescript": 88 / 60}
    for language, leg in legs.items():
        assert type(leg["timeout"]) is int
        assert 2 * longest_minutes[language] <= leg["timeout"] <= 60, (language, leg["timeout"])


def test_typescript_scan_covers_the_extension_source_with_security_queries():
    config = load(".github/codeql/codeql-typescript-config.yml")
    assert config["paths"] == ["src/PPDS.Extension"]
    assert config["queries"] == [{"uses": "security-extended"}]
    # Source directories must not be excluded; only tests, build output and dependencies are.
    assert not any(entry.startswith("src/PPDS.Extension/src") for entry in config["paths-ignore"])
    assert config["paths-ignore"] == [
        "src/PPDS.Extension/e2e/**", "**/__tests__/**", "**/*.test.ts", "**/*.test.mjs",
        "src/PPDS.Extension/dist/**", "**/node_modules/**"]
