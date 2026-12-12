"""PPDS.Plugins restores from a committed NuGet lock file, in locked mode in CI (#1669).

These checks read the project, the central pins and the lock file; they make no
NuGet request. The restore itself enforces the lock in CI: a lock file that does
not match the project fails `dotnet restore` there with NU1004.
"""
import json
from pathlib import Path
import xml.etree.ElementTree as ET

ROOT = Path(__file__).resolve().parents[2]
PROJECT = ROOT / "src/PPDS.Plugins/PPDS.Plugins.csproj"
LOCK = ROOT / "src/PPDS.Plugins/packages.lock.json"
REFERENCE_ASSEMBLIES = "Microsoft.NETFramework.ReferenceAssemblies"


def project():
    return ET.parse(PROJECT).getroot()


def central_pins():
    root = ET.parse(ROOT / "Directory.Packages.props").getroot()
    return {item.get("Include"): item.get("Version") for item in root.iter("PackageVersion")}


def net462_lock():
    lock = json.loads(LOCK.read_text(encoding="utf-8"))
    assert lock["version"] == 2
    assert set(lock["dependencies"]) == {".NETFramework,Version=v4.6.2"}
    return lock["dependencies"][".NETFramework,Version=v4.6.2"]


def test_plugins_restores_with_a_lock_file():
    values = [element.text for element in project().iter("RestorePackagesWithLockFile")]
    assert values == ["true"]
    assert LOCK.is_file()


def test_plugins_restore_is_locked_in_ci_only_and_can_be_overridden():
    elements = list(project().iter("RestoreLockedMode"))
    assert len(elements) == 1
    assert elements[0].text == "true"
    assert elements[0].get("Condition") == (
        "'$(RestoreLockedMode)' == '' and '$(CI)' == 'true' and '$(RuntimeIdentifier)$(RuntimeIdentifiers)' == ''")


def test_runtime_specific_restore_keeps_away_from_the_committed_lock_file():
    # `dotnet publish -r <rid>` of the CLI restores this project with that runtime identifier;
    # the committed lock file has no runtime sections, so that restore uses one under obj.
    elements = list(project().iter("NuGetLockFilePath"))
    assert len(elements) == 1
    assert elements[0].get("Condition") == "'$(RuntimeIdentifier)$(RuntimeIdentifiers)' != ''"
    assert elements[0].text.startswith("$(BaseIntermediateOutputPath)")


def test_reference_assemblies_are_referenced_whatever_the_image_has_installed():
    # The SDK adds this package only when no 4.6.2 targeting pack is installed; without an
    # explicit item a Windows image with the pack restores a different graph than the lock file.
    items = [item for item in project().iter("PackageReference") if item.get("Include") == REFERENCE_ASSEMBLIES]
    assert len(items) == 1
    # A literal version: the SDK's property could differ between SDK patches global.json allows.
    assert items[0].get("Version") == "1.0.3"
    assert items[0].get("IsImplicitlyDefined") == "true"
    assert items[0].get("PrivateAssets") == "All"
    assert items[0].get("Condition") is None


def test_lock_file_direct_packages_match_the_project_and_central_pins():
    pins = central_pins()
    referenced = {item.get("Include") for item in project().iter("PackageReference")}
    locked = net462_lock()
    direct = {name: row for name, row in locked.items() if row["type"] == "Direct"}
    assert set(direct) == referenced
    for name in referenced - {REFERENCE_ASSEMBLIES}:
        assert direct[name]["requested"] == "[" + pins[name] + ", )", name
        assert direct[name]["resolved"] == pins[name], name
    assert direct[REFERENCE_ASSEMBLIES]["requested"] == "[1.0.3, )"
    assert direct[REFERENCE_ASSEMBLIES]["resolved"] == "1.0.3"
    for name, row in locked.items():
        assert row["type"] in ("Direct", "Transitive", "CentralTransitive"), name
        assert row.get("contentHash"), name
        if row["type"] == "CentralTransitive":
            assert row["resolved"] == pins[name], name
