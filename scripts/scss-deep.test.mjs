// Run with: node --test scripts/scss-deep.test.mjs
// WHY: `:deep()` is Vue syntax. Angular does not rewrite it, so it reaches the browser literally, the browser drops the whole
// rule, and nothing warns. Every override written that way (the phone card layout of the tables among them) silently never
// applies. Angular's form is `::ng-deep`, kept scoped with `:host`.
import test from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const root = fileURLToPath(new URL('../projects', import.meta.url));

test('no component style uses :deep(), which Angular ignores', () => {
  const offenders = fs
    .readdirSync(root, { recursive: true })
    .filter((file) => file.endsWith('.scss') && !file.includes('node_modules'))
    .flatMap((file) =>
      fs
        .readFileSync(path.join(root, file), 'utf8')
        .split('\n')
        .map((line, i) => ({ line, at: `${file}:${i + 1}` }))
        // Comments may name the wrong form to warn against it.
        .filter(({ line }) => !line.trim().startsWith('//') && line.includes(':deep('))
        .map(({ at }) => at),
    );
  assert.deepEqual(offenders, []);
});
