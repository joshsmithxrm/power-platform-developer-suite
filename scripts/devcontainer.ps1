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
    .\scripts\devcontainer.ps1 ppds                     # launch TUI (prompts for worktree, builds if needed)
    .\scripts\devcontainer.ps1 ppds query-engine-v3     # launch TUI in worktree
    .\scripts\devcontainer.ps1 down                     # stop container
    .\scripts\devcontainer.ps1 rebase                     # rebase onto origin/main (prompts for worktree)
    .\scripts\devcontainer.ps1 rebase query-engine-v3    # rebase worktree onto origin/main
    .\scripts\devcontainer.ps1 sync                      # sync origin git state into container
    .\scripts\devcontainer.ps1 reset                    # nuke everything, full clean rebuild
#>

param(
    [Parameter(Position = 0)]
    [ValidateSet('up', 'shell', 'ppds', 'down', 'status', 'rebase', 'sync', 'reset', 'help')]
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

function Get-ContainerId {
    docker ps -aq --filter "label=devcontainer.local_folder=$WorkspaceFolder" 2>$null
}

function Stop-Container {
    $ids = Get-ContainerId
    if ($ids) {
        Write-Step 'Stopping container...'
        $ids | ForEach-Object { docker rm -f $_ } | Out-Null
    }
}

function Ensure-ContainerRunning {
    $id = docker ps -q --filter "label=devcontainer.local_folder=$WorkspaceFolder"
    if ($LASTEXITCODE -ne 0) { throw 'Could not check the dev container.' }
    if ($id -and (Get-WorkspaceState) -ne 'ready') {
        throw 'The workspace is empty. Run ./scripts/devcontainer.ps1 up first.'
    }
    if (-not $id) {
        $null = Initialize-Volumes
        Write-Step 'Container not running, starting it...'
        devcontainer up --workspace-folder $WorkspaceFolder | Out-Null
        if ($LASTEXITCODE -ne 0) {
            Write-Err 'Failed to start container.'
            exit 1
        }
    }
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
    # A volume can contain work that has never existed on the host.
    $list = '[ ! -L .worktrees ] || exit 1; for path in .worktrees/*; do ' +
        'case "$path" in *[[:cntrl:]]*) exit 1;; esac; ' +
        '[ -d "$path" ] && [ ! -L "$path" ] && [ -f "$path/.git" ] && [ ! -L "$path/.git" ] || continue; ' +
        'printf "%s\n" "${path##*/}"; done'
    $names = devcontainer exec --workspace-folder $WorkspaceFolder sh -c $list
    if ($LASTEXITCODE -ne 0) { throw 'Could not list container worktrees.' }
    if (-not $names) { return }

    # The checkout and its linked worktrees must share the same refs.
    $common = Get-ContainerGitDirectory '.'
    foreach ($name in $names) {
        $path = ".worktrees/$name"
        if (-not [string]::Equals((Get-ContainerGitDirectory $path), $common, [StringComparison]::Ordinal)) {
            throw 'Found a checkout that does not belong to the PPDS workspace.'
        }
        $name
    }
}

function Get-ContainerGitDirectory([string]$Directory) {
    $common = devcontainer exec --workspace-folder $WorkspaceFolder git -C $Directory rev-parse --path-format=absolute --git-common-dir
    if ($LASTEXITCODE -ne 0 -or $common -isnot [string] -or -not $common.StartsWith('/')) {
        throw 'Cannot verify the repository for a container worktree.'
    }
    return $common
}

function Select-WorkingDirectory {
    param([string]$Target)

    $worktrees = @(Get-Worktrees)

    # Target specified directly — validate and use it
    if ($Target) {
        if ($Target -in @('main', 'root') -and $worktrees -contains $Target) {
            throw 'Ambiguous worktree name. Select the directory interactively.'
        }
        if ($Target -eq 'main' -or $Target -eq 'root') { return $null }
        if ($worktrees -ccontains $Target) { return ".worktrees/$Target" }
        Write-Err "Worktree '$Target' not found. Available: $($worktrees -join ', ')"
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
    # or clear refs before fetching. Reject a missing main and exclude a remote
    # branch named HEAD so the local origin/HEAD symbolic ref is left alone.
    $origin = devcontainer exec --workspace-folder $WorkspaceFolder git remote get-url --all origin
    if ($LASTEXITCODE -ne 0 -or $origin -isnot [string] -or $origin -cne $RepoUrl) {
        throw 'Cannot verify the PPDS origin. No sync was started.'
    }

    devcontainer exec --workspace-folder $WorkspaceFolder env GIT_TERMINAL_PROMPT=0 git -c credential.helper= `
        fetch --atomic --no-tags --no-prune --no-write-fetch-head --no-recurse-submodules --no-auto-maintenance `
        $RepoUrl '+refs/heads/main:refs/remotes/origin/main' '+refs/heads/*:refs/remotes/origin/*' '^refs/heads/HEAD'
    if ($LASTEXITCODE -ne 0) { throw 'Sync failed. Check container network access and the origin refs.' }
    Write-Ok 'Fetched origin branches. Local branches and working files were left in place.'
}

function Get-CleanContainerBranch([string]$Directory) {
    $branch = devcontainer exec --workspace-folder $WorkspaceFolder git -C $Directory branch --show-current
    if ($LASTEXITCODE -ne 0 -or $branch -isnot [string] -or -not $branch) {
        throw 'Cannot verify a checked-out branch in the container.'
    }
    $status = devcontainer exec --workspace-folder $WorkspaceFolder git -C $Directory status --untracked-files=all --ignore-submodules=none --porcelain
    if ($LASTEXITCODE -ne 0 -or $status) {
        throw 'The selected container checkout must be clean. Inspect and save your work first.'
    }
    return $branch
}

# An existing container keeps its mounts even after the configuration changes.
# Check stopped containers too, before any command can restart or enter one.
if ($Command -notin @('help', 'status', 'down', 'reset')) {
    $containers = @(Get-ContainerId)
    if ($LASTEXITCODE -ne 0) { throw 'Could not check existing dev containers.' }
    foreach ($container in $containers) {
        $targets = docker inspect --format '{{range .Mounts}}{{println .Destination}}{{end}}' $container
        if ($LASTEXITCODE -ne 0 -or -not $targets) { throw 'Could not verify dev container mounts.' }
        if ($targets -match '^(/home/vscode/\.claude(/|$)|/tmp/host-(claude-|gitconfig))') {
            Write-Err 'This container still mounts personal files. Save your work and rebuild it without deleting volumes.'
            exit 1
        }
    }
}

switch ($Command) {
    'up' {
        Initialize-Volumes
        Write-Step 'Building and starting devcontainer...'
        devcontainer up --workspace-folder $WorkspaceFolder
        if ($LASTEXITCODE -eq 0) {
            Write-Ok 'Container is running.'
            Write-Host ''
            Write-Host '  Next steps:' -ForegroundColor Yellow
            Write-Host '    .\scripts\devcontainer.ps1 shell     # bash shell'
            Write-Host '    .\scripts\devcontainer.ps1 ppds      # launch TUI'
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

        Write-Step 'Launching TUI...'
        devcontainer exec --workspace-folder $WorkspaceFolder bash -c 'cd "$1" && PPDS_FORCE_TUI=1 dotnet src/PPDS.Cli/bin/Debug/net10.0/ppds.dll' _ $workdir
    }

    'down' {
        Stop-Container
        Write-Ok 'Container stopped.'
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

    'rebase' {
        # Rebase feature branch onto origin/main (syncs origin refs first)
        Ensure-ContainerRunning
        $subdir = Select-WorkingDirectory -Target $Target
        $workdir = if ($subdir) { $subdir } else { '.' }

        $branch = Get-CleanContainerBranch $workdir
        if ($branch -eq 'main') { throw 'Rebase is for a feature branch. Main is never rebased.' }

        # Sync origin refs so origin/main is current
        Sync-ContainerFromOrigin

        # Rebase onto origin/main
        Write-Step "Rebasing '$branch' onto origin/main..."
        devcontainer exec --workspace-folder $WorkspaceFolder git -C $workdir rebase --no-autostash refs/remotes/origin/main
        if ($LASTEXITCODE -ne 0) {
            Write-Err "Rebase failed in '$workdir'. Open a container shell there and inspect git status."
            Write-Step 'If a rebase is in progress, resolve the conflicts and continue it or run git rebase --abort.'
            exit 1
        }

        $newBase = (devcontainer exec --workspace-folder $WorkspaceFolder bash -c 'cd "$1" && git log --oneline -1 origin/main' _ $workdir).Trim()
        Write-Ok "Rebased '$branch' onto origin/main ($newBase)."
    }

    'sync' {
        Ensure-ContainerRunning
        Sync-ContainerFromOrigin
    }

    'reset' {
        Write-Step 'Nuking everything for a clean rebuild...'

        # Stop and remove container
        Stop-Container

        # Remove all named volumes
        foreach ($vol in @($WorkspaceVolume, $NugetVolume, $AuthVolume)) {
            $exists = docker volume ls -q --filter "name=^${vol}$"
            if ($exists) {
                Write-Step "Removing volume $vol..."
                docker volume rm $vol | Out-Null
            }
        }

        # Remove devcontainer images (both manual and CLI-generated)
        $images = docker images --format "{{.Repository}}:{{.Tag}}" | Where-Object {
            $_ -match 'ppds-devcontainer' -or $_ -match 'vsc-ppds-'
        }
        foreach ($img in $images) {
            Write-Step "Removing image $img..."
            docker rmi $img 2>$null | Out-Null
        }

        # Fresh start — volume + container
        Write-Step 'Starting fresh...'
        & $PSCommandPath up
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
        Write-Host '    ppds [worktree]       Launch PPDS TUI (builds if needed, prompts for worktree)'
        Write-Host '    down                  Stop the container'
        Write-Host '    status                Check if container is running'
        Write-Host '    rebase [worktree]     Rebase feature branch onto origin/main (syncs first)'
        Write-Host '    sync                  Fetch public origin refs only (requires network access)'
        Write-Host '    reset                 Nuke container + workspace and cache volumes + rebuild from scratch'
        Write-Host ''
        Write-Host '  Examples:' -ForegroundColor White
        Write-Host '    .\scripts\devcontainer.ps1 ppds                      # build + launch TUI'
        Write-Host '    .\scripts\devcontainer.ps1 ppds query-engine-v3      # TUI from worktree'
        Write-Host '    .\scripts\devcontainer.ps1 shell main               # shell at repo root'
        Write-Host '    .\scripts\devcontainer.ps1 rebase query-engine-v3    # rebase worktree onto origin/main'
        Write-Host '    .\scripts\devcontainer.ps1 sync                      # sync origin refs into container'
        Write-Host ''
    }
}
