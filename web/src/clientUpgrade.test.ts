import assert from 'node:assert/strict'
import { test } from 'node:test'
import { captureCapabilityFragment } from './capabilityFragment.ts'
import { CLIENT_UPGRADE_PATH, retireWithClearSiteData, takeUpgradeReloadFlag, upgradeReloadAddress } from './clientUpgrade.ts'

function environment(fetchResult: { ok: boolean } | Error = { ok: true }) {
  const stored = new Map<string, string>()
  const log: string[] = []
  return {
    log,
    stored,
    value: {
      storage: () => ({
        getItem: (key: string) => stored.get(key) ?? null,
        setItem: (key: string, value: string) => { log.push('marked'); stored.set(key, value) },
      }),
      fetch: async (path: string, init: RequestInit) => {
        log.push(`${path}:${init.cache}`)
        if (fetchResult instanceof Error) throw fetchResult
        return fetchResult
      },
      reloaded: false,
      reload: () => { log.push('reload') },
    },
  }
}

test('the first load fetches the entry from the network, marks it done, then replaces the document', async () => {
  const browser = environment()
  assert.equal(await retireWithClearSiteData(browser.value), true)
  assert.deepEqual(browser.log, [`${CLIENT_UPGRADE_PATH}:no-store`, 'marked', 'reload'])
})

test('a later load does nothing, so an account\'s own storage is never cleared again', async () => {
  const browser = environment()
  await retireWithClearSiteData(browser.value)
  browser.log.length = 0
  assert.equal(await retireWithClearSiteData(browser.value), false)
  assert.deepEqual(browser.log, [])
})

test('a refused or failed entry leaves the document usable and is tried on the next load', async () => {
  for (const result of [{ ok: false }, new Error('offline')]) {
    const browser = environment(result)
    assert.equal(await retireWithClearSiteData(browser.value), false)
    assert.deepEqual(browser.log.filter((entry) => entry === 'marked' || entry === 'reload'), [])
    assert.equal(browser.stored.size, 0)
  }
})

test('blocked storage cannot mark completion, so it never loops through reloads', async () => {
  const browser = environment()
  const blocked = { ...browser.value, storage: () => { throw new Error('blocked') } }
  assert.equal(await retireWithClearSiteData(blocked), false)
  assert.deepEqual(browser.log, [])
})

test('a clearing the browser applies after the marker cannot loop: the reloaded document never upgrades again', async () => {
  const browser = environment()
  assert.equal(await retireWithClearSiteData(browser.value), true)
  browser.stored.clear() // Clear-Site-Data "storage" landing after the marker was written.
  browser.log.length = 0
  assert.equal(await retireWithClearSiteData({ ...browser.value, reloaded: true }), false)
  assert.deepEqual(browser.log, ['marked'], 'no second entry request and no reload')
  browser.log.length = 0
  assert.equal(await retireWithClearSiteData(browser.value), false, 'later loads see the restored marker')
  assert.deepEqual(browser.log, [])
})

test('a reloaded document with blocked storage still stops there', async () => {
  const browser = environment()
  const blocked = { ...browser.value, reloaded: true, storage: () => { throw new Error('blocked') } }
  assert.equal(await retireWithClearSiteData(blocked), false)
  assert.deepEqual(browser.log, [])
})

function page(href: string) {
  const url = new URL(href, 'https://harness.example')
  const calls: string[] = []
  return {
    location: { pathname: url.pathname, search: url.search, hash: url.hash },
    history: { state: { a: 1 }, replaceState(_state: unknown, _title: string, next?: string | URL | null) { calls.push(String(next)) } },
    calls,
  }
}

test('the reload flag is one-shot: it marks only the upgrade\'s reload and leaves the address at once', () => {
  const address = upgradeReloadAddress({ pathname: '/', search: '?keep=1' }, '#/settings')
  assert.equal(address, '/?keep=1&harness-upgraded=1#/settings')
  const reloaded = page(address)
  assert.equal(takeUpgradeReloadFlag(reloaded), true)
  assert.deepEqual(reloaded.calls, ['/?keep=1#/settings'])
  const plain = page('/?keep=1#/settings')
  assert.equal(takeUpgradeReloadFlag(plain), false)
  assert.deepEqual(plain.calls, [])
  const alone = page(upgradeReloadAddress({ pathname: '/', search: '' }, ''))
  assert.equal(takeUpgradeReloadFlag(alone), true)
  assert.deepEqual(alone.calls, ['/'])
})

test('a link read before the upgrade reload goes back in the address for that reload, and is taken out again', () => {
  const reloaded = page(upgradeReloadAddress({ pathname: '/', search: '' }, '#/activate/abc-DEF_1'))
  assert.equal(takeUpgradeReloadFlag(reloaded), true)
  const after = page(reloaded.calls[0]!)
  assert.equal(captureCapabilityFragment(after)?.capability, 'abc-DEF_1')
  assert.deepEqual(after.calls, ['/'])
})
