// Feedback in the production App (docs/design/feedback.md), in isolated Chromium under the deployment's Content-Security-
// Policy (deploy/nginx-security-headers.conf): the header button on several views and widths, the dialog's focus, draft
// retention and validation, paste and file upload with refusals, "Take screenshot" (hidden dialog, captured image without
// it), submission, Account → Feedback, Settings → Feedback triage and its badge, and a User without the administrator view.
// localhost-only fixtures; no persisted data. Run: npm --prefix web run test:feedback (nonzero on any failure).
import assert from 'node:assert/strict'
import fs from 'node:fs/promises'
import os from 'node:os'
import path from 'node:path'
import zlib from 'node:zlib'
import { randomUUID } from 'node:crypto'
import { createRequire } from 'node:module'
import { fileURLToPath } from 'node:url'
import { agentId, installAppFixture } from './feedback-app-fixture.mjs'
import { fixtureUserId, installFetchEventStreams } from './session-test-fixture.mjs'

const root = fileURLToPath(new URL('../', import.meta.url)).replace(/\/$/, '')
const require = createRequire(root + '/web/package.json')
const { build, preview } = await import(require.resolve('vite'))
const { chromium } = await import(root + '/src/Harness.BrowserRuntime/node_modules/playwright/index.mjs')
const csp = (await fs.readFile(root + '/deploy/nginx-security-headers.conf', 'utf8')).match(/Content-Security-Policy "([^"]+)"/)[1]
const output = await fs.mkdtemp(path.join(os.tmpdir(), 'harness-feedback-'))
const checks = [], failures = []
let browser, server

/** A real grayscale PNG of the given size whose rows are a gradient, plus an optional ancillary chunk of `padding` bytes. */
function png(width, height, padding = 0) {
  const chunk = (type, data) => {
    const body = Buffer.concat([Buffer.from(type, 'ascii'), data])
    const out = Buffer.alloc(12 + data.length)
    out.writeUInt32BE(data.length, 0)
    body.copy(out, 4)
    out.writeUInt32BE(zlib.crc32(body), 8 + data.length)
    return out
  }
  const header = Buffer.alloc(13)
  header.writeUInt32BE(width, 0); header.writeUInt32BE(height, 4); header[8] = 8
  const rows = Buffer.alloc((width + 1) * height)
  for (let y = 0; y < height; y++) for (let x = 0; x < width; x++) rows[y * (width + 1) + 1 + x] = (x * 7 + y * 3) & 255
  return Buffer.concat([Buffer.from([137, 80, 78, 71, 13, 10, 26, 10]), chunk('IHDR', header),
    ...(padding ? [chunk('tEXt', Buffer.alloc(padding))] : []), chunk('IDAT', zlib.deflateSync(rows)), chunk('IEND', Buffer.alloc(0))])
}
const pngSize = (bytes) => ({ width: bytes.readUInt32BE(16), height: bytes.readUInt32BE(20) })

/** The server's feedback model, enough to drive the views: submissions, statuses and the admin routes. */
function feedbackServer(role) {
  const items = [], requests = []
  const summary = (item, administrator) => ({ id: item.id, category: item.category, excerpt: item.body.slice(0, 280), status: item.status,
    screenshotCount: item.screenshots.length, createdAt: item.createdAt, updatedAt: item.updatedAt,
    submitter: administrator ? { id: item.owner, displayName: item.owner === fixtureUserId ? 'Fixture user' : 'Other user', username: 'u' } : null,
    duplicateOf: administrator ? item.duplicateOf : null, revision: administrator ? item.revision : null })
  const detail = (item, administrator) => ({ summary: summary(item, administrator), body: item.body, context: item.context,
    adminNote: administrator ? item.adminNote : null, statusChangedBy: null, statusChangedAt: null, own: item.owner === fixtureUserId,
    screenshots: item.screenshots.map((shot, ordinal) => ({ id: shot.id, ordinal, ...pngSize(shot.bytes), byteLength: shot.bytes.length,
      url: `/api/feedback/${item.id}/screenshots/${shot.id}` })) })
  const administrator = role === 'Administrator'
  const add = (owner, category, body, status = 'new') => {
    const stamp = new Date(Date.UTC(2026, 10, 1 + items.length)).toISOString()
    const item = { id: randomUUID(), owner, category, body, status, context: null, screenshots: [], createdAt: stamp, updatedAt: stamp,
      revision: 1, adminNote: null, duplicateOf: null }
    items.unshift(item)
    return item
  }
  const handle = async (request, url) => {
    const method = request.method(), p = url.pathname
    requests.push(`${method} ${p}${url.search}`)
    if (p.startsWith('/api/admin/') && !administrator) return { status: 403, json: { error: 'Forbidden' } }
    if (p === '/api/feedback' && method === 'POST') {
      const form = await new Request('http://fixture.invalid/', { method: 'POST', headers: { 'Content-Type': request.headers()['content-type'] },
        body: request.postDataBuffer() }).formData()
      const item = add(fixtureUserId, form.get('category'), form.get('body'))
      item.context = form.has('context') ? JSON.parse(form.get('context')) : null
      for (const file of form.getAll('screenshots')) item.screenshots.push({ id: randomUUID(), bytes: Buffer.from(await file.arrayBuffer()), name: file.name })
      return { status: 201, json: detail(item, administrator) }
    }
    if (p === '/api/feedback' && method === 'GET') return { json: { items: items.filter((item) => item.owner === fixtureUserId).map((item) => summary(item, false)), nextBefore: null, newCount: null } }
    const shot = /^\/api\/feedback\/([^/]+)\/screenshots\/([^/]+)$/.exec(p)
    if (shot) {
      const found = items.find((item) => item.id === shot[1])?.screenshots.find((item) => item.id === shot[2])
      assert.ok(url.searchParams.has('sessionContext'), 'Screenshot images carry the session context')
      return found ? { status: 200, contentType: 'image/png', body: found.bytes } : { status: 404, json: { error: 'not found' } }
    }
    const one = /^\/api\/feedback\/([^/]+)$/.exec(p)
    if (one && method === 'GET') {
      const item = items.find((value) => value.id === one[1])
      return item ? { json: detail(item, administrator) } : { status: 404, json: { error: 'That feedback does not exist.' } }
    }
    if (p === '/api/admin/feedback/summary') return { json: { newCount: items.filter((item) => item.status === 'new').length } }
    if (p === '/api/admin/feedback') {
      const category = url.searchParams.get('category'), status = url.searchParams.get('status')
      return { json: { items: items.filter((item) => (!category || item.category === category) && (!status || item.status === status)).map((item) => summary(item, true)),
        nextBefore: null, newCount: items.filter((item) => item.status === 'new').length } }
    }
    const update = /^\/api\/admin\/feedback\/([^/]+)$/.exec(p)
    if (update && method === 'PUT') {
      const item = items.find((value) => value.id === update[1]), body = request.postDataJSON()
      assert.deepEqual(Object.keys(body).sort(), ['adminNote', 'duplicateOf', 'expectedRevision', 'status'])
      if (body.expectedRevision !== item.revision) return { status: 409, json: { error: 'Someone else changed this feedback.', code: 'revision_conflict' } }
      Object.assign(item, { status: body.status, duplicateOf: body.duplicateOf, adminNote: body.adminNote || null, revision: item.revision + 1 })
      return { json: detail(item, true) }
    }
    return null
  }
  return { items, requests, add, handle }
}

async function check(name, action) {
  try { await action(); checks.push(name) } catch (error) { failures.push({ name, error: error.stack ?? String(error) }) }
}

/** Mean per-channel difference (0-255) between two PNGs, compared in the page at the first one's size. */
const imageDifference = (page, a, b) => page.evaluate(async ([first, second]) => {
  const decode = async (base64) => createImageBitmap(new Blob([Uint8Array.from(atob(base64), (c) => c.charCodeAt(0))], { type: 'image/png' }))
  const [x, y] = await Promise.all([decode(first), decode(second)])
  const draw = (bitmap) => { const context = new OffscreenCanvas(x.width, x.height).getContext('2d'); context.drawImage(bitmap, 0, 0, x.width, x.height); return context.getImageData(0, 0, x.width, x.height).data }
  const [p, q] = [draw(x), draw(y)]
  let sum = 0
  for (let i = 0; i < p.length; i += 4) sum += (Math.abs(p[i] - q[i]) + Math.abs(p[i + 1] - q[i + 1]) + Math.abs(p[i + 2] - q[i + 2])) / 3
  return sum / (x.width * x.height)
}, [a.toString('base64'), b.toString('base64')])

async function openPage(role, viewport, origin) {
  const context = await browser.newContext({ viewport, locale: 'en-US' })
  const page = await context.newPage()
  page.setDefaultTimeout(15_000)
  const errors = [], cspViolations = []
  page.on('pageerror', (error) => errors.push(error.message))
  page.on('console', (message) => { if (/Content Security Policy/.test(message.text())) cspViolations.push(message.text()) })
  await page.addInitScript(installFetchEventStreams)
  await page.addInitScript(() => {
    window.EventSource = class extends EventTarget { constructor(url) { super(); this.url = url; this.readyState = 1 } close() { this.readyState = 2 } }
  })
  const server = feedbackServer(role)
  await installAppFixture(page, { origin, errors, feedback: server.handle, role })
  // The document gets the production policy; scripts, styles and API routes are fulfilled under it.
  await page.route((url) => url.origin === origin && (url.pathname === '/' || url.pathname === '/index.html'), async (route) => {
    const response = await route.fetch()
    await route.fulfill({ response, headers: { ...response.headers(), 'content-security-policy': csp } })
  })
  return { context, page, errors, cspViolations, server }
}

const headerButton = (page) => page.getByRole('banner').getByRole('button', { name: /^Feedback/ })
const dialog = (page) => page.getByRole('dialog', { name: 'Send feedback' })

async function assertRightMost(page) {
  const layout = await page.evaluate(() => {
    const header = document.querySelector('header.topbar')
    const button = header.querySelector('.feedback-button')
    const others = [...header.children].filter((element) => element !== button && getComputedStyle(element).display !== 'none')
    const box = button.getBoundingClientRect()
    return { last: header.lastElementChild === button, right: box.right, width: innerWidth, othersRight: Math.max(...others.map((element) => element.getBoundingClientRect().right)),
      top: box.top }
  })
  assert.ok(layout.last, 'The Feedback button is the header’s last item')
  assert.ok(layout.right >= layout.othersRight, `Feedback is right-most (${layout.right} >= ${layout.othersRight})`)
  assert.ok(layout.width - layout.right < 24, `Feedback is at the right edge (${layout.width - layout.right}px)`)
  assert.ok(layout.top < 24, 'Feedback is at the top')
}

try {
  await build({ configFile: root + '/web/vite.config.ts', root: root + '/web', logLevel: 'error', build: { outDir: output, emptyOutDir: false } })
  server = await preview({ configFile: false, root: root + '/web', build: { outDir: output }, preview: { host: '127.0.0.1', port: 0 }, logLevel: 'error' })
  const origin = 'http://127.0.0.1:' + server.httpServer.address().port
  browser = await chromium.launch({ headless: true, executablePath: process.env.HARNESS_TEST_CHROMIUM_EXECUTABLE || undefined })

  // The main bundle does not carry the capture library: it is a separate chunk loaded on first use.
  await check('html2canvas is a lazily loaded chunk, not in the entry bundle', async () => {
    const html = await fs.readFile(path.join(output, 'index.html'), 'utf8')
    const entries = [...html.matchAll(/(?:src|href)="\/(assets\/[^"]+\.js)"/g)].map((match) => match[1])
    assert.ok(entries.length > 0)
    for (const entry of entries) assert.ok(!(await fs.readFile(path.join(output, entry), 'utf8')).includes('html2canvas'), entry)
    const chunks = (await fs.readdir(path.join(output, 'assets'))).filter((name) => name.endsWith('.js'))
    const contents = await Promise.all(chunks.map((name) => fs.readFile(path.join(output, 'assets', name), 'utf8')))
    assert.equal(contents.filter((text) => text.includes('html2canvas')).length >= 1, true)
  })

  const admin = await openPage('Administrator', { width: 1400, height: 900 }, origin)
  const { page } = admin
  await page.goto(origin + '/#/chat')
  await page.getByText('Release check').first().click()
  await page.getByText('The release check passed.').waitFor()

  await check('the Feedback button is the top-right item on Chat, Memory Wiki, Settings and Account', async () => {
    for (const view of ['chat', 'memory-wiki', 'settings', 'account']) {
      if (view !== 'chat') await page.getByRole('navigation', { name: 'Primary navigation' }).getByRole('button', { name: new RegExp(`^${view === 'memory-wiki' ? 'Memory Wiki' : view[0].toUpperCase() + view.slice(1)}`) }).click()
      await headerButton(page).waitFor()
      await assertRightMost(page)
      assert.equal(await headerButton(page).getAttribute('aria-haspopup'), 'dialog')
      await page.getByRole('banner').getByText('Feedback', { exact: true }).waitFor()
    }
    await page.getByRole('navigation', { name: 'Primary navigation' }).getByRole('button', { name: /^Chat/ }).click()
  })

  await check('the dialog is modal, labelled, takes focus, and Escape closes it back to the button', async () => {
    await headerButton(page).click()
    await dialog(page).waitFor()
    assert.equal(await dialog(page).evaluate((element) => element.matches(':modal') && element.tagName === 'DIALOG'), true)
    assert.equal(await page.evaluate(() => document.activeElement?.closest('dialog') !== null), true)
    assert.equal(await page.evaluate(() => document.activeElement?.getAttribute('value')), 'bug', 'focus starts on the first category')
    // The page behind is inert while it is open.
    assert.equal(await page.evaluate(() => { document.querySelector('header.topbar .feedback-button').focus(); return document.activeElement?.classList.contains('feedback-button') }), false)
    await page.keyboard.press('Escape')
    await dialog(page).waitFor({ state: 'detached' })
    assert.equal(await page.evaluate(() => document.activeElement?.classList.contains('feedback-button')), true)
  })

  await check('sending an empty draft names each missing field, linked to its control', async () => {
    await headerButton(page).click()
    await dialog(page).getByRole('button', { name: 'Send feedback' }).click()
    const body = dialog(page).getByLabel('Your feedback')
    await dialog(page).getByText('Describe your feedback.').waitFor()
    const describedBy = (await body.getAttribute('aria-describedby')).split(' ')
    assert.ok(await page.evaluate((ids) => ids.some((id) => document.getElementById(id)?.textContent === 'Describe your feedback.'), describedBy))
    assert.equal(await body.getAttribute('aria-invalid'), 'true')
    await dialog(page).getByText('Choose a category.').waitFor()
    assert.equal(admin.server.requests.filter((request) => request.startsWith('POST')).length, 0)
  })

  await check('closing keeps the draft for the page session and the button says so', async () => {
    await dialog(page).getByRole('radio', { name: /^Bug/ }).check()
    await dialog(page).getByLabel('Your feedback').fill('The send button hides behind the keyboard on phones.')
    await dialog(page).getByRole('button', { name: 'Close', exact: true }).click()
    await dialog(page).waitFor({ state: 'detached' })
    assert.equal(await headerButton(page).getAttribute('aria-label'), 'Feedback (draft saved)')
    // Another view and back: the draft is the shell's, not the view's.
    await page.getByRole('navigation', { name: 'Primary navigation' }).getByRole('button', { name: /^Settings/ }).click()
    await headerButton(page).click()
    assert.equal(await dialog(page).getByLabel('Your feedback').inputValue(), 'The send button hides behind the keyboard on phones.')
    assert.equal(await dialog(page).getByRole('radio', { name: /^Bug/ }).isChecked(), true)
    await page.keyboard.press('Escape')
    await page.getByRole('navigation', { name: 'Primary navigation' }).getByRole('button', { name: /^Chat/ }).click()
    await page.getByText('The release check passed.').waitFor()
  })

  await check('pasted and chosen PNGs are added; a non-PNG and an oversized PNG are refused with reasons', async () => {
    await headerButton(page).click()
    const pasted = png(64, 32)
    await dialog(page).getByLabel('Your feedback').focus()
    await page.evaluate((bytes) => {
      const transfer = new DataTransfer()
      transfer.items.add(new File([new Uint8Array(bytes)], 'image.png', { type: 'image/png' }))
      document.activeElement.dispatchEvent(new ClipboardEvent('paste', { clipboardData: transfer, bubbles: true, cancelable: true }))
    }, [...pasted])
    await dialog(page).getByRole('img', { name: 'Screenshot 1: Pasted image 1' }).waitFor()
    const input = dialog(page).locator('input[type=file]')
    await input.setInputFiles([{ name: 'chosen.png', mimeType: 'image/png', buffer: png(40, 20) },
      { name: 'notes.txt', mimeType: 'text/plain', buffer: Buffer.from('not an image at all, just text') },
      { name: 'large.png', mimeType: 'image/png', buffer: png(10, 10, 1_048_576) }])
    await dialog(page).getByRole('img', { name: 'Screenshot 2: chosen.png' }).waitFor()
    const alert = dialog(page).getByRole('alert')
    await alert.getByText('notes.txt is not a PNG image. Only PNG screenshots are accepted.').waitFor()
    await alert.getByText(/large\.png is 1\.0 MB; each screenshot may be at most 1 MB\./).waitFor()
    assert.equal(await dialog(page).getByRole('list').last().locator('li').count(), 2)
    // Removing one: the list follows.
    await dialog(page).getByRole('button', { name: 'Remove screenshot 2' }).click()
    assert.equal(await dialog(page).locator('.feedback-screenshot-list li').count(), 1)
    await input.setInputFiles([{ name: 'chosen.png', mimeType: 'image/png', buffer: png(40, 20) }])
    await dialog(page).getByRole('img', { name: 'Screenshot 2: chosen.png' }).waitFor()
    await page.keyboard.press('Escape')
  })

  let closedReference, openReference
  await check('Take screenshot hides the dialog and its backdrop while capturing, and the image shows Harness without it', async () => {
    await page.mouse.move(1, 899)
    await page.evaluate(() => document.activeElement?.blur())
    closedReference = await page.screenshot()
    await headerButton(page).click()
    await dialog(page).waitFor()
    await page.evaluate(() => document.activeElement?.blur())
    openReference = await page.screenshot()
    await page.evaluate(() => {
      const element = document.querySelector('dialog.feedback-dialog')
      window.__captureStates = []
      new MutationObserver(() => window.__captureStates.push({ hidden: getComputedStyle(element).visibility === 'hidden',
        backdrop: getComputedStyle(element, '::backdrop').backgroundColor })).observe(element, { attributes: true, attributeFilter: ['class'] })
    })
    await dialog(page).getByRole('button', { name: 'Take screenshot' }).click()
    await dialog(page).getByRole('img', { name: /^Screenshot 3: Screenshot of #\/chat/ }).waitFor()
    const states = await page.evaluate(() => window.__captureStates)
    assert.deepEqual(states.map((state) => state.hidden), [true, false])
    assert.equal(states[0].backdrop, 'rgba(0, 0, 0, 0)')
    assert.equal(await dialog(page).isVisible(), true, 'the dialog returns after the capture')
  })

  await check('sending posts the draft with its context and screenshots, then clears the draft', async () => {
    await dialog(page).getByRole('button', { name: 'Send feedback' }).click()
    await page.getByRole('dialog', { name: 'Thank you' }).waitFor()
    const sent = admin.server.items[0]
    assert.equal(sent.category, 'bug')
    assert.equal(sent.body, 'The send button hides behind the keyboard on phones.')
    assert.deepEqual(Object.keys(sent.context).sort(), ['devicePixelRatio', 'route', 'theme', 'timestamp', 'userAgent', 'view', 'viewport'])
    assert.equal(sent.context.route, '#/chat')
    assert.deepEqual(sent.context.viewport, { width: 1400, height: 900 })
    assert.equal(sent.screenshots.length, 3)
    for (const shot of sent.screenshots) assert.ok(shot.bytes.length <= 1_048_576 && shot.bytes.subarray(1, 4).toString() === 'PNG')
    const captured = sent.screenshots[2].bytes
    assert.deepEqual(pngSize(captured), { width: 1400, height: 900 })
    await page.getByRole('dialog', { name: 'Thank you' }).getByRole('button', { name: 'Close', exact: true }).click()
    assert.equal(await headerButton(page).getAttribute('aria-label'), 'Feedback')
    // The capture matches the page without the dialog, not the page with it.
    const withoutDialog = await imageDifference(page, captured, closedReference)
    const withDialog = await imageDifference(page, captured, openReference)
    checks.push(`captured screenshot differs from the page by ${withoutDialog.toFixed(2)} (and from the page with the dialog by ${withDialog.toFixed(2)})`)
    assert.ok(withoutDialog < 6, `capture fidelity ${withoutDialog}`)
    assert.ok(withDialog > withoutDialog * 3, `the dialog is not in the capture (${withDialog} vs ${withoutDialog})`)
  })

  await check('a capture larger than 1 MB is downscaled until it fits, as PNG', async () => {
    // A viewport of random pixels encodes far above 1 MB at full size.
    await page.evaluate(() => {
      const noise = document.createElement('canvas')
      noise.id = 'noise'
      noise.width = 1400; noise.height = 900
      const context = noise.getContext('2d'), image = context.createImageData(1400, 900)
      for (let i = 0; i < image.data.length; i++) image.data[i] = (i * 2654435761 >>> 13) & 255
      context.putImageData(image, 0, 0)
      noise.style.position = 'fixed'; noise.style.inset = '0'; noise.style.zIndex = '1'
      document.body.append(noise)
    })
    await headerButton(page).click()
    await dialog(page).getByRole('button', { name: 'Take screenshot' }).click()
    const thumbnail = dialog(page).getByRole('img', { name: /^Screenshot 1: Screenshot of/ })
    await thumbnail.waitFor()
    const detail = await dialog(page).locator('.feedback-screenshot-list small').first().textContent()
    const [, width, height, megabytes] = /^(\d+) × (\d+) · ([\d.]+) MB$/.exec(detail)
    assert.ok(Number(width) < 1400 && Number(height) < 900 && Number(megabytes) <= 1, detail)
    assert.ok(Math.abs(Number(width) / Number(height) - 1400 / 900) < 0.01, 'the aspect ratio is kept')
    await dialog(page).getByRole('button', { name: 'Discard draft' }).click()
    await dialog(page).getByRole('button', { name: 'Confirm discard draft' }).click()
    await dialog(page).waitFor({ state: 'detached' })
    assert.equal(await headerButton(page).getAttribute('aria-label'), 'Feedback')
    await page.evaluate(() => document.getElementById('noise').remove())
  })

  await check('Account → Feedback lists what this account sent and opens it with its screenshots', async () => {
    await page.getByRole('navigation', { name: 'Primary navigation' }).getByRole('button', { name: /^Account/ }).click()
    await page.getByRole('button', { name: /^Feedback What you sent/ }).click()
    const row = page.getByRole('button', { name: /Bug · .*3 screenshots New The send button hides/ })
    await row.click()
    await page.getByText('The send button hides behind the keyboard on phones.', { exact: true }).waitFor()
    const images = page.locator('.feedback-gallery img')
    await images.nth(2).waitFor()
    assert.equal(await images.count(), 3)
    await images.first().evaluate((image) => image.decode())
    assert.equal(await images.first().evaluate((image) => image.naturalWidth), 64)
  })

  await check('Settings → Feedback lists, filters, opens a lightbox and changes a status; the badges follow', async () => {
    admin.server.add('00000000-0000-4000-8000-0000000000aa', 'enhancement', 'Please add a light theme.')
    admin.server.add('00000000-0000-4000-8000-0000000000ab', 'other', 'Already handled.', 'done')
    await page.reload()
    const settingsNav = page.getByRole('navigation', { name: 'Primary navigation' }).getByRole('button', { name: /^Settings/ })
    await settingsNav.getByLabel('2 new feedback').waitFor()
    await settingsNav.click()
    await page.getByRole('button', { name: /^Feedback Submissions to triage/ }).click()
    const table = page.locator('.feedback-table')
    await table.waitFor()
    assert.equal(await table.locator('tbody tr').count(), 3)
    await page.locator('.feedback-filters').getByLabel('Status').selectOption('new')
    await page.waitForFunction(() => document.querySelectorAll('.feedback-table tbody tr').length === 2)
    assert.ok(admin.server.requests.includes('GET /api/admin/feedback?status=new'))
    await page.locator('.feedback-filters').getByLabel('Category').selectOption('bug')
    await page.waitForFunction(() => document.querySelectorAll('.feedback-table tbody tr').length === 1)
    await table.getByRole('button', { name: /The send button hides/ }).click()
    await page.getByRole('button', { name: 'Open screenshot 1 of 3' }).click()
    const lightbox = page.getByRole('dialog', { name: 'Screenshot 1 of 3' })
    await lightbox.getByRole('img').evaluate((image) => image.decode())
    await lightbox.getByRole('button', { name: 'Next' }).click()
    await page.getByRole('dialog', { name: 'Screenshot 2 of 3' }).waitFor()
    await page.keyboard.press('Escape')
    const triage = page.locator('form.feedback-triage')
    await triage.getByLabel('Status').selectOption('duplicate')
    assert.equal(await triage.getByRole('button', { name: 'Save' }).isDisabled(), true, 'a duplicate needs its original')
    await triage.getByLabel('Status').selectOption('triaged')
    await triage.getByLabel('Note for Administrators').fill('Reproduced on Android.')
    await triage.getByRole('button', { name: 'Save' }).click()
    await page.waitForFunction(() => document.querySelector('.feedback-table tbody tr .status-chip')?.textContent === 'Triaged')
    assert.equal(admin.server.items.find((item) => item.body.startsWith('The send')).status, 'triaged')
    await settingsNav.getByLabel('1 new feedback').waitFor()
    await page.getByRole('navigation', { name: 'Settings sections' }).getByText('1 new feedback').waitFor()
  })

  await check('the administrator session met no CSP violation but html2canvas’s two known ones, no page error or unexpected request', async () => {
    // html2canvas measures text baselines with a 1×1 data: GIF and writes a <style> for pseudo-elements into its clone; the
    // policy blocks both and the capture proceeds without them (docs/design/feedback.md section 3).
    const known = [/^Loading the image 'data:image\/gif;base64,R0lGODlhAQABAIAAAAAAAP\/\/\/yH5BAEAAAAALAAAAAABAAEAAAIBRAA7' violates .*img-src 'self'/,
      /^Applying inline style violates the following Content Security Policy directive 'style-src 'self''/]
    assert.deepEqual(admin.cspViolations.filter((text) => !known.some((pattern) => pattern.test(text))), [])
    assert.ok(admin.cspViolations.length > 0, 'the known violations still occur (else this allowance is stale)')
    assert.deepEqual(admin.errors, [])
  })
  await admin.context.close()

  // A phone-width User: the button collapses to its icon and keeps its name; there is no administrator view or poll.
  const user = await openPage('User', { width: 390, height: 800 }, origin)
  await user.page.goto(origin + '/')
  await check('on a phone the button is the icon alone, still named Feedback and still top-right', async () => {
    await headerButton(user.page).waitFor()
    await assertRightMost(user.page)
    assert.equal(await user.page.locator('.feedback-button-label').evaluate((element) => element.getBoundingClientRect().width), 1)
    assert.equal(await headerButton(user.page).getAttribute('aria-label'), 'Feedback')
  })
  await check('a User has no Settings or administrator feedback, and the client never asks for it', async () => {
    await user.page.getByRole('button', { name: /^Navigation:/ }).click()
    assert.equal(await user.page.getByRole('navigation', { name: 'Primary navigation' }).getByRole('button', { name: /^Settings/ }).count(), 0)
    await user.page.goto(origin + '/#/settings')
    await user.page.getByText(/Settings/).first().waitFor()
    await user.page.waitForTimeout(500)
    assert.equal(await user.page.locator('.feedback-table').count(), 0)
    assert.deepEqual(user.server.requests.filter((request) => request.includes('/api/admin/')), [])
    assert.deepEqual(user.cspViolations, [])
    assert.deepEqual(user.errors, [])
  })
  await user.context.close()
} catch (error) {
  failures.push({ name: 'setup', error: error.stack ?? String(error) })
} finally {
  await browser?.close()
  await new Promise((resolve) => server ? server.httpServer.close(resolve) : resolve())
  await fs.rm(output, { recursive: true, force: true })
}
for (const name of checks) console.log('ok -', name)
for (const failure of failures) console.error('FAIL -', failure.name, '\n', failure.error)
console.log(`${checks.length} passed, ${failures.length} failed`)
process.exitCode = failures.length ? 1 : 0
