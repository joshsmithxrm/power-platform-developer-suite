@AGENTS.md

## Claude Code notes

- See [CONTRIBUTING.md](CONTRIBUTING.md) for the shared contribution and verification requirements.
- The Bash tool runs Git Bash, not PowerShell: do not call PowerShell cmdlets (`Test-Path`, `Get-ChildItem` and so on) or embed backslash paths in inline `python -c` strings; see `.claude/WORKFLOW.md` "Bash Tool Portability".
