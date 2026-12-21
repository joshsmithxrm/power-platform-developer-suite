---
sidebar_position: 1
title: Contributing
description: How to contribute to Power Platform Developer Suite
---

# Contributing

Thank you for your interest in contributing to Power Platform Developer Suite!

## Ways to Contribute

- **Report bugs** - [Open an issue](https://github.com/joshsmithxrm/power-platform-developer-suite/issues/new)
- **Suggest features** - [Start a discussion](https://github.com/joshsmithxrm/power-platform-developer-suite/discussions)
- **Improve documentation** - Edit [`website/`](https://github.com/joshsmithxrm/power-platform-developer-suite/tree/develop/website) in the product repository.
- **Contribute code** - Follow the [product setup and testing instructions](https://github.com/joshsmithxrm/power-platform-developer-suite/blob/develop/CONTRIBUTING.md).

## Development Setup

### Prerequisites

Use Node.js 26 and npm for the site. You can build and test it locally without a Power Platform environment.
For code changes, check the [prerequisites for your component](https://github.com/joshsmithxrm/power-platform-developer-suite/blob/develop/CONTRIBUTING.md#prerequisites).

### Clone the Repository

```bash
git clone --branch develop https://github.com/joshsmithxrm/power-platform-developer-suite.git
cd power-platform-developer-suite
```

### Build

Follow the [product build and test guide](https://github.com/joshsmithxrm/power-platform-developer-suite/blob/develop/CONTRIBUTING.md#build-and-test)
for code changes. To build the documentation site, run these commands from the product root.

```bash
cd website
npm ci --ignore-scripts --no-audit --no-fund
npm run build
```

### Run Tests

From `website/`, run `npm run check` before opening a pull request. This runs
the type check, site tests, screenshot manifest validation and production build.
Broken internal links fail the build. If you also changed product code, run
the [tests for that component](https://github.com/joshsmithxrm/power-platform-developer-suite/blob/develop/CONTRIBUTING.md#build-and-test).

## Documentation Contributions

Run `npm start` from `website/` to preview changes at `http://localhost:3000/ppds-docs/`.

### Adding a Page

Paths below are relative to `website/`.

- **Guides** go in `docs/guides/`. Start from `docs/_templates/guide-template.md`, then add the page to the Guides list in `sidebars.ts`.
- **Reference pages** go under `docs/reference/` (`cli/`, `extension/`, `libraries/`, `mcp/`, `releases/`). Start from `docs/_templates/reference-template.md`. The Reference sidebar is generated from the folder, so no `sidebars.ts` change is needed.
- Use lowercase-kebab-case file names and set `title` and `description` in the front matter.
- Set `sidebar_position` only on pages under `docs/reference/`, where it orders the generated sidebar. Getting Started, Guides and Contributing are ordered by their lists in `sidebars.ts`, so the field has no effect there.

### Generated Reference Pages

Pages marked `Auto-generated` come from the [reference generators](https://github.com/joshsmithxrm/power-platform-developer-suite/tree/develop/scripts/docs-gen). Update the source metadata or generator and include the reviewed output with its provenance. Hand edits disappear at the next regeneration.

### Documentation Style Guide

See the [Documentation Style Guide](./style-guide.md). In short:

- Second person ("you can...") for getting started pages and guides; third person for reference pages
- Present tense ("the command exports...")
- Active voice
- Include working code examples
- Keep paragraphs short and scannable

## Pull Request Process

1. Fork the product repository and start from `develop`.
2. Create a feature branch (`git checkout -b feature/my-feature`)
3. Make your changes
4. Write/update tests as needed
5. Commit with a clear message
6. Push to your fork
7. Open a pull request against `develop`. Include what you tested and link the issue if applicable.

## Code of Conduct

Be respectful, inclusive, and constructive. We're all here to build great tools.

## Questions?

- [GitHub Discussions](https://github.com/joshsmithxrm/power-platform-developer-suite/discussions)
- [Open an Issue](https://github.com/joshsmithxrm/power-platform-developer-suite/issues)
