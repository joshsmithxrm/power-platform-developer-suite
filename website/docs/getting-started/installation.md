---
sidebar_position: 1
title: Installation
description: Install the PPDS CLI and libraries
---

# Installation

Choose the tool you need. [PPDS for VS Code](https://marketplace.visualstudio.com/items?itemName=JoshSmithXRM.power-platform-developer-suite) includes its own daemon. For a terminal or pipeline, install the CLI below.

## Prerequisites

- A compatible [.NET SDK](https://dotnet.microsoft.com/download) for the standalone CLI or library you choose. Check the [CLI package requirements](https://www.nuget.org/packages/PPDS.Cli).
- A Microsoft Power Platform environment

## CLI Installation

Install the CLI as a global .NET tool:

```bash
dotnet tool install --global PPDS.Cli
```

Verify the installation:

```bash
ppds --version
```

### Update the CLI

```bash
dotnet tool update --global PPDS.Cli
```

### Uninstall

```bash
dotnet tool uninstall --global PPDS.Cli
```

## Libraries

Add PPDS libraries to your .NET project based on your needs:

### Plugin Development

```bash
dotnet add package PPDS.Plugins
```

Provides `PluginStep` and `PluginImage` attributes for declarative plugin registration.

### Data Migration

```bash
dotnet add package PPDS.Migration
```

High-performance data export/import with parallel processing and CMT compatibility.

### Dataverse Connectivity

```bash
dotnet add package PPDS.Dataverse
```

Connection pooling, bulk operations, and resilience for Dataverse.

### Signing in

PPDS.Dataverse signs in by itself, with a client secret, a certificate or OAuth. You need no other package. For a managed identity and other ways, [get the token yourself](../guides/authentication.md#sign-in-from-c).

PPDS.Auth is no longer published. Version 1.1.2 is the last one and stays on NuGet, without further fixes once PPDS 2.0 is out. If you use it, set the sign-in on the `DataverseConnection` of PPDS.Dataverse instead.

### Package References

Use the package feed for current package versions and supported frameworks. When deploying plug-ins, check the [plug-in package guidance](../guides/plugin-packages.md) for the deployment target.

## Next Steps

- [Install skills for AI agents](ai-agent-skills.md) for Claude Code or GitHub Copilot CLI
- [Configure authentication](/docs/guides/authentication) to connect to your environment
- [Explore the CLI commands](/docs/reference/cli)
- [Learn the libraries](/docs/reference/libraries)
