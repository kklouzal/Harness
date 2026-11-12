import assert from 'node:assert/strict'
import { readFileSync } from 'node:fs'
import test from 'node:test'
import vm from 'node:vm'
import { readThemeChoice, resolveTheme, ThemeController, themeChromeColour, themeStorageKey, writeThemeChoice, type ThemeChoice } from './theme.ts'

const memoryStorage = (entries: Record<string, string> = {}) => {
  const values = new Map(Object.entries(entries))
  return { getItem: (key: string) => values.get(key) ?? null, setItem: (key: string, value: string) => { values.set(key, value) },
    removeItem: (key: string) => { values.delete(key) }, values }
}
const blocked = () => { throw new DOMException('blocked', 'SecurityError') }

test('the stored choice is read as System when absent, unknown or unreadable', () => {
  assert.equal(readThemeChoice(() => memoryStorage()), 'system')
  assert.equal(readThemeChoice(() => memoryStorage({ [themeStorageKey]: 'sepia' })), 'system')
  assert.equal(readThemeChoice(blocked), 'system')
  for (const choice of ['dark', 'light', 'system'] as const) assert.equal(readThemeChoice(() => memoryStorage({ [themeStorageKey]: choice })), choice)
})

test('System removes the stored entry; a blocked storage reports that the choice was not kept', () => {
  const storage = memoryStorage()
  assert.equal(writeThemeChoice(() => storage, 'light'), true)
  assert.equal(storage.values.get(themeStorageKey), 'light')
  assert.equal(writeThemeChoice(() => storage, 'system'), true)
  assert.equal(storage.values.has(themeStorageKey), false)
  assert.equal(writeThemeChoice(blocked, 'dark'), false)
})

test('System follows the OS; Dark and Light ignore it', () => {
  assert.equal(resolveTheme('system', true), 'light')
  assert.equal(resolveTheme('system', false), 'dark')
  for (const os of [true, false]) { assert.equal(resolveTheme('dark', os), 'dark'); assert.equal(resolveTheme('light', os), 'light') }
})

// public/theme-boot.js runs before the first paint with its own copy of the decision; it must agree with theme.ts.
test('theme-boot.js decides as readThemeChoice and resolveTheme do, blocked storage included', () => {
  const source = readFileSync(new URL('../public/theme-boot.js', import.meta.url), 'utf8')
  for (const stored of [null, 'dark', 'light', 'system', 'sepia', 'blocked'] as const) for (const prefersLight of [true, false]) {
    const storage = stored === 'blocked' ? null : memoryStorage(stored === null ? {} : { [themeStorageKey]: stored })
    const dataset: Record<string, string> = {}
    const window = {
      get localStorage() { if (!storage) throw new DOMException('blocked', 'SecurityError'); return storage },
      matchMedia: (query: string) => { assert.equal(query, '(prefers-color-scheme: light)'); return { matches: prefersLight } },
    }
    vm.runInNewContext(source, { window, document: { documentElement: { dataset } } })
    const expected = resolveTheme(readThemeChoice(() => window.localStorage), prefersLight)
    assert.equal(dataset.theme, expected, `stored ${stored}, OS ${prefersLight ? 'light' : 'dark'}`)
  }
})

function fakeWindow(stored: ThemeChoice | null, prefersLight: boolean) {
  const storage = memoryStorage(stored ? { [themeStorageKey]: stored } : {})
  const metas = { 'color-scheme': { content: 'dark' }, 'theme-color': { content: themeChromeColour.dark } } as Record<string, { content: string }>
  const dataset: Record<string, string> = {}
  const mediaListeners: (() => void)[] = [], windowListeners: ((event: { key: string | null }) => void)[] = []
  const media = { matches: prefersLight, addEventListener: (_: string, listener: () => void) => { mediaListeners.push(listener) } }
  const window = {
    localStorage: storage,
    matchMedia: () => media,
    addEventListener: (type: string, listener: (event: { key: string | null }) => void) => { assert.equal(type, 'storage'); windowListeners.push(listener) },
    document: {
      documentElement: { dataset },
      querySelector: (selector: string) => {
        const meta = metas[/name="([^"]+)"/.exec(selector)![1]!]!
        return { setAttribute: (name: string, value: string) => { assert.equal(name, 'content'); meta.content = value } }
      },
    },
  }
  return {
    window: window as unknown as ConstructorParameters<typeof ThemeController>[0], storage, dataset, metas,
    osChanges: (light: boolean) => { media.matches = light; for (const listener of mediaListeners) listener() },
    otherTab: (key: string | null) => { for (const listener of windowListeners) listener({ key }) },
  }
}

test('the controller applies the stored choice at once, with the color-scheme and theme-color metas', () => {
  const page = fakeWindow('light', false)
  const controller = new ThemeController(page.window)
  assert.deepEqual(controller.snapshot(), { choice: 'light', resolved: 'light' })
  assert.equal(page.dataset.theme, 'light')
  assert.deepEqual([page.metas['color-scheme']!.content, page.metas['theme-color']!.content], ['light', themeChromeColour.light])
})

test('System follows the OS live; an explicit choice does not', () => {
  const page = fakeWindow(null, false)
  const controller = new ThemeController(page.window)
  let notified = 0
  controller.subscribe(() => { notified += 1 })
  assert.equal(page.dataset.theme, 'dark')
  page.osChanges(true)
  assert.deepEqual([controller.snapshot().resolved, page.dataset.theme, page.metas['theme-color']!.content, notified], ['light', 'light', themeChromeColour.light, 1])
  assert.equal(controller.choose('dark'), true)
  assert.equal(page.storage.values.get(themeStorageKey), 'dark')
  page.osChanges(false)
  page.osChanges(true)
  assert.deepEqual([controller.snapshot(), page.dataset.theme, notified], [{ choice: 'dark', resolved: 'dark' }, 'dark', 2])
})

test('a choice made in another tab applies here; an unrelated key changes nothing', () => {
  const page = fakeWindow(null, false)
  const controller = new ThemeController(page.window)
  const before = controller.snapshot()
  page.otherTab('harness:instance:user:draft')
  assert.equal(controller.snapshot(), before)
  page.storage.values.set(themeStorageKey, 'light')
  page.otherTab(themeStorageKey)
  assert.deepEqual([controller.snapshot().choice, page.dataset.theme], ['light', 'light'])
  // localStorage.clear() in another tab reports a null key: back to System.
  page.storage.values.clear()
  page.otherTab(null)
  assert.deepEqual(controller.snapshot(), { choice: 'system', resolved: 'dark' })
})
