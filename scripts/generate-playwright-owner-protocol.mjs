import assert from 'node:assert/strict';
import { readFile, writeFile } from 'node:fs/promises';

const source = new URL('../src/Harness.ExecLauncher/playwright-owner-protocol.h', import.meta.url);
const target = new URL('../src/Harness.Server/PlaywrightOwnerProtocol.g.cs', import.meta.url);
assert.ok(process.argv.slice(2).every(value => value === '--check'), 'Only --check is supported');
const definitions = [...(await readFile(source, 'utf8')).matchAll(/^#define HPO_([A-Z_]+) ([0-9]+|"[A-Za-z-]+")$/gm)];
assert.equal(definitions.length, 19, 'Protocol definition changed; review every wire field and consumer');
const fields = definitions.map(([, name, value]) => {
  const managedName = name.toLowerCase().split('_').map(part => part[0].toUpperCase() + part.slice(1)).join('');
  if (value.startsWith('"')) return `    internal const string ${managedName} = ${value};`;
  assert.ok(Number.isSafeInteger(Number(value)) && Number(value) >= 0 && Number(value) <= 0x7fffffff);
  return `    internal const int ${managedName} = ${value};`;
});
const result = '// Generated from Harness.ExecLauncher/playwright-owner-protocol.h; do not edit.\n'
  + 'internal static class PlaywrightOwnerProtocol\n{\n' + fields.join('\n') + '\n}\n';
if (process.argv.includes('--check'))
  assert.equal(await readFile(target, 'utf8'), result, 'Run node scripts/generate-playwright-owner-protocol.mjs');
else
  await writeFile(target, result);
