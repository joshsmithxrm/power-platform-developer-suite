# Cross-Repo Conventions

Edit the [website](../website/README.md) and [skills](../skills/CONTRIBUTING.md)
on `develop` here. Include related changes in the same product pull request.
Keep engineering guides in `docs/`. The public site and marketplace continue to
use their existing repositories. Merging into `develop` publishes neither.

| Repository | Purpose | Consumes from the main repo |
|------------|---------|-----------------------------|
| `power-platform-developer-suite` | CLI, TUI, VS Code extension, MCP server, NuGet libraries, website and agent skills | n/a |
| `ppds-docs` | [Published site](https://joshsmithxrm.github.io/ppds-docs/) | Reviewed site from `website/` plus verified generated reference |
| `ppds-skills` | [Marketplace and clone installs](https://github.com/joshsmithxrm/ppds-skills) | Reviewed package from `skills/` with help captured from released tools |
| `ppds-alm` | Reusable CI/CD workflow templates for Power Platform ALM | The published `PPDS.Cli` tool, which its workflows run |
| `ppds-tools` | PowerShell module (`PPDS.Tools`) for plugin deployment and data migration | The published `PPDS.Cli` tool, which its cmdlets wrap |
| `ppds-demo` | Reference Dataverse solution that shows the extension and ecosystem in use | The `PPDS.Plugins` NuGet package and the published tools |

## Verify a distribution snapshot

Record the reviewed product commit and the current destination commit. Run
these commands from the product root in a clean checkout at that revision.
Use new output paths. Git archives contain tracked files only, including
dotfiles, and strip the authoring prefix.

```sh
revision=$(git rev-parse --verify HEAD)
git archive --format=zip --output=../ppds-site-$revision.zip "$revision:website"
git archive --format=zip --output=../ppds-skills-$revision.zip "$revision:skills"
```

Extract each archive to a separate empty directory. Run the website checks
in the directory containing `package.json` and the [skill checks](../skills/CONTRIBUTING.md)
beside `.claude-plugin/`. Verify the site base path `/ppds-docs/`, existing deep
links and redirects. Verify `ppds@ppds-skills` loads from `./` and cloning
still exposes `skills/*/SKILL.md`. Test actual installs and upgrades against
the candidate before release. Static checks alone cannot establish this.

## Distribution and rollback

1. Compare each extracted tree to the last distributed tree. Reconcile any
   intervening fixes and open contributions in the product first. Keep their
   attribution. Preserve destination history, settings, policies, automation
   and unowned files. Review deletions explicitly, including obsolete pages.
2. For Docs, change generator inputs here and never hand-edit generated
   pages. The [docs release workflow](../.github/workflows/docs-release.yml)
   proposes generated reference and an API rollover. It does **not** export
   guides or prove parity with shipped binaries. Review the authored site
   and the generated reference together in one distribution change. Reconcile
   stale paths, index pages and provenance before building the final preview.
   The distribution workflows at import used Node 20. Before transferring the
   site, align both the preview and deployment runners with the site's Node 26
   pin in a separately reviewed companion change. Verify the preview builds
   there before any deployment.
   Follow the [release runbook](runbooks/docs-release.md). For 2.0 verify
   the reference against published packages before the Pages deployment.
3. For Skills, refresh captures and generated tables against published
   CLI and MCP versions. Check the plugin version, marketplace version and
   changelog together. Keep independent package versions.
4. Distribution needs separate maintainer approval. Record the source and
   destination revisions, checks and previous known-good release in each
   distribution PR. Recheck both revisions before merge. To recover, revert
   the distribution change through review and verify the previous site or
   skill package. Preserve released tags and published history.

## Import history

- [Website source and contributors](https://github.com/joshsmithxrm/ppds-docs/tree/809b490f8bc62489b3d0dcf3dec09a6846655e2b) · [license](../website/LICENSE)
- [Skill source and contributors](https://github.com/joshsmithxrm/ppds-skills/tree/cc3c8355290856b72ec9a109779296b3eb8c9ded) · [license](../skills/LICENSE)

The initial snapshots retain their original licenses. Repository workflows,
personal tooling and repository policies stay with their respective hosts.

## Rules for work that spans repos

- Open one pull request per repository and link them in both descriptions.
- Merge code first and docs second, so the docs never describe behaviour that is not on `main` yet. If a change is held until a release tag, the docs may merge first; say so in the pull request.
- Skills, templates and the PowerShell module track the *published* CLI. Review pending command changes here and refresh distribution evidence after the release.
