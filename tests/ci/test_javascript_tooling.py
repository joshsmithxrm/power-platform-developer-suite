"""Contracts separating contributor tooling from the supported extension host."""
from pathlib import Path
import json
import re

import yaml


ROOT = Path(__file__).resolve().parents[2]


def workflow(name: str) -> dict:
    return yaml.load(
        (ROOT / ".github" / "workflows" / name).read_text(encoding="utf-8"),
        Loader=yaml.BaseLoader,
    )


def test_tooling_jobs_share_the_declared_runtime():
    assert (ROOT / ".nvmrc").read_text().strip() == "26"
    package = json.loads((ROOT / "package.json").read_text(encoding="utf-8"))
    lock = json.loads((ROOT / "package-lock.json").read_text(encoding="utf-8"))
    assert package["engines"] == lock["packages"][""]["engines"]
    assert package["engines"]["node"] == ">=26 <27"
    container = (ROOT / ".devcontainer/Dockerfile").read_text(encoding="utf-8")
    assert "ARG NODE_MAJOR=" + (ROOT / ".nvmrc").read_text().strip() in container
    assert "setup_${NODE_MAJOR}.x" in container

    for filename in ("build.yml", "full-verification.yml", "extension-publish.yml"):
        for name, job in workflow(filename)["jobs"].items():
            for step in job.get("steps", []):
                if not step.get("uses", "").startswith("actions/setup-node@"):
                    continue
                if filename == "full-verification.yml" and name == "extension-node22":
                    assert step["with"]["node-version"] == "22"
                else:
                    assert step["with"]["node-version-file"] == ".nvmrc"
                    assert "node-version" not in step["with"]
                assert step["with"]["check-latest"] == "true"


def test_extension_node_typings_preserve_the_host_contract():
    extension = ROOT / "src/PPDS.Extension"
    package = json.loads((extension / "package.json").read_text(encoding="utf-8"))
    lock = json.loads((extension / "package-lock.json").read_text(encoding="utf-8"))
    declared = package["devDependencies"]["@types/node"]
    # Exact, tilde, and caret ranges within major 22 keep newer tooling APIs out
    # of extension source. Broad ranges or aliases need explicit policy review.
    assert re.fullmatch(r"[\^~]?22\.\d+\.\d+", declared), declared
    assert lock["packages"][""]["devDependencies"]["@types/node"] == declared
    resolved = lock["packages"]["node_modules/@types/node"]["version"]
    assert re.fullmatch(r"22\.\d+\.\d+", resolved), resolved


def test_extension_typecheck_all_covers_every_typescript_project():
    # CI runs `npm run typecheck:all` (build.yml, full-verification.yml, extension-publish.yml),
    # so a tsconfig that the aggregate does not reach is type-checked by nothing.
    extension = ROOT / "src/PPDS.Extension"
    scripts = json.loads((extension / "package.json").read_text(encoding="utf-8"))["scripts"]
    aggregate = [part.strip() for part in scripts["typecheck:all"].split("&&")]
    checked = set()
    for part in aggregate:
        name = re.fullmatch(r"npm run (typecheck(?::[\w-]+)?)", part)
        assert name, f"typecheck:all runs something other than a typecheck script: {part!r}"
        project = re.fullmatch(r"tsc --noEmit -p (tsconfig[\w.-]*\.json)", scripts[name.group(1)])
        assert project, f"{name.group(1)} is not a plain project type-check: {scripts[name.group(1)]!r}"
        checked.add(project.group(1))
    assert scripts["typecheck:test"] == "tsc --noEmit -p tsconfig.test.json"
    assert "npm run typecheck:test" in aggregate
    assert checked == {path.name for path in extension.glob("tsconfig*.json")}

    test_project = json.loads((extension / "tsconfig.test.json").read_text(encoding="utf-8"))
    assert "src" in test_project["include"]
    assert not any("test" in pattern for pattern in test_project["exclude"])
    for filename in ("build.yml", "full-verification.yml", "extension-publish.yml"):
        runs = [
            step.get("run", "")
            for job in workflow(filename)["jobs"].values()
            for step in job.get("steps", [])
        ]
        assert any("npm run typecheck:all" in run for run in runs), filename
