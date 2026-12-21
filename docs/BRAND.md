# PPDS brand and product language

**Power Platform Developer Suite (PPDS)** is a toolkit for developers and AI agents working with Microsoft Dataverse. The shared banner line is **One Power Platform toolkit for you and your AI agent.**

## Write for the place people found us

| Surface | First question to answer | Next action |
| --- | --- | --- |
| Repository README | What can I do with the toolkit, and where should I start? | Open the extension, CLI, agent setup, or SDK reference. |
| VS Code Marketplace | What can I do in my editor immediately after installation? | Select an environment and run one read-only notebook query. Link to the public docs near the opening and from the native homepage field. |
| Docs homepage | How do I finish my first task? | Offer a walkthrough and a direct route to the reference. |

Use the product name and real tasks in selectable text, including when there is a banner. Name the environment and tool when describing a workflow. Keep version details in release or compatibility guidance when they affect the instructions. Use plain links for actions. Marketplace supplies installs, ratings and version history. Build status and license are useful on GitHub.

## Product names

| Name in prose | What it means |
| --- | --- |
| PPDS for VS Code | Editor extension with notebooks and Dataverse panels. It includes a local CLI daemon. |
| PPDS CLI | Command-line tool. Use `ppds` for the executable and `PPDS.Cli` for the .NET tool package. |
| PPDS MCP | Companion Model Context Protocol server. The executable is `ppds-mcp-server`. The agent host needs a configured connection. |
| PPDS Skills | Workflow instructions for agents using the CLI or MCP. A skill does not establish a connection. |
| PPDS .NET SDK | The family of NuGet libraries. Name the actual package when giving installation instructions. |

## Duplex identity

Use the stepped double-P symbol at small sizes and the custom PPDS lettering in banners. Keep the lettering as vector artwork. Microsoft Power Platform and Microsoft Dataverse name the products PPDS works with. Use the Duplex mark for PPDS itself.

| Role | Color or asset |
| --- | --- |
| Sage mark and dark-theme links | `#A7BD91` |
| Charcoal canvas and Marketplace header | `#171922` |
| Raised dark surface | `#232735` |
| Light lettering on charcoal | `#D5D6D2` |
| Link on light backgrounds | `#486337` |

[Symbol](../website/static/img/ppds-logo.svg) · [Wordmark](../website/static/img/ppds-wordmark.svg) · [Docs color tokens](../website/src/css/custom.css)

| Use | Source and export |
| --- | --- |
| Docs and GitHub banner | [Editable SVG](../website/static/img/ppds-banner.svg) · [1440 × 400 PNG](../website/static/img/ppds-banner.png) |
| Social preview | [1280 × 640 PNG](../website/static/img/ppds-social-card.png) |
| Marketplace tile | [SVG](../src/PPDS.Extension/images/icon.svg) · [256 × 256 PNG](../src/PPDS.Extension/images/icon.png) |
| Marketplace overview | [SVG](../src/PPDS.Extension/media/marketplace-overview.svg) · [1200 × 300 PNG](../src/PPDS.Extension/media/marketplace-overview.png) |
| VS Code activity bar | [Monochrome SVG](../src/PPDS.Extension/images/activity-bar-icon.svg), drawn on a 24 × 24 grid for the host to tint |

For a future extension UI pass, use VS Code theme tokens in panels and webviews. Review the mark in light, dark and high-contrast themes. Preserve the meaning of environment and warning colors. Reserve brand artwork for places that identify PPDS.
