# Power Platform Developer Suite

![PPDS. One Power Platform toolkit for you and your AI agent.](website/static/img/ppds-banner.png)

**Power Platform Developer Suite (PPDS)** gives developers and AI agents tools to query Microsoft Dataverse, investigate plug-in failures, and move data between environments. Explore a problem in VS Code, repeat the work from a terminal, or embed it in a C# application.

[Install PPDS for VS Code](https://marketplace.visualstudio.com/items?itemName=JoshSmithXRM.power-platform-developer-suite) · [Read the docs](https://joshsmithxrm.github.io/ppds-docs/) · [Set up an AI agent](https://joshsmithxrm.github.io/ppds-docs/docs/getting-started/ai-agent-skills)

[![Build](https://github.com/joshsmithxrm/power-platform-developer-suite/actions/workflows/build.yml/badge.svg)](https://github.com/joshsmithxrm/power-platform-developer-suite/actions/workflows/build.yml)
[![License: MIT](https://img.shields.io/badge/license-MIT-486337)](LICENSE)

> [!NOTE]
> **Coming from PPDS 1.x?** Read the [upgrade guide](website/docs/guides/upgrade-to-2.0.md) first. For the source and guides of 1.x, use the [Extension-v1.6.3](https://github.com/joshsmithxrm/power-platform-developer-suite/tree/Extension-v1.6.3) or [Cli-v1.4.3](https://github.com/joshsmithxrm/power-platform-developer-suite/tree/Cli-v1.4.3) tag.

> [!WARNING]
> **Data-correctness notice: SQL in PPDS 1.x.** SQL run through PPDS can return rows the statement did not ask for, and an UPDATE or DELETE can change rows the WHERE clause did not select. This affects PPDS CLI 1.4.3 and earlier, the VS Code extension 1.6.3 and earlier, the MCP server 1.2.2 and earlier, and PPDS.Query 1.0.2 and earlier. PPDS 2.0 fixes it, and there is no fixed 1.x version. Do not run SQL INSERT, UPDATE, DELETE or MERGE with these versions. [Read the full notice](https://github.com/joshsmithxrm/power-platform-developer-suite/issues/1678#issuecomment-7927497135).
>
> **Notice: plug-in trace deletion in PPDS.Mcp 1.x.** If you use PPDS.Mcp 1.2.2 or earlier, start it with `--read-only`, or turn off `ppds_plugin_traces_delete` in your MCP client. This tool can delete more plug-in traces than the call asks for, in some cases every trace in the environment. The PPDS CLI and the VS Code extension can also delete too many when they delete by age, and "Delete selected" in the extension can delete another trace than the one shown. Only trace logs are lost. PPDS 2.0 fixes this. [Read the full notice](website/docs/reference/releases/trace-deletion-1x.md).

## Choose your starting point

| I want to… | Start with |
| --- | --- |
| Query records or inspect a failing plug-in in my editor | [PPDS for VS Code](https://marketplace.visualstudio.com/items?itemName=JoshSmithXRM.power-platform-developer-suite) for notebooks, traces, and registration |
| Repeat an operation from a terminal or pipeline | [PPDS CLI](https://joshsmithxrm.github.io/ppds-docs/docs/reference/cli), the `ppds` command |
| Give my agent tools to inspect an environment | [PPDS MCP](https://joshsmithxrm.github.io/ppds-docs/docs/reference/mcp), the Model Context Protocol server (`ppds-mcp-server`) |
| Teach my agent how to use the CLI or MCP | [PPDS Skills](https://joshsmithxrm.github.io/ppds-docs/docs/getting-started/ai-agent-skills), installable workflow instructions |
| Use pooled connections, bulk operations, or migration in C# | [PPDS .NET SDK](https://joshsmithxrm.github.io/ppds-docs/docs/reference/libraries), available as NuGet libraries |

## Quick start

To try PPDS in a terminal, install the CLI and sign in to an environment where you can read accounts. Replace the example URL in both commands with your own Dataverse URL.

```sh
dotnet tool install --global PPDS.Cli
ppds auth create --environment https://yourorg.crm.dynamics.com
ppds query sql "SELECT TOP 1 name, accountid FROM account" --environment https://yourorg.crm.dynamics.com
```

A successful read returns up to one account visible to your identity. In VS Code you can run the same SQL in a PPDS notebook using the bundled daemon. [Authentication guide](https://joshsmithxrm.github.io/ppds-docs/docs/guides/authentication) · [CLI installation and runtime support](docs/maintainers/RELEASE.md#distributed-native-runtime)

## NuGet libraries

| Package | Use it for |
| --- | --- |
| [PPDS.Dataverse](https://www.nuget.org/packages/PPDS.Dataverse/) | Connection pooling and bulk operations |
| [PPDS.Migration](https://www.nuget.org/packages/PPDS.Migration/) | Schema-driven data migration |
| [PPDS.Plugins](https://www.nuget.org/packages/PPDS.Plugins/) | Declarative plug-in registration attributes |

## Related projects

[CI/CD templates](https://github.com/joshsmithxrm/ppds-alm) · [Reference implementation](https://github.com/joshsmithxrm/ppds-demo) · [Move from PPDS.Tools to the CLI](website/docs/guides/migrate-from-ppds-tools.md) · [Release history](docs/whats-new-v1.md)

## Contributing

Start with the [contributor guide](CONTRIBUTING.md). Website and skill changes live alongside the product code. See [website authoring](website/README.md), [PPDS Skills source](skills/README.md), [brand assets and product language](docs/BRAND.md), [distribution boundaries](docs/CROSS-REPO.md), and [versioning](docs/VERSIONING.md).

## License

PPDS uses the [MIT license](LICENSE). See [third-party notices](THIRD_PARTY_NOTICES.md) for component licenses and attribution.
