import assert from 'node:assert/strict'
import { test } from 'node:test'
import { CLIENT_UPGRADE_PATH, retireWithClearSiteData } from './clientUpgrade.ts'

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
