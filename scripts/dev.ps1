<#
.SYNOPSIS
    Git worktree dashboard.
.DESCRIPTION
    Shows branch and working directory status for checkouts under .worktrees.
    Container commands require scripts/devcontainer.ps1 in this checkout.
.EXAMPLE
    dev                     # Dashboard
    dev cmt                 # cd to worktree matching prefix "cmt"
    dev cmt -tab            # Open in new terminal tab
    dev status cmt-parity   # Detailed status
    dev clean               # Remove merged worktrees
    dev up                  # Devcontainer: start
#>
param(
    [Parameter()]
    [string]$RepoRoot,

    [Parameter(Position = 0, ValueFromRemainingArguments)]
    [string[]]$Args_,

    [switch]$Tab,
    [switch]$DryRun,
    [switch]$Completions
)

$ErrorActionPreference = 'Stop'

# --- Constants ---

$ReservedSubcommands = @('status', 'clean', 'help', 'up', 'shell', 'down', 'sync')
$DevcontainerCommands = @('up', 'shell', 'down', 'sync')

# --- Repo Root Resolution ---

function Resolve-RepoRoot {
    param([string]$Hint)

    if ($Hint -and (Test-Path $Hint)) { return $Hint }

    $root = git rev-parse --show-toplevel 2>$null
    if (-not $root) { return $null }

    # Resolve to main repo root when inside a worktree
    $commonDir = git -C $root rev-parse --path-format=absolute --git-common-dir 2>$null
    if ($commonDir -and (Split-Path $commonDir -Leaf) -eq '.git') {
        return Split-Path $commonDir
    }
    return $root
}

# --- Worktree Discovery ---

function Get-CheckoutRefs {
    param([string]$Root, [switch]$IncludeMerged)

    # Read exact refs from this checkout. A local branch or tag can share a tracking ref's short name.
    $refs = [Collections.Generic.Dictionary[string,string]]::new([StringComparer]::Ordinal)
    $rows = git -C $Root for-each-ref '--format=%(refname) %(objectname)' refs/remotes/origin/main refs/remotes/origin/master refs/heads/main 2>$null
    foreach ($row in $rows) {
        $name, $commit = $row -split ' ', 2
        $refs[$name] = $commit
    }

    $comparison = foreach ($name in 'origin/main', 'origin/master') {
        if ($refs.ContainsKey("refs/remotes/$name")) {
            [PSCustomObject]@{ Name = $name; Commit = $refs["refs/remotes/$name"] }
            break
        }
    }

    $merged = @()
    if ($IncludeMerged -and $refs.ContainsKey('refs/heads/main')) {
        $merged = @(git -C $Root branch --merged refs/heads/main '--format=%(refname:lstrip=2)' 2>$null |
            Where-Object { $_ -and $_ -cnotin @('main', 'master') })
    }
    return [PSCustomObject]@{ Comparison = $comparison; Merged = $merged }
}

function Get-DashboardCheckouts {
    param([string]$Root)
    $wtDir = Join-Path $Root '.worktrees'
    if (-not (Test-Path -LiteralPath $wtDir -PathType Container)) { return }

    foreach ($dir in Get-ChildItem -LiteralPath $wtDir -Directory) {
        # A plain folder inherits the parent checkout. Confirm the root and read the branch together.
        $info = @(git -C $dir.FullName rev-parse --show-toplevel --path-format=absolute --git-common-dir --symbolic-full-name HEAD 2>$null)
        if ($info.Count -lt 2 -or [IO.Path]::GetFullPath($info[0]) -cne $dir.FullName) { continue }
        $branch = if ($info.Count -eq 3 -and $info[2].StartsWith('refs/heads/')) {
            $info[2].Substring('refs/heads/'.Length)
        } else {
            # Unborn branches have a name but no HEAD commit.
            git -C $dir.FullName branch --show-current 2>$null
        }
        if (-not $branch) { $branch = '(detached)' }
        [PSCustomObject]@{ Name = $dir.Name; FullName = $dir.FullName; Branch = $branch; CommonDir = $info[1] }
    }
}

function Get-Worktrees {
    param([string]$Root)

    $wtDir = Join-Path $Root '.worktrees'
    if (-not (Test-Path $wtDir)) { return @() }

    # Linked worktrees share refs. An independent checkout under .worktrees does not.
    $byCommonDir = [Collections.Generic.Dictionary[string,object]]::new([StringComparer]::Ordinal)
    $worktrees = @()
    foreach ($dir in Get-DashboardCheckouts -Root $Root) {
        $path = $dir.FullName
        $name = $dir.Name
        $branch = $dir.Branch
        if (-not $byCommonDir.ContainsKey($dir.CommonDir)) {
            $byCommonDir[$dir.CommonDir] = Get-CheckoutRefs -Root $path -IncludeMerged
        }
        $refs = $byCommonDir[$dir.CommonDir]
        $mainRef = $refs.Comparison
        $ahead = if ($mainRef) { git -C $path rev-list --count "$($mainRef.Commit)..HEAD" 2>$null }

        $dirtyCount = 0
        $dirtyLines = git -C $path status --porcelain 2>$null
        if ($dirtyLines) {
            $dirtyCount = @($dirtyLines).Count
        }

        $worktrees += [PSCustomObject]@{
            Name      = $name
            Path      = $path
            Branch    = $branch
            Merged    = $refs.Merged
            Ahead     = $ahead
            Dirty     = $dirtyCount
        }
    }

    return $worktrees
}

# --- Grouping ---

function Get-WorktreeGroup {
    param($Wt, [string[]]$MergedBranches)

    if ($Wt.Dirty -gt 0) {
        return 'attention'
    }

    if ($Wt.Branch -cne '(detached)' -and [Array]::IndexOf($MergedBranches, [string]$Wt.Branch) -ge 0) {
        return 'clean'
    }

    return 'other'
}

# --- Dashboard Rendering ---

function Format-WorktreeLine {
    param($Wt, [bool]$IsCurrent)

    $marker = if ($IsCurrent) { '→' } else { ' ' }

    $name = $Wt.Name
    if ($name.Length -gt 20) { $name = $name.Substring(0, 19) + '…' }
    $name = $name.PadRight(21)

    $ahead = if ($null -eq $Wt.Ahead) { ' ?' } elseif ([int]$Wt.Ahead -gt 0) { "+$($Wt.Ahead)" } else { ' 0' }
    $ahead = $ahead.PadRight(5)

    $dirty = ''
    if ($Wt.Dirty -gt 0) {
        $dirty = "$($Wt.Dirty) dirty"
    }
    $dirty = $dirty.PadRight(10)

    return @{
        Marker = $marker
        Name   = $name
        Ahead  = $ahead
        Dirty  = $dirty
        Branch = $Wt.Branch
        IsCurrent = $IsCurrent
        Group  = $null  # Computed in Show-Dashboard with real merged branches
        Raw    = $Wt
    }
}

function Show-Dashboard {
    param([string]$Root)

    $worktrees = Get-Worktrees -Root $Root
    $repoName = Split-Path $Root -Leaf

    if ($worktrees.Count -eq 0) {
        # Fallback: no worktrees, show basic branch info
        $branch = git -C $Root branch --show-current 2>$null
        if (-not $branch) { $branch = '(detached)' }
        $mainRef = (Get-CheckoutRefs -Root $Root).Comparison
        $ahead = if ($mainRef) { git -C $Root rev-list --count "$($mainRef.Commit)..HEAD" 2>$null }
        $dirty = @(git -C $Root status --porcelain 2>$null).Count

        Write-Host ""
        Write-Host "  $repoName ($branch)" -ForegroundColor White
        if ($ahead -and [int]$ahead -gt 0) { Write-Host "  +$ahead ahead of $($mainRef.Name)" -ForegroundColor DarkGray }
        if ($dirty -gt 0) { Write-Host "  $dirty dirty files" -ForegroundColor Red }
        Write-Host ""
        return
    }

    # Detect current worktree
    $currentPath = $PWD.Path -replace '\\', '/'
    $currentWt = $null
    foreach ($wt in $worktrees) {
        $wtPath = $wt.Path -replace '\\', '/'
        if ($currentPath -eq $wtPath -or $currentPath.StartsWith("$wtPath/")) {
            $currentWt = $wt.Name
        }
    }

    # Build lines with groups
    $lines = @()
    foreach ($wt in $worktrees) {
        $isCurrent = ($wt.Name -eq $currentWt)
        $line = Format-WorktreeLine -Wt $wt -IsCurrent $isCurrent
        $line.Group = Get-WorktreeGroup -Wt $wt -MergedBranches $wt.Merged
        $lines += $line
    }

    # Group display order
    $groupOrder = @(
        @{ Key = 'attention';   Label = 'Needs attention' }
        @{ Key = 'clean';       Label = 'Merged into local main' }
        @{ Key = 'other';       Label = 'Other' }
    )

    # Render
    Write-Host ""
    $header = "  $repoName dev"
    $countStr = "$($worktrees.Count) worktrees"
    $pad = 60 - $header.Length - $countStr.Length
    if ($pad -lt 1) { $pad = 1 }
    Write-Host "$header$(' ' * $pad)$countStr" -ForegroundColor White
    Write-Host "  $('─' * 58)" -ForegroundColor DarkGray

    $anyGroupShown = $false
    foreach ($group in $groupOrder) {
        $groupLines = @($lines | Where-Object { $_.Group -eq $group.Key })
        if ($groupLines.Count -eq 0) { continue }

        $anyGroupShown = $true
        Write-Host ""
        Write-Host "  $($group.Label):" -ForegroundColor Yellow

        foreach ($line in $groupLines) {
            $prefix = "  $($line.Marker) "

            if ($line.IsCurrent) {
                Write-Host $prefix -ForegroundColor Green -NoNewline
            } else {
                Write-Host $prefix -NoNewline
            }

            Write-Host $line.Name -ForegroundColor White -NoNewline
            Write-Host $line.Ahead -ForegroundColor DarkGray -NoNewline

            if ($line.Raw.Dirty -gt 0) {
                Write-Host $line.Dirty -ForegroundColor Red -NoNewline
            } else {
                Write-Host $line.Dirty -NoNewline
            }

            Write-Host "  $($line.Branch)" -ForegroundColor DarkGray
        }
    }

    Write-Host ""
    Write-Host "  $('─' * 58)" -ForegroundColor DarkGray
    Write-Host "  dev <name>  jump  ·  dev status <name>  detail  ·  --help" -ForegroundColor DarkGray
    Write-Host ""
}

# --- Status Detail ---

function Show-WorktreeStatus {
    param([string]$Root, [string]$Name)

    if ($Name) {
        $wtPath = Resolve-WorktreePath -Root $Root -Prefix $Name
        if (-not $wtPath) { return }
    } else {
        # An inferred checkout must contain the current directory. Only explicit names allow prefixes.
        $current = $PWD.Path -replace '\\', '/'
        $wtPath = foreach ($checkout in Get-DashboardCheckouts -Root $Root) {
            $path = $checkout.FullName -replace '\\', '/'
            if ($current -ceq $path -or $current.StartsWith("$path/", [StringComparison]::Ordinal)) {
                $checkout.FullName
                break
            }
        }
        if (-not $wtPath) {
            Write-Host "  Not in a worktree. Specify a name: dev status <name>" -ForegroundColor Red
            return
        }
    }

    $name = Split-Path $wtPath -Leaf
    $branch = git -C $wtPath branch --show-current 2>$null
    if (-not $branch) { $branch = '(detached)' }
    $mainRef = (Get-CheckoutRefs -Root $wtPath).Comparison
    $ahead = if ($mainRef) { git -C $wtPath rev-list --count "$($mainRef.Commit)..HEAD" 2>$null }
    $behind = if ($mainRef) { git -C $wtPath rev-list --count "HEAD..$($mainRef.Commit)" 2>$null }
    $dirtyLines = git -C $wtPath status --porcelain 2>$null
    $dirtyCount = if ($dirtyLines) { @($dirtyLines).Count } else { 0 }

    Write-Host ""
    Write-Host "  $name ($branch)" -ForegroundColor White
    Write-Host "  $('─' * 45)" -ForegroundColor DarkGray

    Write-Host "  Branch:    " -NoNewline -ForegroundColor DarkGray
    Write-Host "$branch" -ForegroundColor White
    if ($null -ne $ahead -and $null -ne $behind) {
        Write-Host "             +$ahead ahead, -$behind behind $($mainRef.Name)" -ForegroundColor DarkGray
    } else {
        Write-Host "             Ahead/behind unavailable" -ForegroundColor DarkGray
    }

    Write-Host "  Dirty:     " -NoNewline -ForegroundColor DarkGray
    if ($dirtyCount -gt 0) {
        $unit = if ($dirtyCount -eq 1) { "file" } else { "files" }
        Write-Host "$dirtyCount $unit" -ForegroundColor Red
    } else {
        Write-Host "clean" -ForegroundColor Green
    }

    Write-Host ""
}

# --- Navigation ---

function Resolve-WorktreePath {
    param([string]$Root, [string]$Prefix)

    $wtDir = Join-Path $Root '.worktrees'
    if (-not (Test-Path $wtDir)) {
        Write-Host "  No worktrees found in this repo." -ForegroundColor Red
        return $null
    }

    # An exact name takes priority over longer names with the same prefix.
    $all = @(Get-DashboardCheckouts -Root $Root)
    $exact = @($all | Where-Object { $_.Name -ceq $Prefix })
    if ($exact.Count -eq 1) { return $exact[0].FullName }
    $dirs = @($all | Where-Object { $_.Name.StartsWith($Prefix, [StringComparison]::OrdinalIgnoreCase) })

    if ($dirs.Count -eq 0) {
        Write-Host "  No worktree matching '$Prefix'. Available:" -ForegroundColor Red
        foreach ($n in $all) { Write-Host "    $($n.Name)" -ForegroundColor DarkGray }
        return $null
    }

    if ($dirs.Count -gt 1) {
        Write-Host "  Ambiguous — matches:" -ForegroundColor Red
        foreach ($d in $dirs) { Write-Host "    $($d.Name)" -ForegroundColor DarkGray }
        return $null
    }

    return $dirs[0].FullName
}

function Invoke-WorktreeJump {
    param([string]$Root, [string]$Prefix, [switch]$NewTab)

    $path = Resolve-WorktreePath -Root $Root -Prefix $Prefix
    if (-not $path) { return }

    $name = Split-Path $path -Leaf

    if ($NewTab) {
        if ($env:WT_SESSION) {
            & wt -w 0 nt --title $name -d $path
        } else {
            Start-Process pwsh -WorkingDirectory $path
        }
        Write-Host "  Opened $name in new terminal." -ForegroundColor Green
    } else {
        # Output path to pipeline — profile shim calls Set-Location
        return $path
    }
}

# --- Action Commands ---

function Invoke-Clean {
    param([string]$Root, [switch]$DryRun_)

    $wtDir = Join-Path $Root '.worktrees'
    if (-not (Test-Path $wtDir)) {
        Write-Host "  No worktrees found." -ForegroundColor DarkGray
        return
    }

    $mergedRaw = git -C $Root branch --merged main 2>$null
    $mergedBranches = @()
    if ($mergedRaw) {
        $mergedBranches = @($mergedRaw | ForEach-Object { ($_ -replace '^\s*\*?\s*', '') } | Where-Object { $_ -ne 'main' -and $_ -ne 'master' -and $_ -ne '' })
    }

    $toClean = @()
    foreach ($dir in (Get-ChildItem -Directory $wtDir)) {
        $branch = git -C $dir.FullName branch --show-current 2>$null
        if ($branch -and $mergedBranches -contains $branch) {
            $toClean += @{ Name = $dir.Name; Path = $dir.FullName; Branch = $branch }
        }
    }

    if ($toClean.Count -eq 0) {
        Write-Host "  No merged worktrees found." -ForegroundColor DarkGray
        return
    }

    Write-Host ""
    Write-Host "  Found $($toClean.Count) worktrees merged into main:" -ForegroundColor Yellow
    foreach ($wt in $toClean) {
        Write-Host "    $($wt.Name) ($($wt.Branch))" -ForegroundColor White
    }
    Write-Host ""

    if ($DryRun_) {
        Write-Host "  Dry run — no changes made." -ForegroundColor DarkGray
        return
    }

    $confirm = Read-Host "  Remove all? [y/N]"
    if ($confirm -ne 'y' -and $confirm -ne 'Y') {
        Write-Host "  Cancelled." -ForegroundColor DarkGray
        return
    }

    $removed = 0
    foreach ($wt in $toClean) {
        git -C $Root worktree remove $wt.Path 2>$null
        git -C $Root branch -d $wt.Branch 2>$null
        $removed++
    }

    git -C $Root remote prune origin 2>$null

    Write-Host "  Removed $removed worktrees, pruned remote branches." -ForegroundColor Green
}

# --- Completions ---

function Get-Completions {
    param([string]$Root)

    # Subcommands
    $ReservedSubcommands | ForEach-Object { $_ }

    # Worktree names
    Get-DashboardCheckouts -Root $Root | Where-Object { $_.Name -ne 'pr' } | ForEach-Object { $_.Name }
}

# --- Help ---

function Show-Help {
    Write-Host ""
    Write-Host "  dev — Git worktree dashboard" -ForegroundColor White
    Write-Host ""
    Write-Host "  Usage:" -ForegroundColor Yellow
    Write-Host "    dev                     Dashboard (all worktrees)" -ForegroundColor DarkGray
    Write-Host "    dev <name>              cd to worktree (prefix match)" -ForegroundColor DarkGray
    Write-Host "    dev <name> -tab         Open in new terminal tab" -ForegroundColor DarkGray
    Write-Host "    dev status [name]       Detailed status" -ForegroundColor DarkGray
    Write-Host "    dev clean [--dry-run]   Remove merged worktrees" -ForegroundColor DarkGray
    Write-Host ""
    Write-Host "  Container (requires scripts/devcontainer.ps1):" -ForegroundColor Yellow
    Write-Host "    dev up/down/shell/sync" -ForegroundColor DarkGray
    Write-Host ""
}

# --- Main Dispatch ---

$root = Resolve-RepoRoot -Hint $RepoRoot
if (-not $root) {
    Write-Host "  Not in a git repository." -ForegroundColor Red
    return
}

# Handle completions
if ($Completions) {
    Get-Completions -Root $root
    return
}

# Parse args
$command = if ($Args_ -and $Args_.Count -gt 0) { $Args_[0] } else { $null }
$restArgs = [string[]]@(if ($Args_ -and $Args_.Count -gt 1) { $Args_[1..($Args_.Count - 1)] } else { @() })

# No args — dashboard
if (-not $command) {
    Show-Dashboard -Root $root
    return
}

# Check --help / -h
if ($command -eq '--help' -or $command -eq '-h') {
    Show-Help
    return
}

# Reserved subcommands
switch ($command) {
    'reset'  { throw 'The container reset shortcut was retired. Back up your work before rebuilding.' }
    'push'   { throw 'The container push shortcut was retired. Review your branch and remote in Git.' }
    'help'   { Show-Help; return }
    'status' {
        $target = if ($restArgs.Count -gt 0) { $restArgs[0] } else { $null }
        Show-WorktreeStatus -Root $root -Name $target
        return
    }
    'pr'     { throw 'The PR shortcut was retired. Use gh pr view --web from the intended worktree.' }
    'clean' {
        Invoke-Clean -Root $root -DryRun_:$DryRun
        return
    }
}

# Devcontainer delegation
if ($DevcontainerCommands -contains $command) {
    # The dashboard can inspect the main worktree, but it must never launch
    # that checkout's container helper on behalf of a linked checkout.
    $here = git rev-parse --show-toplevel 2>$null
    if ($LASTEXITCODE -ne 0 -or -not $here -or
        [IO.Path]::GetFullPath((Join-Path $here 'scripts')) -cne $PSScriptRoot -or
        ($RepoRoot -and [IO.Path]::GetFullPath($RepoRoot) -cne [IO.Path]::GetFullPath($here))) {
        throw 'Use ./scripts/devcontainer.ps1 directly from the intended updated checkout.'
    }
    $dcScript = Join-Path $PSScriptRoot 'devcontainer.ps1'
    if (-not (Test-Path -LiteralPath $dcScript -PathType Leaf)) {
        throw 'No container launcher in this checkout.'
    }
    & $dcScript @Args_
    return
}

# Worktree navigation (anything not a subcommand)
$result = Invoke-WorktreeJump -Root $root -Prefix $command -NewTab:$Tab
if ($result) {
    # Output path for profile shim to Set-Location
    return $result
}
