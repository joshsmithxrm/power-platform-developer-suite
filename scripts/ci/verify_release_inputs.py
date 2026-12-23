#!/usr/bin/env python3
"""Fail closed before publishing. Read artifacts/registries; never publish or repair."""
from __future__ import annotations

import argparse
from dataclasses import dataclass
import hashlib
import json
from pathlib import Path
import re
import subprocess
import sys
import tempfile
from typing import Any
import xml.etree.ElementTree as ET
import zipfile

if __package__ in {None, ""}:
    sys.path.insert(0, str(Path(__file__).resolve().parents[2]))
from scripts.ci import verify_public_release as public
from scripts.ci.verify_nuget_handoff import nuget_inventory_key, Error as HandoffError

Error = public.VerificationError


def run(command: list[str], cwd: Path | None = None) -> str:
    # Preflight commands never prompt or inherit a caller's interactive stdin.
    result = subprocess.run(command, cwd=cwd, stdin=subprocess.DEVNULL, capture_output=True, text=True, timeout=120, check=False)
    if result.returncode:
        raise Error(f"Read-only command failed ({command[0]}): {result.stderr[-1500:]}")
    return result.stdout


def object_json(text: str | bytes) -> dict[str, Any]:
    result = json.loads(text)
    if not isinstance(result, dict):
        raise Error("Expected a JSON object")
    return result


def strict_version(value: str) -> str:
    version = public.release_version(value)
    if version != value:
        raise Error("Release tag/package versions must not contain build metadata")
    return version


def shared_version(tags: list[str]) -> str:
    """Return the version of the shared release on a commit, given the commit's tags.

    A stable release may sit on the commit of its last release candidate, so its tag wins over theirs.
    """
    versions = [public.parse_release_tag(tag, public.SHARED)[1] for tag in tags if re.match(r"v[0-9]", tag)]
    if len(versions) > 1:
        versions = [version for version in versions if "-" not in version]
    if len(versions) != 1:
        raise Error("Expected one shared vX.Y.Z tag on the release commit")
    return strict_version(versions[0])


def resolve_cli_version(tags: list[str], extension_tag: str) -> str:
    _, extension_version = public.parse_release_tag(extension_tag, "Extension")
    strict_version(extension_version)
    if extension_tag not in tags:
        raise Error("Extension tag does not point at the release commit")
    version = shared_version(tags)
    if int(extension_version.split(".")[1]) % 2 == 0 and "-" in version:
        raise Error("Stable Extension cannot bundle a prerelease CLI")
    return version


@dataclass(frozen=True)
class Project:
    assembly: str
    frameworks: tuple[str, ...]
    is_tool: bool
    references: frozenset[str]


def read_project(root: Path, name: str) -> Project:
    nodes = list(ET.parse(root / "src" / name / f"{name}.csproj").getroot().iter())

    def value(*tags: str) -> str:
        return next((node.text.strip() for node in nodes if node.tag in tags and node.text), "")

    references = frozenset(
        Path(node.get("Include", "").replace("\\", "/")).stem for node in nodes
        if node.tag == "ProjectReference" and node.get("ReferenceOutputAssembly", "true").casefold() != "false")
    return Project(value("AssemblyName") or name, tuple(value("TargetFramework", "TargetFrameworks").split(";")),
                   value("PackAsTool").casefold() == "true", references)


def shipped_projects(root: Path, package: str) -> dict[str, Project]:
    """A tool carries every project it uses. A library carries only itself."""
    projects = {package: read_project(root, package)}
    frontier = list(projects[package].references) if projects[package].is_tool else []
    while frontier:
        name = frontier.pop()
        if name not in projects:
            projects[name] = read_project(root, name)
            frontier.extend(projects[name].references)
    return projects


def tagged_source(root: Path, tag: str, *, runner=run) -> str:
    sha = runner(["git", "rev-parse", "HEAD"], root).strip()
    if not re.fullmatch(r"[0-9a-f]{40}", sha):
        raise Error("Invalid source commit")
    if tag not in runner(["git", "tag", "--points-at", sha], root).splitlines():
        raise Error("Requested release tag does not point at the checkout")
    return sha


def checked_zip(path: Path) -> zipfile.ZipFile:
    archive = zipfile.ZipFile(path)
    names = archive.namelist()
    if len(set(name.casefold() for name in names)) != len(names):
        archive.close()
        raise Error("Artifact contains duplicate archive paths")
    return archive


def xml_children(node: ET.Element, name: str) -> list[ET.Element]:
    return [child for child in node if child.tag.rsplit("}", 1)[-1] == name]


def one_xml(node: ET.Element, name: str) -> ET.Element:
    matches = xml_children(node, name)
    if len(matches) != 1:
        raise Error(f"Expected one XML {name}")
    return matches[0]


def inspect_assemblies(directory: Path, public_key: Path | None, *, runner=run) -> list[dict]:
    command = ["pwsh", "-NoProfile", "-File", str(Path(__file__).with_name("inspect_release_assemblies.ps1")), "-Directory", str(directory)]
    if public_key:
        command += ["-ExpectedPublicKey", str(public_key)]
    result = json.loads(runner(command))
    if not isinstance(result, list) or not result:
        raise Error("Assembly inspection did not return a nonempty inventory")
    return result


def verify_nuget(path: Path, package: str, version: str, root: Path, sha: str, *, inspect=inspect_assemblies) -> None:
    shipped = shipped_projects(root, package)
    project = shipped[package]
    dependencies = frozenset() if project.is_tool else project.references
    published = {name for packages in public.RELEASES.values() for name in packages}
    if dependencies - published:
        raise Error(f"{package} depends on a project that is not published: {sorted(dependencies - published)}")
    with checked_zip(path) as archive:
        specs = [name for name in archive.namelist() if name.endswith(".nuspec")]
        if len(specs) != 1:
            raise Error("Expected exactly one package nuspec")
        metadata = one_xml(ET.fromstring(archive.read(specs[0])), "metadata")
        if one_xml(metadata, "id").text != package or one_xml(metadata, "version").text != version:
            raise Error("Package ID/version differs from release tag")
        if one_xml(metadata, "repository").get("commit") != sha:
            raise Error("Package repository commit differs from release source")
        groups = [node for node in metadata.iter() if node.tag.rsplit("}", 1)[-1] == "group"]
        if dependencies:
            target_frameworks = [group.get("targetFramework") for group in groups]
            if sorted(target_frameworks, key=str) != sorted(project.frameworks):
                raise Error("Internal dependency groups do not cover the expected frameworks")
        for group in groups:
            internal = {}
            for dep in xml_children(group, "dependency"):
                name = dep.get("id", "")
                if name.casefold().startswith("ppds."):
                    if name in internal:
                        raise Error("Duplicate internal package dependency")
                    internal[name] = dep.get("version")
            if set(internal) != dependencies:
                raise Error("Package internal dependency graph differs from project graph")
            for name, actual in internal.items():
                # Exact, because one library uses internals of the other. "2.0.0" without brackets also accepts later versions.
                if actual != f"[{version}]":
                    raise Error(f"Internal dependency {name} is not exactly the version of this release")
        if path.suffix == ".snupkg":
            return
        assembly_map = {item.assembly: name for name, item in shipped.items()}
        prefix, folder = ("tools", "any/") if project.is_tool else ("lib", "")
        expected_paths = {f"{prefix}/{tfm}/{folder}{assembly}.dll" for tfm in project.frameworks for assembly in assembly_map}
        actual_paths = {name for name in archive.namelist() if name.endswith(".dll") and (Path(name).stem in assembly_map or Path(name).stem.startswith("PPDS."))}
        if actual_paths != expected_paths:
            raise Error("Package framework/assembly inventory differs from expected graph")
        with tempfile.TemporaryDirectory(prefix="ppds-release-inspect-") as temporary:
            for tfm in project.frameworks:
                directory = Path(temporary) / tfm
                directory.mkdir()
                for assembly in assembly_map:
                    (directory / f"{assembly}.dll").write_bytes(archive.read(f"{prefix}/{tfm}/{folder}{assembly}.dll"))
                key = root / "src/PPDS.Plugins/PPDS.Plugins.PublicKey" if package == "PPDS.Plugins" else None
                rows = inspect(directory, key)
                names = [row.get("name") for row in rows]
                if len(names) != len(set(names)) or set(names) != set(assembly_map):
                    raise Error("Assembly metadata inventory differs from package graph")
                for row in rows:
                    actual = str(row.get("version"))
                    # PPDS.Plugins has its own version line. Inside a tool only its source commit is checked.
                    if assembly_map[row["name"]] == "PPDS.Plugins" and package != "PPDS.Plugins":
                        matches = actual.endswith(f"+{sha}")
                    else:
                        matches = actual == f"{version}+{sha}"
                    if not matches:
                        raise Error(f"Assembly {row['name']} informational version {actual} differs from tag/source")


def nuget_vacant(package: str, version: str, *, fetch=public.default_http_fetch) -> None:
    data = object_json(fetch(f"https://api.nuget.org/v3-flatcontainer/{package.casefold()}/index.json", "GET", {}, None))
    versions = data.get("versions")
    if not isinstance(versions, list) or not versions or not all(isinstance(item, str) for item in versions):
        raise Error("Incomplete NuGet version inventory")
    try:
        wanted = nuget_inventory_key(strict_version(version))
        existing = {nuget_inventory_key(item) for item in versions}
    except HandoffError:
        raise Error("Invalid NuGet version inventory") from None
    if wanted in existing:
        raise Error(f"NuGet version is already occupied: {package} {version}")


def marketplace_vacant(version: str, target: str | None = None, *, fetch=public.default_http_fetch) -> None:
    data = object_json(fetch("https://marketplace.visualstudio.com/_apis/public/gallery/extensionquery", "POST", {"Accept":"application/json;api-version=7.2-preview.1", "Content-Type":"application/json"}, public.marketplace_query_body()))
    results = data.get("results")
    if not isinstance(results, list) or len(results) != 1 or not isinstance(results[0], dict):
        raise Error("Incomplete Marketplace query")
    extensions = results[0].get("extensions")
    if not isinstance(extensions, list) or len(extensions) != 1:
        raise Error("Expected the existing Marketplace extension")
    extension = extensions[0]
    if not isinstance(extension, dict) or extension.get("extensionName") != public.MARKETPLACE_EXTENSION or not isinstance(extension.get("publisher"), dict) or extension["publisher"].get("publisherName") != public.MARKETPLACE_PUBLISHER:
        raise Error("Marketplace returned an unexpected identity")
    versions = extension.get("versions")
    if not isinstance(versions, list) or not versions:
        raise Error("Incomplete Marketplace version inventory")
    for item in versions:
        if not isinstance(item, dict) or not isinstance(item.get("version"), str):
            raise Error("Malformed Marketplace version")
        strict_version(item["version"])
        if item["version"] == version and (target is None or item.get("targetPlatform") in {target, "universal", None}):
            raise Error(f"Marketplace version/target is already occupied: {version} {target or 'any'}")


def verify_vsix(path: Path, tag: str, cli_version: str, target: str, source: str, extension_root: Path, *, prerelease: bool) -> None:
    _, version = public.parse_release_tag(tag, "Extension")
    strict_version(version)
    if prerelease != (int(version.split(".")[1]) % 2 == 1):
        raise Error("Extension tag/channel parity mismatch")
    strict_version(cli_version)
    if not prerelease and "-" in cli_version:
        raise Error("Stable Extension cannot bundle a prerelease CLI")
    if not re.fullmatch(r"[0-9a-f]{40}", source):
        raise Error("Invalid bundled CLI source commit")
    package = object_json((extension_root / "package.json").read_text(encoding="utf-8"))
    lock = object_json((extension_root / "package-lock.json").read_text(encoding="utf-8"))
    if package.get("publisher") != public.MARKETPLACE_PUBLISHER or package.get("name") != public.MARKETPLACE_EXTENSION or lock.get("name") != public.MARKETPLACE_EXTENSION:
        raise Error("Extension source identity mismatch")
    if package.get("version") != version or lock.get("version") != version or lock.get("packages", {}).get("", {}).get("version") != version:
        raise Error("Extension source manifest/lock/tag mismatch")
    public.verify_vsix(path.read_bytes(), target=target, extension_version=version, cli_version=cli_version)
    with checked_zip(path) as archive:
        manifest = ET.fromstring(archive.read("extension.vsixmanifest"))
        identity = next((node for node in manifest.iter() if node.tag.rsplit("}", 1)[-1] == "Identity"), None)
        if identity is None or identity.get("Id") != public.MARKETPLACE_EXTENSION or identity.get("Publisher") != public.MARKETPLACE_PUBLISHER or identity.get("Version") != version or identity.get("TargetPlatform") != target:
            raise Error("VSIX XML identity/platform differs from tag")
        pre = [node.get("Value") for node in manifest.iter() if node.get("Id") == "Microsoft.VisualStudio.Code.PreRelease"]
        if pre != (["true"] if prerelease else []):
            raise Error("VSIX prerelease channel mismatch")
        bundled = object_json(archive.read("extension/bin/ppds.version.json"))
        if bundled.get("informationalVersion") != f"{cli_version}+{source}":
            raise Error("Bundled CLI source commit differs from release source")
        binary = "ppds.exe" if target.startswith("win32-") else "ppds"
        if archive.read(f"extension/bin/{binary}") != (extension_root / "bin" / binary).read_bytes():
            raise Error("VSIX bundled CLI bytes differ from validated build output")


# GitHub refuses a release body of more than 125,000 characters. The rest is for the marker that the body ends with.
MAX_NOTES = 120_000


def changelog_notes(text: str, version: str) -> str:
    """Return the notes of a version. A release candidate without a section of its own uses the one of its version.

    A section that is too long for a GitHub release gives its introduction, the number of changes of each package and
    a link to the whole section.
    """
    headings = list(re.finditer(r"^## \[([^\]\r\n]+)\][^\r\n]*$", text, re.MULTILINE))
    matches = [index for index, heading in enumerate(headings) if heading.group(1) == version]
    if not matches and "-" in version:
        version = version.split("-", 1)[0]
        matches = [index for index, heading in enumerate(headings) if heading.group(1) == version]
    if len(matches) != 1:
        raise Error("Expected one exact-version CHANGELOG section")
    index = matches[0]
    end = headings[index + 1].start() if index + 1 < len(headings) else len(text)
    notes = text[headings[index].end():end].strip()
    notes = re.split(r"(?m)^\[[^\]]+\]:", notes)[0].strip()
    if not notes or not re.search(r"(?m)^[-*] \S", notes):
        raise Error("Release CHANGELOG section has no release notes")
    if len(notes) > MAX_NOTES:
        notes = short_notes(notes, headings[index].group(0))
    return notes + "\n"


def short_notes(notes: str, heading: str) -> str:
    intro, *parts = re.split(r"(?m)^### ", notes)
    counts = []
    for part in parts:
        entries = re.findall(r"(?m)^[-*] .*$", part)
        breaking = sum(1 for entry in entries if re.match(r"[-*] \*\*Breaking\b", entry))
        counts.append(f"- {part.splitlines()[0].strip()}: {len(entries)} changes, {breaking} of them breaking")
    # The anchor GitHub gives the heading. cli_release_plan points the link at the released commit.
    anchor = re.sub(r"[^\w\- ]", "", heading.removeprefix("## ").strip().lower()).replace(" ", "-")
    link = f"https://github.com/{public.REPOSITORY}/blob/main/CHANGELOG.md#{anchor}"
    short = "\n".join([intro.strip(), "", f"The full list is too long for this page. [Read it in the changelog]({link}):", "", *counts]).strip()
    if len(short) > MAX_NOTES:
        raise Error("The introduction of the CHANGELOG section is too long for a GitHub release")
    return short


def cli_release_plan(pages: Any, tag: str, sha: str, run_id: str, notes: str, directory: Path, *, require_complete: bool = False) -> dict:
    _, version = public.parse_release_tag(tag, public.SHARED)
    strict_version(version)
    if not re.fullmatch(r"[0-9a-f]{40}", sha) or not re.fullmatch(r"[0-9]+", run_id):
        raise Error("Invalid release source/workflow identity")
    expected = {*public.GITHUB_BINARY_ASSETS, public.GITHUB_CHECKSUM_ASSET}
    if {path.name for path in directory.iterdir()} != expected:
        raise Error("CLI release assets differ from expected inventory")
    checksums = public.parse_checksums((directory / public.GITHUB_CHECKSUM_ASSET).read_text(encoding="utf-8"))
    for name, digest in checksums.items():
        if hashlib.sha256((directory / name).read_bytes()).hexdigest() != digest:
            raise Error("Local CLI asset checksum mismatch")
    notes = notes.replace(f"https://github.com/{public.REPOSITORY}/blob/main/", f"https://github.com/{public.REPOSITORY}/blob/{sha}/")
    body = notes.rstrip() + f"\n\n<!-- ppds-release source={sha} run={run_id} -->\n"
    if not isinstance(pages, list) or not pages or not all(isinstance(page, list) for page in pages):
        raise Error("Incomplete GitHub release inventory")
    releases = [release for page in pages for release in page]
    if any(not isinstance(release, dict) or not isinstance(release.get("tag_name"), str) for release in releases):
        raise Error("Malformed GitHub release inventory")
    matches = [release for release in releases if release["tag_name"] == tag]
    if len(matches) > 1:
        raise Error("Ambiguous GitHub release inventory")
    missing = set(expected)
    if matches:
        release = matches[0]
        if release.get("draft") is not True or release.get("target_commitish") != sha or release.get("body") != body or release.get("prerelease") is not ("-" in version):
            raise Error("GitHub version occupied by a published or unowned/changed draft release")
        assets = release.get("assets")
        if not isinstance(assets, list):
            raise Error("Incomplete GitHub draft asset inventory")
        for asset in assets:
            if not isinstance(asset, dict) or asset.get("name") not in missing:
                raise Error("Unexpected or duplicate draft asset")
            name = asset["name"]
            content = (directory / name).read_bytes()
            if asset.get("state") != "uploaded" or asset.get("size") != len(content) or asset.get("digest") != "sha256:" + hashlib.sha256(content).hexdigest():
                raise Error("Existing draft asset has unknown or mismatched bytes")
            missing.remove(name)
    if require_complete and (not matches or missing):
        raise Error("Draft is not complete; stop before public release")
    return {"existing_draft": bool(matches), "body": body, "missing_assets": [str(directory / name) for name in sorted(missing)]}


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    commands = parser.add_subparsers(dest="command", required=True)
    nuget = commands.add_parser("nuget")
    nuget.add_argument("--tag", required=True)
    nuget.add_argument("--directory", type=Path, required=True)
    nuget.add_argument("--root", type=Path, default=Path.cwd())
    vacant = commands.add_parser("marketplace-vacant")
    vacant.add_argument("--tag", required=True)
    vacant.add_argument("--target", choices=list(public.MARKETPLACE_TARGETS))
    resolve = commands.add_parser("resolve-cli")
    resolve.add_argument("--tag", required=True)
    resolve.add_argument("--source", required=True)
    resolve.add_argument("--output", type=Path, required=True)
    vsix = commands.add_parser("vsix")
    for arg in ("tag", "cli-version", "target", "source", "channel"):
        vsix.add_argument("--" + arg, required=True)
    vsix.add_argument("--path", type=Path, required=True)
    vsix.add_argument("--extension-root", type=Path, required=True)
    binary = commands.add_parser("binary")
    binary.add_argument("--path", type=Path, required=True)
    binary.add_argument("--tag", required=True)
    binary.add_argument("--source", required=True)
    cli = commands.add_parser("cli-plan")
    for arg in ("tag", "source", "run-id"):
        cli.add_argument("--" + arg, required=True)
    for arg in ("changelog", "directory", "output", "notes"):
        cli.add_argument("--" + arg, type=Path, required=True)
    cli.add_argument("--require-complete", action="store_true")
    args = parser.parse_args(argv)
    try:
        if args.command == "nuget":
            packages, version = public.packages_from_tag(args.tag)
            strict_version(version)
            sha = tagged_source(args.root, args.tag)
            files = {path.name: path for path in args.directory.iterdir()}
            required = {f"{package}.{version}.nupkg" for package in packages}
            optional = {f"{package}.{version}.snupkg" for package in packages}
            if not required <= set(files) <= required | optional:
                raise Error("Unexpected package output inventory")
            for package in packages:
                for suffix in ("nupkg", "snupkg"):
                    if path := files.get(f"{package}.{version}.{suffix}"):
                        verify_nuget(path, package, version, args.root, sha)
            # Every number must be free before the first upload.
            for package in packages:
                nuget_vacant(package, version)
        elif args.command == "marketplace-vacant":
            _, version = public.parse_release_tag(args.tag, "Extension")
            marketplace_vacant(strict_version(version), args.target)
        elif args.command == "resolve-cli":
            if not re.fullmatch(r"[0-9a-f]{40}", args.source) or run(["git", "rev-parse", "HEAD"]).strip() != args.source:
                raise Error("CLI resolution source does not match checkout")
            tags = run(["git", "tag", "--points-at", args.source]).splitlines()
            version = resolve_cli_version(tags, args.tag)
            args.output.write_text(json.dumps({"version": version}) + "\n", encoding="utf-8")
        elif args.command == "vsix":
            if args.channel not in {"true", "false"}:
                raise Error("Invalid channel value")
            verify_vsix(args.path, args.tag, args.cli_version, args.target, args.source, args.extension_root, prerelease=args.channel == "true")
        elif args.command == "binary":
            _, version = public.parse_release_tag(args.tag, public.SHARED)
            actual = public.extract_cli_version(run([str(args.path.resolve()), "--version"]))
            if actual != f"{strict_version(version)}+{args.source}" or not re.fullmatch(r"[0-9a-f]{40}", args.source):
                raise Error("Native CLI binary version differs from release tag")
        elif args.command == "cli-plan":
            _, version = public.parse_release_tag(args.tag, public.SHARED)
            notes = changelog_notes(args.changelog.read_text(encoding="utf-8"), strict_version(version))
            pages = json.loads(run(["gh", "api", f"repos/{public.REPOSITORY}/releases?per_page=100", "--paginate", "--slurp"]))
            plan = cli_release_plan(pages, args.tag, args.source, args.run_id, notes, args.directory, require_complete=args.require_complete)
            args.notes.write_text(plan["body"], encoding="utf-8")
            args.output.write_text(json.dumps(plan, indent=2) + "\n", encoding="utf-8")
        print(f"Release input gate passed: {args.command}")
        return 0
    except (Error, public.ArtifactPending, OSError, ValueError, KeyError, TypeError, ET.ParseError, zipfile.BadZipFile, subprocess.SubprocessError) as error:
        print(f"::error title=Release input gate failed::STOP before publication: {error}", file=sys.stderr)
        return 1


if __name__ == "__main__":
    sys.exit(main())
