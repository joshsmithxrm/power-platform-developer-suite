"""Cross-input contracts for distributed runtime and the no-publish artifact route."""
from pathlib import Path
import xml.etree.ElementTree as ET

import pytest
import yaml

from scripts.ci.verify_public_release import MARKETPLACE_TARGETS

ROOT = Path(__file__).resolve().parents[2]
PATHS = [".github/workflows/release-cli.yml", ".github/workflows/full-verification.yml",
         ".github/workflows/extension-publish.yml", "src/PPDS.Extension/tools/bundle-cli.mjs"]


def small_vsix_evidence_contract(vsix):
    marker = "$" + "{{ matrix.target }}"
    large = [step for step in vsix["steps"]
             if step.get("with", {}).get("name") == "candidate-vsix-" + marker]
    small = [step for step in vsix["steps"]
             if step.get("with", {}).get("name") == "candidate-vsix-evidence-" + marker]
    assert len(large) == len(small) == 1
    small = small[0]
    assert small["uses"] == large[0]["uses"] == "actions/upload-artifact@v7"
    assert small["if"] == "always()"
    assert small["with"]["retention-days"] == large[0]["with"]["retention-days"] == 7
    root = "$" + "{{ runner.temp }}"
    rid = "$" + "{{ matrix.rid }}"
    expected = {f"{root}/ppds-vsix-build-{rid}/*.json",
                f"{root}/ppds-vsix-{rid}/*.json", f"{root}/ppds-vsix-{rid}/*.log"}
    actual = small["with"]["path"].splitlines()
    assert len(actual) == len(expected) and set(actual) == expected
    assert ".vsix" not in small["with"]["path"] and "src/" not in small["with"]["path"]
    assert {row["target"] for row in vsix["strategy"]["matrix"]["include"]} == {
        "win32-x64", "win32-arm64", "linux-x64", "darwin-x64", "darwin-arm64"}


def contract(sources):
    release, tests, extension = [yaml.safe_load(sources[p]) for p in PATHS[:3]]
    native = release["jobs"]["build"]
    smoke = tests["jobs"]["single-file-extraction"]
    vsix = tests["jobs"]["vsix-artifacts"]
    expected = {"win-x64", "win-arm64", "linux-x64", "osx-x64", "osx-arm64"}
    assert {r["rid"] for r in native["strategy"]["matrix"]["include"]} == expected
    assert {r["rid"] for r in smoke["strategy"]["matrix"]["include"]} == expected
    for job in [native, smoke]:
        commands = "\n".join(s.get("run", "") for s in job["steps"])
        assert "-f net10.0" in commands and "--self-contained" in commands
        assert "obj/Release/net10.0/${{ matrix.rid }}/Net462ReferenceAssemblies.zip" in commands
        assert "ReferenceCacheProbe/bin/Release/net8.0/ReferenceCacheProbe.dll" in commands
        assert "-f net8.0" not in commands
    bundler = sources[PATHS[3]]
    assert "const CLI_TARGET_FRAMEWORK = 'net10.0';" in bundler
    assert "'-f', CLI_TARGET_FRAMEWORK" in bundler
    assert "'obj', 'Release', CLI_TARGET_FRAMEWORK, rid" in bundler
    assert "net8.0" not in bundler
    for job in [native, smoke, vsix, extension["jobs"]["package"], tests["jobs"]["extension-release-rehearsal"]]:
        setup = [s for s in job["steps"] if str(s.get("uses", "")).startswith("actions/setup-dotnet@")]
        assert len(setup) == 1
        versions = setup[0]["with"]["dotnet-version"].splitlines()
        assert [v.strip() for v in versions if v.strip().startswith("10.")] == ["10.0.116"]
    target_map = {"win32-x64": "win-x64", "win32-arm64": "win-arm64", "linux-x64": "linux-x64", "darwin-x64": "osx-x64",
                  "darwin-arm64": "osx-arm64"}
    assert {r["target"]: r["rid"] for r in vsix["strategy"]["matrix"]["include"]} == target_map
    assert set(extension["jobs"]["package"]["strategy"]["matrix"]["target"]) == set(target_map)
    assert MARKETPLACE_TARGETS == target_map
    assert {r["rid"]: r["os"] for r in vsix["strategy"]["matrix"]["include"]} == {
        "win-x64": "windows-latest", "win-arm64": "windows-11-arm", "linux-x64": "ubuntu-latest", "osx-x64": "macos-15-intel", "osx-arm64": "macos-15"}
    assert vsix["permissions"] == {"contents": "read"}
    assert "environment" not in vsix and "secrets." not in str(vsix) and "id-token" not in str(vsix)
    assert all(s.get("with", {}).get("persist-credentials") is False for s in vsix["steps"] if str(s.get("uses", "")).startswith("actions/checkout@"))
    commands = "\n".join(s.get("run", "") for s in vsix["steps"])
    assert "npm ci --ignore-scripts" in commands and "--expected-version" not in commands
    assert "verify_native_distribution.py manifest" in commands and "verify_native_distribution.py vsix" in commands
    assert "node node_modules/@vscode/vsce/vsce package" in commands
    for forbidden in ["vsce publish", "nuget push", "gh release", "NuGet/login", "PLUGINS_SNK", "workflow run"]:
        assert forbidden not in str(vsix)
    assert "verify_native_distribution.py native" in str(smoke)
    assert "verify_native_distribution.py glibc" in str(smoke)
    small_vsix_evidence_contract(vsix)


def sources():
    return {p: (ROOT / p).read_text() for p in PATHS}


def test_distribution_inputs_are_coherent_and_candidate_route_is_no_publish():
    contract(sources())


@pytest.mark.parametrize("path,old,new", [
    (PATHS[0], "-f net10.0", "-f net8.0"),
    (PATHS[1], "obj/Release/net10.0/", "obj/Release/net8.0/"),
    (PATHS[3], "'obj', 'Release', CLI_TARGET_FRAMEWORK, rid", "'obj', 'Release', 'net8.0', rid"),
    (PATHS[2], "dotnet-version: '10.0.116'", "dotnet-version: '8.0.x'"),
    (PATHS[1], "    permissions:\n      contents: read\n    runs-on: ${{ matrix.os }}", "    permissions:\n      contents: write\n    runs-on: ${{ matrix.os }}"),
])
def test_stale_or_unsafe_runtime_input_fails(path, old, new):
    value = sources()
    assert old in value[path]
    value[path] = value[path].replace(old, new, 1)
    with pytest.raises(AssertionError):
        contract(value)


@pytest.mark.parametrize("path,job_name", [
    (PATHS[0], "build"),
    (PATHS[1], "single-file-extraction"),
    (PATHS[1], "vsix-artifacts"),
    (PATHS[2], "package"),
])
@pytest.mark.parametrize("sdk_version", ["10.0.115", "10.0.404"])
def test_each_distribution_job_rejects_stale_or_different_band_sdk(path, job_name, sdk_version):
    value = sources()
    workflow = yaml.safe_load(value[path])
    setup = next(s for s in workflow["jobs"][job_name]["steps"]
                 if str(s.get("uses", "")).startswith("actions/setup-dotnet@"))
    assert "10.0.116" in setup["with"]["dotnet-version"]
    setup["with"]["dotnet-version"] = setup["with"]["dotnet-version"].replace("10.0.116", sdk_version)
    value[path] = yaml.safe_dump(workflow)
    with pytest.raises(AssertionError):
        contract(value)


def test_package_targets_and_independent_fixtures_are_retained():
    for name in ["Auth", "Dataverse", "Migration", "Cli", "Mcp"]:
        project = ET.parse(ROOT / f"src/PPDS.{name}/PPDS.{name}.csproj")
        assert project.findtext(".//TargetFrameworks") == "net8.0;net9.0;net10.0"
    assert ET.parse(ROOT / "src/PPDS.Plugins/PPDS.Plugins.csproj").findtext(".//TargetFramework") == "net462"
    assert ET.parse(ROOT / "tests/fixtures/ReferenceCacheProbe/ReferenceCacheProbe.csproj").findtext(".//TargetFramework") == "net8.0"
    assert ET.parse(ROOT / "tests/fixtures/SingleFilePlugin/SingleFilePlugin.csproj").findtext(".//TargetFramework") == "net462"


def test_quiet_daemon_guard_precedes_all_startup_status_cache_and_http_access():
    program = (ROOT / "src/PPDS.Cli/Program.cs").read_text()
    warning_guard = program.index("var warned = !StartupUpdateNotifier.IsQuietDaemon(args)")
    assert warning_guard < program.index("&& ShowVersionWarning();") < program.index("new VersionWarningService()")
    assert program.count("ShowVersionWarning()") == 2, "Only the guarded call and the method itself"
    guard = program.index("&& !StartupUpdateNotifier.IsQuietDaemon(args)")
    first_io = program.index("ErrorOutput.WriteVersionHeader();")
    assert guard < first_io < program.index("ReadAndDeleteUpdateStatus();")
    assert guard < program.index("updateService.GetLastKnownResult()") < program.index("updateService.RefreshCacheInBackgroundIfStale")
    helper = (ROOT / "scripts/ci/verify_native_distribution.py").read_text()
    assert '[str(binary), "serve", "--quiet"]' in helper
    assert '"method": "_heartbeat"' in helper and '"auth/list"' not in helper


@pytest.mark.parametrize("mutation", ["vsix-binary", "repo-path", "name", "action", "condition", "matrix"])
def test_small_vsix_evidence_artifact_excludes_large_or_wrong_scope(mutation):
    workflow = yaml.safe_load(sources()[PATHS[1]])
    vsix = workflow["jobs"]["vsix-artifacts"]
    small = next(step for step in vsix["steps"]
                 if step.get("with", {}).get("name", "").startswith("candidate-vsix-evidence-"))
    if mutation == "vsix-binary":
        small["with"]["path"] += "\nsrc/PPDS.Extension/ppds-validation-*.vsix"
    if mutation == "repo-path":
        small["with"]["path"] += "\nsrc/PPDS.Extension/package.json"
    if mutation == "name":
        small["with"]["name"] = "candidate-vsix-evidence-without-target"
    if mutation == "action":
        small["uses"] = "actions/upload-artifact@v6"
    if mutation == "condition":
        small["if"] = "false"
    if mutation == "matrix":
        vsix["strategy"]["matrix"]["include"].pop()
    with pytest.raises(AssertionError):
        small_vsix_evidence_contract(vsix)


def test_five_small_vsix_evidence_artifacts_keep_the_existing_archive_upload():
    workflow = yaml.safe_load(sources()[PATHS[1]])
    vsix = workflow["jobs"]["vsix-artifacts"]
    small_vsix_evidence_contract(vsix)
    marker = "$" + "{{ matrix.target }}"
    large = next(step for step in vsix["steps"]
                 if step.get("with", {}).get("name") == "candidate-vsix-" + marker)
    assert "src/PPDS.Extension/ppds-validation-" + marker + ".vsix" in large["with"]["path"]
