#!/usr/bin/env python3
"""Verify that a PPDS release is usable from its public distribution channel.

This script deliberately uses only public, unauthenticated endpoints.  It is run
after publishing has completed and is read-only: failures stop the workflow and
require human escalation; they never attempt to alter a published artifact.
"""

from __future__ import annotations

import argparse
import hashlib
import io
import json
import os
import posixpath
from pathlib import Path
import re
import stat
import subprocess
import sys
import tempfile
import time
from typing import Any, Callable, Mapping, NoReturn, Sequence
from urllib.error import HTTPError, URLError
from urllib.parse import quote
from urllib.request import Request, urlopen
from xml.sax.saxutils import quoteattr
import zipfile

if __package__ in {None, ""}:
    sys.path.insert(0, str(Path(__file__).resolve().parents[2]))
from scripts.ci.verify_nuget_handoff import Error as HandoffError, RELEASES, package_contents, package_url


POLL_INTERVAL_SECONDS = 120
MAX_POLL_ATTEMPTS = 30
HTTP_TIMEOUT_SECONDS = 60
PROCESS_TIMEOUT_SECONDS = 600

REPOSITORY = "joshsmithxrm/power-platform-developer-suite"
MARKETPLACE_PUBLISHER = "JoshSmithXRM"
MARKETPLACE_EXTENSION = "power-platform-developer-suite"
NUGET_SOURCE = "https://api.nuget.org/v3/index.json"

# The shared release tag is ``v2.0.0``. Every other release tag is ``Name-v2.0.0``.
SHARED = ""

# A type from each library, so the check compiles against the package instead of only restoring it.
LIBRARY_TYPES = {
    "PPDS.Dataverse": "PPDS.Dataverse.Pooling.IDataverseConnectionPool",
    "PPDS.Migration": "PPDS.Migration.Export.IExporter",
    "PPDS.Plugins": "PPDS.Plugins.CustomApiAttribute",
}

TOOL_COMMANDS = {
    "PPDS.Cli": "ppds",
    "PPDS.Mcp": "ppds-mcp-server",
}

GITHUB_BINARY_ASSETS = (
    "ppds-win-x64.exe",
    "ppds-win-arm64.exe",
    "ppds-osx-x64",
    "ppds-osx-arm64",
    "ppds-linux-x64",
)
GITHUB_CHECKSUM_ASSET = "checksums.sha256"

MARKETPLACE_TARGETS = {
    "win32-x64": "win-x64",
    "win32-arm64": "win-arm64",
    "linux-x64": "linux-x64",
    "darwin-x64": "osx-x64",
    "darwin-arm64": "osx-arm64",
}

SEMVER_NUMERIC_IDENTIFIER = r"(?:0|[1-9][0-9]*)"
SEMVER_PRERELEASE_IDENTIFIER = (
    r"(?:0|[1-9][0-9]*|[0-9]*[A-Za-z-][0-9A-Za-z-]*)"
)
SEMVER_BUILD_IDENTIFIER = r"[0-9A-Za-z-]+"
SEMVER_TEXT = (
    rf"{SEMVER_NUMERIC_IDENTIFIER}\."
    rf"{SEMVER_NUMERIC_IDENTIFIER}\."
    rf"{SEMVER_NUMERIC_IDENTIFIER}"
    rf"(?:-{SEMVER_PRERELEASE_IDENTIFIER}"
    rf"(?:\.{SEMVER_PRERELEASE_IDENTIFIER})*)?"
    rf"(?:\+{SEMVER_BUILD_IDENTIFIER}"
    rf"(?:\.{SEMVER_BUILD_IDENTIFIER})*)?"
)
SEMVER_PATTERN = re.compile(rf"(?P<version>{SEMVER_TEXT})", re.ASCII)
CLI_VERSION_OUTPUT_PATTERN = re.compile(
    rf"(?:[A-Za-z0-9._-]+[ \t]+)?(?P<version>{SEMVER_TEXT})",
    re.ASCII,
)


class ArtifactPending(Exception):
    """The public channel has not finished propagating an expected artifact."""


class VerificationError(Exception):
    """The published artifact is present but invalid, or polling was exhausted."""


HttpFetch = Callable[[str, str, Mapping[str, str], bytes | None], bytes]
CommandRunner = Callable[[Sequence[str], Path | None, Mapping[str, str] | None], subprocess.CompletedProcess[str]]


def release_version(version: str) -> str:
    """Return the SemVer identity used for release comparisons."""

    match = SEMVER_PATTERN.fullmatch(version)
    if not match:
        raise VerificationError(f"Invalid semantic version: {version!r}")
    return match.group("version").split("+", 1)[0]


def parse_release_tag(tag: str, expected_prefix: str | None = None) -> tuple[str, str]:
    """Parse and validate a ``vSemVer`` or ``Name-vSemVer`` release tag. The name of the first is ``SHARED``."""

    match = re.fullmatch(r"(?:([A-Za-z][A-Za-z0-9]*)-)?v(.+)", tag)
    if not match:
        raise VerificationError(f"Invalid PPDS release tag: {tag!r}")
    prefix, version = match[1] or SHARED, match[2]
    if expected_prefix is not None and prefix != expected_prefix:
        raise VerificationError(
            f"Expected a {f'{expected_prefix}-v*' if expected_prefix else 'v*'} tag, received {tag!r}"
        )
    release_version(version)
    return prefix, version


def packages_from_tag(tag: str) -> tuple[tuple[str, ...], str]:
    prefix, version = parse_release_tag(tag)
    try:
        return RELEASES[f"{prefix}-v" if prefix else "v"], version
    except KeyError as error:
        raise VerificationError(f"Unsupported NuGet release tag prefix: {prefix!r}") from error


def versions_match(actual: str, expected: str) -> bool:
    try:
        return release_version(actual) == release_version(expected)
    except VerificationError:
        return False


def extract_cli_version(output: str) -> str:
    """Validate the complete CLI ``--version`` line and return its strict SemVer."""

    # Both tools emit either ``<semver>`` or ``<command> <semver>``.  Do not
    # search for a SemVer substring: malformed values such as 1.6.1.0 and
    # 1.6.1-01 must fail the public release gate rather than match a prefix.
    match = CLI_VERSION_OUTPUT_PATTERN.fullmatch(output.strip(" \t\r\n"))
    if match is None:
        raise VerificationError(
            "CLI --version output was not one complete strict semantic-version line: "
            f"{output.strip()!r}"
        )
    return match.group("version")


def default_http_fetch(
    url: str,
    method: str = "GET",
    headers: Mapping[str, str] | None = None,
    body: bytes | None = None,
) -> bytes:
    request_headers = {
        "Accept": "application/json",
        "User-Agent": "PPDS-public-release-verifier",
        **(dict(headers) if headers else {}),
    }
    request = Request(url, data=body, headers=request_headers, method=method)
    try:
        with urlopen(request, timeout=HTTP_TIMEOUT_SECONDS) as response:  # noqa: S310
            return response.read()
    except HTTPError as error:
        if error.code in {404, 408, 425, 429, 500, 502, 503, 504}:
            raise ArtifactPending(f"{url} returned HTTP {error.code}") from error
        raise VerificationError(f"{url} returned HTTP {error.code}") from error
    except (TimeoutError, URLError) as error:
        raise ArtifactPending(f"Could not reach {url}: {error}") from error


def default_command_runner(
    command: Sequence[str],
    cwd: Path | None = None,
    env: Mapping[str, str] | None = None,
) -> subprocess.CompletedProcess[str]:
    try:
        return subprocess.run(
            list(command),
            cwd=cwd,
            env=dict(env) if env is not None else None,
            capture_output=True,
            text=True,
            timeout=PROCESS_TIMEOUT_SECONDS,
            check=False,
        )
    except (OSError, subprocess.TimeoutExpired) as error:
        raise ArtifactPending(f"Command could not complete: {command[0]}: {error}") from error


def fetch_json(
    fetch: HttpFetch,
    url: str,
    *,
    method: str = "GET",
    headers: Mapping[str, str] | None = None,
    body: bytes | None = None,
) -> Any:
    try:
        return json.loads(fetch(url, method, headers or {}, body).decode("utf-8"))
    except ArtifactPending:
        raise
    except (UnicodeDecodeError, json.JSONDecodeError) as error:
        raise ArtifactPending(f"Public endpoint returned incomplete JSON: {url}") from error


def poll_until_available(
    probe: Callable[[], Any],
    label: str,
    *,
    attempts: int = MAX_POLL_ATTEMPTS,
    interval_seconds: int = POLL_INTERVAL_SECONDS,
    sleep: Callable[[float], None] = time.sleep,
    notice: Callable[[str], None] = print,
) -> Any:
    """Run ``probe`` at a two-minute cadence until it succeeds or the bound expires."""

    if attempts < 1:
        raise VerificationError("Polling attempts must be at least one")
    if interval_seconds < 0:
        raise VerificationError("Polling interval cannot be negative")

    last_error = "artifact not visible"
    for attempt in range(1, attempts + 1):
        try:
            return probe()
        except ArtifactPending as error:
            last_error = str(error)
            if attempt == attempts:
                break
            notice(
                f"{label} is not ready ({last_error}); "
                f"attempt {attempt}/{attempts}. Retrying in {interval_seconds} seconds."
            )
            sleep(interval_seconds)
    raise VerificationError(
        f"{label} was not publicly usable after {attempts} attempts "
        f"at {interval_seconds}-second intervals: {last_error}"
    )


def _run_or_pending(
    runner: CommandRunner,
    command: Sequence[str],
    *,
    cwd: Path,
    env: Mapping[str, str],
    action: str,
) -> subprocess.CompletedProcess[str]:
    result = runner(command, cwd, env)
    if result.returncode != 0:
        detail = (result.stderr or result.stdout or "no command output").strip()
        raise ArtifactPending(f"{action} failed: {detail[-1000:]}")
    return result


def _verify_installed_tool(
    runner: CommandRunner,
    executable: Path,
    package: str,
    version: str,
    *,
    cwd: Path,
    env: Mapping[str, str],
) -> None:
    try:
        result = runner([str(executable), "--version"], cwd, env)
    except ArtifactPending as error:
        raise VerificationError(
            f"Public {package} launcher could not execute: {error}"
        ) from error
    if result.returncode != 0:
        detail = (result.stderr or result.stdout or "no command output").strip()
        raise VerificationError(
            f"Public {package} launcher failed with exit code {result.returncode}: "
            f"{detail[-1000:]}"
        )
    actual = extract_cli_version(f"{result.stdout}\n{result.stderr}")
    if not versions_match(actual, version):
        raise VerificationError(
            f"Public {package} version mismatch: expected {release_version(version)}, "
            f"got {actual}"
        )


def verify_published_contents(package: str, version: str, built: Path, *, fetch: HttpFetch) -> None:
    """Prove that the public package is the one this release built."""

    public = fetch(package_url(package, version), "GET", {"Accept": "application/octet-stream"}, None)
    try:
        same = package_contents(public) == package_contents((built / f"{package}.{version}.nupkg").read_bytes())
    except HandoffError as error:
        raise VerificationError(f"{package} {version}: {error}") from error
    if not same:
        raise VerificationError(f"Public {package} {version} is not the package this release built")


def require_listed(package: str, version: str, *, fetch: HttpFetch) -> None:
    index_url = (
        "https://api.nuget.org/v3-flatcontainer/"
        f"{quote(package.casefold())}/index.json"
    )
    payload = fetch_json(fetch, index_url)
    listed_versions = payload.get("versions") if isinstance(payload, dict) else None
    if not isinstance(listed_versions, list):
        raise ArtifactPending(f"NuGet registration for {package} is incomplete")
    if not any(isinstance(item, str) and versions_match(item, version) for item in listed_versions):
        raise ArtifactPending(f"NuGet does not list {package} {version} yet")


def nuget_config(feed: Path | None) -> str:
    """Use nuget.org only, or take PPDS packages from a folder and nothing else from it."""

    sources = f"<add key=\"nuget.org\" value=\"{NUGET_SOURCE}\" />"
    mapping = ""
    if feed is not None:
        sources += f"<add key=\"rehearsal\" value={quoteattr(str(feed.resolve()))} />"
        mapping = (
            "<packageSourceMapping><clear />"
            "<packageSource key=\"rehearsal\"><package pattern=\"PPDS.*\" /></packageSource>"
            "<packageSource key=\"nuget.org\"><package pattern=\"*\" /></packageSource>"
            "</packageSourceMapping>"
        )
    return (
        "<?xml version=\"1.0\" encoding=\"utf-8\"?>\n"
        f"<configuration><packageSources><clear />{sources}</packageSources>{mapping}</configuration>\n"
    )


def verify_nuget_once(
    package: str,
    version: str,
    *,
    built: Path | None = None,
    feed: Path | None = None,
    fetch: HttpFetch = default_http_fetch,
    runner: CommandRunner = default_command_runner,
) -> dict[str, Any]:
    """Install or compile against one package in isolation.

    The package comes from nuget.org, and then ``built`` is the folder with the packages this release built. In a
    rehearsal it comes from the folder ``feed`` instead, because nothing has been published.
    """

    if package not in {name for packages in RELEASES.values() for name in packages}:
        raise VerificationError(f"Unsupported NuGet package: {package}")
    release_version(version)

    if feed is None:
        require_listed(package, version, fetch=fetch)
        if built is not None:
            verify_published_contents(package, version, built, fetch=fetch)

    with tempfile.TemporaryDirectory(prefix="ppds-public-nuget-") as temp_name:
        temp = Path(temp_name)
        packages = temp / "packages"
        cli_home = temp / "dotnet-home"
        config = temp / "NuGet.Config"
        config.write_text(nuget_config(feed), encoding="utf-8")
        env = {
            **os.environ,
            "DOTNET_CLI_HOME": str(cli_home),
            "NUGET_PACKAGES": str(packages),
            "NUGET_XMLDOC_MODE": "skip",
            "DOTNET_NOLOGO": "1",
            "DOTNET_CLI_TELEMETRY_OPTOUT": "1",
        }

        if package in TOOL_COMMANDS:
            tool_dir = temp / "tool"
            install = [
                "dotnet",
                "tool",
                "install",
                package,
                "--tool-path",
                str(tool_dir),
                "--version",
                version,
                "--configfile",
                str(config),
                "--no-cache",
            ]
            _run_or_pending(
                runner,
                install,
                cwd=temp,
                env=env,
                action=f"Clean install of {package} {version}",
            )
            command_name = TOOL_COMMANDS[package]
            executable = tool_dir / (
                f"{command_name}.exe" if os.name == "nt" else command_name
            )
            _verify_installed_tool(
                runner,
                executable,
                package,
                version,
                cwd=temp,
                env=env,
            )
        else:
            target_framework = "net462" if package == "PPDS.Plugins" else "net8.0"
            project = temp / "verify.csproj"
            project.write_text(
                "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup>"
                f"<TargetFramework>{target_framework}</TargetFramework>"
                "</PropertyGroup><ItemGroup>"
                f"<PackageReference Include=\"{package}\" Version=\"{version}\" />"
                "</ItemGroup></Project>\n",
                encoding="utf-8",
            )
            (temp / "Verify.cs").write_text(
                f"class Verify {{ static System.Type Found = typeof({LIBRARY_TYPES[package]}); }}\n",
                encoding="utf-8",
            )
            restore = [
                "dotnet",
                "restore",
                str(project),
                "--configfile",
                str(config),
                "--packages",
                str(packages),
                "--no-cache",
            ]
            _run_or_pending(
                runner,
                restore,
                cwd=temp,
                env=env,
                action=f"Clean restore of {package} {version}",
            )
            compiled = runner(["dotnet", "build", str(project), "--no-restore"], temp, env)
            if compiled.returncode != 0:
                detail = (compiled.stdout or compiled.stderr or "no command output").strip()
                raise VerificationError(f"A project that uses {package} {version} does not compile: {detail[-1000:]}")

    return {"channel": "nuget.org" if feed is None else "rehearsal", "package": package, "version": version}


def verify_nuget(
    tag: str,
    *,
    built: Path | None = None,
    feed: Path | None = None,
    fetch: HttpFetch = default_http_fetch,
    runner: CommandRunner = default_command_runner,
    attempts: int = MAX_POLL_ATTEMPTS,
    interval_seconds: int = POLL_INTERVAL_SECONDS,
    sleep: Callable[[float], None] = time.sleep,
) -> list[dict[str, Any]]:
    """Check every package the tag publishes."""

    packages, version = packages_from_tag(tag)
    return [
        poll_until_available(
            lambda package=package: verify_nuget_once(
                package, version, built=built, feed=feed, fetch=fetch, runner=runner
            ),
            f"NuGet package {package} {version}",
            attempts=1 if feed is not None else attempts,
            interval_seconds=interval_seconds,
            sleep=sleep,
        )
        for package in packages
    ]


def parse_checksums(contents: str) -> dict[str, str]:
    checksums: dict[str, str] = {}
    for line in contents.splitlines():
        if not line.strip():
            continue
        match = re.fullmatch(r"([0-9a-fA-F]{64})\s+\*?(.+)", line.strip())
        if not match:
            raise VerificationError(f"Malformed checksum line: {line!r}")
        digest, name = match.groups()
        if name in checksums:
            raise VerificationError(f"Duplicate checksum entry for {name}")
        checksums[name] = digest.casefold()

    expected = set(GITHUB_BINARY_ASSETS)
    if set(checksums) != expected:
        missing = sorted(expected - set(checksums))
        unexpected = sorted(set(checksums) - expected)
        raise VerificationError(
            f"Checksum target coverage mismatch; missing={missing}, unexpected={unexpected}"
        )
    return checksums


def verify_github_release_once(
    tag: str,
    *,
    fetch: HttpFetch = default_http_fetch,
    runner: CommandRunner = default_command_runner,
) -> dict[str, Any]:
    _, version = parse_release_tag(tag, SHARED)
    api_url = f"https://api.github.com/repos/{REPOSITORY}/releases/tags/{quote(tag)}"
    release = fetch_json(fetch, api_url)
    if not isinstance(release, dict) or release.get("draft") is not False:
        raise ArtifactPending(f"GitHub release {tag} is not public yet")

    assets = release.get("assets")
    if not isinstance(assets, list):
        raise ArtifactPending(f"GitHub release {tag} has no public asset list yet")

    by_name: dict[str, str] = {}
    for asset in assets:
        if not isinstance(asset, dict):
            continue
        name, url = asset.get("name"), asset.get("browser_download_url")
        if not isinstance(name, str) or not isinstance(url, str):
            continue
        if name in by_name:
            raise VerificationError(f"GitHub release has duplicate asset {name}")
        by_name[name] = url

    expected_assets = {*GITHUB_BINARY_ASSETS, GITHUB_CHECKSUM_ASSET}
    missing = sorted(expected_assets - set(by_name))
    if missing:
        raise ArtifactPending(f"GitHub release {tag} is missing assets: {missing}")

    checksum_bytes = fetch(by_name[GITHUB_CHECKSUM_ASSET], "GET", {}, None)
    try:
        checksums = parse_checksums(checksum_bytes.decode("utf-8"))
    except UnicodeDecodeError as error:
        raise VerificationError("checksums.sha256 is not UTF-8 text") from error

    binaries: dict[str, bytes] = {}
    for name in GITHUB_BINARY_ASSETS:
        content = fetch(by_name[name], "GET", {}, None)
        actual_hash = hashlib.sha256(content).hexdigest()
        if actual_hash != checksums[name]:
            raise VerificationError(
                f"GitHub asset checksum mismatch for {name}: "
                f"expected {checksums[name]}, got {actual_hash}"
            )
        binaries[name] = content

    with tempfile.TemporaryDirectory(prefix="ppds-public-cli-") as temp_name:
        executable = Path(temp_name) / "ppds-linux-x64"
        executable.write_bytes(binaries["ppds-linux-x64"])
        executable.chmod(executable.stat().st_mode | stat.S_IXUSR)
        result = runner([str(executable), "--version"], executable.parent, os.environ)
        if result.returncode != 0:
            detail = (result.stderr or result.stdout or "no command output").strip()
            raise VerificationError(f"Public GitHub CLI execution failed: {detail[-1000:]}")
        actual_version = extract_cli_version(f"{result.stdout}\n{result.stderr}")
        if not versions_match(actual_version, version):
            raise VerificationError(
                f"Public GitHub CLI version mismatch: expected {version}, got {actual_version}"
            )

    return {
        "channel": "GitHub Releases",
        "tag": tag,
        "version": version,
        "assets": sorted(expected_assets),
    }


def verify_github_release(
    tag: str,
    *,
    fetch: HttpFetch = default_http_fetch,
    runner: CommandRunner = default_command_runner,
    attempts: int = MAX_POLL_ATTEMPTS,
    interval_seconds: int = POLL_INTERVAL_SECONDS,
    sleep: Callable[[float], None] = time.sleep,
) -> dict[str, Any]:
    return poll_until_available(
        lambda: verify_github_release_once(tag, fetch=fetch, runner=runner),
        f"GitHub release {tag}",
        attempts=attempts,
        interval_seconds=interval_seconds,
        sleep=sleep,
    )


def marketplace_query_body() -> bytes:
    return json.dumps(
        {
            "filters": [
                {
                    "criteria": [
                        {
                            "filterType": 7,
                            "value": f"{MARKETPLACE_PUBLISHER}.{MARKETPLACE_EXTENSION}",
                        }
                    ],
                    "pageNumber": 1,
                    "pageSize": 100,
                    "sortBy": 0,
                    "sortOrder": 0,
                }
            ],
            "assetTypes": [],
            "flags": 131,
        },
        separators=(",", ":"),
    ).encode("utf-8")


def marketplace_version_assets(payload: Any, version: str) -> dict[str, str]:
    try:
        extensions = payload["results"][0]["extensions"]
    except (KeyError, IndexError, TypeError) as error:
        raise ArtifactPending("Marketplace extension query response is incomplete") from error

    extension = next(
        (
            item
            for item in extensions
            if isinstance(item, dict)
            and str(item.get("extensionName", "")).casefold()
            == MARKETPLACE_EXTENSION.casefold()
            and str(item.get("publisher", {}).get("publisherName", "")).casefold()
            == MARKETPLACE_PUBLISHER.casefold()
        ),
        None,
    )
    if extension is None:
        raise ArtifactPending("PPDS extension is not visible in the Marketplace query")

    matching = [
        item
        for item in extension.get("versions", [])
        if isinstance(item, dict) and versions_match(str(item.get("version", "")), version)
    ]
    if not matching:
        raise ArtifactPending(f"Marketplace does not list extension version {version} yet")

    assets: dict[str, str] = {}
    expected_targets = set(MARKETPLACE_TARGETS)
    for item in matching:
        target = item.get("targetPlatform")
        if target not in expected_targets:
            continue
        if target in assets:
            raise VerificationError(
                f"Marketplace version {version} has duplicate target {target}"
            )
        package_files = [
            file
            for file in item.get("files", [])
            if isinstance(file, dict)
            and file.get("assetType") == "Microsoft.VisualStudio.Services.VSIXPackage"
            and isinstance(file.get("source"), str)
        ]
        if len(package_files) != 1:
            raise ArtifactPending(
                f"Marketplace target {target} does not expose one public VSIX package yet"
            )
        assets[target] = package_files[0]["source"]

    missing = sorted(expected_targets - set(assets))
    if missing:
        raise ArtifactPending(
            f"Marketplace version {version} is missing public targets: {missing}"
        )
    return assets


PANEL_FILE = re.compile(r"""\bjoinPath\(\s*[\w$.]*\bextensionUri\s*,((?:\s*(?:"[^"]*"|'[^']*'|`[^`]*`)\s*,?)+)\s*\)""")


STYLE_FILE = re.compile(r"""\burl\(\s*["']?(?![a-zA-Z][\w+.-]*:|/|#)([^"')?#\s]+)""")


def require_panel_files(archive: zipfile.ZipFile) -> None:
    """Every file that a panel loads from the extension's folder is in the package.

    VS Code says nothing when one is missing: the panel opens without it, as 1.9.1 did without its button library.
    """
    names = set(archive.namelist())
    code = archive.read("extension/dist/extension.js").decode("utf-8")
    paths = ["/".join(re.findall(r"""["'`]([^"'`]*)["'`]""", segments)) for segments in PANEL_FILE.findall(code)]
    files = {path for path in paths if "." in path.rsplit("/", 1)[-1]}  # The others are folders that a panel may read.
    missing = sorted(path for path in files if f"extension/{path}" not in names)
    if missing:
        raise VerificationError(f"The panels load files that the VSIX does not contain: {', '.join(missing)}")
    # A style names its own files, such as the editor's icon font, from the folder that it is in.
    styles = [name for name in names if name.startswith("extension/dist/") and name.endswith(".css")]
    style_files = {
        posixpath.normpath(posixpath.join(posixpath.dirname(name), file))
        for name in styles
        for file in STYLE_FILE.findall(archive.read(name).decode("utf-8"))
    }
    if missing := sorted(name.removeprefix("extension/") for name in style_files - names):
        raise VerificationError(f"The panels' styles load files that the VSIX does not contain: {', '.join(missing)}")
    # A panel script that no panel names means that this check no longer reads the code right.
    scripts = {name.removeprefix("extension/") for name in names if re.fullmatch(r"extension/dist/[\w-]+-panel\.js", name)}
    if not scripts or scripts - files:
        raise VerificationError(f"Cannot tell which files the panels load: {', '.join(sorted(scripts - files)) or 'no panel script'}")


def verify_vsix(
    contents: bytes,
    *,
    target: str,
    extension_version: str,
    cli_version: str,
) -> None:
    binary_name = "ppds.exe" if target.startswith("win32-") else "ppds"
    try:
        with zipfile.ZipFile(io.BytesIO(contents)) as archive:
            package = json.loads(archive.read("extension/package.json").decode("utf-8"))
            cli_manifest = json.loads(
                archive.read("extension/bin/ppds.version.json").decode("utf-8")
            )
            bundled_cli = archive.read(f"extension/bin/{binary_name}")
            require_panel_files(archive)
    except (zipfile.BadZipFile, KeyError, UnicodeDecodeError, json.JSONDecodeError) as error:
        raise VerificationError(f"Marketplace VSIX for {target} is invalid: {error}") from error

    expected_identity = (MARKETPLACE_PUBLISHER, MARKETPLACE_EXTENSION)
    actual_identity = (package.get("publisher"), package.get("name"))
    if actual_identity != expected_identity:
        raise VerificationError(
            f"Marketplace VSIX identity mismatch for {target}: "
            f"expected {expected_identity}, got {actual_identity}"
        )
    if not versions_match(str(package.get("version", "")), extension_version):
        raise VerificationError(
            f"Marketplace VSIX version mismatch for {target}: "
            f"expected {extension_version}, got {package.get('version')!r}"
        )
    if not bundled_cli:
        raise VerificationError(f"Marketplace VSIX for {target} has an empty bundled CLI")

    expected_rid = MARKETPLACE_TARGETS[target]
    if cli_manifest.get("schemaVersion") != 1 or cli_manifest.get("rid") != expected_rid:
        raise VerificationError(
            f"Bundled CLI target mismatch for {target}: expected {expected_rid}, "
            f"got {cli_manifest.get('rid')!r}"
        )
    for field in ("releaseVersion", "informationalVersion"):
        actual = str(cli_manifest.get(field, ""))
        if not versions_match(actual, cli_version):
            raise VerificationError(
                f"Bundled CLI version mismatch for {target}: "
                f"expected {cli_version}, {field}={actual!r}"
            )


def verify_marketplace_once(
    extension_version: str,
    cli_version: str,
    *,
    fetch: HttpFetch = default_http_fetch,
) -> dict[str, Any]:
    query_url = "https://marketplace.visualstudio.com/_apis/public/gallery/extensionquery"
    payload = fetch_json(
        fetch,
        query_url,
        method="POST",
        headers={
            "Accept": "application/json;api-version=7.2-preview.1",
            "Content-Type": "application/json",
        },
        body=marketplace_query_body(),
    )
    assets = marketplace_version_assets(payload, extension_version)
    for target, url in assets.items():
        verify_vsix(
            fetch(url, "GET", {}, None),
            target=target,
            extension_version=extension_version,
            cli_version=cli_version,
        )
    return {
        "channel": "VS Code Marketplace",
        "extensionVersion": extension_version,
        "cliVersion": cli_version,
        "targets": sorted(assets),
    }


def verify_marketplace(
    tag: str,
    cli_version: str,
    *,
    fetch: HttpFetch = default_http_fetch,
    attempts: int = MAX_POLL_ATTEMPTS,
    interval_seconds: int = POLL_INTERVAL_SECONDS,
    sleep: Callable[[float], None] = time.sleep,
) -> dict[str, Any]:
    _, extension_version = parse_release_tag(tag, "Extension")
    release_version(cli_version)
    return poll_until_available(
        lambda: verify_marketplace_once(extension_version, cli_version, fetch=fetch),
        f"Marketplace extension {extension_version}",
        attempts=attempts,
        interval_seconds=interval_seconds,
        sleep=sleep,
    )


def _positive_int(value: str) -> int:
    parsed = int(value)
    if parsed < 1:
        raise argparse.ArgumentTypeError("must be at least one")
    return parsed


def build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--attempts", type=_positive_int, default=MAX_POLL_ATTEMPTS)
    parser.add_argument(
        "--interval-seconds", type=int, default=POLL_INTERVAL_SECONDS, help=argparse.SUPPRESS
    )
    subparsers = parser.add_subparsers(dest="channel", required=True)

    nuget = subparsers.add_parser("nuget")
    nuget.add_argument("--tag", required=True)
    source = nuget.add_mutually_exclusive_group(required=True)
    source.add_argument("--built", type=Path, help="folder with the packages this release built and uploaded")
    source.add_argument("--feed", type=Path, help="rehearsal: install from this folder instead of nuget.org")

    github = subparsers.add_parser("github")
    github.add_argument("--tag", required=True)

    marketplace = subparsers.add_parser("marketplace")
    marketplace.add_argument("--tag", required=True)
    marketplace.add_argument("--cli-version", required=True)
    return parser


def fail(message: str) -> NoReturn:
    safe_message = message.replace("\r", " ").replace("\n", " ")
    print(f"::error title=Public artifact verification failed::{safe_message}", file=sys.stderr)
    print(
        "STOP AND ESCALATE: published artifacts were not modified. "
        "Do not automatically unpublish, delete, deprecate, or replace them.",
        file=sys.stderr,
    )
    raise SystemExit(1)


def main(argv: Sequence[str] | None = None) -> int:
    args = build_parser().parse_args(argv)
    try:
        if args.channel == "nuget":
            result = verify_nuget(
                args.tag,
                built=args.built,
                feed=args.feed,
                attempts=args.attempts,
                interval_seconds=args.interval_seconds,
            )
        elif args.channel == "github":
            result = verify_github_release(
                args.tag,
                attempts=args.attempts,
                interval_seconds=args.interval_seconds,
            )
        else:
            result = verify_marketplace(
                args.tag,
                args.cli_version,
                attempts=args.attempts,
                interval_seconds=args.interval_seconds,
            )
    except VerificationError as error:
        fail(str(error))
    except Exception as error:  # Defensive: every unexpected verifier failure must escalate.
        fail(f"Unexpected {type(error).__name__}: {error}")
    print(json.dumps(result, sort_keys=True))
    return 0


if __name__ == "__main__":
    main()
