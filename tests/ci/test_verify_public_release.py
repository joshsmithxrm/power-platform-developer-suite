"""Behavior tests for public post-publish artifact verification (issue #1269)."""

from __future__ import annotations

import hashlib
import io
import json
from pathlib import Path
import re
import subprocess
from typing import Any, Sequence
import zipfile

import pytest
import yaml

from scripts.ci import verify_public_release as verifier


REPO_ROOT = Path(__file__).resolve().parents[2]


def completed(
    command: list[str] | tuple[str, ...],
    *,
    returncode: int = 0,
    stdout: str = "",
    stderr: str = "",
) -> subprocess.CompletedProcess[str]:
    return subprocess.CompletedProcess(command, returncode, stdout, stderr)


# What esbuild writes for a panel, minified as in a release.
PANEL_CODE = (
    'localResourceRoots:[o.Uri.joinPath(e,"node_modules"),o.Uri.joinPath(e,"dist")]});'
    'let r=t.asWebviewUri(o.Uri.joinPath(this.extensionUri,"node_modules","@vscode","kit","dist","kit.min.js")).toString(),'
    'n=t.asWebviewUri(o.Uri.joinPath(this.extensionUri,"dist","traces-panel.js")).toString();'
)
PANEL_FILES = ("dist/extension.js", "dist/traces-panel.js", "node_modules/@vscode/kit/dist/kit.min.js")


def write_panels(archive: zipfile.ZipFile, code: str = PANEL_CODE, files: Sequence[str] = PANEL_FILES) -> None:
    for file in files:
        archive.writestr(f"extension/{file}", code if file == "dist/extension.js" else "")


def make_vsix(
    *,
    target: str,
    extension_version: str = "1.6.1",
    cli_version: str = "1.6.1",
    informational_version: str | None = None,
    rid: str | None = None,
    panel_files: Sequence[str] = PANEL_FILES,
) -> bytes:
    stream = io.BytesIO()
    with zipfile.ZipFile(stream, "w") as archive:
        archive.writestr(
            "extension/package.json",
            json.dumps(
                {
                    "publisher": verifier.MARKETPLACE_PUBLISHER,
                    "name": verifier.MARKETPLACE_EXTENSION,
                    "version": extension_version,
                }
            ),
        )
        archive.writestr(
            "extension/bin/ppds.version.json",
            json.dumps(
                {
                    "schemaVersion": 1,
                    "rid": rid or verifier.MARKETPLACE_TARGETS[target],
                    "releaseVersion": cli_version,
                    "informationalVersion": informational_version or f"{cli_version}+abc1234",
                }
            ),
        )
        binary_name = "ppds.exe" if target.startswith("win32-") else "ppds"
        archive.writestr(f"extension/bin/{binary_name}", b"public bundled CLI")
        write_panels(archive, files=panel_files)
    return stream.getvalue()


def marketplace_payload(version: str, targets: list[str]) -> dict[str, Any]:
    return {
        "results": [
            {
                "extensions": [
                    {
                        "extensionName": verifier.MARKETPLACE_EXTENSION,
                        "publisher": {"publisherName": verifier.MARKETPLACE_PUBLISHER},
                        "versions": [
                            {
                                "version": version,
                                "targetPlatform": target,
                                "files": [
                                    {
                                        "assetType": "Microsoft.VisualStudio.Services.VSIXPackage",
                                        "source": f"https://public.example/{target}.vsix",
                                    }
                                ],
                            }
                            for target in targets
                        ],
                    }
                ]
            }
        ]
    }


@pytest.mark.parametrize(
    ("tag", "expected"),
    [
        ("v1.6.1", ("", "1.6.1")),
        ("v2.0.0-rc.1", ("", "2.0.0-rc.1")),
        ("Plugins-v3.1.1", ("Plugins", "3.1.1")),
        ("Extension-v1.7.0-beta.2", ("Extension", "1.7.0-beta.2")),
        ("Migration-v2.0.0-rc.1+build.7", ("Migration", "2.0.0-rc.1+build.7")),
    ],
)
def test_release_tag_parsing(tag: str, expected: tuple[str, str]) -> None:
    assert verifier.parse_release_tag(tag) == expected


@pytest.mark.parametrize(
    "tag",
    [
        "1.6.1",
        "-v1.6.1",
        "Plugins-1.6.1",
        "v01.6.1",
        "v1.6",
        "v1.6.1-01",
        "v1.6.1!",
    ],
)
def test_release_tag_parsing_fails_closed(tag: str) -> None:
    with pytest.raises(verifier.VerificationError):
        verifier.parse_release_tag(tag)


@pytest.mark.parametrize(
    ("output", "expected"),
    [
        ("1.6.1\n", "1.6.1"),
        ("ppds 1.6.1\n", "1.6.1"),
        ("ppds-mcp-server 1.7.0-beta.2+build.7\r\n", "1.7.0-beta.2+build.7"),
    ],
)
def test_cli_version_output_is_one_complete_strict_semver_token(
    output: str, expected: str
) -> None:
    assert verifier.extract_cli_version(output) == expected


@pytest.mark.parametrize(
    "output",
    [
        "1.6.1.0",
        "1.6.1-01",
        "v01.6.1",
        "prefix1.6.1",
        "1.6.1junk",
        "ppds 1.6.1 trailing",
        "ppds release=1.6.1",
        "ppds １.6.1",
    ],
)
def test_cli_version_output_rejects_partial_or_malformed_versions(output: str) -> None:
    with pytest.raises(verifier.VerificationError, match="complete strict"):
        verifier.extract_cli_version(output)


@pytest.mark.parametrize("tag", ["Auth-v2.0.0", "Cli-v2.0.0", "Extension-v2.0.0", "Query-v2.0.0"])
def test_a_tag_without_packages_is_refused(tag: str) -> None:
    with pytest.raises(verifier.VerificationError, match="Unsupported NuGet release tag"):
        verifier.verify_nuget(tag, attempts=1)


def nupkg(content: bytes = b"library", *, signed: bool = False) -> bytes:
    stream = io.BytesIO()
    with zipfile.ZipFile(stream, "w") as archive:
        archive.writestr("lib/net8.0/library.dll", content)
        if signed:
            archive.writestr(".signature.p7s", b"added by nuget.org")
    return stream.getvalue()


def shared_release(folder: Path, changed: str | None = None) -> tuple[Any, Any]:
    """Public packages that match the built ones in ``folder``, except ``changed``."""

    for package in verifier.RELEASES["v"]:
        (folder / f"{package}.2.0.0.nupkg").write_bytes(nupkg())

    def fetch(url: str, method: str, headers: dict[str, str], body: bytes | None) -> bytes:
        if url.endswith("/index.json"):
            return json.dumps({"versions": ["2.0.0"]}).encode()
        replaced = changed is not None and f"/{changed.casefold()}/" in url
        return nupkg(b"something else" if replaced else b"library", signed=True)

    def runner(command: list[str], cwd: Path, env: dict[str, str]) -> subprocess.CompletedProcess[str]:
        return completed(command, stdout="2.0.0\n")

    return fetch, runner


def test_every_package_of_the_shared_tag_is_checked(tmp_path: Path) -> None:
    fetch, runner = shared_release(tmp_path)
    results = verifier.verify_nuget("v2.0.0", built=tmp_path, attempts=1, fetch=fetch, runner=runner)
    assert [row["package"] for row in results] == list(verifier.RELEASES["v"])


@pytest.mark.parametrize("changed", verifier.RELEASES["v"])
def test_a_public_package_that_this_release_did_not_build_is_refused(tmp_path: Path, changed: str) -> None:
    fetch, runner = shared_release(tmp_path, changed)
    with pytest.raises(verifier.VerificationError, match=f"Public {changed} 2.0.0 is not the package"):
        verifier.verify_nuget("v2.0.0", built=tmp_path, attempts=1, fetch=fetch, runner=runner)


def test_a_rehearsal_takes_ppds_packages_from_the_folder_only(tmp_path: Path) -> None:
    configs: list[str] = []

    def no_network(*args: Any) -> bytes:
        pytest.fail("a rehearsal must not look for the packages on nuget.org")

    def runner(command: list[str], cwd: Path, env: dict[str, str]) -> subprocess.CompletedProcess[str]:
        if "--configfile" in command:
            configs.append(Path(command[command.index("--configfile") + 1]).read_text())
        return completed(command, stdout="999.0.0\n")

    results = verifier.verify_nuget("v999.0.0", feed=tmp_path, fetch=no_network, runner=runner)

    assert {row["channel"] for row in results} == {"rehearsal"} and len(configs) == 4
    for config in configs:
        assert str(tmp_path.resolve()) in config
        assert '<packageSource key="rehearsal"><package pattern="PPDS.*" />' in config


def test_a_library_that_does_not_compile_is_refused() -> None:
    def fetch(url: str, method: str, headers: dict[str, str], body: bytes | None) -> bytes:
        return json.dumps({"versions": ["1.6.1"]}).encode()

    def runner(command: list[str], cwd: Path, env: dict[str, str]) -> subprocess.CompletedProcess[str]:
        return completed(command, returncode=int(command[1] == "build"), stdout="error CS0246")

    with pytest.raises(verifier.VerificationError, match="does not compile: error CS0246"):
        verifier.verify_nuget_once("PPDS.Dataverse", "1.6.1", fetch=fetch, runner=runner)


def test_polling_retries_at_two_minute_intervals_then_succeeds() -> None:
    calls = 0
    sleeps: list[float] = []

    def probe() -> str:
        nonlocal calls
        calls += 1
        if calls < 3:
            raise verifier.ArtifactPending("still propagating")
        return "ready"

    result = verifier.poll_until_available(
        probe,
        "artifact",
        attempts=3,
        sleep=sleeps.append,
        notice=lambda _: None,
    )

    assert result == "ready"
    assert calls == 3
    assert sleeps == [120, 120]


def test_polling_timeout_is_bounded_and_does_not_sleep_after_last_attempt() -> None:
    calls = 0
    sleeps: list[float] = []

    def probe() -> None:
        nonlocal calls
        calls += 1
        raise verifier.ArtifactPending("not indexed")

    with pytest.raises(verifier.VerificationError, match="after 4 attempts"):
        verifier.poll_until_available(
            probe,
            "artifact",
            attempts=4,
            sleep=sleeps.append,
            notice=lambda _: None,
        )

    assert calls == 4
    assert sleeps == [120, 120, 120]


def test_nuget_library_restore_uses_only_clean_public_feed() -> None:
    observed: dict[str, Any] = {}

    def fetch(url: str, method: str, headers: dict[str, str], body: bytes | None) -> bytes:
        assert url.endswith("/ppds.migration/index.json")
        return json.dumps({"versions": ["1.6.1"]}).encode()

    def runner(command: list[str], cwd: Path, env: dict[str, str]) -> subprocess.CompletedProcess[str]:
        if command[1] == "build":
            observed["source"] = (cwd / "Verify.cs").read_text()
            return completed(command)
        observed["command"] = command
        observed["config"] = Path(command[command.index("--configfile") + 1]).read_text()
        observed["project"] = Path(command[2]).read_text()
        observed["packages"] = env["NUGET_PACKAGES"]
        return completed(command)

    result = verifier.verify_nuget_once(
        "PPDS.Migration", "1.6.1", fetch=fetch, runner=runner
    )

    assert result["package"] == "PPDS.Migration"
    assert observed["command"][:2] == ["dotnet", "restore"]
    assert "--no-cache" in observed["command"]
    assert "<clear />" in observed["config"]
    assert observed["config"].count("<add ") == 1
    assert verifier.NUGET_SOURCE in observed["config"]
    assert 'PackageReference Include="PPDS.Migration" Version="1.6.1"' in observed["project"]
    assert observed["packages"] in observed["command"]
    assert "typeof(PPDS.Migration.Export.IExporter)" in observed["source"]


def test_public_cli_is_installed_to_temp_and_version_checked() -> None:
    commands: list[list[str]] = []

    def fetch(url: str, method: str, headers: dict[str, str], body: bytes | None) -> bytes:
        return json.dumps({"versions": ["1.6.1"]}).encode()

    def runner(command: list[str], cwd: Path, env: dict[str, str]) -> subprocess.CompletedProcess[str]:
        commands.append(command)
        if command[:3] == ["dotnet", "tool", "install"]:
            return completed(command)
        return completed(command, stdout="ppds 1.6.1\n")

    verifier.verify_nuget_once("PPDS.Cli", "1.6.1", fetch=fetch, runner=runner)

    assert commands[0][:4] == ["dotnet", "tool", "install", "PPDS.Cli"]
    assert "--tool-path" in commands[0]
    assert "--global" not in commands[0]
    assert commands[1][-1] == "--version"


def test_public_cli_version_mismatch_fails() -> None:
    def fetch(url: str, method: str, headers: dict[str, str], body: bytes | None) -> bytes:
        return json.dumps({"versions": ["1.6.1"]}).encode()

    def runner(command: list[str], cwd: Path, env: dict[str, str]) -> subprocess.CompletedProcess[str]:
        if command[:3] == ["dotnet", "tool", "install"]:
            return completed(command)
        return completed(command, stdout="ppds 9.9.9\n")

    with pytest.raises(verifier.VerificationError, match="version mismatch"):
        verifier.verify_nuget_once("PPDS.Cli", "1.6.1", fetch=fetch, runner=runner)


def test_public_mcp_launcher_exits_zero_and_reports_exact_version() -> None:
    commands: list[list[str]] = []

    def fetch(url: str, method: str, headers: dict[str, str], body: bytes | None) -> bytes:
        return json.dumps({"versions": ["1.6.1"]}).encode()

    def runner(command: list[str], cwd: Path, env: dict[str, str]) -> subprocess.CompletedProcess[str]:
        commands.append(command)
        if command[:3] == ["dotnet", "tool", "install"]:
            return completed(command)
        return completed(command, returncode=0, stdout="1.6.1\n")

    verifier.verify_nuget_once("PPDS.Mcp", "1.6.1", fetch=fetch, runner=runner)

    assert commands[0][:4] == ["dotnet", "tool", "install", "PPDS.Mcp"]
    assert Path(commands[1][0]).stem == "ppds-mcp-server"
    assert commands[1][1] == "--version"


def test_public_mcp_failed_launcher_fails_verification() -> None:
    def fetch(url: str, method: str, headers: dict[str, str], body: bytes | None) -> bytes:
        return json.dumps({"versions": ["1.6.1"]}).encode()

    def runner(command: list[str], cwd: Path, env: dict[str, str]) -> subprocess.CompletedProcess[str]:
        if command[:3] == ["dotnet", "tool", "install"]:
            return completed(command)
        return completed(command, returncode=23, stderr="launcher failed")

    with pytest.raises(verifier.VerificationError, match="exit code 23"):
        verifier.verify_nuget_once("PPDS.Mcp", "1.6.1", fetch=fetch, runner=runner)


def test_public_mcp_wrong_version_fails_verification() -> None:
    def fetch(url: str, method: str, headers: dict[str, str], body: bytes | None) -> bytes:
        return json.dumps({"versions": ["1.6.1"]}).encode()

    def runner(command: list[str], cwd: Path, env: dict[str, str]) -> subprocess.CompletedProcess[str]:
        if command[:3] == ["dotnet", "tool", "install"]:
            return completed(command)
        return completed(command, stdout="1.6.2\n")

    with pytest.raises(verifier.VerificationError, match="version mismatch"):
        verifier.verify_nuget_once("PPDS.Mcp", "1.6.1", fetch=fetch, runner=runner)


def test_checksum_parser_requires_exact_binary_coverage() -> None:
    digest = "a" * 64
    text = "\n".join(f"{digest}  {name}" for name in verifier.GITHUB_BINARY_ASSETS[:-1])
    with pytest.raises(verifier.VerificationError, match="coverage mismatch"):
        verifier.parse_checksums(text)


def test_github_release_checksum_mismatch_fails_before_execution() -> None:
    contents = {name: f"content:{name}".encode() for name in verifier.GITHUB_BINARY_ASSETS}
    checksums = {
        name: hashlib.sha256(content).hexdigest() for name, content in contents.items()
    }
    checksums["ppds-linux-x64"] = "0" * 64
    checksum_text = "\n".join(
        f"{checksums[name]}  {name}" for name in verifier.GITHUB_BINARY_ASSETS
    ).encode()
    release = {
        "draft": False,
        "assets": [
            {"name": name, "browser_download_url": f"https://public.example/{name}"}
            for name in (*verifier.GITHUB_BINARY_ASSETS, verifier.GITHUB_CHECKSUM_ASSET)
        ],
    }

    def fetch(url: str, method: str, headers: dict[str, str], body: bytes | None) -> bytes:
        name = url.rsplit("/", 1)[-1]
        if "/releases/tags/" in url:
            return json.dumps(release).encode()
        if name == verifier.GITHUB_CHECKSUM_ASSET:
            return checksum_text
        return contents[name]

    def should_not_run(*args: Any) -> subprocess.CompletedProcess[str]:
        pytest.fail("a mismatched binary must not be executed")

    with pytest.raises(verifier.VerificationError, match="checksum mismatch"):
        verifier.verify_github_release_once(
            "v1.6.1", fetch=fetch, runner=should_not_run
        )


def test_marketplace_requires_all_five_public_targets() -> None:
    targets = list(verifier.MARKETPLACE_TARGETS)[:-1]
    with pytest.raises(verifier.ArtifactPending, match="missing public targets"):
        verifier.marketplace_version_assets(marketplace_payload("1.6.1", targets), "1.6.1")


def test_marketplace_duplicate_target_fails_closed() -> None:
    targets = [*verifier.MARKETPLACE_TARGETS, "win32-x64"]
    with pytest.raises(verifier.VerificationError, match="duplicate target"):
        verifier.marketplace_version_assets(marketplace_payload("1.6.1", targets), "1.6.1")


def test_marketplace_downloads_and_validates_every_target() -> None:
    targets = list(verifier.MARKETPLACE_TARGETS)
    payload = marketplace_payload("1.6.1", targets)
    downloads: list[str] = []

    def fetch(url: str, method: str, headers: dict[str, str], body: bytes | None) -> bytes:
        if method == "POST":
            assert body == verifier.marketplace_query_body()
            return json.dumps(payload).encode()
        target = Path(url).stem
        downloads.append(target)
        return make_vsix(target=target)

    result = verifier.verify_marketplace_once("1.6.1", fetch=fetch)

    assert result["targets"] == sorted(targets)
    assert sorted(downloads) == sorted(targets)


@pytest.mark.parametrize(
    ("kwargs", "message"),
    [
        ({"extension_version": "9.9.9"}, "VSIX version mismatch"),
        ({"cli_version": "9.9.9"}, "Bundled CLI version mismatch"),
        ({"rid": "wrong-rid"}, "Bundled CLI target mismatch"),
        ({"panel_files": PANEL_FILES[:2]}, "does not contain: node_modules/@vscode/kit/dist/kit.min.js"),
    ],
)
def test_marketplace_version_target_and_content_mismatches_fail(
    kwargs: dict[str, Any], message: str
) -> None:
    target = "linux-x64"
    contents = make_vsix(target=target, **kwargs)
    with pytest.raises(verifier.VerificationError, match=message):
        verifier.verify_vsix(
            contents,
            target=target,
            version="1.6.1",
        )


@pytest.mark.parametrize("tag", ["Extension-v2.0.2", "Plugins-v3.1.2"])
def test_marketplace_takes_only_the_shared_tag(tag: str) -> None:
    with pytest.raises(verifier.VerificationError, match=r"Expected a v\* tag"):
        verifier.verify_marketplace(tag, fetch=lambda *args: pytest.fail("no request before the tag is checked"))


def panel_archive(**kwargs: Any) -> zipfile.ZipFile:
    stream = io.BytesIO()
    with zipfile.ZipFile(stream, "w") as archive:
        write_panels(archive, **kwargs)
    return zipfile.ZipFile(stream)


READABLE_PANEL_CODE = PANEL_CODE.replace(",", ",\n    ").replace('"', "'")


@pytest.mark.parametrize("code", [PANEL_CODE, READABLE_PANEL_CODE], ids=["minified", "readable"])
def test_every_file_that_a_panel_loads_must_be_in_the_package(code: str) -> None:
    verifier.require_panel_files(panel_archive(code=code))
    for missing in PANEL_FILES[1:]:
        others = [file for file in PANEL_FILES if file != missing]
        with pytest.raises(verifier.VerificationError, match=f"does not contain: {re.escape(missing)}$"):
            verifier.require_panel_files(panel_archive(code=code, files=others))


def test_every_file_that_a_packed_style_loads_must_be_in_the_package() -> None:
    style = (
        '@font-face{src:url("./icons-AB12.ttf") format("truetype")}.a{background:url(img/a.png?v=1)}'
        ".b{background:url(data:image/png;base64,AAAA)}.c{background:url('https://example.test/x.png')}.d{fill:url(#mask)}"
    )

    def archive(*files: str) -> zipfile.ZipFile:
        stream = io.BytesIO()
        with zipfile.ZipFile(stream, "w") as package:
            write_panels(package)
            package.writestr("extension/dist/traces-panel.css", style)
            for file in files:
                package.writestr(f"extension/{file}", "")
        return zipfile.ZipFile(stream)

    verifier.require_panel_files(archive("dist/icons-AB12.ttf", "dist/img/a.png"))
    with pytest.raises(verifier.VerificationError, match=r"styles load .* does not contain: dist/icons-AB12\.ttf$"):
        verifier.require_panel_files(archive("dist/img/a.png"))
    with pytest.raises(verifier.VerificationError, match=r"does not contain: dist/img/a\.png$"):
        verifier.require_panel_files(archive("dist/icons-AB12.ttf"))


def test_a_check_that_no_longer_finds_the_files_of_a_panel_fails() -> None:
    with pytest.raises(verifier.VerificationError, match="Cannot tell .*dist/traces-panel.js"):
        verifier.require_panel_files(panel_archive(code="let r=t.asWebviewUri(where(name));"))
    with pytest.raises(verifier.VerificationError, match="no panel script"):
        verifier.require_panel_files(panel_archive(code="", files=PANEL_FILES[:1]))


def test_failure_exits_with_escalation_and_no_rollback(monkeypatch: pytest.MonkeyPatch, capsys: pytest.CaptureFixture[str]) -> None:
    def fail_verification(*args: Any, **kwargs: Any) -> dict[str, Any]:
        raise verifier.VerificationError("public artifact is corrupt")

    monkeypatch.setattr(verifier, "verify_github_release", fail_verification)
    with pytest.raises(SystemExit) as exit_info:
        verifier.main(["--attempts", "1", "github", "--tag", "v1.6.1"])

    assert exit_info.value.code == 1
    error = capsys.readouterr().err
    assert "::error title=Public artifact verification failed::" in error
    assert "STOP AND ESCALATE" in error
    assert "were not modified" in error
    assert "Do not automatically unpublish, delete, deprecate, or replace" in error


def load_workflow(name: str) -> dict[str, Any]:
    return yaml.safe_load(
        (REPO_ROOT / ".github" / "workflows" / name).read_text(encoding="utf-8")
    )


def assert_isolated_verifier_job(
    workflow: dict[str, Any], job_name: str, publishing_job: str
) -> dict[str, Any]:
    job = workflow["jobs"][job_name]
    assert job["needs"] == publishing_job
    assert job["permissions"] == {"contents": "read"}
    checkout = next(step for step in job["steps"] if str(step.get("uses", "")).startswith("actions/checkout@"))
    assert checkout["with"]["persist-credentials"] is False
    serialized = json.dumps(job)
    assert "NUGET_API_KEY" not in serialized
    assert "ADO_MARKETPLACE_PAT" not in serialized
    assert "GH_TOKEN" not in serialized
    return job


def test_publish_workflows_run_verification_in_follow_on_jobs() -> None:
    nuget = load_workflow("publish-nuget.yml")
    assert nuget["permissions"] == {"contents": "read"}
    nuget_job = assert_isolated_verifier_job(
        nuget, "verify-public-artifact", "publish"
    )
    assert "verify_public_release.py nuget" in nuget_job["steps"][-1]["run"]
    assert '--built "$RUNNER_TEMP/nuget-built"' in nuget_job["steps"][-1]["run"]
    assert nuget["jobs"]["publish"]["outputs"] == {
        "tag": "${{ steps.verify-handoff.outputs.tag }}",
        "artifact-id": "${{ needs.build-package.outputs.artifact-id }}",
    }
    checkout = next(step for step in nuget_job["steps"] if str(step.get("uses", "")).startswith("actions/checkout@"))
    assert checkout["with"]["ref"] == "${{ github.sha }}"
    assert "NUGET_API_KEY" not in json.dumps(nuget_job)

    cli = load_workflow("release-cli.yml")
    assert cli["permissions"] == {"contents": "read"}
    assert cli["jobs"]["release"]["permissions"] == {"contents": "write"}
    # The same gate as the NuGet upload, so a tag that one refuses cannot be published by the other.
    assert cli["jobs"]["release"]["environment"] == nuget["jobs"]["publish"]["environment"] == "release"
    cli_job = assert_isolated_verifier_job(
        cli, "verify-public-release", "release"
    )
    assert "verify_public_release.py github" in cli_job["steps"][-1]["run"]
    assert all(
        "verify_public_release.py" not in str(step.get("run", ""))
        for step in cli["jobs"]["release"]["steps"]
    )


def test_marketplace_verification_waits_for_full_publish_matrix() -> None:
    workflow = load_workflow("extension-publish.yml")
    assert workflow["permissions"] == {"contents": "read"}
    publish = workflow["jobs"]["publish"]
    matrix_targets = set(workflow["jobs"]["package"]["strategy"]["matrix"]["target"])
    assert matrix_targets == set(verifier.MARKETPLACE_TARGETS)
    assert set(publish["strategy"]["matrix"]["target"]) == matrix_targets
    assert publish["needs"] == "package"

    verification = workflow["jobs"]["verify-public-artifacts"]
    assert_isolated_verifier_job(
        workflow, "verify-public-artifacts", "publish"
    )
    assert "!inputs.dry_run" in verification["if"]
    verify_step = verification["steps"][-1]
    assert "verify_public_release.py marketplace" in verify_step["run"]
    assert '--tag "$GITHUB_REF_NAME"' in verify_step["run"]
    assert "env" not in verify_step, "public verification must not receive publishing secrets"


def test_polling_defaults_are_bounded_two_minute_checks() -> None:
    assert verifier.POLL_INTERVAL_SECONDS == 120
    assert 1 < verifier.MAX_POLL_ATTEMPTS <= 30
