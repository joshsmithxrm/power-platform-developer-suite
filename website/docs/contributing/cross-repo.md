---
title: Where to change PPDS documentation
description: How to update product code, the documentation site and generated references together
---

# Where to change PPDS documentation

Edit product code and the public site in the
[Power Platform Developer Suite repository](https://github.com/joshsmithxrm/power-platform-developer-suite/tree/develop).
Start from `develop` and target that branch when opening a pull request.

| To change | Edit |
| --- | --- |
| Installation steps, guides, release notes or contributor pages | `website/docs/` |
| Blog posts | `website/blog/` |
| Site navigation, styles or components | `website/sidebars.ts`, `website/docusaurus.config.ts` or `website/src/` |
| Generated reference pages | Product metadata, XML documentation or the generators in `scripts/docs-gen/` |
| Maintainer guides and release procedures | The repository's top-level `docs/` directory |

Include documentation for a behavior change in the same pull request as the code.
Explain which release introduces it so the published site describes features
people can install. See the [contributor guide](./index.md) for local checks.

The [published site](https://joshsmithxrm.github.io/ppds-docs/) still uses
`ppds-docs` for distribution. Maintainers handle [export and publication](https://github.com/joshsmithxrm/power-platform-developer-suite/blob/develop/docs/CROSS-REPO.md)
separately. You only need a product checkout to author and preview the site.
