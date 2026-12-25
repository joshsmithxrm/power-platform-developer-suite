"""Adversarial pre-upload guards; no publishing commands or live service calls."""
from __future__ import annotations

import copy
import hashlib
import json
import re
import os
from pathlib import Path
import shutil
import subprocess
import xml.etree.ElementTree as ET
import zipfile

import pytest
import yaml

from scripts.ci import verify_release_inputs as guard
from scripts.ci import verify_public_release as public

ROOT = Path(__file__).resolve().parents[2]
SHA = "a" * 40
VERSION = "2.0.0"
PLUGINS_VERSION = "3.1.1"
REFERENCES = {"PPDS.Dataverse": [], "PPDS.Plugins": [], "PPDS.Auth": [], "PPDS.Migration": ["PPDS.Dataverse"],
              "PPDS.Cli": ["PPDS.Auth", "PPDS.Migration", "PPDS.Plugins"]}
FRAMEWORKS = ("net8.0", "net9.0", "net10.0")


def project_fixture(root: Path, references=REFERENCES) -> None:
    for name, dependencies in references.items():
        directory = root / "src" / name
        directory.mkdir(parents=True)
        items = "".join(f'<ProjectReference Include="..\\{item}\\{item}.csproj" />' for item in dependencies)
        analyzer = '<ProjectReference Include="..\\PPDS.Analyzers\\PPDS.Analyzers.csproj" OutputItemType="Analyzer" ReferenceOutputAssembly="false" />'
        tool = "<PackAsTool>true</PackAsTool><AssemblyName>ppds</AssemblyName>" if name == "PPDS.Cli" else ""
        (directory / f"{name}.csproj").write_text(f'<Project><PropertyGroup><TargetFrameworks>{";".join(FRAMEWORKS)}</TargetFrameworks>{tool}</PropertyGroup><ItemGroup>{items}{analyzer}</ItemGroup></Project>', encoding="utf-8")


def package_fixture(path: Path, package="PPDS.Migration", *, version=VERSION, source=SHA, dependency=f"[{VERSION}]", missing_assembly=False, tool_version=None, plugins_version=PLUGINS_VERSION, tool_dependency=None, suffix="") -> Path:
    metadata = ET.Element("metadata")
    ET.SubElement(metadata, "id").text = package
    ET.SubElement(metadata, "version").text = version
    ET.SubElement(metadata, "repository", {"commit": source})
    deps = ET.SubElement(metadata, "dependencies")
    for tfm in FRAMEWORKS:
        group = ET.SubElement(deps, "group", {"targetFramework": tfm})
        if package == "PPDS.Migration" and dependency is not None:
            ET.SubElement(group, "dependency", {"id": "PPDS.Dataverse", "version": dependency})
        if tool_dependency:
            ET.SubElement(group, "dependency", {"id": tool_dependency, "version": version})
    spec = ET.Element("package")
    spec.append(metadata)
    with zipfile.ZipFile(path, "w") as archive:
        archive.writestr(package + ".nuspec", ET.tostring(spec))
        if path.suffix == ".snupkg":
            return path
        for tfm in FRAMEWORKS:
            if package == "PPDS.Cli":
                for name in REFERENCES:
                    assembly = "ppds" if name == "PPDS.Cli" else name
                    carried = plugins_version if name == "PPDS.Plugins" else tool_version or version
                    archive.writestr(f"tools/{tfm}/any/{assembly}.dll", f"{carried}+{source}")
            elif not (missing_assembly and tfm == "net10.0"):
                archive.writestr(f"lib/{tfm}/{package}.dll", f"{version}+{source}{suffix}")
    return path


def fake_inspect(directory, key):
    return [{"name": path.stem, "version": path.read_text()} for path in sorted(directory.glob("*.dll"))]


class TestNugetInputs:
    @pytest.mark.parametrize("package", ["PPDS.Dataverse", "PPDS.Migration", "PPDS.Cli"])
    def test_exact_package_and_internal_graph(self, tmp_path, package):
        project_fixture(tmp_path)
        path = package_fixture(tmp_path / "fixture.nupkg", package)
        guard.verify_nuget(path, package, VERSION, tmp_path, SHA, inspect=fake_inspect)

    @pytest.mark.parametrize("changes,match", [
        ({"version": "9.9.9"}, "ID/version"),
        ({"source": "b" * 40}, "repository commit"),
        ({"dependency": "[2.0.1-alpha.0.1]"}, "exactly the version of this release"),
        ({"dependency": "[1.3.0,2.0.0)"}, "exactly the version of this release"),
        ({"dependency": VERSION}, "exactly the version of this release"),
        ({"dependency": None}, "dependency graph"),
        ({"missing_assembly": True}, "assembly inventory"),
        ({"suffix": "dirty"}, "informational version"),
    ])
    def test_wrong_package_graph_or_payload_stops(self, tmp_path, changes, match):
        project_fixture(tmp_path)
        path = package_fixture(tmp_path / "fixture.nupkg", **changes)
        with pytest.raises(guard.Error, match=match):
            guard.verify_nuget(path, "PPDS.Migration", VERSION, tmp_path, SHA, inspect=fake_inspect)

    def test_a_tool_carries_every_shared_assembly_at_the_release_version(self, tmp_path):
        project_fixture(tmp_path)
        path = package_fixture(tmp_path / "fixture.nupkg", "PPDS.Cli", tool_version="1.0.0")
        with pytest.raises(guard.Error, match="informational version"):
            guard.verify_nuget(path, "PPDS.Cli", VERSION, tmp_path, SHA, inspect=fake_inspect)

    def test_a_tool_may_carry_another_plugins_version_but_not_another_source(self, tmp_path):
        project_fixture(tmp_path)
        path = package_fixture(tmp_path / "fixture.nupkg", "PPDS.Cli", plugins_version="3.1.2-alpha.0.4")
        guard.verify_nuget(path, "PPDS.Cli", VERSION, tmp_path, SHA, inspect=fake_inspect)

        def other_source(directory, key):
            return [{**row, "version": "3.1.1+" + "b" * 40} if row["name"] == "PPDS.Plugins" else row for row in fake_inspect(directory, key)]
        with pytest.raises(guard.Error, match="PPDS.Plugins informational version"):
            guard.verify_nuget(path, "PPDS.Cli", VERSION, tmp_path, SHA, inspect=other_source)

    def test_a_tool_that_asks_for_a_ppds_package_is_refused(self, tmp_path):
        project_fixture(tmp_path)
        path = package_fixture(tmp_path / "fixture.nupkg", "PPDS.Cli", tool_dependency="PPDS.Auth")
        with pytest.raises(guard.Error, match="dependency graph"):
            guard.verify_nuget(path, "PPDS.Cli", VERSION, tmp_path, SHA, inspect=fake_inspect)

    def test_a_library_that_uses_an_unpublished_project_is_refused(self, tmp_path):
        project_fixture(tmp_path, {**REFERENCES, "PPDS.Migration": ["PPDS.Dataverse", "PPDS.Auth"]})
        path = package_fixture(tmp_path / "fixture.nupkg")
        with pytest.raises(guard.Error, match="not published.*PPDS.Auth"):
            guard.verify_nuget(path, "PPDS.Migration", VERSION, tmp_path, SHA, inspect=fake_inspect)

    def test_the_real_projects_give_the_agreed_packages(self):
        assert guard.read_project(ROOT, "PPDS.Dataverse").references == set()
        assert guard.read_project(ROOT, "PPDS.Migration").references == {"PPDS.Dataverse"}
        for tool in ("PPDS.Cli", "PPDS.Mcp"):
            assert {"PPDS.Auth", "PPDS.Dataverse", "PPDS.Migration", "PPDS.Plugins", tool} <= set(guard.shipped_projects(ROOT, tool))
        assert set(guard.shipped_projects(ROOT, "PPDS.Plugins")) == {"PPDS.Plugins"}

    @pytest.mark.parametrize("mutation", ["missing", "duplicate", "wrong"])
    def test_dependency_groups_cover_every_framework(self, tmp_path, mutation):
        project_fixture(tmp_path)
        path = package_fixture(tmp_path / "fixture.nupkg")
        with zipfile.ZipFile(path) as archive:
            contents = {name: archive.read(name) for name in archive.namelist()}
        spec = ET.fromstring(contents["PPDS.Migration.nuspec"])
        dependencies = spec.find("metadata/dependencies")
        if mutation == "missing": dependencies.remove(dependencies[1])
        elif mutation == "duplicate": dependencies[1].set("targetFramework", "net8.0")
        else: dependencies[1].set("targetFramework", "net11.0")
        contents["PPDS.Migration.nuspec"] = ET.tostring(spec)
        with zipfile.ZipFile(path, "w") as archive:
            for name, content in contents.items(): archive.writestr(name, content)
        with pytest.raises(guard.Error, match="expected frameworks"):
            guard.verify_nuget(path, "PPDS.Migration", VERSION, tmp_path, SHA, inspect=fake_inspect)

    def test_symbols_still_require_correct_package_identity(self, tmp_path):
        project_fixture(tmp_path)
        path = package_fixture(tmp_path / "fixture.snupkg")
        guard.verify_nuget(path, "PPDS.Migration", VERSION, tmp_path, SHA, inspect=fake_inspect)
        with pytest.raises(guard.Error, match="ID/version"):
            guard.verify_nuget(path, "PPDS.Dataverse", VERSION, tmp_path, SHA, inspect=fake_inspect)

    def test_duplicate_archive_paths_are_rejected(self, tmp_path):
        project_fixture(tmp_path)
        path = package_fixture(tmp_path / "fixture.nupkg")
        with zipfile.ZipFile(path, "a") as archive:
            archive.writestr("LIB/net8.0/PPDS.Migration.dll", b"replacement")
        with pytest.raises(guard.Error, match="duplicate archive"):
            guard.verify_nuget(path, "PPDS.Migration", VERSION, tmp_path, SHA, inspect=fake_inspect)

    def test_the_tag_must_point_at_the_checkout(self, tmp_path):
        def runner(command, cwd=None):
            return SHA if command[1] == "rev-parse" else "v2.0.0-rc.1\nv2.0.0"
        assert guard.tagged_source(tmp_path, "v2.0.0", runner=runner) == SHA
        with pytest.raises(guard.Error, match="does not point"):
            guard.tagged_source(tmp_path, "v2.0.1", runner=runner)

    @pytest.mark.parametrize("taken", guard.public.RELEASES["v"])
    def test_every_number_must_be_free_before_anything_is_uploaded(self, tmp_path, monkeypatch, capsys, taken):
        for package in guard.public.RELEASES["v"]:
            (tmp_path / f"{package}.{VERSION}.nupkg").write_bytes(b"checked elsewhere")
        checked = []
        monkeypatch.setattr(guard, "tagged_source", lambda root, tag: SHA)
        monkeypatch.setattr(guard, "verify_nuget", lambda path, package, *rest: checked.append(package))

        def vacant(package, version):
            assert checked == list(guard.public.RELEASES["v"])
            if package == taken:
                raise guard.Error(f"NuGet version is already occupied: {package} {version}")
        monkeypatch.setattr(guard, "nuget_vacant", vacant)
        assert guard.main(["nuget", "--tag", "v2.0.0", "--directory", str(tmp_path)]) == 1
        assert f"already occupied: {taken}" in capsys.readouterr().err

    @pytest.mark.parametrize("change", ["missing", "foreign"])
    def test_the_output_has_exactly_the_packages_of_the_tag(self, tmp_path, monkeypatch, capsys, change):
        for package in guard.public.RELEASES["v"][change == "missing":]:
            (tmp_path / f"{package}.{VERSION}.nupkg").write_bytes(b"x")
        if change == "foreign":
            (tmp_path / f"PPDS.Auth.{VERSION}.nupkg").write_bytes(b"x")
        monkeypatch.setattr(guard, "tagged_source", lambda root, tag: SHA)
        assert guard.main(["nuget", "--tag", "v2.0.0", "--directory", str(tmp_path)]) == 1
        assert "Unexpected package output inventory" in capsys.readouterr().err


class TestPluginSignature:
    def test_inspector_invokes_metadata_only_script_and_key(self, tmp_path):
        seen = []
        def runner(command):
            seen.append(command)
            return '[{"name":"PPDS.Plugins","version":"3.1.0+'+SHA+'"}]'
        key = tmp_path / "public-key"
        rows = guard.inspect_assemblies(tmp_path, key, runner=runner)
        assert rows[0]["name"] == "PPDS.Plugins"
        assert seen[0][-2:] == ["-ExpectedPublicKey", str(key)]
        assert "-File" in seen[0] and seen[0][0] == "pwsh"

    @pytest.mark.parametrize("failure", [guard.Error("signature failed"), subprocess.TimeoutExpired("pwsh", 120), OSError("missing SDK")])
    def test_signature_failure_never_becomes_success(self, tmp_path, failure):
        def runner(command):
            raise failure
        with pytest.raises(type(failure)):
            guard.inspect_assemblies(tmp_path, tmp_path / "key", runner=runner)

    @pytest.mark.skipif(os.name != "nt" or not os.environ.get("PPDS_PUBLISHER_TEST_SIGNED_PLUGINS"), reason="Windows signed public fixture supplied by local release validation")
    @pytest.mark.parametrize("variant", ["signed", "wrong-key", "tampered", "public-only", "unsigned"])
    def test_real_windows_signature_gate(self, tmp_path, variant):
        signed = Path(os.environ["PPDS_PUBLISHER_TEST_SIGNED_PLUGINS"])
        key = ROOT / "src/PPDS.Plugins/PPDS.Plugins.PublicKey"
        source = signed
        if variant == "public-only":
            source = Path(os.environ["PPDS_PUBLISHER_TEST_PUBLIC_PLUGINS"])
        elif variant == "unsigned":
            source = Path(os.environ["PPDS_PUBLISHER_TEST_UNSIGNED"])
        destination = tmp_path / "PPDS.Plugins.dll"
        shutil.copyfile(source, destination)
        if variant == "wrong-key":
            key = tmp_path / "wrong-public-key"
            key.write_bytes(b"not the expected public key")
        elif variant == "tampered":
            contents = bytearray(destination.read_bytes())
            contents[len(contents)//2] ^= 1
            destination.write_bytes(contents)
        if variant == "signed":
            assert guard.inspect_assemblies(tmp_path, key)[0]["name"] == "PPDS.Plugins"
        else:
            with pytest.raises(guard.Error):
                guard.inspect_assemblies(tmp_path, key)


def gallery(versions=None):
    return {"results": [{"extensions": [{"extensionName": public.MARKETPLACE_EXTENSION, "publisher": {"publisherName": public.MARKETPLACE_PUBLISHER}, "versions": versions or [{"version":"1.6.2","targetPlatform":"win32-x64"}]}]}]}


class TestVacancy:
    @pytest.mark.parametrize("payload", [{}, [], {"versions":[]}, {"versions":[None]}, {"versions":["garbage"]}, {"versions":["1.5.0"]}])
    def test_nuget_occupied_or_malformed_never_means_vacant(self, payload):
        with pytest.raises((guard.Error, ValueError)):
            guard.nuget_vacant("PPDS.Cli", "1.5.0", fetch=lambda *args: json.dumps(payload).encode())

    def test_nuget_vacant(self):
        guard.nuget_vacant("PPDS.Cli", "1.5.0", fetch=lambda *args: b'{"versions":["1.4.2"]}')

    @pytest.mark.parametrize("failure", [public.ArtifactPending("HTTP 404"), public.ArtifactPending("timeout"), guard.Error("HTTP 401")])
    def test_lookup_failure_is_not_absence(self, failure):
        def fetch(*args):
            raise failure
        with pytest.raises(type(failure)):
            guard.nuget_vacant("PPDS.Cli", "1.5.0", fetch=fetch)
        with pytest.raises(type(failure)):
            guard.marketplace_vacant("1.8.0", fetch=fetch)

    @pytest.mark.parametrize("payload", [{}, {"results":[]}, {"results":[{}]}, {"results":[{"extensions":[]}]}, gallery([{"version":"garbage"}]), gallery([{"version":"1.8.0","targetPlatform":"linux-x64"}])])
    def test_marketplace_occupied_or_malformed_fails(self, payload):
        with pytest.raises(guard.Error):
            guard.marketplace_vacant("1.8.0", fetch=lambda *args: json.dumps(payload).encode())

    def test_matrix_target_check_tolerates_completed_sibling_only(self):
        payload = gallery([{"version":"1.8.0","targetPlatform":"linux-x64"}])
        fetch = lambda *args: json.dumps(payload).encode()
        guard.marketplace_vacant("1.8.0", "win32-x64", fetch=fetch)
        with pytest.raises(guard.Error, match="occupied"):
            guard.marketplace_vacant("1.8.0", "linux-x64", fetch=fetch)
        with pytest.raises(guard.Error, match="occupied"):
            guard.marketplace_vacant("1.8.0", fetch=fetch)

    @pytest.mark.parametrize("target", [None, "universal"])
    def test_universal_artifact_blocks_any_target(self, target):
        with pytest.raises(guard.Error, match="occupied"):
            guard.marketplace_vacant("1.8.0", "linux-x64", fetch=lambda *args: json.dumps(gallery([{"version":"1.8.0","targetPlatform":target}])).encode())


def source_with(tags, root, tag, original=guard.tagged_source):
    return original(root, tag, runner=lambda command, cwd=None: SHA if "rev-parse" in command else "\n".join(tags))


def vsix_fixture(root, *, version="2.1.0", cli=None, source=SHA, target="linux-x64", xml_target=None, xml_version=None, binary=b"same CLI", package_version=None, properties="", panel_files=("jobs-panel.js", "kit.js")):
    cli = cli or version
    (root / "bin").mkdir()
    (root / "bin/ppds").write_bytes(b"same CLI")
    package = {"name":public.MARKETPLACE_EXTENSION,"publisher":public.MARKETPLACE_PUBLISHER,"version":"0.0.0"}
    (root / "package.json").write_text(json.dumps(package))
    path = root / "release.vsix"
    with zipfile.ZipFile(path, "w") as archive:
        archive.writestr("extension/package.json", json.dumps({**package,"version":package_version or version}))
        archive.writestr("extension/bin/ppds.version.json", json.dumps({"schemaVersion":1,"rid":public.MARKETPLACE_TARGETS[target],"releaseVersion":cli,"informationalVersion":cli+"+"+source}))
        archive.writestr("extension/bin/ppds", binary)
        archive.writestr("extension.vsixmanifest", f'<PackageManifest><Metadata><Identity Id="{public.MARKETPLACE_EXTENSION}" Publisher="{public.MARKETPLACE_PUBLISHER}" Version="{xml_version or version}" TargetPlatform="{xml_target or target}" />{properties}</Metadata></PackageManifest>')
        archive.writestr("extension/dist/extension.js", 'let r=o.Uri.joinPath(this.extensionUri,"dist","jobs-panel.js"),n=o.Uri.joinPath(this.extensionUri,"dist","kit.js");')
        for file in panel_files:
            archive.writestr(f"extension/dist/{file}", "")
    return path


class TestVsixInputs:
    @pytest.mark.parametrize("tag", ["v2.1.0", "v2.2.0", "v3.0.0", "v2.1.10"])
    def test_the_extension_gets_the_version_of_the_shared_tag(self, tag):
        assert guard.extension_version(tag) == tag[1:]

    @pytest.mark.parametrize("tag", ["Extension-v2.1.0", "Plugins-v3.1.2", "v3.0.0-rc.1", "v2.1.0+build", "v2.1", "main"])
    def test_no_other_tag_publishes_the_extension(self, tag):
        with pytest.raises(guard.Error):
            guard.extension_version(tag)

    @pytest.mark.parametrize("tags,code", [(["v2.1.0-rc.1", "v2.1.0"], 0), (["v2.1.0-rc.1"], 1), ([], 1)])
    def test_the_tag_must_be_on_the_commit(self, monkeypatch, capsys, tags, code):
        monkeypatch.setattr(guard, "tagged_source", lambda root, tag: source_with(tags, root, tag))
        assert guard.main(["extension-version", "--tag", "v2.1.0"]) == code
        # The packaging script reads the version from stdout, so nothing else may be there.
        assert capsys.readouterr().out == ("2.1.0\n" if code == 0 else "")

    def test_validated_archive_matches_source_cli_bytes(self, tmp_path):
        # An odd minor is an ordinary stable version.
        guard.verify_vsix(vsix_fixture(tmp_path), "v2.1.0", "linux-x64", SHA, tmp_path)

    @pytest.mark.parametrize("changes,match", [
        ({"source":"b"*40}, "source commit"),
        ({"binary":b"substituted"}, "bytes differ"),
        ({"cli":"2.0.2"}, "CLI version"),
        ({"cli":"2.1.0-rc.1"}, "CLI version"),
        ({"xml_target":"darwin-arm64"}, "XML identity"),
        ({"xml_version":"0.0.0"}, "XML identity"),
        ({"package_version":"0.0.0"}, "VSIX version"),
        ({"version":"2.0.2"}, "VSIX version"),
        ({"properties":'<Properties><Property Id="Microsoft.VisualStudio.Code.PreRelease" Value="true" /></Properties>'}, "pre-release"),
        ({"panel_files":("jobs-panel.js",)}, "does not contain: dist/kit.js"),
    ])
    def test_payload_mismatch_is_rejected(self, tmp_path, changes, match):
        path = vsix_fixture(tmp_path, **changes)
        with pytest.raises(guard.Error, match=match):
            guard.verify_vsix(path, "v2.1.0", "linux-x64", SHA, tmp_path)


def cli_assets(directory):
    for name in public.GITHUB_BINARY_ASSETS:
        (directory / name).write_bytes(name.encode())
    (directory / public.GITHUB_CHECKSUM_ASSET).write_text("".join(hashlib.sha256((directory/name).read_bytes()).hexdigest()+"  "+name+"\n" for name in public.GITHUB_BINARY_ASSETS))


class TestCliReleasePlan:
    def test_exact_section_excludes_neighbor_and_link_definitions(self):
        text = "## [Unreleased]\n- future\n## [1.5.0] - 2026-11-01\n\n### Added\n\n- Approved.\n\n## [1.4.2]\n- old\n"
        assert guard.changelog_notes(text, "1.5.0") == "### Added\n\n- Approved.\n"
        assert guard.changelog_notes("## [1.5.0]\n- approved\n[1.5.0]: url", "1.5.0") == "- approved\n"

    def test_a_release_candidate_uses_the_notes_of_its_version(self):
        text = "## [2.0.0] - Unreleased\n\n- Everything.\n\n## [1.4.3]\n- old\n"
        assert guard.changelog_notes(text, "2.0.0-rc.1") == "- Everything.\n"
        assert guard.changelog_notes("## [2.0.0-rc.1]\n- candidate\n" + text, "2.0.0-rc.1") == "- candidate\n"
        with pytest.raises(guard.Error):
            guard.changelog_notes(text, "2.1.0-rc.1")

    def test_a_section_that_fits_is_used_whole(self):
        entry = "- " + "x" * 98 + "\n"
        notes = guard.changelog_notes("## [2.1.0] - 2027-01-10\n\n" + entry * 1100, "2.1.0")
        assert notes == entry * 1100

    def test_a_section_too_long_for_github_gives_its_introduction_and_the_way_to_the_rest(self):
        # GitHub refuses a release body of more than 125,000 characters, after the packages are already public.
        text = ("## [2.0.0] - Unreleased\n\nRead the guide.\n\n### PPDS.Cli\n\n#### Fixed\n\n- **Breaking:** a.\n- "
                + "x" * 125_000 + "\n  - a detail\n\n### PPDS.Mcp\n\n- b.\n\n## [PPDS.Cli 1.4.3] - 2026-12-22\n\n- old\n")
        assert guard.changelog_notes(text, "2.0.0") == (
            "Read the guide.\n\nThe full list is too long for this page. [Read it in the changelog]"
            f"(https://github.com/{public.REPOSITORY}/blob/main/CHANGELOG.md#200---unreleased):\n\n"
            "- PPDS.Cli: 2 changes, 1 of them breaking\n- PPDS.Mcp: 1 changes, 0 of them breaking\n")

    def test_an_introduction_that_is_too_long_itself_fails(self):
        with pytest.raises(guard.Error, match="introduction"):
            guard.changelog_notes("## [2.0.0]\n\n" + "x" * 125_000 + "\n\n### PPDS.Cli\n\n- a\n", "2.0.0")

    def test_the_notes_of_the_next_release_fit(self, tmp_path):
        # The runbook leaves the section of the next version open, so the newest section is the next release.
        text = (ROOT / "CHANGELOG.md").read_text(encoding="utf-8")
        # Right after a release that section is still empty. A release needs an entry, so give it one.
        text = re.sub(r"(?m)^(## \[\d[^\]]*\] - Unreleased\n)\n*(?=## \[)", r"\1\n- An entry.\n\n", text, count=1)
        version = re.search(r"(?m)^## \[(\d[^\]]*)\]", text).group(1)
        notes = guard.changelog_notes(text, version)
        cli_assets(tmp_path)
        body = guard.cli_release_plan([[]], f"v{version}", SHA, "123", notes, tmp_path)["body"]
        assert len(body) <= 125_000
        assert "/blob/main/CHANGELOG.md" not in body

    @pytest.mark.parametrize("text", ["## [Unreleased]\n- future", "## [1.5.0]\n## [1.5.0]\n- duplicate", "## [1.5.0]\n### Added\n", "## [1.5.0-beta.1]\n- prerelease"])
    def test_missing_empty_ambiguous_or_wrong_version_notes_fail(self, text):
        with pytest.raises(guard.Error):
            guard.changelog_notes(text, "1.5.0")

    def test_a_stable_release_links_the_section_of_the_extension(self, tmp_path, monkeypatch):
        (tmp_path / "assets").mkdir()
        cli_assets(tmp_path / "assets")
        (tmp_path / "shared.md").write_text("## [2.1.0] - 2027-02-01\n\n- A fix.\n")
        (tmp_path / "extension.md").write_text("## [2.1.0] - 2027-02-01\n\nNothing changed.\n\n## [2.0.2] - 2026-12-24\n")
        monkeypatch.setattr(guard, "run", lambda command, cwd=None: "[[]]")

        def body(tag):
            code = guard.main(["cli-plan", "--tag", tag, "--source", SHA, "--run-id", "1", "--changelog", str(tmp_path / "shared.md"),
                               "--extension-changelog", str(tmp_path / "extension.md"), "--directory", str(tmp_path / "assets"),
                               "--output", str(tmp_path / "plan.json"), "--notes", str(tmp_path / "notes.md")])
            return code, (tmp_path / "notes.md").read_text() if code == 0 else ""

        code, text = body("v2.1.0")
        assert code == 0 and "- A fix.\n\nPPDS for VS Code 2.1.0 is part of this release." in text
        assert f"/blob/{SHA}/src/PPDS.Extension/CHANGELOG.md#210---2027-02-01)" in text
        # A candidate does not publish the extension.
        code, text = body("v2.1.0-rc.1")
        assert code == 0 and "- A fix." in text and "VS Code" not in text
        (tmp_path / "extension.md").write_text("## [2.0.2] - 2026-12-24\n")
        assert body("v2.1.0")[0] == 1

    def test_new_release_plans_all_assets_and_pins_only_the_changelog(self, tmp_path):
        cli_assets(tmp_path)
        blob = f"https://github.com/{public.REPOSITORY}/blob/"
        # A notice is merged after the packages are public, so the released commit doesn't have it.
        notice = "website/docs/reference/releases/http-addresses.md"
        plan = guard.cli_release_plan([[]], "v1.5.0", SHA, "123",
                                      f"- [Notice]({blob}main/{notice}), [all]({blob}main/CHANGELOG.md#150)", tmp_path)
        assert plan["existing_draft"] is False
        assert len(plan["missing_assets"]) == 6
        assert f"[Notice]({blob}main/{notice}), [all]({blob}{SHA}/CHANGELOG.md#150)" in plan["body"]
        assert "run=123" in plan["body"]

    def test_owned_partial_draft_resumes_only_missing_assets(self, tmp_path):
        cli_assets(tmp_path)
        plan = guard.cli_release_plan([[]], "v1.5.0", SHA, "123", "- approved", tmp_path)
        path = tmp_path / public.GITHUB_BINARY_ASSETS[0]
        release = {"tag_name":"v1.5.0","draft":True,"prerelease":False,"target_commitish":SHA,"body":plan["body"],"assets":[{"name":path.name,"state":"uploaded","size":path.stat().st_size,"digest":"sha256:"+hashlib.sha256(path.read_bytes()).hexdigest()}]}
        resumed = guard.cli_release_plan([[release]], "v1.5.0", SHA, "123", "- approved", tmp_path)
        assert resumed["existing_draft"] is True and len(resumed["missing_assets"]) == 5
        assert str(path) not in resumed["missing_assets"]

    @pytest.mark.parametrize("mutation", ["published","foreign-run","foreign-source","notes","unknown-digest","wrong-size","duplicate","unexpected","prerelease","missing-channel","string-channel"])
    def test_occupied_or_mismatched_draft_never_resumes(self, tmp_path, mutation):
        cli_assets(tmp_path)
        plan = guard.cli_release_plan([[]], "v1.5.0", SHA, "123", "- approved", tmp_path)
        name = public.GITHUB_BINARY_ASSETS[0]
        data = (tmp_path/name).read_bytes()
        asset = {"name":name,"state":"uploaded","size":len(data),"digest":"sha256:"+hashlib.sha256(data).hexdigest()}
        release = {"tag_name":"v1.5.0","draft":True,"prerelease":False,"target_commitish":SHA,"body":plan["body"],"assets":[asset]}
        if mutation=="published": release["draft"]=False
        elif mutation=="foreign-run": release["body"]=plan["body"].replace("run=123","run=456")
        elif mutation=="foreign-source": release["target_commitish"]="b"*40
        elif mutation=="notes": release["body"]+="changed"
        elif mutation=="unknown-digest": asset["digest"]=None
        elif mutation=="wrong-size": asset["size"]+=1
        elif mutation=="duplicate": release["assets"].append(copy.deepcopy(asset))
        elif mutation=="unexpected": asset["name"]="unexpected.exe"
        elif mutation=="prerelease": release["prerelease"]=True
        elif mutation=="missing-channel": del release["prerelease"]
        elif mutation=="string-channel": release["prerelease"]="false"
        with pytest.raises(guard.Error):
            guard.cli_release_plan([[release]], "v1.5.0", SHA, "123", "- approved", tmp_path)

    def test_postupload_requires_complete_reverified_draft(self, tmp_path):
        cli_assets(tmp_path)
        plan = guard.cli_release_plan([[]], "v1.5.0", SHA, "123", "- approved", tmp_path)
        release = {"tag_name":"v1.5.0","draft":True,"prerelease":False,"target_commitish":SHA,"body":plan["body"],"assets":[]}
        with pytest.raises(guard.Error, match="not complete"):
            guard.cli_release_plan([[release]], "v1.5.0", SHA, "123", "- approved", tmp_path, require_complete=True)
        for path in tmp_path.iterdir():
            release["assets"].append({"name":path.name,"state":"uploaded","size":path.stat().st_size,"digest":"sha256:"+hashlib.sha256(path.read_bytes()).hexdigest()})
        complete = guard.cli_release_plan([[release]], "v1.5.0", SHA, "123", "- approved", tmp_path, require_complete=True)
        assert complete["existing_draft"] and complete["missing_assets"] == []

    @pytest.mark.parametrize("pages", [None, [], {}, [{}], [[None]], [[{"tag_name":None}]]])
    def test_incomplete_release_inventory_fails(self, tmp_path, pages):
        cli_assets(tmp_path)
        with pytest.raises(guard.Error):
            guard.cli_release_plan(pages, "v1.5.0", SHA, "123", "- approved", tmp_path)

    def test_changed_local_asset_stops_before_planning(self, tmp_path):
        cli_assets(tmp_path)
        (tmp_path/public.GITHUB_BINARY_ASSETS[0]).write_bytes(b"changed")
        with pytest.raises(guard.Error, match="checksum"):
            guard.cli_release_plan([[]], "v1.5.0", SHA, "123", "- approved", tmp_path)


class TestPublisherOrdering:
    def workflow(self, name):
        return yaml.safe_load((ROOT/".github/workflows"/name).read_text())

    def test_nuget_guards_precede_every_push_and_only_the_reviewed_upload_may_skip(self):
        steps = self.workflow("publish-nuget.yml")["jobs"]["publish"]["steps"]
        gate = next(i for i,s in enumerate(steps) if s.get("id") == "verify-handoff")
        build = self.workflow("publish-nuget.yml")["jobs"]["build-package"]["steps"]
        build_gate = next(i for i,s in enumerate(build) if "pack_release.sh" in s.get("run",""))
        upload = next(i for i,s in enumerate(build) if str(s.get("uses","")).startswith("actions/upload-artifact@"))
        assert build_gate < upload
        pushes = [i for i,s in enumerate(steps) if "dotnet nuget push" in s.get("run","")]
        assert pushes and all(gate < i for i in pushes)
        # A re-run passes over what is public already. So the last job must compare the public packages with the built ones.
        last = self.workflow("publish-nuget.yml")["jobs"]["verify-public-artifact"]["steps"]
        assert all("--skip-duplicate" in steps[i]["run"] for i in pushes)
        assert '--built "$RUNNER_TEMP/nuget-built"' in last[-1]["run"]
        assert "--no-symbols" in steps[pushes[0]]["run"]
        assert "shopt -s nullglob" in steps[pushes[1]]["run"]

    def test_marketplace_publishes_only_validated_archive(self):
        workflow = self.workflow("extension-publish.yml")
        assert "marketplace-vacant" in json.dumps(workflow["jobs"]["preflight"])
        package = workflow["jobs"]["package"]["steps"]
        gate = next(i for i,s in enumerate(package) if "pack_extension.sh" in s.get("run",""))
        saved = next(i for i,s in enumerate(package) if str(s.get("uses","")).startswith("actions/upload-artifact@"))
        assert gate < saved
        assert "vsce publish" not in json.dumps(package)
        publish = workflow["jobs"]["publish"]
        assert publish["needs"] == "package"
        steps = publish["steps"]
        fetched = next(i for i,s in enumerate(steps) if str(s.get("uses","")).startswith("actions/download-artifact@"))
        assert steps[fetched]["with"]["name"] == package[saved]["with"]["name"]
        vacant = next(i for i,s in enumerate(steps) if "marketplace-vacant" in s.get("run","") and "--target" in s["run"])
        uploads = [i for i,s in enumerate(steps) if "vsce publish" in s.get("run","")]
        assert len(uploads) == 1 and fetched < vacant < uploads[0]
        assert "--packagePath ppds-"+chr(36)+"{{ matrix.target }}.vsix" in steps[uploads[0]]["run"]
        assert "--target" not in steps[uploads[0]]["run"]

    def test_cli_guards_and_curated_notes_precede_mutations(self):
        workflow = self.workflow("release-cli.yml")
        steps = workflow["jobs"]["release"]["steps"]
        gate = next(i for i,s in enumerate(steps) if "verify_release_inputs.py cli-plan" in s.get("run",""))
        for i, step in enumerate(steps):
            if any(command in step.get("run","") for command in ("gh release create","gh release upload","gh release edit")):
                assert i > gate
        serialized = json.dumps(steps)
        assert "--generate-notes" not in serialized and "--clobber" not in serialized
        assert "--notes-file release-notes.md" in serialized
        complete = next(i for i,s in enumerate(steps) if "--require-complete" in s.get("run", ""))
        upload_assets = next(i for i,s in enumerate(steps) if "gh release upload" in s.get("run", ""))
        publish = next(i for i,s in enumerate(steps) if "gh release edit" in s.get("run", ""))
        assert upload_assets < complete < publish
        build = workflow["jobs"]["build"]["steps"]
        binary_gate = next(i for i,s in enumerate(build) if "verify_release_inputs.py binary" in s.get("run",""))
        upload = next(i for i,s in enumerate(build) if str(s.get("uses","")).startswith("actions/upload-artifact@"))
        assert binary_gate < upload and "--source" in build[binary_gate]["run"]

    def test_native_version_mismatch_has_no_mutating_command(self, monkeypatch, tmp_path, capsys):
        calls = []
        def runner(command, cwd=None):
            calls.append(command)
            return "1.5.0+"+"b"*40
        monkeypatch.setattr(guard, "run", runner)
        assert guard.main(["binary","--path",str(tmp_path/"ppds"),"--tag","v1.5.0","--source",SHA]) == 1
        assert calls == [[str((tmp_path/"ppds").resolve()),"--version"]]
        assert "STOP before publication" in capsys.readouterr().err

