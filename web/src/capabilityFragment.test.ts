import assert from 'node:assert/strict'
import test from 'node:test'
import { captureCapabilityFragment, parseCapabilityFragment, restoreCapabilityFragment } from './capabilityFragment.ts'
import { viewFromRouteHash } from './viewRoute.ts'

function page(hash: string) {
  const calls: Array<[unknown, string, string]> = []
  return {
    location: { hash, pathname: '/', search: '?keep=1' },
    history: { state: { a: 1 }, replaceState(state: unknown, title: string, url?: string | URL | null) { calls.push([state, title, String(url)]) } },
    calls,
  }
}

test('the three capability routes parse, whatever their token grammar', () => {
  assert.deepEqual(parseCapabilityFragment('#/activate/abc-DEF_1'), { kind: 'activate', capability: 'abc-DEF_1' })
  const reset = '12345678-1234-1234-1234-123456789abc.dG9rZW4'
  assert.deepEqual(parseCapabilityFragment(`#/reset/${reset}`), { kind: 'reset', capability: reset })
  assert.deepEqual(parseCapabilityFragment('#/verify-email/xyz'), { kind: 'verify-email', capability: 'xyz' })
})

test('other fragments are not capabilities, and capability routes are not views', () => {
  for (const hash of ['', '#workspace', '#/chat', '#/settings', '#/activated/x', '#/reset-all/x'])
    assert.equal(parseCapabilityFragment(hash), null, hash)
  assert.equal(viewFromRouteHash('#/activate/abc'), null)
})

test('a malformed capability is still taken out of the address, and never redeemed', () => {
  for (const hash of ['#/activate/', '#/activate', '#/reset/has space', '#/verify-email/a/b', `#/activate/${'x'.repeat(4097)}`, '#/reset/é'])
    assert.deepEqual(parseCapabilityFragment(hash)?.capability, null, hash)
  const malformed = page('#/reset/has space')
  assert.equal(captureCapabilityFragment(malformed)?.capability, null)
  assert.equal(malformed.calls.length, 1)
})

test('capture removes the capability from this history entry and keeps the rest of the address', () => {
  const link = page('#/activate/secret-token')
  assert.deepEqual(captureCapabilityFragment(link), { kind: 'activate', capability: 'secret-token' })
  assert.deepEqual(link.calls, [[{ a: 1 }, '', '/?keep=1']])
  assert.doesNotMatch(JSON.stringify(link.calls), /secret-token/)
})

test('an ordinary view route leaves the address alone', () => {
  const view = page('#/chat')
  assert.equal(captureCapabilityFragment(view), null)
  assert.deepEqual(view.calls, [])
})

test('a link read before the upgrade reload goes back in the address for that reload', () => {
  const opened = page('#/activate/abc-DEF_1')
  assert.equal(captureCapabilityFragment(opened)?.capability, 'abc-DEF_1')
  restoreCapabilityFragment(opened, '#/activate/abc-DEF_1')
  assert.deepEqual(opened.calls.at(-1), [{ a: 1 }, '', '/?keep=1#/activate/abc-DEF_1'])
  // What the reload then reads, and takes out again.
  assert.equal(captureCapabilityFragment(page('#/activate/abc-DEF_1'))?.capability, 'abc-DEF_1')
})
