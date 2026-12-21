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
    assert.ok(page.includes('https://joshsmithxrm.github.io/ppds-docs' + route), route);
  }
});

test('guide and blog edit links target the product source', () => {
  const base = 'https://github.com/joshsmithxrm/power-platform-developer-suite/edit/develop/website/';
  assert.ok(html('docs/guides/authentication').includes(base + 'docs/guides/authentication.md'));
  assert.ok(html('blog/welcome').includes(base + 'blog/2026-01-07-welcome.md'));
});
