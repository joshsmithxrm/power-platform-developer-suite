# Power Platform Developer Suite

![PPDS. One Power Platform toolkit for you and your AI agent.](website/static/img/ppds-banner.png)

**Power Platform Developer Suite (PPDS)** gives developers and AI agents tools to query Microsoft Dataverse, investigate plug-in failures, and move data between environments. Explore a problem in VS Code, repeat the work from a terminal, or embed it in a C# application.

[Install PPDS for VS Code](https://marketplace.visualstudio.com/items?itemName=JoshSmithXRM.power-platform-developer-suite) · [Read the docs](https://joshsmithxrm.github.io/power-platform-developer-suite/) · [Use PPDS with an AI agent](https://joshsmithxrm.github.io/power-platform-developer-suite/docs/getting-started/ai-agent-skills)

[![Build](https://github.com/joshsmithxrm/power-platform-developer-suite/actions/workflows/build.yml/badge.svg)](https://github.com/joshsmithxrm/power-platform-developer-suite/actions/workflows/build.yml)
[![License: MIT](https://img.shields.io/badge/license-MIT-486337)](LICENSE)

> [!NOTE]
> **Coming from PPDS 1.x?** Read the [upgrade guide](website/docs/guides/upgrade-to-2.0.md) first. For the source and guides of 1.x, use the [Extension-v1.6.3](https://github.com/joshsmithxrm/power-platform-developer-suite/tree/Extension-v1.6.3) or [Cli-v1.4.3](https://github.com/joshsmithxrm/power-platform-developer-suite/tree/Cli-v1.4.3) tag.

> [!WARNING]
> **Using PPDS 1.x? Update to 2.0.** SQL in 1.x can return or change the wrong rows, deleting plug-in traces can remove more than you asked for, and a profiles file that 1.x cannot read is deleted. All three are fixed in 2.0.0. Read the notices about [SQL](website/docs/reference/releases/data-correctness-1x.md), [plug-in traces](website/docs/reference/releases/trace-deletion-1x.md) and [saved profiles](website/docs/reference/releases/saved-profiles-1x.md).

> [!WARNING]
> **Did you use PPDS before 2.1.0? Update and check your data.** Some commands and panels could change something other than what you chose, or import, load or export wrong data, and still report success. [Read the notice](website/docs/reference/releases/data-correctness-2.0.md), which says what to check.

> [!WARNING]
> **Did you use `ppds data import` before 2.0.2?** With a user mapping, it can replace the user in a column of an existing record, such as a reviewer, with the user who ran the import. Update to 2.0.2 and [read the notice](website/docs/reference/releases/user-columns-import.md), which says what to check.

> [!WARNING]
> **Did you ever use an environment address that starts with `http://`?** Before 2.0.2, this could expose the access token or the client secret. Update, create a new secret and delete the old one: [read the notice](website/docs/reference/releases/http-addresses.md). **Did you ever run `ppds webresources push` on a folder that someone else prepared?** It could upload a text file from outside that folder: [read the notice](website/docs/reference/releases/webresources-push-outside-folder.md).

> [!WARNING]
> **Did you ever run `ppds webresources pull` in a folder that someone else prepared?** Before 2.1.1, it could overwrite a file elsewhere on your computer, and so run code. Update to 2.1.1 from your home folder and [read the notice](website/docs/reference/releases/webresources-pull-outside-folder.md).

> [!WARNING]
> **Did you ever run `ppds version --update` or `ppds logs dump` in a folder that someone else prepared?** Before 2.1.0, code from that folder could run. Update to 2.1.0 from your home folder and [read the notice](website/docs/reference/releases/dotnet-current-folder.md).

## Choose your starting point

| I want to… | Start with |
| --- | --- |
| Query records or inspect a failing plug-in in my editor | [PPDS for VS Code](https://marketplace.visualstudio.com/items?itemName=JoshSmithXRM.power-platform-developer-suite) for notebooks, traces, and registration |
| Repeat an operation from a terminal or pipeline | [PPDS CLI](https://joshsmithxrm.github.io/power-platform-developer-suite/docs/reference/cli), the `ppds` command |
| Give my agent tools to inspect an environment | [PPDS MCP](https://joshsmithxrm.github.io/power-platform-developer-suite/docs/reference/mcp), the Model Context Protocol server (`ppds-mcp-server`) |
| Let my agent work with the CLI | [Use PPDS with an AI agent](https://joshsmithxrm.github.io/power-platform-developer-suite/docs/getting-started/ai-agent-skills). PPDS Skills 0.1.2 and earlier are for PPDS 1.x |
| Use pooled connections, bulk operations, or migration in C# | [PPDS .NET SDK](https://joshsmithxrm.github.io/power-platform-developer-suite/docs/reference/libraries), available as NuGet libraries |

## Quick start

To try PPDS in a terminal, install the CLI and sign in to an environment where you can read accounts. Replace the example URL in both commands with your own Dataverse URL.

```sh
dotnet tool install --global PPDS.Cli
ppds auth create --environment https://yourorg.crm.dynamics.com
ppds query sql "SELECT TOP 1 name, accountid FROM account" --environment https://yourorg.crm.dynamics.com
```

A successful read returns up to one account visible to your identity. In VS Code you can run the same SQL in a PPDS notebook using the bundled daemon. [Authentication guide](https://joshsmithxrm.github.io/power-platform-developer-suite/docs/guides/authentication) · [CLI installation and runtime support](docs/maintainers/RELEASE.md#distributed-native-runtime)

## NuGet libraries

| Package | Use it for |
| --- | --- |
| [PPDS.Dataverse](https://www.nuget.org/packages/PPDS.Dataverse/) | Connection pooling and bulk operations |
| [PPDS.Migration](https://www.nuget.org/packages/PPDS.Migration/) | Schema-driven data migration |
| [PPDS.Plugins](https://www.nuget.org/packages/PPDS.Plugins/) | Declarative plug-in registration attributes |

## Related projects

[CI/CD templates](https://github.com/joshsmithxrm/ppds-alm) · [Reference implementation](https://github.com/joshsmithxrm/ppds-demo) · [Move from PPDS.Tools to the CLI](website/docs/guides/migrate-from-ppds-tools.md) · [Release history](CHANGELOG.md)

## Contributing

Start with the [contributor guide](CONTRIBUTING.md). Website and skill changes live alongside the product code. See [website authoring](website/README.md), [PPDS Skills source](skills/README.md), [brand assets and product language](docs/BRAND.md), [distribution boundaries](docs/CROSS-REPO.md), and [versioning](docs/VERSIONING.md).

## License

PPDS uses the [MIT license](LICENSE). See [third-party notices](THIRD_PARTY_NOTICES.md) for component licenses and attribution.
