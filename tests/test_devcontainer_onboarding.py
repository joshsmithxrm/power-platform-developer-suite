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


def bash_path():
    if os.name == "nt":
        # The first bash on PATH can be the Windows WSL launcher.
        roots = [Path(os.environ[k]) / "Git" for k in ("ProgramFiles", "ProgramW6432", "ProgramFiles(x86)")
                 if os.environ.get(k)]
        if local := os.environ.get("LOCALAPPDATA"):
            roots.append(Path(local) / "Programs/Git")
        for name in ("git.exe", "bash.exe"):
            if found := shutil.which(name):
                roots.extend(Path(found).resolve().parents)
        for root in roots:
            if (root / "usr/bin/bash.exe").is_file():
                launcher = root / "bin/bash.exe"
                return launcher if launcher.exists() else root / "usr/bin/bash.exe"
    elif found := shutil.which("bash"):
        return Path(found)
    pytest.fail("These tests need Bash (Git Bash on Windows).")


def test_container_needs_no_host_files_or_personal_tools():
    config = json.loads((CONTAINER / "devcontainer.json").read_text(encoding="utf-8"))
    assert config["remoteUser"] == "vscode"
    assert config["updateRemoteUserUID"] is False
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
    assert 'test "$(id -u vscode):$(id -g vscode)" = 1000:1000' in image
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
    launcher = (ROOT / "scripts/devcontainer.ps1").read_text(encoding="utf-8")
    assert "$env:TEMP" not in launcher
    assert "[IO.Path]::GetTempPath()" in launcher


def run_setup(tmp_path, *args, status=0, bad_git=""):
    home = tmp_path / "home"
    home.mkdir(exist_ok=True)
    workspace = tmp_path / "volume"
    workspace.mkdir(exist_ok=True)
    harness = r"""
export PATH="$HOME"
git() {
    if [[ $1 == -c ]]; then
        [[ $3 != "$BAD_GIT" ]] || return 1
        case $3 in
            rev-parse|ls-files) return 0 ;;
            config) echo https://github.com/joshsmithxrm/power-platform-developer-suite.git ;;
            *) exit 89 ;;
        esac
        return
    fi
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
source "$@"
"""
    env = {"HOME": str(home), "RESTORE_STATUS": str(status), "BAD_GIT": bad_git}
    if os.name == "nt":
        env["SystemRoot"] = os.environ["SystemRoot"]
    return subprocess.run(
        [bash_path(), "--noprofile", "--norc", "-c", harness, "test", (CONTAINER / "setup.sh").as_posix(), *args],
        cwd=workspace, env=env, text=True, capture_output=True, timeout=CHILD_PROCESS_HANG_BOUND_SECONDS,
    )


@pytest.mark.parametrize("restore_status", [0, 17])
def test_setup_from_fresh_home(tmp_path, restore_status):
    (tmp_path / "volume/.git").mkdir(parents=True)
    (tmp_path / "volume/PPDS.sln").touch()
    result = run_setup(tmp_path, status=restore_status)
    assert result.returncode == restore_status, result.stderr
    assert result.stdout.splitlines().count("workspace") == 1
    assert result.stdout.splitlines().count("restore") == 1
    assert ("Setup complete" in result.stdout) == (restore_status == 0)
    assert not list((tmp_path / "home").iterdir())


def test_direct_start_and_read_only_inspection(tmp_path):
    result = run_setup(tmp_path)
    assert result.returncode != 0 and "devcontainer.ps1 up" in result.stderr
    assert "restore" not in result.stdout
    assert run_setup(tmp_path, "--inspect").stdout.strip() == "empty"
    (tmp_path / "volume/.personal").touch()
    assert run_setup(tmp_path, "--inspect").stdout.strip() == "unknown"
    (tmp_path / "volume/.git").mkdir()
    (tmp_path / "volume/PPDS.sln").touch()
    for failed in ("rev-parse", "ls-files", "config"):
        assert run_setup(tmp_path, "--inspect", bad_git=failed).stdout.strip() == "unknown"
    assert run_setup(tmp_path, "--inspect").stdout.strip() == "ready"


def run_helper(tmp_path, action="up", *, legacy="", fail=""):
    pwsh = shutil.which("pwsh")
    if not pwsh:
        pytest.skip("PowerShell 7 required for the dev container helper")
    (tmp_path / ".devcontainer").mkdir(exist_ok=True)
    (tmp_path / "scripts").mkdir(exist_ok=True)
    (tmp_path / "volume").mkdir(exist_ok=True)
    for file in ("scripts/devcontainer.ps1", ".devcontainer/setup.sh"):
        shutil.copyfile(ROOT / file, tmp_path / file)
    env = {"HOME": str(tmp_path), "USERPROFILE": str(tmp_path), "TEST_ACTION": action,
           "TMP": str(tmp_path), "TMPDIR": str(tmp_path), "TEST_BASH": str(bash_path()),
           "FAIL_AT": fail, "LEGACY_MOUNT": legacy, "POWERSHELL_TELEMETRY_OPTOUT": "1"}
    if os.name == "nt":
        env["SystemRoot"] = os.environ["SystemRoot"]
        env["PATHEXT"] = ".EXE"
    return subprocess.run(
        [pwsh, "-NoProfile", "-NonInteractive", "-File", Path(__file__).with_suffix(".ps1")],
        cwd=tmp_path, env=env, capture_output=True, text=True, timeout=CHILD_PROCESS_HANG_BOUND_SECONDS,
    )


@pytest.mark.parametrize("action,target", [
    ("up", "/tmp/host-gitconfig"),
    ("shell", "/home/vscode/.claude/.credentials.json"),
])
def test_helper_refuses_legacy_mounts(tmp_path, action, target):
    result = run_helper(tmp_path, action, legacy=target)
    assert result.returncode == 1 and "mounts personal files" in result.stdout, result.stderr


@pytest.mark.parametrize("fail", ["/workspace", "/auth", "clone"])
def test_bootstrap_failure_and_retry(tmp_path, fail):
    result = run_helper(tmp_path, fail=fail)
    assert result.returncode != 0 and "Bootstrap requested" not in result.stdout
    retry = run_helper(tmp_path)
    assert retry.returncode == 0 and "Bootstrap requested" in retry.stdout, retry.stderr
    # A failed cache chown leaves a valid checkout, which must not be cloned again.
    assert ("Clone requested" in retry.stdout) == (fail != "/auth")


def test_partial_clone_must_not_overwrite_unfamiliar_contents(tmp_path):
    assert run_helper(tmp_path, fail="clone").returncode != 0
    data = tmp_path / "volume/.partial"
    data.write_bytes(b"keep")
    retry = run_helper(tmp_path)
    assert retry.returncode != 0 and "incomplete PPDS workspace" in retry.stderr
    assert "Clone requested" not in retry.stdout and "Bootstrap requested" not in retry.stdout
    assert data.read_bytes() == b"keep"


def test_existing_workspace_preserves_container_only_worktree(tmp_path):
    worktree = tmp_path / "volume/.worktrees/volume only"
    worktree.mkdir(parents=True)
    (tmp_path / "volume/ready").touch()
    (worktree / ".git").write_bytes(b"gitdir: ../volume-only")
    (worktree / "changes").write_bytes(b"uncommitted")
    up = run_helper(tmp_path)
    assert up.returncode == 0 and "Bootstrap requested" in up.stdout, up.stderr
    assert "Clone requested" not in up.stdout and "Fetch requested" not in up.stdout
    shell = run_helper(tmp_path, "shell")
    assert shell.returncode == 0 and "Selected volume only" in shell.stdout, shell.stderr
    assert (worktree / ".git").read_bytes() == b"gitdir: ../volume-only"
    assert (worktree / "changes").read_bytes() == b"uncommitted"


def test_send_keeps_the_destination_literal_and_refuses_dirty_work(tmp_path):
    for root in (tmp_path, tmp_path / "volume"):
        checkout = root / ".worktrees/volume only"
        checkout.mkdir(parents=True)
        (checkout / ".git").touch()
    (tmp_path / ".worktrees/volume only/src").mkdir()
    (tmp_path / "volume/ready").touch()
    copy = run_helper(tmp_path, "send")
    assert copy.returncode == 0, copy.stderr
    assert "</source/>\n<.worktrees/volume only/>" in copy.stdout
    assert all(f"<{flag}>" in copy.stdout for flag in ("--no-recursive", "--from0", "--files-from=/send-list"))
    assert (tmp_path / "selected.bin").read_bytes() == b"file.txt\0src/edited [1].cs\0src/new file.txt\0"
    dirty = run_helper(tmp_path, "send", fail="dirty")
    assert dirty.returncode != 0 and "</source/>" not in dirty.stdout


@pytest.mark.parametrize("failure", [
    "source", "target", "collision", "directory", "ancestor", "truncated", "untracked",
    "index", "assume", "skip", "incomplete", "multiple", "changed", "inspect",
    "wrong", "readonly", "bind", "nested", "partial", "missing",
])
def test_send_refuses_unsafe_files_or_an_unverified_destination(tmp_path, failure):
    for root in (tmp_path, tmp_path / "volume"):
        checkout = root / ".worktrees/volume only"
        checkout.mkdir(parents=True)
        (checkout / ".git").touch()
    (tmp_path / "volume/ready").touch()
    (tmp_path / ".worktrees/volume only/src").mkdir()
    result = run_helper(tmp_path, "send", fail=failure)
    assert result.returncode != 0 and not (tmp_path / "selected.bin").exists()


def test_send_rejects_a_link_in_place_of_a_tracked_parent(tmp_path):
    for root in (tmp_path, tmp_path / "volume"):
        checkout = root / ".worktrees/volume only"
        checkout.mkdir(parents=True)
        (checkout / ".git").touch()
    (tmp_path / "volume/ready").touch()
    outside = tmp_path / "outside"
    outside.mkdir()
    (outside / "new file.txt").write_text("private")
    link = tmp_path / ".worktrees/volume only/src"
    if os.name == "nt":
        # A junction exercises the reparse-point check without symlink privileges.
        subprocess.run(["pwsh", "-NoProfile", "-NonInteractive", "-Command",
                        "New-Item -ItemType Junction -Path src -Target (Resolve-Path ../../outside).Path"],
                       cwd=link.parent, check=True, timeout=CHILD_PROCESS_HANG_BOUND_SECONDS)
    else:
        link.symlink_to(outside, target_is_directory=True)
    result = run_helper(tmp_path, "send")
    assert result.returncode != 0 and "Unsafe host parent" in result.stderr
    assert not (tmp_path / "selected.bin").exists()


@pytest.mark.parametrize("failure", ["origin", "fetch"])
def test_rebase_stops_if_sync_fails(tmp_path, failure):
    checkout = tmp_path / "volume/.worktrees/volume only"
    checkout.mkdir(parents=True)
    (checkout / ".git").touch()
    (tmp_path / "volume/ready").touch()
    result = run_helper(tmp_path, "rebase", fail=failure)
    assert result.returncode != 0 and "Rebasing" not in result.stdout
    assert ("Fetch requested" in result.stdout) == (failure == "fetch")


def test_sync_transaction_preserves_tracking_head_and_dirty_work_on_failure(tmp_path):
    (tmp_path / "volume").mkdir()
    (tmp_path / "volume/ready").touch()
    result = run_helper(tmp_path, "sync")
    assert result.returncode == 0, result.stderr
    args = json.loads((tmp_path / "fetch.json").read_text(encoding="utf-8-sig"))
    assert args[:3] == ["-c", "credential.helper=", "fetch"]
    assert "--atomic" in args
    # Exercise the captured arguments entirely locally. No host Git settings,
    # network protocols, authentication or container are needed.
    origin = "https://github.com/joshsmithxrm/power-platform-developer-suite.git"
    assert origin in args
    src, dst = tmp_path / "origin", tmp_path / "workspace"
    args[args.index(origin)] = src.as_uri()
    env = {k: os.environ[k] for k in ("PATH", "SystemRoot", "PATHEXT") if k in os.environ}
    env.update(HOME=str(tmp_path), USERPROFILE=str(tmp_path), GIT_CONFIG_GLOBAL=os.devnull,
               GIT_CONFIG_NOSYSTEM="1", GIT_ALLOW_PROTOCOL="file", GIT_TERMINAL_PROMPT="0",
               GIT_CEILING_DIRECTORIES=str(tmp_path))

    def git(folder, *command, check=True):
        return subprocess.run(
            ["git", "-c", "user.name=Test", "-c", "user.email=test@example.invalid", *command],
            cwd=folder, env=env, capture_output=True, text=True, check=check,
            timeout=CHILD_PROCESS_HANG_BOUND_SECONDS,
        )

    for folder in (src, dst):
        folder.mkdir()
        git(folder, "init", "-b", "main")
        git(folder, "commit", "--allow-empty", "-m", folder.name)
    git(src, "branch", "second")
    git(dst, "update-ref", "refs/remotes/origin/main", "HEAD")
    git(dst, "symbolic-ref", "refs/remotes/origin/HEAD", "refs/remotes/origin/main")
    (dst / "unsaved").write_bytes(b"keep")
    local_head = git(dst, "rev-parse", "HEAD").stdout
    before = git(dst, "show-ref").stdout
    # A lock on the second branch must leave the first one untouched.
    lock = dst / ".git/refs/remotes/origin/second.lock"
    lock.touch()
    assert git(dst, *args, check=False).returncode != 0
    assert git(dst, "show-ref").stdout == before
    lock.unlink()
    git(dst, *args)
    assert git(dst, "rev-parse", "origin/main").stdout == git(src, "rev-parse", "HEAD").stdout
    assert git(dst, "symbolic-ref", "refs/remotes/origin/HEAD").stdout.strip() == "refs/remotes/origin/main"
    assert git(dst, "rev-parse", "HEAD").stdout == local_head
    assert (dst / "unsaved").read_bytes() == b"keep"
