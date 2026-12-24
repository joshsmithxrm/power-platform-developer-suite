# PPDS documentation site

Edit the [Power Platform Developer Suite documentation](https://joshsmithxrm.github.io/power-platform-developer-suite/)
in [`website/` in the product repository](https://github.com/joshsmithxrm/power-platform-developer-suite/tree/main/website).
The product's top-level `docs/` directory holds engineering and maintainer guides.

## Build and verify

Use Node.js 26 and npm. Run these commands from the directory containing this file.

```sh
npm ci --ignore-scripts --no-audit --no-fund
npm run check
```

The check runs TypeScript, verifies the generated reference pages against
[their provenance](validation/candidate-provenance.json), checks the screenshot
manifest without taking screenshots, and builds the static site in `build/`.
For local preview, run `npm start` and open <http://localhost:3000/power-platform-developer-suite/>.
Use `npm run serve` to inspect a production build locally.

## Authoring

Use the [PPDS brand guide](../docs/BRAND.md) for product names, artwork, color tokens, and surface-specific copy.

- Add guides, release notes and other pages under `docs/`. See the
  [contributor guide](docs/contributing/index.md) and [style guide](docs/contributing/style-guide.md).
- Keep blog posts in `blog/`, React pages and styles in `src/` and images in `static/img/`.
- Document implemented behavior and test examples. Change generated references
  through the product's [documentation generators](https://github.com/joshsmithxrm/power-platform-developer-suite/tree/main/scripts/docs-gen).
  Refresh the provenance with the reviewed generated files, preserving curated pages.
- For optional visual checks, see [audit capture](specs/audit-capture.md).

Prepare future site builds and [distribution](https://github.com/joshsmithxrm/power-platform-developer-suite/blob/main/docs/CROSS-REPO.md)
from this product directory. The former `ppds-docs` repository only forwards old addresses.
[`website-deploy.yml`](https://github.com/joshsmithxrm/power-platform-developer-suite/blob/main/.github/workflows/website-deploy.yml)
publishes the site when a change of `website/` reaches `main`. Hold a text about something that is not released yet
until its release.

## Source and license

Imported from [joshsmithxrm/ppds-docs at `809b490f8bc62489b3d0dcf3dec09a6846655e2b`](https://github.com/joshsmithxrm/ppds-docs/tree/809b490f8bc62489b3d0dcf3dec09a6846655e2b).
[Original history](https://github.com/joshsmithxrm/ppds-docs/commits/809b490f8bc62489b3d0dcf3dec09a6846655e2b/)
includes Josh Smith and generated updates from `ppds-docs-bot[bot]`.
Copyright © 2026 Josh Smith. [MIT license](LICENSE).
