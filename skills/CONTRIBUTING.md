# Contributing to PPDS Skills

Edit the [product repository's skills directory](https://github.com/joshsmithxrm/power-platform-developer-suite/tree/main/skills)
and open a pull request against `main`. Follow the
[product contribution guide](https://github.com/joshsmithxrm/power-platform-developer-suite/blob/main/CONTRIBUTING.md).
Report skill, CLI and MCP bugs in the
[product issue tracker](https://github.com/joshsmithxrm/power-platform-developer-suite/issues).
Use the [security policy](https://github.com/joshsmithxrm/power-platform-developer-suite/blob/main/SECURITY.md)
for private reports.

The package started from [ppds-skills at cc3c8355](https://github.com/joshsmithxrm/ppds-skills/tree/cc3c8355290856b72ec9a109779296b3eb8c9ded).
The import retained the [MIT license](LICENSE), [release history](CHANGELOG.md),
manifests, seven skill folders, captured help, evaluation suite and tools.
The standalone repository's workflows, project settings, release skill and
governance files stay outside the package.
[joshsmithxrm/ppds-skills](https://github.com/joshsmithxrm/ppds-skills)
is frozen for retirement. It stays at 0.1.2.

## Edit a skill

Run the commands below from the **package root**. In the product checkout,
run `cd skills` once. Each skill then lives at `skills/<name>/SKILL.md`.
See [DESIGN.md](DESIGN.md) for the rationale.

- Keep each `SKILL.md` within 150 lines. Move details to `references/`.
- Match the frontmatter `name` to the directory and include a "Use when …"
  trigger in the description (up to 1024 characters), a license and the
  tested CLI and MCP version pins.
- Explain when to use the CLI or MCP. End each domain skill with a
  `## Skill boundaries` routing table.
- Keep relative links inside the seven copied skill directories.
- Generate `references/cli-*.md` and `references/mcp-tools.md` from captures.
  If the CLI help or MCP description needs correction, fix the product
  source and refresh the captures after release.

## Check the package offline

Python 3.8+ and the standard library suffice. The following commands use the
committed captures and never invoke the installed CLI. In PowerShell set
`$env:PPDS_SKIP_FRESHNESS = '1'` for the check in place of the Bash prefix.

```bash
PPDS_SKIP_FRESHNESS=1 python evals/check_skills.py
python evals/test_marketplace.py
python evals/live/_selftest.py
```

The checks cover skill structure, command and flag references, copied links,
plugin installation metadata and scenario assertions. The harness self-test
uses synthetic transcripts. [Model-based evaluations](evals/live/README.md)
are separate, billed and optional.

## Refresh published references

Skills track published CLI and MCP packages. A change on `main` alone
does not change the tested versions. For a refresh, use an isolated tool
directory with the exact reviewed packages on `PATH`, an empty PPDS config
directory and no inherited account or environment configuration. Verify the
package versions, source commit and hashes before capture.

```bash
python tools/recapture.py
python evals/check_skills.py
```

Run the second command with `PPDS_SKIP_FRESHNESS` unset so the installed
CLI version is checked. Run the other offline checks above too.
`tools/recapture.py` walks the CLI help tree, requests MCP `tools/list`,
regenerates reference tables and updates the tested-version frontmatter.
It recaptures even when the semantic versions match. Review the diff, including
handwritten examples, version mentions and prerelease flags.

Update [capture provenance](skills/ppds-core/references/candidate-provenance.json)
from the actual package and binary hashes, source commit and capture evidence.
The script does not generate this record. Keep previous evidence for review
and distinguish simulations from verified public packages.

## Prepare a distribution update

For a version change, update `.claude-plugin/plugin.json` and both version
fields in `.claude-plugin/marketplace.json` together. Use a major version for
skill renames or removals, a minor version for additions and a patch version
for fixes. Update [CHANGELOG.md](CHANGELOG.md) and rerun the checks.

Prepare future packages and [distribution](https://github.com/joshsmithxrm/power-platform-developer-suite/blob/main/docs/CROSS-REPO.md)
from the reviewed `skills/` directory in the product repository.
Preserve `ppds@ppds-skills`, plugin source `./` and the `skills/ppds-*/` paths
inside the package.

A merge into `skills/` does not publish the package. Users get the commit that
`.claude-plugin/marketplace.json` at the **repository root** names as `sha`. To publish:

1. Merge the new version into `main`. Without a new version number, existing users
   keep the old skills.
2. With separate approval, put the commit of that merge on `main` into `sha`, in a pull
   request of its own. Do not use a commit of the branch: a squash merge leaves it behind.
   `tests/ci/test_skills_catalog.py` checks that the commit is on `main` and has a new
   version. Merging the pull request publishes the package.
