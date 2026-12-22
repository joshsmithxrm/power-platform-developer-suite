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
    for marker in ("reset --hard", "/tmp/push.bundle", "rsync", "--force-with-lease", "docker volume rm", "docker rmi"):
        assert marker not in launcher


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
            config|remote) echo https://github.com/joshsmithxrm/power-platform-developer-suite.git ;;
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
    for failed in ("rev-parse", "ls-files", "config", "remote"):
        assert run_setup(tmp_path, "--inspect", bad_git=failed).stdout.strip() == "unknown"
    assert run_setup(tmp_path, "--inspect").stdout.strip() == "ready"


def run_helper(tmp_path, action="up", *, legacy="", fail="", target="volume only"):
    pwsh = shutil.which("pwsh")
    if not pwsh:
        if os.environ.get("GITHUB_ACTIONS") == "true":
            pytest.fail("Hosted container checks require PowerShell 7")
        pytest.skip("PowerShell 7 required for the dev container helper")
    (tmp_path / ".devcontainer").mkdir(exist_ok=True)
    (tmp_path / "scripts").mkdir(exist_ok=True)
    (tmp_path / "volume").mkdir(exist_ok=True)
    for file in ("scripts/dev.ps1", "scripts/dev-profile.ps1",
                 "scripts/devcontainer.ps1", ".devcontainer/setup.sh"):
        shutil.copyfile(ROOT / file, tmp_path / file)
    env = {"HOME": str(tmp_path), "USERPROFILE": str(tmp_path), "TEST_ACTION": action,
           "TMP": str(tmp_path), "TMPDIR": str(tmp_path), "TEST_BASH": str(bash_path()),
           "TEST_TARGET": target, "TEST_GIT": Path(shutil.which("git")).as_posix(),
           "GIT_CONFIG_GLOBAL": os.devnull, "GIT_CONFIG_NOSYSTEM": "1", "GIT_ALLOW_PROTOCOL": "file",
           "GIT_CEILING_DIRECTORIES": str(tmp_path), "GIT_TERMINAL_PROMPT": "0",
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


def linked_checkout(tmp_path, *, second=False):
    volume = tmp_path / "volume"
    volume.mkdir()
    env = {k: os.environ[k] for k in ("PATH", "SystemRoot", "PATHEXT") if k in os.environ}
    env.update(HOME=str(tmp_path), USERPROFILE=str(tmp_path), GIT_CONFIG_GLOBAL=os.devnull,
               GIT_CONFIG_NOSYSTEM="1", GIT_ALLOW_PROTOCOL="file", GIT_TERMINAL_PROMPT="0",
               GIT_CEILING_DIRECTORIES=str(tmp_path))
    commands = [["init", "-b", "main"], ["commit", "--allow-empty", "-m", "fixture"],
                ["worktree", "add", "-b", "feature", ".worktrees/volume only"]]
    if second:
        commands.append(["worktree", "add", "-b", "other", ".worktrees/second"])
    for args in commands:
        subprocess.run(["git", "-c", "user.name=Test", "-c", "user.email=test@example.invalid", *args],
                       cwd=volume, env=env, capture_output=True, check=True,
                       timeout=CHILD_PROCESS_HANG_BOUND_SECONDS)
    (volume / "ready").touch()
    return volume / ".worktrees/volume only"


def test_workspace_probe_requires_one_canonical_origin(tmp_path):
    linked_checkout(tmp_path)
    workspace = tmp_path / "volume"
    (workspace / "PPDS.sln").touch()
    env = {k: os.environ[k] for k in ("PATH", "SystemRoot", "PATHEXT") if k in os.environ}
    env.update(HOME=str(tmp_path), USERPROFILE=str(tmp_path), GIT_CONFIG_GLOBAL=os.devnull,
               GIT_CONFIG_NOSYSTEM="1", GIT_ALLOW_PROTOCOL="file", GIT_TERMINAL_PROMPT="0",
               GIT_CEILING_DIRECTORIES=str(tmp_path))

    def run(*args):
        return subprocess.run(args, cwd=workspace, env=env, text=True, check=True, capture_output=True,
                              timeout=CHILD_PROCESS_HANG_BOUND_SECONDS).stdout.strip()

    def inspect():
        return run(bash_path(), "--noprofile", "--norc", (CONTAINER / "setup.sh").as_posix(), "--inspect")

    canonical = "https://github.com/joshsmithxrm/power-platform-developer-suite.git"
    fork = "https://example.invalid/other.git"
    run("git", "add", "PPDS.sln")
    run("git", "remote", "add", "origin", fork)
    run("git", "config", "--add", "remote.origin.url", canonical)
    assert inspect() == "unknown"
    run("git", "config", "--replace-all", "remote.origin.url", canonical)
    assert inspect() == "ready"
    run("git", "config", "--add", "remote.origin.url", "")
    assert inspect() == "unknown"
    run("git", "config", "--replace-all", "remote.origin.url", canonical)
    run("git", "config", f"url.{fork}.insteadOf", canonical)
    assert inspect() == "unknown"


def test_shortcut_uses_only_the_updated_checkout(tmp_path):
    linked = linked_checkout(tmp_path)
    for scripts in (tmp_path / "volume/scripts", linked / "dotfiles/scripts"):
        scripts.mkdir(parents=True)
        for name in ("dev.ps1", "devcontainer.ps1"):
            (scripts / name).write_text("throw 'Stale launcher'")
    result = run_helper(linked, "shortcut")
    assert result.returncode == 0 and "Bootstrap requested" in result.stdout, result.stderr
    (linked / "volume/ready").touch()
    interactive = run_helper(linked, "shortcut", fail="interactive")
    assert interactive.returncode == 0 and "Selected root" in interactive.stdout, interactive.stderr
    other = run_helper(linked, "shortcut", fail="other")
    assert other.returncode != 0 and "intended updated checkout" in other.stderr, other.stderr
    assert "Bootstrap requested" not in other.stdout


def test_existing_workspace_preserves_container_only_worktree(tmp_path):
    worktree = linked_checkout(tmp_path)
    pointer = (worktree / ".git").read_bytes()
    (worktree / "changes").write_bytes(b"uncommitted")
    up = run_helper(tmp_path)
    assert up.returncode == 0 and "Bootstrap requested" in up.stdout, up.stderr
    assert "Clone requested" not in up.stdout and "Fetch requested" not in up.stdout
    shell = run_helper(tmp_path, "shell")
    assert shell.returncode == 0 and "Selected volume only" in shell.stdout, shell.stderr
    assert (worktree / ".git").read_bytes() == pointer
    assert (worktree / "changes").read_bytes() == b"uncommitted"


@pytest.mark.parametrize("action", ["shell", "ppds"])
def test_copied_and_stale_checkouts_cannot_share_an_index(tmp_path, action):
    worktree = linked_checkout(tmp_path, second=True)
    stale = worktree.parent / "copied"
    stale.mkdir()
    pointer = (worktree / ".git").read_bytes()
    (stale / ".git").write_bytes(pointer)
    result = run_helper(tmp_path, action, target="copied")
    assert result.returncode != 0 and "registration invalid" in result.stdout
    assert "Build requested" not in result.stdout
    (stale / ".git").write_text("gitdir: missing")
    valid = run_helper(tmp_path, "shell")
    assert valid.returncode == 0 and "Selected volume only" in valid.stdout
    # A copied pointer at a registered path must also fail. Save the
    # fixture's hidden Git files before simulating stale registrations.
    second = worktree.parent / "second/.git"
    second.rename(second.with_name("original"))
    second.write_bytes(pointer)
    invalid = run_helper(tmp_path, action, target="second")
    assert invalid.returncode != 0 and "registration invalid" in invalid.stdout
    assert "Build requested" not in invalid.stdout
    (worktree / ".git").rename(worktree / "original")
    (worktree / ".git").write_text("gitdir: missing")
    root = run_helper(tmp_path, "shell", target="root")
    assert root.returncode == 0 and "Selected root" in root.stdout
    assert (worktree / ".git").read_text() == "gitdir: missing"


@pytest.mark.parametrize("failure", ["stopped", "build", ""])
def test_cli_help_from_volume_worktree(tmp_path, failure):
    linked_checkout(tmp_path)
    result = run_helper(tmp_path, "ppds", fail=failure)
    assert ("Bootstrap requested" in result.stdout) == (failure == "stopped")
    assert "Build requested" in result.stdout, result.stderr
    assert (result.returncode == 0) == (failure != "build"), result.stderr
    assert ("CLI help requested" in result.stdout) == (failure != "build")
    assert "Fetch requested" not in result.stdout


@pytest.mark.parametrize("action,target", [("shell", "root"), ("ppds", "volume only")])
def test_launch_failure_is_reported_by_helper(tmp_path, action, target):
    linked_checkout(tmp_path)
    result = run_helper(tmp_path, action, target=target, fail="launch")
    assert result.returncode != 0 and "exited with code 23" in result.stderr, result.stderr


@pytest.mark.parametrize("action", ["send", "push", "rebase", "reset", "dev-push", "dev-reset"])
def test_retired_commands_are_rejected_before_container_access(tmp_path, action):
    result = run_helper(tmp_path, action)
    assert result.returncode != 0
    assert ("shortcut was retired" if action.startswith("dev-") else action) in result.stderr
    assert not (tmp_path / "unexpected-access").exists()
    assert not list((tmp_path / "volume").iterdir())


@pytest.mark.parametrize("failure", ["origin", "fetch"])
def test_sync_propagates_failure(tmp_path, failure):
    (tmp_path / "volume").mkdir()
    (tmp_path / "volume/ready").touch()
    result = run_helper(tmp_path, "sync", fail=failure)
    assert result.returncode != 0 and "Fetched origin branches" not in result.stdout
    assert ("Fetch requested" in result.stdout) == (failure == "fetch")


@pytest.mark.parametrize("action", ["down", "up", "shell", "ppds", "sync"])
def test_multiple_containers_must_be_disambiguated(tmp_path, action):
    result = run_helper(tmp_path, action, fail="multiple")
    assert result.returncode != 0 and "Multiple matching containers" in result.stderr
    assert "Container removal requested" not in result.stdout
    assert "Bootstrap requested" not in result.stdout


@pytest.mark.parametrize("action,failure", [
    ("up", "shared"), ("down", "shared"), ("up", "list-error"),
    ("sync", "swapped"), ("down", "swapped"), ("shell", "bind"),
    ("down", "bind"), ("up", "after"),
])
def test_rejects_foreign_or_unverified_volume_users(tmp_path, action, failure):
    result = run_helper(tmp_path, action, fail=failure)
    assert result.returncode != 0, result.stdout
    expected = {"shared": "Another container", "list-error": "Could not check PPDS volume"}
    assert expected.get(failure, "Unexpected PPDS mount") in result.stderr
    assert ("Bootstrap requested" in result.stdout) == (failure == "after")
    for marker in ("Container removal requested", "Fetch requested", "Container is running"):
        assert marker not in result.stdout


@pytest.mark.parametrize("failure", ["remove", ""])
def test_down_removes_container_only(tmp_path, failure):
    result = run_helper(tmp_path, "down", fail=failure)
    assert "Container removal requested" in result.stdout
    assert (result.returncode == 0) == (not failure)
    assert ("Named volumes were retained" in result.stdout) == (not failure)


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
    git(dst, "update-ref", "refs/remotes/origin/second", "HEAD")
    git(dst, "symbolic-ref", "refs/remotes/origin/HEAD", "refs/remotes/origin/main")
    (dst / "unsaved").write_bytes(b"keep")
    local_head = git(dst, "rev-parse", "HEAD").stdout
    before = git(dst, "show-ref").stdout
    # A stale contribution base must never be reported as freshly fetched.
    git(src, "branch", "-m", "main", "renamed")
    assert git(dst, *args, check=False).returncode != 0
    assert git(dst, "show-ref").stdout == before
    git(src, "branch", "-m", "renamed", "main")
    # A lock on the second branch must leave the first one untouched.
    lock = dst / ".git/refs/remotes/origin/second.lock"
    lock.touch()
    assert git(dst, *args, check=False).returncode != 0
    assert git(dst, "show-ref").stdout == before
    lock.unlink()
    git(dst, *args)
    assert git(dst, "rev-parse", "origin/main").stdout == git(src, "rev-parse", "HEAD").stdout
    assert git(dst, "rev-parse", "origin/second").stdout == git(src, "rev-parse", "HEAD").stdout
    assert git(dst, "symbolic-ref", "refs/remotes/origin/HEAD").stdout.strip() == "refs/remotes/origin/main"
    assert git(dst, "rev-parse", "HEAD").stdout == local_head
    assert (dst / "unsaved").read_bytes() == b"keep"
