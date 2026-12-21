<#
.SYNOPSIS
    Optional PowerShell shortcut for the dashboard in this checkout.
.DESCRIPTION
    Dot-source this file from a trusted checkout. Keep it beside dev.ps1.
    Use the direct container launcher when working in a different checkout.
.EXAMPLE
    . ./scripts/dev-profile.ps1
#>

#region dev (Git worktree dashboard)
function _Resolve-DevScriptContext {
    # Never search a personal directory or switch to another checkout's script.
    $devScript = Join-Path $PSScriptRoot 'dev.ps1'
    if (-not (Test-Path -LiteralPath $devScript -PathType Leaf)) {
        return @{ Error = 'Keep the profile helper beside dev.ps1 in a trusted checkout.' }
    }
    return @{ DevScript = $devScript }
}

function dev {
    $context = _Resolve-DevScriptContext
    if ($context.Error) {
        Write-Host "  $($context.Error)" -ForegroundColor Red
        return
    }

    # Keep interactive input and output connected to the terminal.
    if ($args.Count -and $args[0] -in @('up', 'shell', 'sync', 'down')) {
        & $context.DevScript @args
        return
    }
    # Capture only the dashboard's navigation result.
    $result = & $context.DevScript @args
    if ($result -and (Test-Path -LiteralPath $result -ErrorAction SilentlyContinue)) {
        Set-Location -LiteralPath $result
    }
}

# dev forwards unbound arguments, so completion receives the native three arguments.
Register-ArgumentCompleter -Native -CommandName dev -ScriptBlock {
    param($wordToComplete, $commandAst, $cursorPosition)

    $context = _Resolve-DevScriptContext
    if ($context.Error) { return }

    & $context.DevScript -Completions 2>$null |
        Where-Object { $_.StartsWith($wordToComplete, [StringComparison]::OrdinalIgnoreCase) } |
        ForEach-Object {
            $value = if ($_ -match '^[a-zA-Z0-9_][a-zA-Z0-9_.-]*$') { $_ } else {
                "'" + [System.Management.Automation.Language.CodeGeneration]::EscapeSingleQuotedStringContent($_) + "'"
            }
            [System.Management.Automation.CompletionResult]::new($value, $_, 'ParameterValue', $_)
        }
}
#endregion
