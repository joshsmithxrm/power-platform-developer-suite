<#
.SYNOPSIS
    PPDS devcontainer management script.
.DESCRIPTION
    Uses a Docker volume for the workspace (not a bind mount) for native Linux I/O performance.
    The local Windows repo is only used to locate the devcontainer config.
    Code lives in the ppds-workspace Docker volume.
.EXAMPLE
    .\scripts\devcontainer.ps1 up                       # build + start + ready to go
    .\scripts\devcontainer.ps1 shell                    # bash shell (prompts for worktree)
    .\scripts\devcontainer.ps1 shell query-engine-v3    # bash shell in worktree
    .\scripts\devcontainer.ps1 ppds                     # launch CLI help (prompts for worktree, builds if needed)
    .\scripts\devcontainer.ps1 ppds query-engine-v3     # launch CLI help in worktree
    .\scripts\devcontainer.ps1 down                     # remove container, keep named volumes
    .\scripts\devcontainer.ps1 sync                      # sync origin git state into container
#>

param(
    [Parameter(Position = 0)]
    [ValidateSet('up', 'shell', 'ppds', 'down', 'status', 'sync', 'help')]
    [string]$Command = 'help',

    [Parameter(Position = 1)]
    [string]$Target
)

$ErrorActionPreference = 'Stop'
$WorkspaceFolder = Split-Path -Parent $PSScriptRoot
$WorkspaceVolume = 'ppds-workspace'
$NugetVolume = 'ppds-nuget-cache'
$AuthVolume = 'ppds-auth-cache'
$RepoUrl = 'https://github.com/joshsmithxrm/power-platform-developer-suite.git'

function Write-Step($msg) { Write-Host "  $msg" -ForegroundColor Cyan }
function Write-Ok($msg)   { Write-Host "  $msg" -ForegroundColor Green }
function Write-Err($msg)  { Write-Host "  $msg" -ForegroundColor Red }

function Get-VerifiedContainer {
    param([switch]$ForRemoval)

    $ids = @(docker ps -aq --no-trunc --filter "label=devcontainer.local_folder=$WorkspaceFolder")
    if ($LASTEXITCODE -ne 0) { throw 'Could not list containers.' }
    if ($ids.Count -gt 1) { throw 'Multiple matching containers. Inspect them individually in Docker.' }

    # The label identifies a host folder. Named volumes are shared across
    # folders, including containers that are stopped and can be restarted.
    $expected = @{
        '/workspaces/ppds' = $WorkspaceVolume
        '/home/vscode/.nuget' = $NugetVolume
        '/home/vscode/.ppds' = $AuthVolume
    }
    foreach ($volume in $expected.Values) {
        $owners = @(docker ps -aq --no-trunc --filter "volume=$volume")
        if ($LASTEXITCODE -ne 0) { throw 'Could not check PPDS volume use.' }
        if ($owners | Where-Object { $_ -cnotin $ids }) {
            throw 'Another container uses a PPDS volume. Inspect all attachments and back up work before continuing.'
        }
    }
    if (!$ids.Count) { return }

    $id = $ids[0]
    $json = docker inspect --type container --format '{{json .Mounts}}' $id
    if ($LASTEXITCODE -ne 0 -or !$json) { throw 'Could not verify dev container mounts.' }
    $mounts = @($json | ConvertFrom-Json)
    if (!$ForRemoval -and $mounts.Destination -match '^(/home/vscode/\.claude(/|$)|/tmp/host-(claude-|gitconfig))') {
        Write-Err 'This container still mounts personal files. Save your work and rebuild it without deleting volumes.'
        exit 1
    }
    foreach ($path in $expected.Keys) {
        $match = @($mounts | Where-Object { $_.Destination -ceq $path })
        if ($match.Count -ne 1 -or $match[0].Type -cne 'volume' -or $match[0].Name -cne $expected[$path] -or
            ($mounts.Destination -clike "$path/*")) {
            throw 'Unexpected PPDS mount. Check volume names, types and destinations in Docker.'
        }
    }
    return $id
}

function Assert-ContainerRunning {
    $id = Get-VerifiedContainer
    $running = @(docker ps -q --no-trunc --filter "label=devcontainer.local_folder=$WorkspaceFolder")
    if ($LASTEXITCODE -ne 0 -or !$id -or $running.Count -ne 1 -or $running[0] -cne $id) {
        throw 'Could not verify a single running PPDS container.'
    }
}

function Stop-Container {
    $id = Get-VerifiedContainer -ForRemoval
    if ($id) {
        Write-Step 'Stopping container...'
        docker rm -f $id | Out-Null
        if ($LASTEXITCODE -ne 0) { throw 'Container removal failed. Check container status.' }
    }
}

function Ensure-ContainerRunning {
    $id = Get-VerifiedContainer
    $running = @(docker ps -q --no-trunc --filter "label=devcontainer.local_folder=$WorkspaceFolder")
    if ($LASTEXITCODE -ne 0) { throw 'Could not check the dev container.' }
    if ($running.Count) {
        if ($running.Count -ne 1 -or $running[0] -cne $id) { throw 'Container identity changed.' }
        if ((Get-WorkspaceState) -ne 'ready') { throw 'The workspace is empty. Run ./scripts/devcontainer.ps1 up first.' }
        return
    }
    $null = Initialize-Volumes
    Write-Step 'Container not running, starting it...'
    devcontainer up --workspace-folder $WorkspaceFolder | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'Failed to start container.' }
    Assert-ContainerRunning
}

function Get-WorkspaceState {
    # Use the host bootstrap, never a script from the volume being checked.
    $setup = (Get-Content -Raw -LiteralPath (Join-Path $WorkspaceFolder '.devcontainer/setup.sh')).Replace("`r", '')
    $state = docker run --rm --network none --user 1000:1000 --entrypoint sh `
        -v "${WorkspaceVolume}:/workspace:ro" -w /workspace alpine/git -c $setup setup.sh --inspect
    if ($LASTEXITCODE -ne 0 -or $state -isnot [string] -or $state -notin @('empty', 'ready')) {
        throw 'Unrecognized or incomplete PPDS workspace. Inspect and back up the volume before retrying. No checkout was replaced.'
    }
    return $state
}

function Initialize-Volumes {
    # Docker creates missing named volumes when mounted. Only clone into an empty one.
    $empty = (Get-WorkspaceState) -eq 'empty'
    if ($empty) {
        Write-Step 'Preparing an empty workspace...'
        docker run --rm -v "${WorkspaceVolume}:/workspace" alpine chown 1000:1000 /workspace
        if ($LASTEXITCODE -ne 0) { throw 'Workspace ownership setup failed. The volume was preserved.' }
        docker run --rm --user 1000:1000 -e HOME=/tmp -v "${WorkspaceVolume}:/workspace" alpine/git clone $RepoUrl /workspace | Out-Host
        if ($LASTEXITCODE -ne 0) { throw 'Workspace clone failed. Inspect the preserved volume before retrying.' }
        if ((Get-WorkspaceState) -ne 'ready') { throw 'Workspace is still empty after cloning.' }
    }

    docker run --rm -v "${NugetVolume}:/nuget" -v "${AuthVolume}:/auth" alpine chown 1000:1000 /nuget /auth
    if ($LASTEXITCODE -ne 0) { throw 'Cache ownership setup failed. Check the NuGet and PPDS profile volumes.' }
}

function Get-Worktrees {
    # A copied folder can still point to another checkout's index.
    # Use the root registrations and verify each pointer in both directions.
    $list = @'
set -o pipefail
root=$(git rev-parse --show-toplevel) || exit 1
[[ ! -L .worktrees ]] || exit 1
git worktree list --porcelain -z | while IFS= read -r -d '' field; do
    [[ $field == "worktree $root/.worktrees/"* ]] || continue
    path=${field#worktree }
    name=${path#"$root/.worktrees/"}
    [[ -n $name && $name != */* && $name != *[[:cntrl:]]* ]] || continue
    [[ -d $path && ! -L $path && -f $path/.git && ! -L $path/.git ]] || continue
    admin=$(git -C "$path" rev-parse --absolute-git-dir 2>/dev/null) || continue
    [[ $admin == "$root/.git/worktrees/"* && -d $admin && ! -L $admin ]] || continue
    [[ -f $admin/gitdir && ! -L $admin/gitdir ]] || continue
    back=$(<"$admin/gitdir") || continue
    [[ $back == /* || $back == ?:/* ]] || back="$admin/$back"
    [[ ${back##*/} == .git && ${back%/*} -ef $path ]] || continue
    common=$(git -C "$path" rev-parse --path-format=absolute --git-common-dir 2>/dev/null) || continue
    [[ $common == "$root/.git" ]] || continue
    printf '%s\n' "$name"
done
'@
    $names = devcontainer exec --workspace-folder $WorkspaceFolder bash -c ($list.Replace("`r", ''))
    if ($LASTEXITCODE -ne 0) { throw 'Could not list container worktrees.' }
    if ($names) { $names }
}

function Select-WorkingDirectory {
    param([string]$Target)

    # Allow recovery from the root even if a linked checkout is stale.
    if ($Target -eq 'root') { return $null }
    $worktrees = @(Get-Worktrees)

    # Target specified directly — validate and use it
    if ($Target) {
        if ($Target -eq 'main' -and $worktrees -contains $Target) {
            throw 'Ambiguous worktree name. Select the directory interactively.'
        }
        if ($Target -eq 'main') { return $null }
        foreach ($name in $worktrees) {
            if ([string]::Equals($name, $Target, [StringComparison]::Ordinal)) { return ".worktrees/$name" }
        }
        Write-Err "Worktree '$Target' not found or registration invalid. Available: $($worktrees -join ', ')"
        exit 1
    }

    if ($worktrees.Count -eq 0) { return $null }

    # Get main branch name from container
    $mainBranch = devcontainer exec --workspace-folder $WorkspaceFolder git branch --show-current 2>$null
    if (-not $mainBranch) { $mainBranch = 'main' }

    # Prompt user to pick
    Write-Host ''
    Write-Host '  Where do you want to work?' -ForegroundColor Yellow
    Write-Host ''
    Write-Host "  [0] main repo ($($mainBranch.Trim()))" -ForegroundColor White
    for ($i = 0; $i -lt $worktrees.Count; $i++) {
        $branch = devcontainer exec --workspace-folder $WorkspaceFolder git -C ".worktrees/$($worktrees[$i])" branch --show-current 2>$null
        if (-not $branch) { $branch = $worktrees[$i] }
        Write-Host "  [$($i + 1)] $($worktrees[$i]) ($($branch.Trim()))" -ForegroundColor White
    }
    Write-Host ''
    $choice = Read-Host '  Select'

    if ($choice -eq '0' -or $choice -eq '') { return $null }

    $idx = [int]$choice - 1
    if ($idx -ge 0 -and $idx -lt $worktrees.Count) {
        return ".worktrees/$($worktrees[$idx])"
    }

    Write-Err "Invalid selection."
    exit 1
}

function Sync-ContainerFromOrigin {
    # Use the same public source as the first clone. Never stage a host bundle
    # or clear refs before fetching. Require both main and develop. Exclude the
    # remote HEAD branch to leave the local origin/HEAD symbolic ref alone.
    $origin = devcontainer exec --workspace-folder $WorkspaceFolder git remote get-url --all origin
    if ($LASTEXITCODE -ne 0 -or $origin -isnot [string] -or $origin -cne $RepoUrl) {
        throw 'Cannot verify the PPDS origin. No sync was started.'
    }

    devcontainer exec --workspace-folder $WorkspaceFolder env GIT_TERMINAL_PROMPT=0 git -c credential.helper= `
        fetch --atomic --no-tags --no-prune --no-write-fetch-head --no-recurse-submodules --no-auto-maintenance `
        $RepoUrl '+refs/heads/main:refs/remotes/origin/main' '+refs/heads/develop:refs/remotes/origin/develop' `
        '+refs/heads/*:refs/remotes/origin/*' '^refs/heads/HEAD'
    if ($LASTEXITCODE -ne 0) { throw 'Sync failed. Check container network access and the origin refs.' }
    Write-Ok 'Fetched origin branches. Local branches and working files were left in place.'
}

switch ($Command) {
    'up' {
        $null = Get-VerifiedContainer
        Initialize-Volumes
        Write-Step 'Building and starting devcontainer...'
        devcontainer up --workspace-folder $WorkspaceFolder
        if ($LASTEXITCODE -eq 0) {
            Assert-ContainerRunning
            Write-Ok 'Container is running.'
            Write-Host ''
            Write-Host '  Next steps:' -ForegroundColor Yellow
            Write-Host '    .\scripts\devcontainer.ps1 shell     # bash shell'
            Write-Host '    .\scripts\devcontainer.ps1 ppds      # launch CLI help'
            Write-Host ''
        }
        else { Write-Err 'Failed to start container.'; exit 1 }
    }

    'shell' {
        Ensure-ContainerRunning
        $subdir = Select-WorkingDirectory -Target $Target
        if ($subdir) {
            devcontainer exec --workspace-folder $WorkspaceFolder bash -c 'cd "$1" && exec bash' _ $subdir
        }
        else {
            devcontainer exec --workspace-folder $WorkspaceFolder bash
        }
        if ($LASTEXITCODE -ne 0) { throw "Container shell exited with code $LASTEXITCODE." }
    }

    'ppds' {
        Ensure-ContainerRunning
        $subdir = Select-WorkingDirectory -Target $Target
        $workdir = if ($subdir) { $subdir } else { '.' }
        Write-Step 'Building PPDS CLI...'
        devcontainer exec --workspace-folder $WorkspaceFolder bash -c 'cd "$1" && dotnet build src/PPDS.Cli -f net10.0' _ $workdir
        if ($LASTEXITCODE -ne 0) {
            Write-Err 'Build failed.'
            exit 1
        }

        Write-Step 'Launching CLI help...'
        devcontainer exec --workspace-folder $WorkspaceFolder bash -c 'cd "$1" && dotnet src/PPDS.Cli/bin/Debug/net10.0/ppds.dll' _ $workdir
        if ($LASTEXITCODE -ne 0) { throw "Container CLI help exited with code $LASTEXITCODE." }
    }

    'down' {
        Stop-Container
        Write-Ok 'No matching container remains. Named volumes were retained.'
    }

    'status' {
        $id = docker ps -q --filter "label=devcontainer.local_folder=$WorkspaceFolder"
        if ($id) {
            Write-Ok 'Container is running.'
            docker ps --filter "label=devcontainer.local_folder=$WorkspaceFolder" --format "table {{.ID}}\t{{.Status}}\t{{.Ports}}"
        }
        else {
            Write-Err 'Container is not running.'
        }
    }

    'sync' {
        Ensure-ContainerRunning
        Sync-ContainerFromOrigin
    }

    'help' {
        Write-Host ''
        Write-Host '  PPDS Devcontainer' -ForegroundColor Yellow
        Write-Host ''
        Write-Host '  Usage: .\scripts\devcontainer.ps1 <command> [target]' -ForegroundColor White
        Write-Host ''
        Write-Host '  Commands:' -ForegroundColor White
        Write-Host '    up                    Build + clone into volume + start'
        Write-Host '    shell [worktree]      Open bash shell (prompts for worktree if any exist)'
        Write-Host '    ppds [worktree]       Launch PPDS CLI help (builds if needed, prompts for worktree)'
        Write-Host '    down                  Remove the container and keep named volumes'
        Write-Host '    status                Check if container is running'
        Write-Host '    sync                  Fetch public origin refs only (requires network access)'
        Write-Host ''
        Write-Host '  Examples:' -ForegroundColor White
        Write-Host '    .\scripts\devcontainer.ps1 ppds                      # build + launch CLI help'
        Write-Host '    .\scripts\devcontainer.ps1 ppds query-engine-v3      # CLI help from worktree'
        Write-Host '    .\scripts\devcontainer.ps1 shell main               # shell at repo root'
        Write-Host '    .\scripts\devcontainer.ps1 sync                      # sync origin refs into container'
        Write-Host ''
    }
}
