---
sidebar_position: 5
title: How PPDS fits together
description: Follow a request from your editor, terminal, AI agent, or C# application to Microsoft Dataverse.
---

import useBaseUrl from '@docusaurus/useBaseUrl';

# How PPDS fits together

PPDS gives developers and AI agents tools to inspect and change Dataverse. Start where you work. A developer can investigate in a notebook, give an agent the same environment to inspect, and check its findings with a separate read.

## Architecture {#architecture-layers}

<svg className="architecture-flow" viewBox="0 155 1672 786" role="img" aria-labelledby="ppds-flow-title">
  <title id="ppds-flow-title">Paths from VS Code, terminals, agents, and .NET applications to Dataverse. Each path is described below.</title>
  <image href={useBaseUrl('/img/ppds-architecture.png')} width="1672" height="941" />
</svg>

## Choose how to connect {#when-to-use-each-layer}

### From your editor or terminal {#cli-tool-dotnet-tool-install}

**PPDS for VS Code** sends requests to its bundled daemon over a local RPC connection. **PPDS CLI** exposes operations to a terminal, script, or CI job. The application services resolve the identity and environment and check the scope and protection for the operation. Record queries use FetchXML or native read-only SQL. Metadata Browser uses Dataverse SDK metadata requests to inspect tables and columns. Changes go through the Dataverse SDK or Web API.

[Run a query from either tool](../getting-started/first-query.md)

### From an AI agent

**PPDS Skills** teach an agent how to approach a task. The agent can run PPDS CLI commands or call the tools exposed by **PPDS MCP**. Skills provide instructions. CLI and MCP perform operations. Check the acting identity and target environment before delegating a change. Afterward, read the affected state independently to verify the result.

[Set up PPDS Skills](../getting-started/ai-agent-skills.md) · [Explore MCP tools](../reference/mcp/index.md)

### From a .NET app or Azure Function {#library-nuget-package-reference}

Use the **PPDS .NET SDK** directly for connection pooling and bulk operations. Add migration and mapping when you need them. Your application owns authorization and verification for calls it makes directly.

[Choose a .NET library](../reference/libraries/index.md)

## Choose a starting point {#decision-matrix}

| If you want to… | Start here |
| --- | --- |
| Explore records and save a repeatable investigation | [VS Code notebook](../getting-started/first-query.md#in-vs-code) |
| Run the same operation in a shell or pipeline | [PPDS CLI](../reference/cli/index.md) |
| Give an agent access to specific Dataverse operations | [PPDS MCP](../reference/mcp/index.md) |
| Embed Dataverse operations in C# | [PPDS .NET SDK](../reference/libraries/index.md) |

## Check compatibility {#version-coordination}

Use the [release notes](../reference/releases/maintenance-2026-10.md) for historical package combinations and the [installation guide](../getting-started/installation.md) for the package feeds.
