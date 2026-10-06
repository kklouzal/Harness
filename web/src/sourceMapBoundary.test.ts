import assert from 'node:assert/strict'
import { createRequire } from 'node:module'
import { spawnSync } from 'node:child_process'
import test from 'node:test'

const require = createRequire(import.meta.url)
const { SourceMapConsumer, SourceNode } = require('source-map-js')
const basic = { version: 3, sources: ['input.js'], names: [], mappings: 'AAAA', sourcesContent: ['one();'] }
const indexed = (line: unknown, map = basic) => ({ version: 3, sections: [{ offset: { line, column: 0 }, map }] })

test('pinned source-map dependency rejects malicious section offsets without map expansion', () => {
  assert.equal(require('source-map-js/package.json').version, '1.2.2')
  for (const offset of [100_000_000, -1, 0.5, Infinity, NaN, '1', Number.MAX_SAFE_INTEGER + 1]) {
    assert.throws(() => new SourceMapConsumer(indexed(offset)), /Section offset/)
  }
  assert.throws(() => new SourceMapConsumer(indexed(6_000_000, indexed(6_000_000))), /nested sections/)
})

test('patched indexed maps preserve valid source positions and generated text', () => {
  const consumer = new SourceMapConsumer(indexed(1))
  const positions: unknown[] = []
  consumer.eachMapping((mapping: Record<string, unknown>) => positions.push({
    source: mapping.source, generatedLine: mapping.generatedLine, generatedColumn: mapping.generatedColumn,
    originalLine: mapping.originalLine, originalColumn: mapping.originalColumn,
  }))
  assert.deepEqual(positions, [{ source: 'input.js', generatedLine: 2, generatedColumn: 0,
    originalLine: 1, originalColumn: 0 }])
  const output = SourceNode.fromStringWithSourceMap('header\none();\n', consumer)
  assert.equal(output.toString(), 'header\none();\n')
  const generated = new SourceMapConsumer(output.toStringWithSourceMap({ file: 'output.js' }).map.toJSON())
  assert.deepEqual(generated.originalPositionFor({ line: 2, column: 0 }),
    { source: 'input.js', line: 1, column: 0, name: null })
})

test('patched nested sources and beyond-code offsets complete within a process deadline', () => {
  // A child deadline bounds a regression even when the broken library blocks
  // its event loop synchronously. This is a boundary gate, not a speedup claim.
  const child = spawnSync(process.execPath, ['--max-old-space-size=128', '--input-type=commonjs', '-e', `
    const assert = require('node:assert/strict');
    const { SourceMapConsumer, SourceNode } = require(${JSON.stringify(require.resolve('source-map-js'))});
    let map = ${JSON.stringify(basic)};
    for (let depth = 0; depth < 200; depth++) map = { version: 3, sections: [{ offset: { line: 0, column: 0 }, map }] };
    assert.deepEqual(new SourceMapConsumer(map).sources, ['input.js']);
    const offset = { version: 3, sections: [{ offset: { line: 1000000, column: 0 }, map: ${JSON.stringify(basic)} }] };
    assert.equal(SourceNode.fromStringWithSourceMap('actual code', new SourceMapConsumer(offset)).toString(), 'actual code');
  `], { timeout: 5_000, maxBuffer: 8_192 })
  assert.equal(child.error, undefined, child.error?.message)
  assert.equal(child.status, 0, child.stderr.toString())
})
