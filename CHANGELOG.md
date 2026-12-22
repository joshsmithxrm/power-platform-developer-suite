# PPDS Changelog Index

This repository contains multiple packages with independent release cycles.

## Per-Package Changelogs

- [PPDS.Plugins](src/PPDS.Plugins/CHANGELOG.md) - Plugin attributes for Dataverse
- [PPDS.Dataverse](src/PPDS.Dataverse/CHANGELOG.md) - High-performance Dataverse connectivity
- [PPDS.Migration](src/PPDS.Migration/CHANGELOG.md) - Data migration library
- [PPDS.Auth](src/PPDS.Auth/CHANGELOG.md) - Authentication profiles and credentials
- [PPDS.Cli](src/PPDS.Cli/CHANGELOG.md) - Unified CLI tool (`ppds` command)
- [PPDS.Query](src/PPDS.Query/CHANGELOG.md) - Retired in PPDS 2.0; the history of the published 1.x versions
- [PPDS.Mcp](src/PPDS.Mcp/CHANGELOG.md) - MCP server for AI assistant integration
- [PPDS.Extension](src/PPDS.Extension/CHANGELOG.md) - VS Code extension (published to the Marketplace via vsce)

## GitHub Releases

For full release notes with each version, see:
https://github.com/joshsmithxrm/power-platform-developer-suite/releases

## Versioning

This repository uses [MinVer](https://github.com/adamralph/minver) for automated versioning.
Each package has its own tag prefix:

| Package | Tag Format | Example |
|---------|------------|---------|
| PPDS.Plugins | `Plugins-v{version}` | `Plugins-v3.0.0` |
| PPDS.Dataverse | `Dataverse-v{version}` | `Dataverse-v1.0.0` |
| PPDS.Migration | `Migration-v{version}` | `Migration-v1.0.0` |
| PPDS.Auth | `Auth-v{version}` | `Auth-v1.0.0` |
| PPDS.Cli | `Cli-v{version}` | `Cli-v1.0.0` |
| PPDS.Query (retired) | `Query-v{version}` | `Query-v1.0.0` |
| PPDS.Mcp | `Mcp-v{version}` | `Mcp-v1.0.0` |
| PPDS.Extension | `Extension-v{version}` | `Extension-v1.2.0` |

Pre-release versions follow SemVer:
- Alpha: `Dataverse-v1.0.0-alpha.1`
- Beta: `Dataverse-v1.0.0-beta.1`
- Release Candidate: `Dataverse-v1.0.0-rc.1`
