# Run the real helper against a disposable workspace with no executable search path.
$ErrorActionPreference = 'Stop'
$env:PATH = ''
$env:TEMP = $null

function docker {
    if ($env:TEST_ACTION -in @('send', 'push', 'rebase', 'reset', 'dev-push', 'dev-reset')) {
        Set-Content unexpected-access 'container'
        throw 'Unexpected container access.'
    }
    $global:LASTEXITCODE = 0
    switch ($args[0]) {
        'ps' {
            if ($env:FAIL_AT -ne 'stopped' -or $global:started) { 'existing' }
            if ($env:FAIL_AT -eq 'multiple') { 'second' }
            if ($args -contains 'volume=ppds-workspace' -and $args -contains '-aq' -and
                $env:FAIL_AT -eq 'shared') { 'another-checkout' }
            if ($env:FAIL_AT -eq 'list-error' -and $args -contains 'volume=ppds-auth-cache') {
                $global:LASTEXITCODE = 1
            }
        }
        'rm' {
            if ($args[1] -ne '-f' -or $args[2] -ne 'existing') { throw 'Unexpected removal.' }
            Write-Host 'Container removal requested'
            if ($env:FAIL_AT -eq 'remove') { $global:LASTEXITCODE = 1 }
        }
        'inspect' {
            if ($args -notcontains '{{json .Mounts}}' -or $args[-1] -ne 'existing') { throw 'Bad inspect' }
            $workspace = @{ Type='volume'; Name='ppds-workspace'; Destination='/workspaces/ppds' }
            if ($env:FAIL_AT -eq 'bind') { $workspace.Type = 'bind' }
            if ($env:FAIL_AT -eq 'swapped' -or ($env:FAIL_AT -eq 'after' -and $global:started)) {
                $workspace.Name = 'unrelated'
            }
            $mounts = @(
                $workspace
                @{ Type='volume'; Name='ppds-nuget-cache'; Destination='/home/vscode/.nuget' }
                @{ Type='volume'; Name='ppds-auth-cache'; Destination='/home/vscode/.ppds' }
            )
            if ($env:LEGACY_MOUNT) { $mounts += @{ Destination=$env:LEGACY_MOUNT } }
            $mounts | ConvertTo-Json -Compress
        }
        'run' {
            if ($env:LEGACY_MOUNT) { throw 'Must inspect before setup.' }
            if ($args -contains '--inspect') {
                if ($args -notcontains 'ppds-workspace:/workspace:ro' -or $args -notcontains 'none') {
                    throw 'Expected an offline, read-only volume check.'
                }
                if (Test-Path volume/ready) { 'ready' }
                elseif (Get-ChildItem -Force volume) { 'unknown' }
                else { 'empty' }
            } elseif ($args -contains 'clone') {
                if ($args -notcontains '1000:1000') { throw 'Wrong clone owner.' }
                Write-Host 'Clone requested'
                if ($env:FAIL_AT -eq 'clone') { $global:LASTEXITCODE = 1 }
                else { Set-Content volume/ready 'checkout' }
            } elseif ($args -contains 'chown') {
                if ($args -notcontains '1000:1000') { throw 'Wrong volume owner.' }
                if ($args[-1] -eq $env:FAIL_AT) { $global:LASTEXITCODE = 1 }
            } else { throw "Unexpected Docker run." }
        }
        default { throw "Unexpected Docker operation." }
    }
}

function devcontainer {
    if ($env:TEST_ACTION -in @('send', 'push', 'rebase', 'reset', 'dev-push', 'dev-reset')) {
        Set-Content unexpected-access 'container'
        throw 'Unexpected container access.'
    }
    $global:LASTEXITCODE = 0
    if ($env:LEGACY_MOUNT) { throw 'Must not enter the container.' }
    if ($args[0] -eq 'up') { $global:started = $true; Write-Host 'Bootstrap requested'; return }
    if ($args[0] -ne 'exec') { throw 'Unexpected launcher action.' }
    if ($env:TEST_ACTION -eq 'up') { throw 'Startup must not sync or modify refs.' }
    if ($args -contains 'fetch') {
        Write-Host 'Fetch requested'
        $args[6..($args.Length - 1)] | ConvertTo-Json | Set-Content fetch.json
        if ($env:FAIL_AT -eq 'fetch') { $global:LASTEXITCODE = 1 }
        return
    }
    if ($env:FAIL_AT -eq 'launch' -and ($args[-1] -eq 'bash' -or $args[-3] -like '*PPDS_FORCE_TUI*')) {
        $global:LASTEXITCODE = 23
        return
    }
    switch -Wildcard ($args[-1]) {
        'origin' {
            if ($env:FAIL_AT -eq 'origin') { $global:LASTEXITCODE = 1 }
            else { 'https://github.com/joshsmithxrm/power-platform-developer-suite.git' }
        }
        'set -o pipefail*' {
            # Exercise the actual selection script with disposable Git checkouts.
            Push-Location volume
            try {
                $probe = 'git() { "$TEST_GIT" "$@"; }' + "`n" + $args[-1]
                & $env:TEST_BASH --noprofile --norc -c $probe
            }
            finally { Pop-Location }
        }
        'bash' { Write-Output 'Selected root' }
        '.worktrees/volume only' {
            switch ($args[-3]) {
                'cd "$1" && exec bash' { Write-Host 'Selected volume only' }
                'cd "$1" && dotnet build src/PPDS.Cli -f net10.0' {
                    Write-Host 'Build requested'
                    if ($env:FAIL_AT -eq 'build') { $global:LASTEXITCODE = 1 }
                }
                'cd "$1" && PPDS_FORCE_TUI=1 dotnet src/PPDS.Cli/bin/Debug/net10.0/ppds.dll' {
                    Write-Host 'TUI requested'
                }
                default { throw 'Expected a quoted worktree argument.' }
            }
        }
        default { throw "Unexpected container command: $args" }
    }
}

if ($env:TEST_ACTION -eq 'shortcut') {
    function git { & $env:TEST_GIT @args }
    . ./scripts/dev-profile.ps1
    if ($env:FAIL_AT -eq 'other') { Set-Location ../.. }
    try {
        if ($env:FAIL_AT -eq 'interactive') { dev shell root } else { dev up }
    }
    catch {
        # Avoid host-dependent line wrapping and formatting in the captured error.
        [Console]::Error.WriteLine($_.Exception.Message)
        exit 1
    }
    exit 0
}
if ($env:TEST_ACTION -in @('dev-push', 'dev-reset')) {
    & ./scripts/dev.ps1 -RepoRoot $PWD.Path $env:TEST_ACTION.Substring(4)
    exit 0
}
& ./scripts/devcontainer.ps1 $env:TEST_ACTION $env:TEST_TARGET
# The helper must signal a failure itself. Do not inherit a native command's
# stale exit code when the script returns normally.
if ($?) { exit 0 }
exit 1
