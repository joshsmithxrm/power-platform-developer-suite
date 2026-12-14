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
            if ($env:FAIL_AT -ne 'stopped') { 'existing' }
            if ($env:FAIL_AT -eq 'multiple') { 'second' }
        }
        'rm' {
            if ($args[1] -ne '-f' -or $args[2] -ne 'existing') { throw 'Unexpected removal.' }
            Write-Host 'Container removal requested'
            if ($env:FAIL_AT -eq 'remove') { $global:LASTEXITCODE = 1 }
        }
        'inspect' { '/workspaces/ppds'; $env:LEGACY_MOUNT }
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
    if ($args[0] -eq 'up') { Write-Host 'Bootstrap requested'; return }
    if ($args[0] -ne 'exec') { throw 'Unexpected launcher action.' }
    if ($env:TEST_ACTION -eq 'up') { throw 'Startup must not sync or modify refs.' }
    if ($args -contains 'fetch') {
        Write-Host 'Fetch requested'
        $args[6..($args.Length - 1)] | ConvertTo-Json | Set-Content fetch.json
        if ($env:FAIL_AT -eq 'fetch') { $global:LASTEXITCODE = 1 }
        return
    }
    switch -Wildcard ($args[-1]) {
        'origin' {
            if ($env:FAIL_AT -eq 'origin') { $global:LASTEXITCODE = 1 }
            else { 'https://github.com/joshsmithxrm/power-platform-developer-suite.git' }
        }
        '--git-common-dir' {
            if ($args[-4] -ceq '.') { '/workspaces/ppds/.git'; return }
            if ($args[-4] -cne '.worktrees/volume only') { throw 'Unexpected checkout.' }
            switch ($env:FAIL_AT) {
                'other' { '/workspaces/other/.git' }
                'case' { '/workspaces/PPDS/.git' }
                'unreadable' { $global:LASTEXITCODE = 1 }
                default { '/workspaces/ppds/.git' }
            }
        }
        '*for path in .worktrees/*' {
            # Execute only the listing with Bash builtins. No Git or Docker.
            Push-Location volume
            try { & $env:TEST_BASH --noprofile --norc -c $args[-1] }
            finally { Pop-Location }
        }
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

if ($env:TEST_ACTION -in @('dev-push', 'dev-reset')) {
    & ./scripts/dev.ps1 -RepoRoot $PWD.Path $env:TEST_ACTION.Substring(4)
    exit 0
}
& ./scripts/devcontainer.ps1 $env:TEST_ACTION 'volume only'
exit $LASTEXITCODE
