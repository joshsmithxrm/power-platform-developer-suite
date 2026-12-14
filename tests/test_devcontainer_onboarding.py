"""Check the contributor bootstrap without Docker, accounts or a package feed."""
import json
import os
from pathlib import Path
import shutil
import subprocess

import pytest

from hang_bound import CHILD_PROCESS_HANG_BOUND_SECONDS

ROOT = Path(__file__).resolve().parents[1]
CONTAINER = ROOT / ".devcontainer"
BASH = Path("C:/Program Files/Git/bin/bash.exe") if os.name == "nt" else Path("/bin/bash")


def test_container_needs_no_host_files_or_personal_tools():
    config = json.loads((CONTAINER / "devcontainer.json").read_text(encoding="utf-8"))
    assert config["remoteUser"] == "vscode"
    assert config["workspaceFolder"] == "/workspaces/ppds"
    assert config["workspaceMount"] == "source=ppds-workspace,target=/workspaces/ppds,type=volume"
    assert set(config["mounts"]) == {
        "source=ppds-nuget-cache,target=/home/vscode/.nuget,type=volume",
        "source=ppds-auth-cache,target=/home/vscode/.ppds,type=volume",
    }
    # A pre-existing workspace or the default branch may have an older setup script.
    context = CONTAINER / config["build"]["context"]
    assert (context / "setup.sh").resolve() == (CONTAINER / "setup.sh").resolve()
    image = (CONTAINER / config["build"]["dockerfile"]).read_text(encoding="utf-8")
    assert "COPY setup.sh /usr/local/share/ppds/setup.sh" in image
    assert config["postCreateCommand"] == "bash /usr/local/share/ppds/setup.sh"
    assert [line for line in image.splitlines() if line.startswith("USER ")][-1] == "USER vscode"
    setup = (CONTAINER / "setup.sh").read_text(encoding="utf-8")
    for marker in ("claude", "marketplace", "oauthaccount", "host-gitconfig", "user.email", "user.name"):
        assert marker not in (image + setup).lower()
    for script in ("dev.ps1", "devcontainer.ps1"):
        helper = (ROOT / "scripts" / script).read_text(encoding="utf-8").lower()
        for marker in ("ppds-claude-", "--dangerously-skip-permissions", "'claude'"):
            assert marker not in helper


@pytest.mark.parametrize("restore_status", [0, 17])
def test_setup_from_fresh_home(tmp_path, restore_status):
    home = tmp_path / "home"
    home.mkdir()
    (tmp_path / "PPDS.sln").touch()
    # Empty PATH and Bash functions let us verify the exact requests without
    # invoking Git, contacting a feed or changing ownership on the host.
    harness = r"""
export HOME="$PWD/home" PATH="$PWD/home"
git() {
    [[ $# == 5 && $1 == config && $2 == --global && $3 == --add &&
       $4 == safe.directory && $5 == "$PWD" ]] || exit 90
    echo workspace
}
dotnet() {
    [[ $# == 2 && $1 == restore && $2 == PPDS.sln && -f $2 ]] || exit 91
    echo restore
    return "$RESTORE_STATUS"
}
id() { echo 1000; }
source "$1"
"""
    env = {"HOME": str(home), "RESTORE_STATUS": str(restore_status)}
    if os.name == "nt":
        env["SystemRoot"] = os.environ["SystemRoot"]
    result = subprocess.run(
        [BASH, "--noprofile", "--norc", "-c", harness, "test", (CONTAINER / "setup.sh").as_posix()],
        cwd=tmp_path, env=env, text=True, capture_output=True, timeout=CHILD_PROCESS_HANG_BOUND_SECONDS,
    )
    assert result.returncode == restore_status, result.stderr
    assert result.stdout.splitlines().count("workspace") == 1
    assert result.stdout.splitlines().count("restore") == 1
    assert ("Setup complete" in result.stdout) == (restore_status == 0)
    assert not list(home.iterdir())


@pytest.mark.parametrize("action,target", [
    ("up", ""),
    ("up", "/tmp/host-gitconfig"),
    ("shell", "/home/vscode/.claude/.credentials.json"),
])
def test_helper_allows_fresh_setup_but_refuses_legacy_mounts(tmp_path, action, target):
    pwsh = shutil.which("pwsh")
    if not pwsh:
        pytest.skip("PowerShell 7 required for the dev container helper")
    shutil.copyfile(ROOT / "scripts/devcontainer.ps1", tmp_path / "devcontainer.ps1")
    harness = r"""
$ErrorActionPreference = 'Stop'
$env:PATH = ''
function docker {
    $global:LASTEXITCODE = 0
    switch ($args[0]) {
        'ps'      { if ($env:LEGACY_MOUNT) { 'existing' } }
        'inspect' { '/workspaces/ppds'; $env:LEGACY_MOUNT }
        'volume'  { if ($args[1] -notin 'ls', 'create') { throw 'Unexpected volume operation.' } }
        'run'     { if ($env:LEGACY_MOUNT) { throw 'Must inspect before setup.' } }
        default   { throw "Unexpected Docker operation." }
    }
}
function devcontainer {
    if ($env:LEGACY_MOUNT) { throw 'Must not start or enter the container.' }
    if ($args[0] -eq 'up') { Write-Host 'Bootstrap requested' }
    if ($args[-1] -eq 'pwd') { '/workspaces/ppds' }
    $global:LASTEXITCODE = 0
}
& ./devcontainer.ps1 $env:TEST_ACTION
exit $LASTEXITCODE
"""
    env = {"HOME": str(tmp_path), "USERPROFILE": str(tmp_path), "TEST_ACTION": action,
           "LEGACY_MOUNT": target, "POWERSHELL_TELEMETRY_OPTOUT": "1"}
    if os.name == "nt":
        env["SystemRoot"] = os.environ["SystemRoot"]
    result = subprocess.run(
        [pwsh, "-NoProfile", "-NonInteractive", "-Command", harness],
        cwd=tmp_path, env=env, capture_output=True, text=True, timeout=CHILD_PROCESS_HANG_BOUND_SECONDS,
    )
    if target:
        assert result.returncode == 1 and "mounts personal files" in result.stdout, result.stderr
    else:
        assert result.returncode == 0 and "Bootstrap requested" in result.stdout, result.stderr
