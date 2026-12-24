# Cross-Repo Conventions

Edit the [website](../website/README.md) and [skills](../skills/CONTRIBUTING.md)
on `main` here. Include related changes in the same product pull request.
Keep engineering guides in `docs/`. The old site and marketplace repositories
are retired. Keep changes and release preparation here. A change of `website/` is
live minutes after it reaches `main`: [website-deploy.yml](../.github/workflows/website-deploy.yml)
publishes it. Merging does not publish the skills.

| Repository | Purpose | Consumes from the main repo |
|------------|---------|-----------------------------|
| `power-platform-developer-suite` | CLI, VS Code extension, MCP server, NuGet libraries, website and agent skills | n/a |
| `ppds-docs` | The former site. Its addresses are in PPDS 2.0.0 and earlier, so its pages stay online and forward to the [site](https://joshsmithxrm.github.io/power-platform-developer-suite/). | Nothing. Never delete or rename it. |
| `ppds-skills` | [Existing installations](https://github.com/joshsmithxrm/ppds-skills) | Frozen. Test upgrades from this distribution. |
| `ppds-alm` | Reusable CI/CD workflow templates for Power Platform ALM | The published `PPDS.Cli` tool, which its workflows run |
| `ppds-tools` | Retired PowerShell module. [Move from PPDS.Tools to the CLI](../website/docs/guides/migrate-from-ppds-tools.md). | The 1.2.0-alpha3 cmdlets wrap the published CLI. |
| `ppds-demo` | Reference Dataverse solution that shows the extension and ecosystem in use | The `PPDS.Plugins` NuGet package and the published tools |

## Verify a distribution snapshot

Record the reviewed product commit and the versions currently in use. Run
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
beside `.claude-plugin/`. Verify the site base path `/power-platform-developer-suite/` and existing deep
links. Verify `ppds@ppds-skills` loads from `./` and cloning
still exposes `skills/*/SKILL.md`. Test actual installs and upgrades against
the candidate before release. Static checks alone cannot establish this.

## Distribution and rollback

1. Compare each product snapshot with the last release. Retain contributor
   credit and reconcile removed pages or files. Neither frozen repository
   receives pull requests, mirrored content or release updates.
2. Build the Node 26 site from the product revision. Change generator inputs
   here and never hand-edit generated pages. Preview guides, release notes,
   generated references and their provenance together. Check deep links,
   old section targets and redirects. For 2.0 verify reference against the
   published binaries before merging, because merging publishes the site.
   `docs-release.yml` only produces preview artifacts. See the [runbook](maintainers/runbooks/docs-release.md).
3. For Skills, refresh captures and generated tables against published CLI
   and MCP versions. Verify a fresh install and upgrade from the previous
   marketplace and clone layouts to the product distribution. Document any
   migration and test rollback. Keep independent package versions.
4. Before cutover, verify product-owned publishing and recovery from the
   previous known-good artifacts. Record revisions and results. Publishing
   and archiving each require separate maintainer approval. Preserve released
   tags, contributor history and the ability to recover without a write to
   either old repository.

## Import history

- [Website source and contributors](https://github.com/joshsmithxrm/ppds-docs/tree/809b490f8bc62489b3d0dcf3dec09a6846655e2b) · [license](../website/LICENSE)
- [Skill source and contributors](https://github.com/joshsmithxrm/ppds-skills/tree/cc3c8355290856b72ec9a109779296b3eb8c9ded) · [license](../skills/LICENSE)

The initial snapshots retain their original licenses. Repository workflows,
personal tooling and repository policies stay with their respective hosts.

## Rules for work that spans repos

- Open one pull request per repository and link them in both descriptions.
- Merge code first and docs second, so the docs never describe behaviour that is not on `main` yet. A text in `website/` about something that is not released yet waits for the release, because the site shows it at once.
- Skills and templates track the *published* CLI. Review pending command changes here and refresh distribution evidence after the release.
