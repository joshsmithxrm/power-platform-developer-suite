import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { join } from 'node:path';
import test from 'node:test';
import { parse } from 'yaml';

const site = join(import.meta.dirname, '..');
const html = (route) => readFileSync(join(site, 'build', route + '.html'), 'utf8');

test('the built site includes all audit routes at the published base URL', () => {
  const manifest = parse(readFileSync(join(site, 'tools/audit-manifests/docs.yaml'), 'utf8'));
  for (const { route } of manifest.entries) {
    if (!route) continue;
    const page = html(route === '/' ? 'index' : route);
    assert.ok(page.includes('https://joshsmithxrm.github.io/power-platform-developer-suite' + route), route);
  }
});

test('guide and blog edit links target the product source', () => {
  const base = 'https://github.com/joshsmithxrm/power-platform-developer-suite/edit/main/website/';
  assert.ok(html('docs/guides/authentication').includes(base + 'docs/guides/authentication.md'));
  assert.ok(html('blog/welcome').includes(base + 'blog/2026-01-07-welcome.md'));
});

test('published contributor links still reach a unique target after the authoring move', () => {
  const anchors = {
    'docs/contributing': [
      'development-setup',
      'prerequisites',
      'clone-the-repository',
      'build',
      'run-tests',
    ],
    'docs/contributing/cross-repo': [
      'why-this-exists',
      '1-decision-matrix',
      '2-sibling-checkout-convention',
      'discovery',
      'cloning',
      '3-cross-repo-pr-convention',
      'pr-body-template-minimal',
      '4-when-in-doubt',
      '5-future-cross-repo-pr-skill-post-v1',
      'out-of-scope-decided-not-done',
    ],
  };
  for (const [route, fragments] of Object.entries(anchors)) {
    const ids = [...html(route).matchAll(/\sid="([^"]+)"/g)].map((match) => match[1]);
    for (const fragment of fragments) {
      assert.equal(ids.filter((id) => id === fragment).length, 1, `${route}#${fragment}`);
    }
  }
});
