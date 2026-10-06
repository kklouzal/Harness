// Production CSS in isolated Chromium; no API, model, SDK room, or remote URL.
import assert from 'node:assert/strict'
import { readFile } from 'node:fs/promises'
import { createHash } from 'node:crypto'
const root = new URL('../', import.meta.url)
const { chromium } = await import(new URL('src/Harness.BrowserRuntime/node_modules/playwright/index.mjs', root))
const styles = await readFile(new URL('web/src/styles.css', root), 'utf8')
const browser = await chromium.launch({ headless: true,
  executablePath: process.env.HARNESS_TEST_CHROMIUM_EXECUTABLE || undefined })
const checks = [], failures = []
try {
  const page = await browser.newPage({ viewport: { width: 1300, height: 900 } })
  await page.route('**/*', route => route.abort())
  await page.setContent(`<style>${styles}</style><div class="app-shell">
    <header class="topbar"><div class="brand"><h1>Harness</h1><span>Workspace</span></div>
      <nav class="primary-navigation">${Array.from({ length: 10 }, (_, i) => `<button>Navigation ${i}</button>`).join('')}</nav>
      <details class="system-status" open><summary><span class="health-dot ready"></span><strong>System ready</strong></summary>
        <dl class="status-list"><div><dt>Server</dt><dd>Ready</dd></div><div><dt>Database</dt><dd>Ready</dd></div></dl></details>
    </header><main><div class="workspace-frame" data-view="chat"><aside class="workspace-pane workspace-rail"></aside>
      <section class="workspace-pane workspace-content"><div class="help-content">Help</div>
        <label class="ask-user-choice"><input type="radio">Choice</label>
        <nav class="settings-navigation"><button aria-current="true">Selected</button></nav>
        <form class="rail-form" hidden>Must stay hidden</form><div class="channel-account-bindings" hidden>Hidden bindings</div>
      </section></div></main></div>`)
  async function check(name, action) {
    try { await action(); checks.push(name) } catch (error) { failures.push({ name, error: error.message }) }
  }
  await check('desktop status dropdown is not clipped by topbar scrolling', async () => {
    assert.equal(await page.evaluate(() => {
      const card = document.querySelector('.status-list > div')
      const bounds = card.getBoundingClientRect()
      return card.contains(document.elementFromPoint(bounds.x + bounds.width / 2, bounds.y + bounds.height / 2))
    }), true)
  })
  await page.emulateMedia({ reducedMotion: 'reduce' })
  await check('reduced motion wins cascade for choices and help scroll', async () => {
    const values = await page.evaluate(() => [getComputedStyle(document.querySelector('.ask-user-choice')).transitionDuration,
      getComputedStyle(document.querySelector('.help-content')).scrollBehavior])
    assert.deepEqual(values, ['0s', 'auto'])
  })
  await check('selected settings have a defined background and hidden content stays absent', async () => {
    const values = await page.evaluate(() => ({
      background: getComputedStyle(document.querySelector('.settings-navigation button')).backgroundColor,
      hidden: [...document.querySelectorAll('[hidden]')].map(element => getComputedStyle(element).display),
    }))
    assert.notEqual(values.background, 'rgba(0, 0, 0, 0)')
    assert.deepEqual(values.hidden, ['none', 'none'])
  })
  for (const width of [320, 560, 760, 900, 1300]) {
    await page.setViewportSize({ width, height: 900 })
    // A resize can retain an already-focused element without a new focus scroll.
    // Exercise an actual fresh focus transition, as keyboard navigation does.
    await page.locator('.primary-navigation button').first().focus()
    await page.locator('.primary-navigation button').last().focus()
    await page.evaluate(() => new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve))))
    await check(`keyboard navigation remains reachable at ${width}px`, async () => {
      const values = await page.evaluate(() => {
        const nav = document.querySelector('.primary-navigation').getBoundingClientRect()
        const button = document.activeElement.getBoundingClientRect()
        return { left: button.left >= nav.left - 1, right: button.right <= nav.right + 1,
          summary: document.querySelector('.system-status summary').getBoundingClientRect().right <= innerWidth }
      })
      assert.deepEqual(values, { left: true, right: true, summary: true })
    })
  }
} finally { await browser.close() }
console.log(JSON.stringify({ checks, failures, node: process.version, chromium: browser.version(),
  stylesSha256: createHash('sha256').update(styles).digest('hex'), scope: 'Controlled CSS/DOM fixture, not full App accessibility certification.' }, null, 2))
if (failures.length) process.exitCode = 1
