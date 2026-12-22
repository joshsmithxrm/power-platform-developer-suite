# PPDS Changelog Index

From 2.0.0, PPDS.Cli, PPDS.Mcp, PPDS.Dataverse and PPDS.Migration are released together with one version. PPDS.Plugins and the VS Code extension have their own.

## Per-Package Changelogs

- [PPDS.Plugins](src/PPDS.Plugins/CHANGELOG.md) - Plugin attributes for Dataverse
- [PPDS.Dataverse](src/PPDS.Dataverse/CHANGELOG.md) - High-performance Dataverse connectivity
- [PPDS.Migration](src/PPDS.Migration/CHANGELOG.md) - Data migration library
- [PPDS.Auth](src/PPDS.Auth/CHANGELOG.md) - Not published since PPDS 2.0; the history of the published 1.x versions
- [PPDS.Cli](src/PPDS.Cli/CHANGELOG.md) - Unified CLI tool (`ppds` command)
- [PPDS.Query](src/PPDS.Query/CHANGELOG.md) - Retired in PPDS 2.0; the history of the published 1.x versions
- [PPDS.Mcp](src/PPDS.Mcp/CHANGELOG.md) - MCP server for AI assistant integration
- [PPDS.Extension](src/PPDS.Extension/CHANGELOG.md) - VS Code extension (published to the Marketplace via vsce)

## GitHub Releases

For full release notes with each version, see:
https://github.com/joshsmithxrm/power-platform-developer-suite/releases

## Versioning

This repository uses [MinVer](https://github.com/adamralph/minver) for automated versioning.
The tag prefix says what it versions:

| Tag | Example | Versions |
|---|---|---|
| `v{version}` | `v2.0.0` | PPDS.Cli, PPDS.Mcp, PPDS.Dataverse and PPDS.Migration |
| `Extension-v{version}` | `Extension-v2.0.0` | The VS Code extension |
| `Plugins-v{version}` | `Plugins-v3.1.1` | PPDS.Plugins |

1.x releases used one tag per package, such as `Cli-v1.4.2`. A pre-release has a suffix, such as `v2.0.0-rc.1`.
