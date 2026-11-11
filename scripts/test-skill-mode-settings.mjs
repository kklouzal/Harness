// Production React component in its runtime-form context; isolated API fixtures.
import assert from 'node:assert/strict'
import fs from 'node:fs/promises'
import os from 'node:os'
import path from 'node:path'
import { createRequire } from 'node:module'
import { randomUUID } from 'node:crypto'
import { fileURLToPath } from 'node:url'
const root = fileURLToPath(new URL('../', import.meta.url)).replace(/\/$/, '')
const require = createRequire(root + '/web/package.json')
const { build, preview } = await import(require.resolve('vite'))
const { chromium } = await import(root + '/src/Harness.BrowserRuntime/node_modules/playwright/index.mjs')
const name = `.skill-mode-check-${randomUUID()}.html`, htmlPath = root + '/web/' + name
const output = await fs.mkdtemp(path.join(os.tmpdir(), 'harness-skill-mode-'))
const html = `<!doctype html><html><body><button id="show">Show settings</button><button id="hide">Hide settings</button><div id="root"></div><script type="module">
import { sessionTransport } from '/src/sessionTransport.ts'
sessionTransport.bind({ sessionContext: 'fixture-context', userId: 'fixture-user' })
import{createElement as h}from'react';import{createRoot}from'react-dom/client';import{SkillModeSettings}from'/src/SkillModeSettings.tsx';
const root=createRoot(document.getElementById('root'));window.submits=0;function show(){root.render(h('form',{onSubmit:e=>{e.preventDefault();window.submits++}},h(SkillModeSettings)))}document.getElementById('show').onclick=show;document.getElementById('hide').onclick=()=>root.render(null);show();
</script></body></html>`
let server, browser, ownsHtml = false, release
const failures = []
try {
  await fs.writeFile(htmlPath, html, { flag: 'wx' }); ownsHtml = true
  await build({ configFile: false, root: root + '/web', logLevel: 'error', build: { outDir: output, emptyOutDir: false, rollupOptions: { input: htmlPath } } })
  server = await preview({ configFile: false, root: root + '/web', build: { outDir: output }, preview: { host: '127.0.0.1', port: 0 }, logLevel: 'error' })
  browser = await chromium.launch({ headless: true, executablePath: process.env.HARNESS_TEST_CHROMIUM_EXECUTABLE || undefined })
  const page = await browser.newPage(); page.setDefaultTimeout(15000)
  const origin = 'http://127.0.0.1:' + server.httpServer.address().port
  const errors = [], writes = []
  let mode = 'shadow', failGet = true, failPut = false, invalid = false, slow = false
  page.on('pageerror', error => errors.push(error.message))
  await page.route('**/*', async route => {
    const request = route.request(), url = new URL(request.url())
    if (url.origin !== origin) { errors.push('Unexpected external request'); return route.abort() }
    if (!url.pathname.startsWith('/api/')) return route.continue()
    assert.equal(url.pathname, '/api/skills/settings')
    if (slow) await new Promise(resolve => { release = resolve })
    if (request.method() === 'PUT') {
      writes.push(request.postDataJSON())
      if (failPut) return route.fulfill({ status: 503, json: { error: 'Controlled save failure' } })
      mode = request.postDataJSON().mode
    } else if (failGet) return route.fulfill({ status: 503, json: { error: 'Controlled load failure' } })
    return route.fulfill({ json: { mode: invalid ? 'bad-mode' : mode } })
  })
  await page.goto(origin + '/' + name)
  const select = page.getByLabel('Skill use across all agents')
  await page.getByRole('alert').filter({ hasText: 'Controlled load failure' }).waitFor()
  assert.equal(await select.isDisabled(), true)
  failGet = false
  await page.getByRole('button', { name: 'Reload skill mode' }).click()
  await page.waitForFunction(() => document.querySelector('select')?.value === 'shadow')
  assert.equal(await page.getByRole('alert').count(), 0)
  assert.equal(writes.length, 0)
  await select.selectOption('active')
  await page.getByText('Skill mode saved.', { exact: true }).waitFor()
  assert.equal(await select.inputValue(), 'active')
  assert.deepEqual(writes, [{ mode: 'active' }])
  await page.getByText('Skills learned in Shadow stay unused until you activate each one', { exact: false }).waitFor()
  failPut = true
  await select.selectOption('disabled')
  await page.getByRole('alert').filter({ hasText: 'Controlled save failure' }).waitFor()
  assert.equal(await select.inputValue(), 'active')
  assert.equal(await page.getByText('Skill mode saved.', { exact: true }).count(), 0)
  failPut = false
  await select.selectOption('disabled')
  await page.getByText('Skill mode saved.', { exact: true }).waitFor()
  assert.equal(await select.inputValue(), 'disabled')
  await select.selectOption('shadow')
  await page.waitForFunction(() => document.querySelector('select')?.value === 'shadow' && !document.querySelector('select').disabled)
  // Keyboard only: the field is disabled while its own save runs, and has the focus again when the save ends,
  // so the arrow keys keep working.
  await select.focus()
  await page.keyboard.press('ArrowUp')
  await page.waitForFunction(() => document.querySelector('select')?.value === 'disabled' && !document.querySelector('select').disabled)
  assert.equal(await page.evaluate(() => document.activeElement.tagName), 'SELECT')
  await page.keyboard.press('ArrowDown')
  await page.waitForFunction(() => document.querySelector('select')?.value === 'shadow' && !document.querySelector('select').disabled)
  assert.equal(await page.evaluate(() => document.activeElement.tagName), 'SELECT')
  invalid = true
  await select.selectOption('active')
  await page.getByRole('alert').filter({ hasText: 'Invalid skill-mode response.' }).waitFor()
  assert.equal(await select.inputValue(), 'shadow')
  invalid = false
  await page.getByRole('button', { name: 'Reload skill mode' }).click()
  await page.waitForFunction(() => document.querySelector('select')?.value === 'active' && !document.querySelector('select').disabled)
  // Navigation cancels both initial loads and in-flight writes. Remount reads authority.
  for (const method of ['GET', 'PUT']) {
    if (method === 'GET') await page.locator('#hide').click()
    slow = true
    const [pending] = await Promise.all([
      page.waitForRequest(request => request.method() === method && new URL(request.url()).pathname === '/api/skills/settings'),
      method === 'GET' ? page.locator('#show').click() : select.selectOption('disabled'),
    ])
    assert.equal(await select.isDisabled(), true)
    const aborted = page.waitForEvent('requestfailed', { predicate: request => request === pending })
    await page.locator('#hide').click()
    await aborted
    slow = false; release(); release = undefined
    await page.locator('#show').click()
    await page.waitForFunction(() => document.querySelector('select') && !document.querySelector('select').disabled)
    assert.equal(await select.inputValue(), mode)
    assert.equal(await page.getByRole('alert').count(), 0)
    assert.equal(await page.getByText('Skill mode saved.', { exact: true }).count(), 0)
  }
  assert.equal(await page.evaluate(() => window.submits), 0)
  assert.equal(await page.locator('form form').count(), 0)
  assert.deepEqual(errors, [])
  console.log('Production Chromium skill settings passed: load failure/retry, active/shadow/disabled immediate save, failed save recovery, invalid response rejection, GET/PUT navigation cancellation, remount reconciliation, no parent form submission.')
} catch (error) { failures.push(error) }
finally {
  release?.()
  const cleanup = await Promise.allSettled([browser?.close(), server?.httpServer.close ? new Promise((resolve, reject) => server.httpServer.close(error => error ? reject(error) : resolve())) : undefined, ownsHtml ? fs.unlink(htmlPath) : undefined, fs.rm(output, { recursive: true, force: true })])
  for (const result of cleanup) if (result.status === 'rejected') failures.push(result.reason)
}
if (failures.length) throw new AggregateError(failures, 'Skill mode settings regression check failed.')
