"""The published NuGet packages carry the PPDS icon and a readme that works on nuget.org."""
import re
import xml.etree.ElementTree as ET
from pathlib import Path

import pytest

ROOT = Path(__file__).resolve().parents[2]
PACKAGES = ["PPDS.Cli", "PPDS.Mcp", "PPDS.Dataverse", "PPDS.Migration", "PPDS.Plugins"]


def packed_files(name):
    folder = ROOT / "src" / name
    project = ET.parse(folder / f"{name}.csproj").getroot()
    files = {}
    for item in project.iter("None"):
        if item.get("Pack") == "true":
            source = (folder / item.get("Include").replace("\\", "/")).resolve()
            files[source.name] = source
    return project, files


@pytest.mark.parametrize("name", PACKAGES)
def test_package_has_the_ppds_icon(name):
    project, files = packed_files(name)
    icon = project.findtext("./PropertyGroup/PackageIcon")
    assert icon == "icon.png"
    assert files[icon] == ROOT / "src/PPDS.Extension/images/icon.png"
    assert files[icon].is_file()


@pytest.mark.parametrize("name", PACKAGES)
def test_package_readme_is_its_own_and_has_no_relative_links(name):
    _, files = packed_files(name)
    assert files["README.md"] == ROOT / "src" / name / "README.md"
    text = re.sub(r"```.*?```", "", files["README.md"].read_text(encoding="utf-8"), flags=re.S)
    targets = re.findall(r"\]\(([^)\s]+)", text)
    # nuget.org drops the target of a relative link and shows a relative picture as broken.
    assert [t for t in targets if not t.startswith(("https://", "#"))] == []
