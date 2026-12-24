# PPDS Skills

[![License: MIT](https://img.shields.io/badge/License-MIT-yellow.svg)](https://opensource.org/licenses/MIT)
[![Agent Skills](https://img.shields.io/badge/Agent%20Skills-Claude%20Code%20%7C%20Copilot%20CLI-8A2BE2)](https://agentskills.io)
[![Docs](https://img.shields.io/badge/docs-ppds--docs-blue)](https://joshsmithxrm.github.io/ppds-docs/)

PPDS Skills teaches coding agents to use the [Power Platform Developer
Suite](https://github.com/joshsmithxrm/power-platform-developer-suite)
CLI and MCP server with Microsoft Dataverse. Each `SKILL.md` describes
workflows and safety rules. The reference tables come directly from
captured `ppds <command> --help` output.

[Contribute changes](CONTRIBUTING.md) under `skills/` in the product
repository. The skills are installed from there too. The old repository,
[joshsmithxrm/ppds-skills](https://github.com/joshsmithxrm/ppds-skills),
stays at **0.1.2**, which describes PPDS 1.x.

The package contains Markdown and reference files.

How prompts and results are processed depends on the agent host you choose.

## The skills

| Skill | Covers |
|-------|--------|
| `ppds-core` | Install, auth profiles (browser / device code / service principal / managed identity / federated), environment selection, **the safety model** (environment types, dry-run-first, multi-environment confirmation), the read-only MCP server, error/exit-code interpretation, CLI↔MCP routing |
| `ppds-query` | One read-only SQL SELECT that Dataverse runs itself (joins, subqueries, aggregates, window functions), FetchXML, history |
| `ppds-plugins` | Declarative plugin registration (attributes → extract → diff → deploy), Custom APIs, plugin trace debugging recipe (list/get/timeline) |
| `ppds-solutions-alm` | Solution export/import, import jobs, environment variables, connection references, deployment settings |
| `ppds-metadata` | Browse + author tables, columns, relationships, keys, choices; schema compare; views and forms |
| `ppds-data` | Schema-driven bulk export/import/copy, CSV load, bulk update/delete/truncate, user mapping |
| `ppds-webresources` | Pull/edit/push/publish loop with conflict detection |

The flag tables were captured from the published CLI **2.0.0-rc.1** and MCP
**2.0.0-rc.1** packages, release commit `e848c371410b193e5bfe119f21315d25d09d1ae5`
(257 CLI command nodes, 15 MCP tools). The exact versions are in each skill's
frontmatter and enforced by the eval suite.
[Capture provenance](skills/ppds-core/references/candidate-provenance.json)
records public package URLs, package and installed binary hashes, the verified
source commit, and the isolated offline recapture procedure.

## Prerequisite

```bash
dotnet tool install -g PPDS.Cli    # the `ppds` CLI
dotnet tool install -g PPDS.Mcp    # optional: `ppds-mcp-server`
```

Update later with `dotnet tool update -g PPDS.Cli`. These commands install the
published tools. Prefer the installed tool's live `--help` when versions differ.

## Install — Claude Code

```bash
claude plugin marketplace add joshsmithxrm/power-platform-developer-suite
claude plugin install ppds@ppds-skills
```

In a session, `/plugin marketplace add` and `/plugin install` do the same.

**You have the skills from `joshsmithxrm/ppds-skills`?** Run the first command, then
`claude plugin update ppds@ppds-skills`. You don't need to uninstall anything. If you
copied the folders into `~/.claude/skills/`, delete the seven `ppds-*` folders there first.

To remove the skills: `claude plugin uninstall ppds@ppds-skills`, then
`claude plugin marketplace remove ppds-skills`.

## Install — GitHub Copilot CLI

```bash
copilot plugin marketplace add joshsmithxrm/power-platform-developer-suite
copilot plugin install ppds@ppds-skills
```

`copilot skill list` then shows the seven `ppds-*` skills. If you copied the folders into
`~/.copilot/skills/` before, delete the seven `ppds-*` folders there first: Copilot uses
the first skill it finds with a name.

## Install — other agents

Copy the skill folders to where your agent looks for them, such as `.agents/skills/` in
your project. `main` can be ahead of the version that the commands above install.

```bash
git clone https://github.com/joshsmithxrm/power-platform-developer-suite
mkdir -p <your-project>/.agents/skills
cp -r power-platform-developer-suite/skills/skills/* <your-project>/.agents/skills/
```

Copy all seven folders, including their `references/` files. The core skill
contains the capture provenance, so it remains available after a copy-only
installation; the other skills refer to core and to one another by name.

## Smoke test

1. Create an auth profile once: `ppds auth create`
2. Ask your agent: **"List my Dataverse environments."**

The agent should load `ppds-core` and run `ppds env list` or the
`ppds_env_list` MCP tool. Follow up with "How many accounts are in
this environment?" and it should route to
`ppds query sql` with a `COUNT(*)`.

## Verification

Run the [offline checks](CONTRIBUTING.md#check-the-package-offline) to validate
commands and flags against the committed captures, check the marketplace
manifests and test the scenario harness. [Behavioral evaluations](evals/live/README.md)
use a separate, optional billed model run.

## Conventions

- Frontmatter: `name` (= directory), `description` with a "Use when …"
  trigger clause (≤1024 chars), `license`, and
  `metadata.ppds_cli_version_tested` / `metadata.ppds_mcp_version_tested`.
- `SKILL.md` body ≤150 lines; depth goes to `references/` (loaded on demand).
- Every non-cross-cutting skill ends with a `## Skill boundaries` routing
  table; every skill states CLI↔MCP routing.
- Versioning: semver in `.claude-plugin/plugin.json` +
  `.claude-plugin/marketplace.json` (kept equal by the eval suite). MAJOR =
  skill renames/removals; MINOR = new skills or capabilities; PATCH = fixes.

## Related projects

| Project | Description |
|---------|-------------|
| [power-platform-developer-suite](https://github.com/joshsmithxrm/power-platform-developer-suite) | The PPDS CLI, MCP server, VS Code extension, and NuGet libraries these skills drive |
| [ppds-docs](https://joshsmithxrm.github.io/ppds-docs/) | PPDS documentation site |
| [VS Code extension](https://marketplace.visualstudio.com/items?itemName=JoshSmithXRM.power-platform-developer-suite) | PPDS in the editor — profiles, solutions browser, `.ppdsnb` notebooks |

## Contributing

See [CONTRIBUTING.md](CONTRIBUTING.md) for how the captured-help layer and
reference tables are regenerated, how to run the evals, and the release
process. By participating you agree to the
[Code of Conduct](https://github.com/joshsmithxrm/power-platform-developer-suite/blob/main/CODE_OF_CONDUCT.md).
Use the [security policy](https://github.com/joshsmithxrm/power-platform-developer-suite/blob/main/SECURITY.md)
for private reports.

## Trademarks

This is an independent, community project and is not affiliated with, endorsed
by, or sponsored by Microsoft, Anthropic, or GitHub. Microsoft, Dataverse,
Power Platform, Power Apps, Power Automate, and Dynamics 365 are trademarks of
Microsoft Corporation. Claude and Anthropic are trademarks of Anthropic, PBC.
GitHub and GitHub Copilot are trademarks of GitHub, Inc. All third-party marks
are used nominatively to identify the products this package interoperates with;
their use does not imply endorsement.

## License

MIT — matching PPDS itself. See [LICENSE](LICENSE).
