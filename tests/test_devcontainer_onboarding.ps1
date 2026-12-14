# Run the real helper against a disposable workspace with no executable search path.
$ErrorActionPreference = 'Stop'
$env:PATH = ''
$env:TEMP = $null

function docker {
    $global:LASTEXITCODE = 0
    switch ($args[0]) {
        'ps'      { 'existing' }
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
        'cp' { if ($args[1] -ne $global:Bundle) { throw 'Unexpected bundle.' } }
        'exec' { if ($args[-1] -ne '/tmp/sync.bundle') { throw 'Unexpected exec.' } }
        default { throw "Unexpected Docker operation." }
    }
}

function git {
    $global:LASTEXITCODE = 0
    switch ($args[2]) {
        'fetch' {}
        'for-each-ref' { 'refs/remotes/origin/main' }
        'bundle' {
            $global:Bundle = $args[4]
            if ((Split-Path -Parent $global:Bundle) -ne (Get-Location).Path) { throw 'Unexpected temp path.' }
            Write-Host 'Bundled without TEMP'
        }
        default { throw 'Unexpected host Git command.' }
    }
}

function devcontainer {
    $global:LASTEXITCODE = 0
    if ($env:LEGACY_MOUNT) { throw 'Must not enter the container.' }
    if ($args[0] -eq 'up') { Write-Host 'Bootstrap requested'; return }
    if ($args[0] -ne 'exec') { throw 'Unexpected launcher action.' }
    switch -Wildcard ($args[-1]) {
        'git symbolic-ref *' {}
        'git fetch /tmp/sync.bundle *' {}
        'git for-each-ref *' { '1' }
        '--show-current' { 'feature' }
        'origin/feature' { $global:LASTEXITCODE = 1 }
        'for path in .worktrees/*' {
            # Execute only the listing with Bash builtins. No Git or Docker.
            Push-Location volume
            try { & $env:TEST_BASH --noprofile --norc -c $args[-1] }
            finally { Pop-Location }
        }
        '.worktrees/volume only' {
            if ($args[-3] -ne 'cd "$1" && exec bash') { throw 'Expected a quoted worktree argument.' }
            Write-Host 'Selected volume only'
        }
        default { throw "Unexpected container command: $args" }
    }
}

if ($env:TEST_ACTION -eq 'shell') { & ./scripts/devcontainer.ps1 shell 'volume only' }
else { & ./scripts/devcontainer.ps1 up }
exit $LASTEXITCODE
