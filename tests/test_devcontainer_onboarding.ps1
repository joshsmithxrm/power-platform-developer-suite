# Run the real helper against a disposable workspace with no executable search path.
$ErrorActionPreference = 'Stop'
$env:PATH = ''
$env:TEMP = $null

function docker {
    $global:LASTEXITCODE = 0
    switch ($args[0]) {
        'ps' {
            if ($args -notcontains '--no-trunc') { 'existing'; return }
            $global:sendChecks++
            if ($env:FAIL_AT -eq 'changed' -and $global:sendChecks -gt 1) { 'b' * 64; return }
            if ($env:FAIL_AT -eq 'multiple') { 'b' * 64 }
            'a' * 64
        }
        'inspect' {
            if ($args -notcontains '--type') { '/workspaces/ppds'; $env:LEGACY_MOUNT; return }
            if ($args[-2] -notlike '*json .HostConfig.Mounts*') { throw 'Missing subpath check.' }
            $root = '/workspaces/ppds'
            $volume = @{ Destination=$root; Name='ppds-workspace'; Type='volume'; RW=$true }
            $view = @{ actual=@($volume); configured=@() }
            switch ($env:FAIL_AT) {
                'inspect' { $global:LASTEXITCODE = 1 }
                'wrong' { $volume.Name = 'other' }
                'readonly' { $volume.RW = $false }
                'bind' { $volume.Type = 'bind' }
                'nested' { $view.actual += @{ Destination="$root/.worktrees" } }
                'partial' { $view.configured += @{ Target=$root; VolumeOptions=@{ Subpath='other' } } }
                'missing' { $view.Remove('configured') }
            }
            $view | ConvertTo-Json -Compress -Depth 6
        }
        'exec' {
            if ($args[2] -cne 'vscode' -or $args[3] -cne ('a' * 64) -or $args[4] -ne 'git' -or
                $args[5] -ne '-C' -or $args[6] -cne '/workspaces/ppds/.worktrees/volume only') {
                throw 'Git check not pinned to the destination.'
            }
            if ($args[-1] -eq '--cached') {
                if ($args -cnotcontains '-v' -or $args -notcontains '-z') { throw 'Missing index tags.' }
                switch ($env:FAIL_AT) {
                    'index' { $global:LASTEXITCODE = 1 }
                    'assume' { "h file.txt`0" }
                    'skip' { "S file.txt`0" }
                    'incomplete' { 'H file.txt' }
                    default { "H file.txt`0" }
                }
            } else { Invoke-TestGit @args }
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
    if ($env:TEST_ACTION -eq 'send' -and $args -contains 'git') { throw 'Unpinned Git check.' }
    Invoke-TestGit @args
}

function Invoke-TestGit {
    switch -Wildcard ($args[-1]) {
        '--directory' {
            if ($args -notcontains '--ignored' -or $args -notcontains '--exclude-standard') { throw 'Unsafe target list.' }
            switch ($env:FAIL_AT) {
                'target' { $global:LASTEXITCODE = 1 }
                'collision' { "file.txt`0" }
                'directory' { "src/`0" }
                'ancestor' { "file.txt/private`0" }
                'truncated' { "unrelated.txt" }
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
