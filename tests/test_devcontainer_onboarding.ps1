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
            } elseif ($args -contains '--mount' -and $env:TEST_ACTION -eq 'send') {
                if ($args[-1] -ne '.worktrees/volume only' -or $args[-2] -ne 'send') { throw 'Split target.' }
                $script = $args[-3]
                if ($script.Contains('volume only') -or $script.Contains('--delete')) { throw 'Unsafe copy.' }
                $mount = $args | Where-Object { $_ -match 'target=/send-list,readonly$' }
                if ($mount -notmatch '^type=bind,source=(.*),target=/send-list,readonly$') { throw 'Missing manifest.' }
                Copy-Item -LiteralPath $Matches[1] -Destination selected.bin
                $script = $script.Replace('done < /send-list', 'done < ../selected.bin')
                Push-Location volume
                try {
                    $inert = 'test() { if [[ $2 = /source/.git ]]; then return 0; fi; builtin test "$@"; }; ' +
                        'apk() { :; }; rsync() { printf "<%s>\n" "$@"; }; '
                    & $env:TEST_BASH --noprofile --norc -c ($inert + $script) send $args[-1]
                } finally { Pop-Location }
            } else { throw "Unexpected Docker run." }
        }
        default { throw "Unexpected Docker operation." }
    }
}

function git {
    $global:LASTEXITCODE = 0
    if ($env:TEST_ACTION -eq 'send' -and $args[2] -eq 'ls-files') {
        if ($env:FAIL_AT -eq 'source') { $global:LASTEXITCODE = 1; return }
        if ($args -notcontains '--exclude-standard' -or $args -notcontains '--others') { throw 'Unsafe source list.' }
        "file.txt`0src/edited [1].cs`0src/new file.txt`0"
        return
    }
    if ($env:TEST_ACTION -ne 'send' -or $args[2] -ne 'branch') { throw 'Unexpected host Git command.' }
    'feature'
}

function devcontainer {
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
        '--directory' {
            if ($args -notcontains '--ignored' -or $args -notcontains '--exclude-standard') { throw 'Unsafe target list.' }
            switch ($env:FAIL_AT) {
                'target' { $global:LASTEXITCODE = 1 }
                'collision' { "file.txt`0" }
                'directory' { "src/`0" }
                'ancestor' { "file.txt/private`0" }
                'truncated' { "file.txt" }
                default { ".env.local`0src/obj/`0" }
            }
        }
        'origin' {
            if ($env:FAIL_AT -eq 'origin') { $global:LASTEXITCODE = 1 }
            else { 'https://github.com/joshsmithxrm/power-platform-developer-suite.git' }
        }
        '--show-current' { 'feature' }
        '--porcelain' {
            if ($args -notcontains '--untracked-files=all') { throw 'Untracked files might be hidden.' }
            if ($env:FAIL_AT -eq 'dirty') { ' M unsaved' }
            if ($env:FAIL_AT -eq 'untracked') { '?? new.txt' }
        }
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

& ./scripts/devcontainer.ps1 $env:TEST_ACTION 'volume only'
exit $LASTEXITCODE
