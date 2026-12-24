---
title: Where to change PPDS documentation
description: How to update product code, the documentation site and generated references together
---

# Where to change PPDS documentation

## Why this exists

Keeping product code and the public site together lets reviewers check a
change and its documentation in one pull request.

## Choose the right files {#1-decision-matrix}

| To change | Edit |
| --- | --- |
| Installation steps, guides, release notes or contributor pages | `website/docs/` |
| Blog posts | `website/blog/` |
| Site navigation, styles or components | `website/sidebars.ts`, `website/docusaurus.config.ts` or `website/src/` |
| Generated reference pages | Product metadata, XML documentation or the generators in `scripts/docs-gen/` |
| Maintainer guides and release procedures | The repository's top-level `docs/` directory |

## Set up one checkout {#2-sibling-checkout-convention}

<span id="discovery" className="anchor" />

Edit the site under `website/` in the
[Power Platform Developer Suite repository](https://github.com/joshsmithxrm/power-platform-developer-suite/tree/main).
You can work there without a sibling checkout or a `PPDS_DOCS_PATH` setting.

<span id="cloning" className="anchor" />

Follow the [clone instructions](./index.md#clone-the-repository) to start from `main`
and [build the site](./index.md#build) locally.

## Submit one pull request {#3-cross-repo-pr-convention}

<span id="5-future-cross-repo-pr-skill-post-v1" className="anchor" />

Include documentation for a behavior change in the same pull request as the code.
Target `main`. The standard [pull request process](./index.md#pull-request-process)
covers both changes.

<span id="pr-body-template-minimal" className="anchor" />

In the description, summarize the change, link the issue, and list the checks
you ran. Explain which release introduces the behavior so the published site
describes features people can install.

## When in doubt {#4-when-in-doubt}

<span id="out-of-scope-decided-not-done" className="anchor" />

Start in the product repository. Maintainers prepare [site releases](https://github.com/joshsmithxrm/power-platform-developer-suite/blob/main/docs/CROSS-REPO.md)
from `website/`. A change there is live on the [published site](https://joshsmithxrm.github.io/power-platform-developer-suite/)
minutes after it is merged. The former `ppds-docs` repository only forwards old addresses.
