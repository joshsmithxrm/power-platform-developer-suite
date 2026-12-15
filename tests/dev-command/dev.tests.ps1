BeforeAll {
    $script:DevScript = Join-Path $PSScriptRoot '..\..\scripts\dev.ps1'

    function New-TestRepo {
        <#
        .SYNOPSIS
            Creates a temporary Git repository with optional worktrees.
        #>
        param([string[]]$Worktrees)

        $tmpDir = Join-Path ([System.IO.Path]::GetTempPath()) "dev-test-$(Get-Random)"
        New-Item -ItemType Directory -Path $tmpDir -Force | Out-Null

        # Init main repo
        Push-Location $tmpDir
        git init --initial-branch main 2>$null | Out-Null
        git commit --allow-empty -m 'init' 2>$null | Out-Null
        Pop-Location

        # Create worktrees
        if ($Worktrees) {
            $wtDir = Join-Path $tmpDir '.worktrees'
            New-Item -ItemType Directory -Path $wtDir -Force | Out-Null

            foreach ($name in $Worktrees) {
                $wtPath = Join-Path $wtDir $name
                git -C $tmpDir worktree add $wtPath -b "feat/$name" 2>$null | Out-Null
            }
        }

        return $tmpDir
    }

    function Remove-TestRepo {
        param([string]$Path)
        if ($Path -and (Test-Path $Path)) {
            # Remove worktrees first
            $wtDir = Join-Path $Path '.worktrees'
            if (Test-Path $wtDir) {
                Get-ChildItem -Directory $wtDir | ForEach-Object {
                    git -C $Path worktree remove $_.FullName --force 2>$null | Out-Null
                }
            }
            Remove-Item $Path -Recurse -Force -ErrorAction SilentlyContinue
        }
    }

    function Invoke-Dev {
        <#
        .SYNOPSIS
            Run dev.ps1 and capture Write-Host output as strings.
        #>
        param(
            [string]$Root,
            [string[]]$Arguments
        )

        if ($Arguments) {
            $output = pwsh -NoProfile -Command "& '$script:DevScript' -RepoRoot '$Root' $($Arguments -join ' ')" 2>&1
            return $output
        } else {
            $output = pwsh -NoProfile -Command "& '$script:DevScript' -RepoRoot '$Root'" 2>&1
            return $output
        }
    }
}

Describe "dashboard" {
    BeforeAll {
        $script:repo = New-TestRepo -Worktrees @('alpha', 'beta', 'gamma')
        Set-Content -LiteralPath (Join-Path $script:repo '.worktrees' 'alpha' 'dirty.txt') -Value 'change'
    }

    AfterAll {
        Remove-TestRepo -Path $script:repo
    }

    It "groups by attention priority" {
        $output = Invoke-Dev -Root $script:repo
        $text = $output -join "`n"

        $text | Should -Match '(?s)Needs attention.*alpha\s+\?\s+1 dirty'
        $text | Should -Match 'beta'
    }

    It "shows all status columns" {
        $output = Invoke-Dev -Root $script:repo
        $text = $output -join "`n"

        # All worktree names present
        $text | Should -Match 'alpha'
        $text | Should -Match 'beta'
        $text | Should -Match 'gamma'
    }

    It "shows worktree count" {
        $output = Invoke-Dev -Root $script:repo
        $text = $output -join "`n"

        $text | Should -Match '3 worktrees'
    }

    It "hides empty groups" {
        $output = Invoke-Dev -Root $script:repo
        $text = $output -join "`n"

        $text | Should -Not -Match 'PRs open|In progress|Design'
    }
}

Describe "navigation" {
    BeforeAll {
        $script:repo = New-TestRepo -Worktrees @('feature-auth', 'feature-api', 'bugfix-login')
    }

    AfterAll {
        Remove-TestRepo -Path $script:repo
    }

    It "cd to worktree by prefix" {
        $output = Invoke-Dev -Root $script:repo -Arguments @('bugfix')
        $text = $output -join "`n"

        $text | Should -Match 'bugfix-login'
    }

    It "rejects ambiguous prefix" {
        $output = Invoke-Dev -Root $script:repo -Arguments @('feature')
        $text = $output -join "`n"

        $text | Should -Match 'Ambiguous'
        $text | Should -Match 'feature-auth'
        $text | Should -Match 'feature-api'
    }

    It "shows error for no match" {
        $output = Invoke-Dev -Root $script:repo -Arguments @('xyz')
        $text = $output -join "`n"

        $text | Should -Match "No worktree matching 'xyz'"
        $text | Should -Match 'Available'
    }
}

Describe 'Local dashboard' -Tag 'LocalDashboard' {
    BeforeAll {
        $script:repo = Join-Path $TestDrive 'dashboard'
        $script:trees = Join-Path $script:repo '.worktrees'
        $script:state = Join-Path $script:trees 'feature' '.workflow'
        foreach ($dir in @($script:state, (Join-Path $script:trees 'feature-api' '.workflow'), (Join-Path $script:trees 'case-sibling'), (Join-Path $script:trees 'pr'))) {
            New-Item -ItemType Directory -Path $dir -Force | Out-Null
        }
        New-Item -ItemType Directory -Path (Join-Path $script:trees 'ordinary') -Force | Out-Null
        $script:json = '{"pr":{"url":"https://example.invalid/team/project/pull/42"}}'
        Set-Content (Join-Path $script:state 'state.json') $script:json
        Set-Content (Join-Path $script:state 'pipeline.lock') 'stale'
        Set-Content (Join-Path $script:trees 'feature-api' '.workflow' 'state.json') '{'

        function git {
            $tree = Split-Path $args[1] -Leaf
            switch ($args[2]) {
                'branch' {
                    if ($args[3] -eq '--merged') {
                        if ($args[4] -ne 'refs/heads/main' -or $args[5] -ne '--format=%(refname:lstrip=2)') {
                            throw 'Expected raw branch names for local main'
                        }
                        return 'feat/feature-api', '(detached)'
                    }
                    if ($tree -eq 'case-sibling') { return 'feat/Feature-api' }
                    if ($tree -ne 'pr') { return "feat/$tree" }
                }
                'rev-parse' {
                    if ($args[3] -eq '--show-toplevel') {
                        $common = if ($separateRepo -eq $tree) { 'separate' } else { 'shared' }
                        if ($tree -eq 'ordinary') { return (Split-Path (Split-Path $args[1])), 'refs/heads/develop' }
                        if ($tree -eq 'pr') { return $args[1], $common, 'HEAD' }
                        if ($tree -eq 'case-sibling') { return $args[1], $common, 'refs/heads/feat/Feature-api' }
                        return $args[1], $common, "refs/heads/feat/$tree"
                    }
                    throw "Unexpected rev-parse $args"
                }
                'for-each-ref' {
                    if ($separateRepo -eq $tree) { return 'refs/remotes/origin/main other' }
                    'refs/heads/main local'
                    'refs/heads/origin/main shadow'
                    'refs/tags/origin/main tag'
                    if ($availableRef) { "refs/remotes/$availableRef base" }
                }
                'rev-list' {
                    if ($args[4] -in 'HEAD..other', 'other..HEAD') { return '0' }
                    if ($args[4] -eq 'HEAD..base') { return '2' }
                    if ($args[4] -eq 'base..HEAD') { return '3' }
                    throw "Unexpected comparison $args"
                }
                'status' { if ($tree -eq 'feature') { return ' M file.txt' } }
                default { throw "Unexpected Git call $args" }
            }
        }
        function gh { $dashboardCalls.Add('gh') }
        function Start-Process { $dashboardCalls.Add('launch') }
    }

    BeforeEach {
        $separateRepo = $null
        $availableRef = 'origin/main'
        $dashboardCalls = [Collections.Generic.List[string]]::new()
    }

    It 'renders branches and dirty status without fetching PRs or writing a cache' {
        $text = (& $script:DevScript -RepoRoot $script:repo 6>&1) -join "`n"
        $text | Should -Match '(?s)Needs attention.*1 dirty.*feat/feature'
        $text | Should -Match '(?s)Merged into local main.*feat/feature-api'
        $text | Should -Match '\(detached\)'
        $text | Should -Not -Match 'pipeline|PRs open|workflow|Ready to clean'
        $dashboardCalls.Count | Should -Be 0
        (Join-Path $script:repo '.workflow') | Should -Not -Exist
        Get-Content (Join-Path $script:state 'state.json') | Should -BeExactly $script:json
        Get-Content (Join-Path $script:state 'pipeline.lock') | Should -BeExactly 'stale'
    }

    It 'keeps distinct Git branch spellings and detached checkouts out of the merged group' {
        $text = (& $script:DevScript -RepoRoot $script:repo 6>&1) -join "`n"
        $groups = $text -csplit 'Other:'
        $groups.Count | Should -Be 2
        $groups[0] | Should -MatchExactly 'feat/feature-api'
        $groups[1] | Should -MatchExactly 'feat/Feature-api'
        $groups[1] | Should -MatchExactly '\(detached\)'
    }

    It 'shows Git detail for an exact name even with a longer prefix match' {
        $text = (& $script:DevScript -RepoRoot $script:repo status feature 6>&1) -join "`n"
        $text | Should -Match 'feat/feature\b'
        $text | Should -Match '\+3 ahead, -2 behind'
        $text | Should -Match '(?s)Dirty:\s+1 file'
        $text | Should -Not -Match 'pipeline|workflow|example\.invalid'
        $dashboardCalls.Count | Should -Be 0
    }

    It 'compares an independent checkout only with its own refs' {
        $separateRepo = 'feature-api'
        $text = (& $script:DevScript -RepoRoot $script:repo status feature-api 6>&1) -join ' '
        $text | Should -Match '\+0 ahead, -0 behind origin/main'
        $list = (& $script:DevScript -RepoRoot $script:repo 6>&1) -join ' '
        $list | Should -Not -Match 'Merged into local main'
        $list | Should -Match 'feature-api\s+0\s+feat/feature-api'
    }

    It 'does not invent a distance when the comparison ref is missing' {
        $availableRef = $null
        $text = (& $script:DevScript -RepoRoot $script:repo status feature 6>&1) -join ' '
        $text | Should -Match 'Ahead/behind unavailable'
        $text | Should -Not -Match 'behind main|behind origin'
        $list = (& $script:DevScript -RepoRoot $script:repo 6>&1) -join ' '
        $list | Should -Match 'feature\s+\?\s+1 dirty'
    }

    It 'names the actual fallback comparison ref' {
        $availableRef = 'origin/master'
        $text = (& $script:DevScript -RepoRoot $script:repo status feature 6>&1) -join ' '
        $text | Should -Match '\+3 ahead, -2 behind origin/master'
    }

    It 'excludes ordinary folders from the dashboard, status, navigation and completion' {
        $list = (& $script:DevScript -RepoRoot $script:repo 6>&1) -join ' '
        $list | Should -Not -Match 'ordinary|develop'
        $list | Should -Match '4 worktrees'
        (& $script:DevScript -RepoRoot $script:repo -Completions) | Should -Not -Contain 'ordinary'
        (& $script:DevScript -RepoRoot $script:repo status ordinary 6>&1) -join ' ' | Should -Match 'No worktree matching'
        (& $script:DevScript -RepoRoot $script:repo ordinary 6>&1) -join ' ' | Should -Match 'No worktree matching'
    }

    It 'infers status only from a checkout that contains the current directory' {
        $root = Join-Path $TestDrive 'implicit-status'
        $trees = Join-Path $root '.worktrees'
        $plain = Join-Path $trees 'ordinary'
        $nested = Join-Path $trees 'ordinary-api' 'src'
        $null = [IO.Directory]::CreateDirectory($plain)
        $null = [IO.Directory]::CreateDirectory($nested)
        Push-Location -LiteralPath $plain
        try {
            $text = (& $script:DevScript -RepoRoot $root status 6>&1) -join ' '
            $text | Should -Match 'Not in a worktree'
            $text | Should -Not -Match 'ordinary-api'
            (& $script:DevScript -RepoRoot $root status ordinary-a 6>&1) -join ' ' | Should -Match 'feat/ordinary-api'
            Set-Location -LiteralPath $trees
            (& $script:DevScript -RepoRoot $root status 6>&1) -join ' ' | Should -Match 'Not in a worktree'
            Set-Location -LiteralPath $nested
            (& $script:DevScript -RepoRoot $root status 6>&1) -join ' ' | Should -Match 'feat/ordinary-api'
        } finally {
            Pop-Location
        }
    }

    It 'offers local names through the optional PowerShell profile' {
        # Isolate the completer registration from the caller's session.
        $profilePath = Join-Path (Split-Path $script:DevScript) 'dev-profile.ps1'
        $profileRoot = Join-Path $TestDrive 'profile-completion'
        foreach ($name in 'feature', 'feature-api') {
            $null = [IO.Directory]::CreateDirectory((Join-Path $profileRoot '.worktrees' $name))
        }
        $session = [powershell]::Create()
        try {
            $null = $session.AddScript({
                param($ProfilePath, $Root)
                Set-Location -LiteralPath $Root
                $global:completionRoot = $Root
                function git {
                    if ($args[-1] -eq 'HEAD') { return $args[1], 'common', 'refs/heads/feature' }
                    if ($args[-1] -eq '--show-toplevel') { return $global:completionRoot }
                    if ($args[-1] -eq '--git-common-dir') { return (Join-Path $global:completionRoot '.git') }
                    throw "Unexpected Git call $args"
                }
                . $ProfilePath
                $trees = Join-Path $Root '.worktrees'
                $null = [IO.Directory]::CreateDirectory((Join-Path $trees 'team[1]'))
                $null = [IO.Directory]::CreateDirectory((Join-Path $trees 'team1'))
                foreach ($inputLine in 'dev feat', 'dev status feat', 'dev sta', 'dev pr') {
                    $matches = (TabExpansion2 $inputLine $inputLine.Length).CompletionMatches
                    ($matches | ForEach-Object CompletionText | Sort-Object) -join ','
                }
                try {
                    dev 'team[1]'
                    Split-Path -Leaf $PWD.Path
                } finally {
                    Set-Location -LiteralPath $Root
                }
            }).AddArgument($profilePath).AddArgument($profileRoot)
            $result = @($session.Invoke())
            $session.HadErrors | Should -BeFalse
            $result.Count | Should -Be 5
            $result[0] | Should -BeExactly 'feature,feature-api'
            $result[1] | Should -BeExactly 'feature,feature-api'
            $result[2] | Should -BeExactly 'status'
            $result[3] | Should -BeNullOrEmpty
            $result[4] | Should -BeExactly 'team[1]'
        } finally {
            $session.Dispose()
        }
    }

    It 'ignores malformed personal state' {
        $text = (& $script:DevScript -RepoRoot $script:repo status feature-api 6>&1) -join "`n"
        $text | Should -Match 'clean'
        $text | Should -Not -Match 'Warning|workflow|pipeline'
        Get-Content (Join-Path $script:trees 'feature-api' '.workflow' 'state.json') | Should -BeExactly '{'
    }

    It 'retires pr without launching a URL or navigating to a directory named pr' {
        { & $script:DevScript -RepoRoot $script:repo pr feature } | Should -Throw '*gh pr view --web*'
        $dashboardCalls.Count | Should -Be 0
    }

    It 'omits the retired command from help and completion' {
        $text = (& $script:DevScript -RepoRoot $script:repo help 6>&1) -join "`n"
        $text | Should -Not -Match 'dev pr\b|workflow|pipeline'
        & $script:DevScript -RepoRoot $script:repo -Completions | Should -Not -Contain 'pr'
    }
    It 'keeps prefix navigation, ambiguity diagnostics and completion' {
        (& $script:DevScript -RepoRoot $script:repo feature-a) | Should -Be (Join-Path $script:trees 'feature-api')
        $text = (& $script:DevScript -RepoRoot $script:repo feat 6>&1) -join "`n"
        $text | Should -Match 'Ambiguous'
        $commands = & $script:DevScript -RepoRoot $script:repo -Completions
        foreach ($entry in 'feature', 'feature-api', 'status', 'clean', 'help', 'up', 'down', 'shell', 'sync') {
            $commands | Should -Contain $entry
        }
    }

    It 'retains the Git fallback without worktrees' {
        $text = (& $script:DevScript -RepoRoot $TestDrive 6>&1) -join "`n"
        $text | Should -Match '\+3 ahead of origin/main'
        $dashboardCalls.Count | Should -Be 0
    }

    It 'preserves rejection of retired container commands' {
        foreach ($command in 'reset', 'push') {
            { & $script:DevScript -RepoRoot $script:repo $command } | Should -Throw '*shortcut was retired*'
        }
    }
}

Describe "fallback" {
    It "works without conventions" {
        $tmpDir = Join-Path ([System.IO.Path]::GetTempPath()) "dev-bare-$(Get-Random)"
        New-Item -ItemType Directory -Path $tmpDir -Force | Out-Null
        Push-Location $tmpDir
        git init --initial-branch main 2>$null | Out-Null
        git commit --allow-empty -m 'init' 2>$null | Out-Null
        Pop-Location

        $output = Invoke-Dev -Root $tmpDir
        $text = $output -join "`n"

        # Should show branch info, not error
        $text | Should -Match 'main'
        $text | Should -Not -Match 'error'
        $text | Should -Not -Match 'not found'

        Remove-Item $tmpDir -Recurse -Force -ErrorAction SilentlyContinue
    }
}

Describe "completion" {
    BeforeAll {
        $script:repo = New-TestRepo -Worktrees @('alpha', 'beta')
    }

    AfterAll {
        Remove-TestRepo -Path $script:repo
    }

    It "completes names and subcommands" {
        $output = pwsh -NoProfile -Command "& '$script:DevScript' -RepoRoot '$($script:repo)' -Completions" 2>&1
        $text = $output -join "`n"

        # Subcommands
        $text | Should -Match 'status'
        $text | Should -Match 'clean'
        $text | Should -Match 'help'

        # Worktree names
        $text | Should -Match 'alpha'
        $text | Should -Match 'beta'
    }
}

Describe "performance" {
    It "renders under 2 seconds" {
        $repo = New-TestRepo -Worktrees @('wt1', 'wt2', 'wt3', 'wt4', 'wt5', 'wt6')

        $elapsed = Measure-Command {
            pwsh -NoProfile -Command "& '$script:DevScript' -RepoRoot '$repo'" 2>$null
        }

        $elapsed.TotalMilliseconds | Should -BeLessThan 2000

        Remove-TestRepo -Path $repo
    }
}
