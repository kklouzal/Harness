import test from 'node:test'
import assert from 'node:assert/strict'
import { copy, copyStrict, MaxDepthExceededError } from 'fast-copy'
import { readFile } from 'node:fs/promises'

test('maintained pinned fast-copy rejects excessive depth with explicit bounded error', async () => {
  assert.equal(JSON.parse(await readFile(new URL('./node_modules/fast-copy/package.json', import.meta.url))).version, '4.1.2')
  let nested = { value: 'leaf' }
  for (let index = 0; index < 5000; index++) nested = { nested }
  for (const clone of [copy, copyStrict])
    assert.throws(() => clone(nested), error => error instanceof MaxDepthExceededError
      && error instanceof RangeError && error.maxDepth === 1000)
})

test('normal SDK diagnostic shapes preserve circular identity, data and descriptors', () => {
  const original = { user: 'fixture', frame: { keyIndex: 0, data: new Uint8Array([1, 2, 3]) } }
  original.self = original
  const cloned = copy(original)
  assert.notEqual(cloned, original)
  assert.equal(cloned.self, cloned)
  assert.deepEqual(cloned.frame.data, original.frame.data)
  assert.notEqual(cloned.frame, original.frame)
  Object.defineProperty(original, 'privateFixtureProperty', { value: 0, enumerable: false, writable: false })
  const strict = copyStrict(original)
  assert.deepEqual(Object.getOwnPropertyDescriptor(strict, 'privateFixtureProperty'),
    Object.getOwnPropertyDescriptor(original, 'privateFixtureProperty'))
  assert.equal(strict.self, strict)
})

test('DataView cloning preserves exact offset, length and visible bytes', () => {
  const buffer = Uint8Array.from([0, 1, 2, 3, 4, 5, 6, 7]).buffer
  const original = new DataView(buffer, 3, 4)
  const cloned = copy(original)
  assert.notEqual(cloned, original)
  assert.equal(cloned.byteOffset, 3)
  assert.equal(cloned.byteLength, 4)
  assert.deepEqual(Array.from({ length: 4 }, (_, index) => cloned.getUint8(index)), [3, 4, 5, 6])
  assert.notEqual(cloned.buffer, buffer)
})
