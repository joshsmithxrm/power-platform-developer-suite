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
    .\scripts\devcontainer.ps1 push                      # push container commits via host (prompts for worktree)
    .\scripts\devcontainer.ps1 push query-engine-v3      # push worktree branch via host
    .\scripts\devcontainer.ps1 rebase                     # rebase onto origin/main (prompts for worktree)
    .\scripts\devcontainer.ps1 rebase query-engine-v3    # rebase worktree onto origin/main
    .\scripts\devcontainer.ps1 send                      # send host files to container (prompts for worktree)
    .\scripts\devcontainer.ps1 send query-engine-v3      # send host worktree to container worktree
    .\scripts\devcontainer.ps1 sync                      # sync origin git state into container
    .\scripts\devcontainer.ps1 reset                    # nuke everything, full clean rebuild
#>

param(
    [Parameter(Position = 0)]
    [ValidateSet('up', 'shell', 'ppds', 'down', 'status', 'send', 'push', 'rebase', 'sync', 'reset', 'help')]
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
    $list = 'for path in .worktrees/*; do ' +
        '[ -d "$path" ] && [ ! -L "$path" ] && [ -f "$path/.git" ] || continue; ' +
        'printf "%s\n" "${path##*/}"; done'
    $names = devcontainer exec --workspace-folder $WorkspaceFolder sh -c $list
    if ($LASTEXITCODE -ne 0) { throw 'Could not list container worktrees.' }
    if ($names) { $names }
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

function Read-GitPaths($Listing) {
    # Native output is one NUL-terminated string. PowerShell splits CR/LF
    # into separate records. Never guess at a path after lossy decoding.
    if ($null -eq $Listing) { return }
    if ($Listing -isnot [string] -or -not $Listing.EndsWith([string][char]0, [StringComparison]::Ordinal) -or
        $Listing.Contains([char]0xfffd) -or
        ([Console]::OutputEncoding.CodePage -ne 65001 -and $Listing -match '[^\x00-\x7f]')) {
        throw 'Could not safely decode the Git file list. No files were sent.'
    }
    $Listing.Split([char]0, [StringSplitOptions]::RemoveEmptyEntries)
}

function Get-SendContainer {
    # send writes the *whole* named volume from a separate helper. Pin the
    # Git checks to a container that sees exactly that view of the workspace.
    $id = docker ps -q --no-trunc --filter "label=devcontainer.local_folder=$WorkspaceFolder"
    if ($LASTEXITCODE -ne 0 -or $id -isnot [string] -or $id -cnotmatch '^[0-9a-f]{64}$') {
        throw 'Expected one running dev container for send.'
    }
    $format = '{"actual":{{json .Mounts}},"configured":{{json .HostConfig.Mounts}}}'
    $raw = docker inspect --type container --format $format $id
    if ($LASTEXITCODE -ne 0 -or $raw -isnot [string]) { throw 'Could not inspect the destination.' }
    $mounts = $raw | ConvertFrom-Json
    $root = '/workspaces/ppds'
    $workspace = @($mounts.actual | Where-Object { $_.Destination -ceq $root })
    $nested = $mounts.actual | Where-Object { $_.Destination -clike "$root/*" }
    $partial = $mounts.configured | Where-Object { $_.Target -ceq $root -and $_.VolumeOptions.Subpath }
    if ($workspace.Count -ne 1 -or $workspace[0].Type -cne 'volume' -or
        $workspace[0].Name -cne $WorkspaceVolume -or $workspace[0].RW -isnot [bool] -or
        -not $workspace[0].RW -or $nested -or $partial -or
        'configured' -notin $mounts.PSObject.Properties.Name) {
        throw 'Expected the full writable PPDS workspace volume with no nested mounts.'
    }
    return $id
}

function Get-SendPaths([string]$Source, [string]$Destination, [string]$ContainerId) {
    # Git applies each checkout's own nested ignore rules and local excludes.
    $sourceList = git -C $Source ls-files -z --cached --others --exclude-standard
    if ($LASTEXITCODE -ne 0) { throw 'Could not list host files.' }
    $targetList = docker exec --user vscode $ContainerId git -C $Destination ls-files -z --others --ignored --exclude-standard --directory
    if ($LASTEXITCODE -ne 0) { throw 'Could not check ignored container paths.' }

    $protected = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    $parents = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach ($entry in (Read-GitPaths $targetList)) {
        $path = $entry.TrimEnd('/')
        [void]$protected.Add($path)
        while ($path.Contains('/')) {
            $path = $path.Substring(0, $path.LastIndexOf('/'))
            [void]$parents.Add($path)
        }
    }
    $checked = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    :sourceEntry foreach ($path in (Read-GitPaths $sourceList)) {
        if ($path.EndsWith('/') -or $path -match '(^|/)(\.git|\.worktrees)(/|$)') { continue }
        if ($path -match '(^|/)(\.{0,2})(/|$)|\\') { throw 'Ambiguous Git path. No files were sent.' }
        # A tracked path may still appear in the index after a parent was
        # replaced by a link. Do not let rsync follow such a parent.
        $dir = $Source
        $parts = $path.Split('/')
        for ($i = 0; $i -lt $parts.Length - 1; $i++) {
            $dir = [IO.Path]::Combine($dir, $parts[$i])
            if ($checked.Contains($dir)) { continue }
            try { $attrs = [IO.File]::GetAttributes($dir) }
            catch [IO.FileNotFoundException], [IO.DirectoryNotFoundException] { continue sourceEntry }
            if (($attrs -band [IO.FileAttributes]::ReparsePoint) -or
                -not ($attrs -band [IO.FileAttributes]::Directory)) {
                throw 'Unsafe host parent directory. No files were sent.'
            }
            [void]$checked.Add($dir)
        }
        # Refuse both file/directory substitutions and exact collisions.
        $prefix = $path
        while ($true) {
            if ($protected.Contains($prefix) -or $parents.Contains($path)) {
                throw 'Host files conflict with ignored data in the container. No files were sent.'
            }
            if (-not $prefix.Contains('/')) { break }
            $prefix = $prefix.Substring(0, $prefix.LastIndexOf('/'))
        }
        $path
    }
}

function Get-CleanContainerBranch([string]$Directory, [string]$ContainerId) {
    if ($ContainerId) {
        $cli = 'docker'
        $prefix = @('exec', '--user', 'vscode', $ContainerId, 'git', '-C', $Directory)
        $index = & $cli @prefix ls-files -v -z --cached
        if ($LASTEXITCODE -ne 0 -or -not $index) { throw 'Could not verify the destination index.' }
        # Lowercase tags mean assume-unchanged. S denotes skip-worktree.
        foreach ($entry in (Read-GitPaths $index)) {
            if ($entry -cnotmatch '^H .') { throw 'The destination index may hide local work.' }
        }
    } else {
        $cli = 'devcontainer'
        $prefix = @('exec', '--workspace-folder', $WorkspaceFolder, 'git', '-C', $Directory)
    }
    $branch = & $cli @prefix branch --show-current
    if ($LASTEXITCODE -ne 0 -or $branch -isnot [string] -or -not $branch) {
        throw 'Cannot verify a checked-out branch in the container.'
    }
    $status = & $cli @prefix status --untracked-files=all --ignore-submodules=none --porcelain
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

    'push' {
        # Push container commits to origin via the host (container has no git credentials)
        Ensure-ContainerRunning
        $subdir = Select-WorkingDirectory -Target $Target
        $workdir = if ($subdir) { $subdir } else { '.' }

        # Get branch name and local HEAD SHA from container
        $branch = (devcontainer exec --workspace-folder $WorkspaceFolder bash -c 'cd "$1" && git branch --show-current' _ $workdir).Trim()
        if (-not $branch) {
            Write-Err "Could not determine branch (detached HEAD?)."
            exit 1
        }
        $localSha = (devcontainer exec --workspace-folder $WorkspaceFolder bash -c 'cd "$1" && git rev-parse HEAD' _ $workdir).Trim()

        # Compare against actual remote state (not local tracking refs which may be stale)
        $remoteSha = (git -C $WorkspaceFolder ls-remote origin "refs/heads/${branch}" 2>$null)
        if ($remoteSha) { $remoteSha = ($remoteSha -split '\s')[0] }

        if ($localSha -eq $remoteSha) {
            Write-Ok "Branch '$branch' is already up-to-date on origin."
            return
        }

        if (-not $remoteSha) {
            $ahead = (devcontainer exec --workspace-folder $WorkspaceFolder bash -c 'cd "$1" && git rev-list --count HEAD' _ $workdir).Trim()
            Write-Step "New branch '$branch' ($ahead commit(s))."
        }
        else {
            $ahead = (devcontainer exec --workspace-folder $WorkspaceFolder bash -c 'cd "$1" && git rev-list --count "$2..HEAD" 2>/dev/null' _ $workdir $remoteSha).Trim()
            if (-not $ahead -or $ahead -eq '0') {
                Write-Ok "Branch '$branch' is already up-to-date on origin."
                return
            }
            Write-Step "Branch '$branch' is $ahead commit(s) ahead of origin."
        }

        # Check if force push is needed (e.g., after rebasing onto main)
        $forceNeeded = $false
        if ($remoteSha) {
            $hasRemote = (devcontainer exec --workspace-folder $WorkspaceFolder bash -c 'cd "$1" && git cat-file -t "$2" 2>/dev/null && echo yes || echo no' _ $workdir $remoteSha).Trim()
            if ($hasRemote -eq 'yes') {
                $isFF = (devcontainer exec --workspace-folder $WorkspaceFolder bash -c 'cd "$1" && git merge-base --is-ancestor "$2" HEAD 2>/dev/null && echo yes || echo no' _ $workdir $remoteSha).Trim()
            }
            else {
                $isFF = 'no'
            }
            if ($isFF -eq 'no') {
                Write-Step "Branch has been rebased — will force push with lease."
                $forceNeeded = $true
            }
        }

        # Create git bundle in container
        Write-Step 'Bundling commits...'
        devcontainer exec --workspace-folder $WorkspaceFolder bash -c 'cd "$1" && git bundle create /tmp/push.bundle "$2"' _ $workdir $branch | Out-Null
        if ($LASTEXITCODE -ne 0) {
            Write-Err 'Failed to create git bundle.'
            exit 1
        }

        # Copy bundle from container to host
        $containerId = (docker ps -q --filter "label=devcontainer.local_folder=$WorkspaceFolder").Trim()
        $tempBundle = Join-Path ([IO.Path]::GetTempPath()) ([IO.Path]::GetRandomFileName())
        docker cp "${containerId}:/tmp/push.bundle" $tempBundle | Out-Null
        if ($LASTEXITCODE -ne 0) {
            Write-Err 'Failed to copy bundle from container.'
            exit 1
        }

        # Fetch objects from bundle into host repo (sets FETCH_HEAD, doesn't touch working tree)
        Write-Step 'Fetching into host repo...'
        git -C $WorkspaceFolder fetch $tempBundle "refs/heads/${branch}"
        if ($LASTEXITCODE -ne 0) {
            Write-Err 'Failed to fetch from bundle.'
            Remove-Item $tempBundle -ErrorAction SilentlyContinue
            exit 1
        }

        # Push from host using FETCH_HEAD (host has git credentials)
        if ($forceNeeded) {
            Write-Step 'Force pushing to origin (with lease)...'
            git -C $WorkspaceFolder push --force-with-lease="refs/heads/${branch}:${remoteSha}" origin "FETCH_HEAD:refs/heads/${branch}"
        }
        else {
            Write-Step 'Pushing to origin...'
            git -C $WorkspaceFolder push origin "FETCH_HEAD:refs/heads/${branch}"
        }
        if ($LASTEXITCODE -ne 0) {
            Write-Err 'Push failed. Run rebase to sync with origin first.'
            Remove-Item $tempBundle -ErrorAction SilentlyContinue
            exit 1
        }

        # Clean up
        Remove-Item $tempBundle -ErrorAction SilentlyContinue
        devcontainer exec --workspace-folder $WorkspaceFolder rm -f /tmp/push.bundle

        # Update container's remote tracking ref so git status shows up-to-date
        Write-Step 'Updating container remote refs...'
        devcontainer exec --workspace-folder $WorkspaceFolder bash -c 'cd "$1" && git fetch origin "$2" 2>/dev/null || git update-ref "refs/remotes/origin/$2" HEAD' _ $workdir $branch

        # Sync host: update remote tracking ref and local worktree to match what was pushed
        Write-Step 'Syncing host repo...'
        git -C $WorkspaceFolder fetch origin "refs/heads/${branch}:refs/remotes/origin/${branch}" --force 2>$null

        # Find if any host worktree has this branch checked out and update it
        $wtLines = git -C $WorkspaceFolder worktree list --porcelain
        $wtPath = $null
        foreach ($line in $wtLines) {
            if ($line -match '^worktree (.+)$') {
                $wtPath = $Matches[1]
            }
            if ($line -eq "branch refs/heads/${branch}") {
                break
            }
            if ($line -eq '') {
                $wtPath = $null
            }
        }
        if ($wtPath) {
            $wtDirty = (git -C $wtPath status --porcelain 2>$null)
            if ($wtDirty) {
                Write-Warning "Host worktree at '$wtPath' has uncommitted changes — skipping reset. Run 'git -C $wtPath reset --hard origin/${branch}' manually."
            }
            else {
                git -C $wtPath reset --hard "origin/${branch}" 2>$null | Out-Null
                Write-Ok "Host worktree at '$wtPath' synced to latest."
            }
        }

        $verb = if ($forceNeeded) { 'Force pushed' } else { 'Pushed' }
        Write-Ok "$verb '$branch' to origin ($ahead commit(s))."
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

    'send' {
        Ensure-ContainerRunning
        $subdir = Select-WorkingDirectory -Target $Target
        $hostPath = $WorkspaceFolder
        $destination = '.'
        if ($subdir) {
            $name = $subdir -creplace '^\.worktrees/', ''
            if ($name -match '[\\/:,\x00-\x1f]' -or $name -in @('', '.', '..') -or $name -cne $name.TrimEnd(' ', '.')) {
                throw 'Invalid worktree name.'
            }
            $parent = Get-Item -LiteralPath (Join-Path $WorkspaceFolder '.worktrees') -Force
            $matchesOnHost = @(Get-ChildItem -LiteralPath $parent.FullName -Force -Directory |
                Where-Object { $_.Name -ceq $name })
            if ($parent.LinkType -or $matchesOnHost.Count -ne 1 -or $matchesOnHost[0].LinkType) {
                throw 'No unique matching host worktree. Nothing was copied.'
            }
            $hostPath = $matchesOnHost[0].FullName
            $destination = $subdir
        }

        # Docker --mount fails if the bind source disappears. Do not allow a
        # path to introduce another CSV field or fall back to a parent repo.
        if ($hostPath -match '[,"\x00-\x1f]' -or -not (Test-Path -LiteralPath (Join-Path $hostPath '.git'))) {
            throw 'Invalid host checkout for send.'
        }
        $branch = git -C $hostPath branch --show-current
        if ($LASTEXITCODE -ne 0 -or $branch -isnot [string] -or -not $branch) { throw 'Could not verify the source branch.' }
        $id = Get-SendContainer
        $absolute = if ($subdir) { "/workspaces/ppds/$subdir" } else { '/workspaces/ppds' }
        if ((Get-CleanContainerBranch $absolute $id) -cne $branch) { throw 'Source and target branches differ.' }

        $paths = @(Get-SendPaths $hostPath $absolute $id)
        if (-not $paths.Count) { throw 'No eligible files to send.' }
        # --files-from must not expand a directory into ignored children.
        $copy = 'test -d "$1" && test ! -L "$1" && test -e "$1/.git" && ' +
            'test ! -L .worktrees && test -e /source/.git && ' +
            # Recheck the same ancestors inside the read-only mount. Count
            # records so a failed or unsupported NUL read stops the copy.
            'checked=0 && while IFS= read -r -d "" path; do ' +
            '  while [ "${path%/*}" != "$path" ]; do path=${path%/*}; ' +
            '    [ ! -L "/source/$path" ] || exit 1; done; ' +
            '  checked=$((checked + 1)); done < /send-list && ' +
            'test "$checked" -eq ' + $paths.Count + ' && ' +
            'apk add --no-cache rsync >/dev/null && ' +
            'rsync -a --no-recursive --from0 --files-from=/send-list --ignore-missing-args ' +
            '--chown=1000:1000 --exclude=.git --exclude=.worktrees -- /source/ "$1/"'
        $list = [IO.Path]::GetTempFileName()
        try {
            if ($list -match '[,"\x00-\x1f]') { throw 'Cannot mount the temporary file list.' }
            [IO.File]::WriteAllText($list, ($paths -join [char]0) + [char]0, [Text.UTF8Encoding]::new($false))
            if ((Get-SendContainer) -cne $id) { throw 'The dev container changed during send.' }
            docker run --rm -w /workspace -v "${WorkspaceVolume}:/workspace" `
                --mount "type=bind,source=$hostPath,target=/source,readonly" `
                --mount "type=bind,source=$list,target=/send-list,readonly" `
                alpine sh -c $copy send $destination
            if ($LASTEXITCODE -ne 0) { throw 'Copy failed. Inspect the selected checkout before retrying.' }
        } finally {
            Remove-Item -LiteralPath $list -Force
        }
        Write-Ok "Copied files to $destination ($branch)."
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
        Write-Host '    push [worktree]       Push container commits to origin via host credentials'
        Write-Host '    rebase [worktree]     Rebase feature branch onto origin/main (syncs first)'
        Write-Host '    send [worktree]       Copy files to a clean matching branch without mirroring deletions'
        Write-Host '    sync                  Fetch public origin refs only (requires network access)'
        Write-Host '    reset                 Nuke container + workspace and cache volumes + rebuild from scratch'
        Write-Host ''
        Write-Host '  Examples:' -ForegroundColor White
        Write-Host '    .\scripts\devcontainer.ps1 ppds                      # build + launch TUI'
        Write-Host '    .\scripts\devcontainer.ps1 ppds query-engine-v3      # TUI from worktree'
        Write-Host '    .\scripts\devcontainer.ps1 shell main               # shell at repo root'
        Write-Host '    .\scripts\devcontainer.ps1 push query-engine-v3      # push worktree branch via host'
        Write-Host '    .\scripts\devcontainer.ps1 rebase query-engine-v3    # rebase worktree onto origin/main'
        Write-Host '    .\scripts\devcontainer.ps1 send query-engine-v3      # send host worktree to container'
        Write-Host '    .\scripts\devcontainer.ps1 sync                      # sync origin refs into container'
        Write-Host ''
    }
}
