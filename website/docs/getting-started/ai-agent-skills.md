---
sidebar_position: 2
title: Skills for AI agents
description: Install PPDS Skills in Claude Code or GitHub Copilot CLI
---

# Skills for AI agents

Install [PPDS Skills](https://github.com/joshsmithxrm/power-platform-developer-suite/tree/main/skills) to give your
AI coding agent guidance for Power Platform Developer Suite (PPDS). The seven
skills cover authentication and environment selection, queries, plugins,
solutions, metadata, data migration, and web resources.

The skills include command references generated from actual CLI `--help`
output and captured MCP tool names and descriptions. Static checks reject
commands and flags absent from those captures. This reduces invented syntax;
you should still review the selected environment and proposed changes before
authorizing a write.

## Prerequisites

Install the [PPDS CLI](installation.md) and either Claude Code or GitHub
Copilot CLI. Skills supply instructions; they do not install the CLI,
configure authentication, or connect an MCP server for you. The CLI works
without MCP; see the [MCP reference](../reference/mcp/index.md) if your host
needs that integration.

Each skill includes a record of the CLI and MCP inputs used to write its references. Check the installed CLI's `--help` if your tools differ.

## Claude Code

Add the PPDS catalog and install its plugin:

```bash
claude plugin marketplace add joshsmithxrm/power-platform-developer-suite
claude plugin install ppds@ppds-skills
```

In a session, `/plugin marketplace add` and `/plugin install` do the same. See Claude Code's
[plugin installation guide](https://code.claude.com/docs/en/discover-plugins)
for install scopes and updates.

## GitHub Copilot CLI

```bash
copilot plugin marketplace add joshsmithxrm/power-platform-developer-suite
copilot plugin install ppds@ppds-skills
```

Run `copilot skill list` and confirm that all seven `ppds-*` skills appear. If a session was
already open, run `/skills reload` there.

## Update from the old repository

Versions up to 0.1.2 came from `joshsmithxrm/ppds-skills` and describe PPDS 1.x. That
repository gets no more updates.

- **Claude Code:** run the first command above, then `claude plugin update ppds@ppds-skills`.
  You don't need to uninstall anything.
- **GitHub Copilot CLI, with the plugin:** run `copilot plugin uninstall ppds@ppds-skills` and
  `copilot plugin marketplace remove ppds-skills`, then the two commands above.
- **Copied folders:** delete the seven `ppds-*` folders from `~/.copilot/skills/` or
  `~/.claude/skills/`, then install the plugin. Otherwise your agent can keep using the old copy.

## Other agents

Copy the seven folders in
[`skills/skills`](https://github.com/joshsmithxrm/power-platform-developer-suite/tree/main/skills/skills)
to the place where your agent looks for skills, such as `.agents/skills/` in your project. Keep
every folder's `SKILL.md` and `references/` together, and copy all seven: they refer to one
another. `main` can be ahead of the version that the commands above install.

## Check the installation

Ask your agent: **"Use PPDS core guidance to explain how I select a Dataverse
environment. Do not authenticate or change any records."** It should load
the core skill and refer to PPDS commands. This checks discovery without
requiring a live environment.

When you are ready to connect, follow the [authentication guide](../guides/authentication.md).
For skill corrections and reference updates, edit
[`skills/` in the product repository](https://github.com/joshsmithxrm/power-platform-developer-suite/tree/main/skills)
and open a pull request against `main`.
