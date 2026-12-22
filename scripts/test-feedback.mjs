// Feedback in the production App (docs/design/feedback.md), in isolated Chromium under the deployment's Content-Security-
// Policy (deploy/nginx-security-headers.conf): the header button on several views and widths, the dialog's focus, draft
// retention and validation, paste and file upload with refusals, "Take screenshot" (hidden dialog, captured image without
// it), submission, Account → Feedback, Settings → Feedback's review tabs and badge, the curator conversation, Mark ready,
// the overview and a topic decision, the Feedback curation role in Settings → Providers, and a User without the
// administrator view.
// localhost-only fixtures; no persisted data. Run: npm --prefix web run test:feedback (nonzero on any failure).
import assert from 'node:assert/strict'
import fs from 'node:fs/promises'
import os from 'node:os'
import path from 'node:path'
import zlib from 'node:zlib'
import { randomUUID } from 'node:crypto'
import { createRequire } from 'node:module'
import { fileURLToPath, pathToFileURL } from 'node:url'
import { agentId, curationRoleRequests, installAppFixture, providerId } from './feedback-app-fixture.mjs'
import { fixtureUserId, installFetchEventStreams } from './session-test-fixture.mjs'

const root = fileURLToPath(new URL('../', import.meta.url)).replace(/\/$/, '')
const require = createRequire(root + '/web/package.json')
const { build, preview } = await import(pathToFileURL(require.resolve('vite')).href)
const { chromium } = await import(pathToFileURL(path.join(root, 'src/Harness.BrowserRuntime/node_modules/playwright/index.mjs')).href)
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

const analysis = (summary) => ({ summary, verdict: 'actionable', verdictReason: 'Reproducible from the layout.', severity: 'medium', size: 'S',
  areas: ['Chat'], analysis: 'The composer row cannot wrap.', sources: [{ path: 'web/src/Composer.tsx', startLine: 10, endLine: 20, note: 'Row' }],
  links: [{ url: 'https://developer.mozilla.org/en-US/docs/Web/CSS/flex-wrap', title: 'flex-wrap' }, { url: 'javascript:alert(1)', title: 'Unsafe link' }],
  related: [], relatedTopics: [] })

/**
 * The server's feedback model, enough to drive the views: submissions with the submitter's status, the review workflow
 * (each submission gets a triage at once; an Administrator's message gets a curator reply on the next read, as the worker
 * would), Mark ready into a topic, topic decisions, and the admin routes.
 */
function feedbackServer(role) {
  let failNextList = false
  const items = [], requests = [], topics = []
  const stamp = () => new Date().toISOString()
  const status = (item) => item.reviewState === 'declined' ? 'declined' : item.resolution ?? (item.reviewState === 'awaiting_review' ? 'received' : 'under_review')
  const summary = (item, administrator) => ({ id: item.id, category: item.category, excerpt: item.body.slice(0, 280), status: status(item),
    screenshotCount: item.screenshots.length, createdAt: item.createdAt, updatedAt: item.updatedAt,
    submitter: administrator ? { id: item.owner, displayName: item.owner === fixtureUserId ? 'Fixture user' : 'Other user', username: 'u' } : null,
    reviewState: administrator ? item.reviewState : null, resolution: administrator ? item.resolution : null, revision: administrator ? item.revision : null,
    curation: administrator ? { verdict: item.messages.findLast((message) => message.analysis)?.analysis.verdict ?? null,
      summary: item.messages.findLast((message) => message.analysis)?.analysis.summary ?? null, jobKind: item.job?.kind ?? null, jobState: item.job ? 'pending' : null } : null,
    topicId: administrator ? item.topicId : null })
  const detail = (item, administrator) => ({ summary: summary(item, administrator), body: item.body, context: item.context,
    adminNote: administrator ? item.adminNote : null, stateChangedBy: null, stateChangedAt: null, own: item.owner === fixtureUserId,
    screenshots: item.screenshots.map((shot, ordinal) => ({ id: shot.id, ordinal, ...pngSize(shot.bytes), byteLength: shot.bytes.length,
      url: `/api/feedback/${item.id}/screenshots/${shot.id}` })) })
  const message = (item, kind, body, extra = {}) => item.messages.push({ id: randomUUID(), sequence: item.messages.length + 1, kind, author: null, body,
    analysis: null, provider: null, model: null, steps: null, promptTokens: null, completionTokens: null, createdAt: stamp(), ...extra })
  const administrator = role === 'Administrator'
  const add = (owner, category, body, reviewState = 'awaiting_review') => {
    const created = new Date(Date.UTC(2026, 10, 1 + items.length)).toISOString()
    const item = { id: randomUUID(), owner, category, body, reviewState, resolution: null, context: null, screenshots: [], createdAt: created, updatedAt: created,
      revision: 1, adminNote: null, messages: [], job: null, direction: null, topicId: null }
    message(item, 'triage', `Actionable: ${body}`, { analysis: analysis(body), provider: 'Fixture curator', model: 'fixture-model', steps: 3 })
    items.unshift(item)
    return item
  }
  const review = (item) => {
    // The curator answers an Administrator's message by the next read, as the worker would.
    if (item.job?.kind === 'reply') {
      message(item, 'curator', 'Checked: it also happens in landscape.', { analysis: analysis('Hidden in landscape too.'), provider: 'Fixture curator', model: 'fixture-model', steps: 2 })
      item.job = null
      item.revision++
    }
    return { messages: item.messages, jobs: item.job ? [{ id: item.job.id, kind: item.job.kind, state: 'pending', attempts: 0, availableAt: stamp(), lastError: null }] : [],
      topic: item.topicId ? { id: item.topicId, title: topics.find((topic) => topic.id === item.topicId)?.content.title ?? null } : null,
      direction: item.direction, declineReason: null, readySequence: item.readySequence ?? null, revision: item.revision }
  }
  const topicView = (topic) => {
    const members = items.filter((item) => item.topicId === topic.id)
    return { ...topic, reports: members.length, priority: 50 + members.length * 10, firstReport: members.at(-1)?.createdAt ?? null, lastReport: members[0]?.createdAt ?? null,
      stale: false, createdAt: stamp(), updatedAt: stamp(),
      members: members.map((item) => ({ feedbackId: item.id, category: item.category, excerpt: item.body.slice(0, 280), direction: item.direction,
        contribution: 'The first report.', submitter: 'Fixture user', screenshotCount: item.screenshots.length, createdAt: item.createdAt, joinedAt: stamp() })) }
  }
  const counts = () => ({ awaitingReview: items.filter((item) => item.reviewState === 'awaiting_review').length,
    inDiscussion: items.filter((item) => item.reviewState === 'in_discussion').length, ready: items.filter((item) => item.reviewState === 'ready').length,
    declined: items.filter((item) => item.reviewState === 'declined').length, topics: topics.length, failedJobs: 0, pendingJobs: items.filter((item) => item.job).length,
    curation: { configured: true, paused: false, reason: null, provider: { id: providerId, name: 'Fixture provider', model: 'fixture-model', leavesNetwork: true } } })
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
      if (item.body.startsWith('A second note')) return { status: 201, json: {} }
      return { status: 201, json: detail(item, administrator) }
    }
    if (p === '/api/feedback' && method === 'GET') return { json: { items: items.filter((item) => item.owner === fixtureUserId).map((item) => summary(item, false)), nextBefore: null } }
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
    if (p === '/api/admin/feedback/summary') return { json: counts() }
    if (p === '/api/admin/feedback') {
      if (failNextList) {
        failNextList = false
        return { status: 503, json: { error: 'Feedback temporarily unavailable' } }
      }
      const category = url.searchParams.get('category'), state = url.searchParams.get('state')
      return { json: { items: items.filter((item) => (!category || item.category === category) && (!state || item.reviewState === state)).map((item) => summary(item, true)),
        nextBefore: null } }
    }
    if (p === '/api/admin/feedback/topics') return { json: { topics: topics.map(topicView) } }
    if (p === '/api/admin/feedback/overview/refresh' && method === 'POST') return { status: 202, body: '' }
    const topicStatus = /^\/api\/admin\/feedback\/topics\/([^/]+)\/status$/.exec(p)
    if (topicStatus && method === 'PUT') {
      const topic = topics.find((value) => value.id === topicStatus[1]), body = request.postDataJSON()
      assert.equal(body.expectedRevision, topic.revision)
      topic.status = body.status
      topic.revision++
      for (const item of items.filter((value) => value.topicId === topic.id && value.reviewState === 'ready')) item.resolution = body.status === 'open' ? null : body.status
      return { status: 204 }
    }
    const action = /^\/api\/admin\/feedback\/([^/]+)\/(review|note|messages|ready|decline|reopen)$/.exec(p)
    if (action) {
      const item = items.find((value) => value.id === action[1])
      if (!item) return { status: 404, json: { error: 'That feedback does not exist.', code: 'not_found' } }
      if (action[2] === 'review') return { json: review(item) }
      const body = request.postDataJSON()
      if (body.expectedRevision !== item.revision) return { status: 409, json: { error: 'This feedback changed after you opened it.', code: 'revision_conflict' } }
      item.revision++
      switch (action[2]) {
        case 'note': item.adminNote = body.adminNote || null; break
        case 'messages':
          assert.deepEqual(Object.keys(body).sort(), ['expectedRevision', 'text'])
          message(item, 'administrator', body.text, { author: { id: fixtureUserId, displayName: 'Fixture user' } })
          item.reviewState = 'in_discussion'
          item.job = { id: randomUUID(), kind: 'reply' }
          break
        case 'ready': {
          message(item, 'ready', body.direction, { author: { id: fixtureUserId, displayName: 'Fixture user' } })
          item.readySequence = item.messages.findLast((value) => value.analysis).sequence
          Object.assign(item, { reviewState: 'ready', direction: body.direction })
          // The overview step, at once: a new topic from this submission.
          const topic = { id: randomUUID(), status: 'open', version: 1, revision: 1, content: { title: 'Composer hidden on phones', description: 'The send button is out of reach.',
            category: 'bug', areas: ['Chat'], severity: 'medium', impact: 'high', size: 'S',
            findings: [{ text: 'Hidden behind the keyboard.', feedbackIds: [item.id], sources: [{ path: 'web/src/Composer.tsx', startLine: 10, endLine: 20, note: '' }], links: [] }] } }
          topics.push(topic)
          item.topicId = topic.id
          break
        }
        case 'decline': Object.assign(item, { reviewState: 'declined', direction: null }); message(item, 'declined', body.reason || null); break
        case 'reopen': Object.assign(item, { reviewState: 'in_discussion', direction: null, resolution: null }); message(item, 'reopened', null); break
      }
      return { json: { revision: item.revision } }
    }
    return null
  }
  return { items, requests, topics, add, handle, failNextList: () => { failNextList = true } }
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
    // Focus goes to the first control that needs an answer: the first category.
    await page.waitForFunction(() => document.activeElement?.getAttribute('type') === 'radio' && document.activeElement.getAttribute('aria-invalid') === 'true')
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

  await check('a pending screenshot read settles before the draft can be sent or discarded', async () => {
    await headerButton(page).click()
    await page.evaluate(() => {
      const read = Blob.prototype.arrayBuffer
      Blob.prototype.arrayBuffer = function () {
        Blob.prototype.arrayBuffer = read
        return new Promise((resolve) => { window.releaseScreenshotRead = () => resolve(read.call(this)) })
      }
    })
    try {
      await dialog(page).locator('input[type=file]').setInputFiles({ name: 'pending.png', mimeType: 'image/png', buffer: png(32, 16) })
      await page.waitForFunction(() => window.releaseScreenshotRead)
      assert.equal(await dialog(page).getByRole('button', { name: 'Send feedback' }).isDisabled(), true)
      assert.equal(await dialog(page).getByRole('button', { name: 'Discard draft' }).isDisabled(), true)
      await page.keyboard.press('Escape')
      assert.equal(await dialog(page).isVisible(), true)
    } finally {
      await page.evaluate(() => { window.releaseScreenshotRead?.(); delete window.releaseScreenshotRead })
    }
    await dialog(page).getByRole('img', { name: 'Screenshot 3: pending.png' }).waitFor()
    await dialog(page).getByRole('button', { name: 'Remove screenshot 3' }).click()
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
    await page.waitForFunction(() => document.activeElement?.textContent === 'Close' && document.activeElement.closest('dialog') !== null)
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

  await check('captures paint visible summaries and expanded content without disclosing collapsed text or fields', async () => {
    // Watch the text actually painted to the capture canvas. A tiny leaked field can pass a whole-image average.
    await page.evaluate(() => {
      const fixture = document.createElement('div')
      Object.assign(fixture.style, { position: 'fixed', inset: '100px auto auto 300px', zIndex: '10' })
      fixture.innerHTML = '<details><summary>VisibleSummary</summary>PrivateText<input value="PrivateDraft"><summary>ExtraSummary</summary></details>'
        + '<details>NoSummaryText<input value="NoSummaryDraft"></details>'
        + '<details open><summary>ExpandedSummary</summary>VisibleContent<input value="VisibleDraft"></details>'
        + '<span class="visually-hidden">HiddenLabel</span>'
      document.body.append(fixture)
      const painted = []
      const original = CanvasRenderingContext2D.prototype.fillText
      CanvasRenderingContext2D.prototype.fillText = function (text, ...args) {
        painted.push(text)
        return original.call(this, text, ...args)
      }
      window.finishDisclosureCapture = () => {
        CanvasRenderingContext2D.prototype.fillText = original
        const intact = fixture.querySelector('input').value === 'PrivateDraft' && fixture.querySelectorAll('details[open]').length === 1
        fixture.remove()
        return { intact, text: painted.join('') }
      }
    })
    let result
    try {
      await headerButton(page).click()
      await dialog(page).getByRole('button', { name: 'Take screenshot' }).click()
      await dialog(page).getByRole('img', { name: /^Screenshot 1: Screenshot of/ }).waitFor()
    } finally {
      result = await page.evaluate(() => {
        const value = window.finishDisclosureCapture()
        delete window.finishDisclosureCapture
        return value
      })
    }
    await dialog(page).getByRole('button', { name: 'Discard draft' }).click()
    await dialog(page).getByRole('button', { name: 'Confirm discard draft' }).click()
    await dialog(page).waitFor({ state: 'detached' })
    assert.ok(result.intact)
    for (const visible of ['VisibleSummary', 'ExpandedSummary', 'VisibleContent', 'VisibleDraft'])
      assert.ok(result.text.includes(visible), `missing visible content: ${visible}`)
    for (const hidden of ['PrivateText', 'PrivateDraft', 'ExtraSummary', 'NoSummaryText', 'NoSummaryDraft', 'HiddenLabel'])
      assert.ok(!result.text.includes(hidden), `disclosed hidden content: ${hidden}`)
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
    const row = page.getByRole('button', { name: /Bug · .*3 screenshots Received The send button hides/ })
    await row.click()
    // The opened submission's full text (the row above it shows the same short text as its excerpt).
    await page.locator('p.feedback-body').filter({ hasText: /^The send button hides behind the keyboard on phones\.$/ }).waitFor()
    const images = page.locator('.feedback-gallery img')
    await images.nth(2).waitFor()
    assert.equal(await images.count(), 3)
    await images.first().evaluate((image) => image.decode())
    assert.equal(await images.first().evaluate((image) => image.naturalWidth), 64)
    // A small image's size is given in kB, never as "0.00 MB".
    const sizes = await page.locator('.feedback-gallery small').allTextContents()
    assert.match(sizes[0], /^64 × 32 · \d+ kB$/)
    assert.ok(sizes.every((text) => !text.includes('0.00 MB')), sizes.join(' | '))
    // The diagnostic details read as the dialog named them when they were sent, not as stored field names.
    await page.locator('.feedback-context-view summary').click()
    assert.deepEqual(await page.locator('.feedback-context-view dt').allTextContents(), ['Page', 'Browser', 'Window', 'Time', 'Theme'])
    assert.equal(await page.locator('.feedback-context-view dd').nth(2).textContent(), '1400 × 900 at 1× pixel ratio')
  })

  await check('feedback sent while Account → Feedback is open appears in its list without a refresh', async () => {
    const rows = page.locator('.feedback-list > li')
    const before = await rows.count()
    await page.getByRole('region', { name: 'Your feedback' }).getByRole('button', { name: 'Send feedback' }).click()
    await dialog(page).getByRole('radio', { name: /Other/ }).check()
    await dialog(page).getByLabel('Your feedback').fill('A second note, sent from the Account page.')
    await dialog(page).getByRole('button', { name: 'Send feedback' }).click()
    await page.getByRole('status').filter({ hasText: 'the receipt could not be read' }).waitFor()
    await page.getByRole('dialog', { name: 'Thank you' }).getByRole('button', { name: 'Close', exact: true }).click()
    await page.getByRole('button', { name: /Other · .*Received A second note, sent from the Account page\./ }).waitFor()
    assert.equal(await rows.count(), before + 1)
    // Later checks count what awaits review from the first submission on.
    admin.server.items.splice(admin.server.items.findIndex((item) => item.body.startsWith('A second note')), 1)
  })

  await check('Settings → Feedback has a tab per review state with the awaiting-review badge, and opens the curator’s triage', async () => {
    admin.server.add('00000000-0000-4000-8000-0000000000aa', 'enhancement', 'Please add a light theme.')
    admin.server.add('00000000-0000-4000-8000-0000000000ab', 'other', 'Already handled.', 'declined')
    await page.reload()
    const settingsNav = page.getByRole('navigation', { name: 'Primary navigation' }).getByRole('button', { name: /^Settings/ })
    await settingsNav.getByLabel('2 feedback awaiting review').waitFor()
    await settingsNav.click()
    await page.getByRole('button', { name: /^Feedback Review and overview/ }).click()
    const tabs = page.getByRole('tablist', { name: 'Feedback by review state' })
    assert.deepEqual(await tabs.getByRole('tab').allTextContents(), ['Awaiting review22 awaiting review', 'In discussion (0)', 'Ready (0)', 'Declined (1)', 'Overview (0)'])
    assert.equal(await tabs.getByRole('tab', { name: /Awaiting review/ }).getAttribute('aria-selected'), 'true')
    // The curation state is said up front, with the outside-network warning.
    await page.getByRole('note').getByText(/Curated by Fixture provider/).waitFor()
    await page.getByRole('note').getByText(/outside your network/).waitFor()
    const table = page.locator('.feedback-table')
    await table.waitFor()
    assert.equal(await table.locator('tbody tr').count(), 2)
    assert.ok(admin.server.requests.includes('GET /api/admin/feedback?state=awaiting_review'))
    // Arrow keys move between tabs.
    await tabs.getByRole('tab', { name: /Awaiting review/ }).focus()
    await page.keyboard.press('ArrowRight')
    assert.equal(await tabs.getByRole('tab', { name: /In discussion/ }).getAttribute('aria-selected'), 'true')
    await page.getByText('No feedback in this tab yet.', { exact: true }).waitFor()
    assert.equal(await page.locator('.feedback-filters select').count(), 0)
    await page.keyboard.press('End')
    await page.keyboard.press('ArrowLeft')
    await page.waitForFunction(() => document.querySelectorAll('.feedback-table tbody tr').length === 1)
    await page.keyboard.press('Home')
    await page.waitForFunction(() => document.querySelectorAll('.feedback-table tbody tr').length === 2)
    admin.server.failNextList()
    await page.locator('.feedback-filters').getByLabel('Category').selectOption('bug')
    await page.getByRole('alert').filter({ hasText: 'Feedback temporarily unavailable' }).getByRole('button', { name: 'Retry' }).click()
    await page.waitForFunction(() => document.querySelectorAll('.feedback-table tbody tr').length === 1)
    await table.getByRole('button', { name: /The send button hides/ }).click()
    const review = page.getByRole('region', { name: /^Bug from Fixture user/ })
    // The review opens below the list: it takes focus and comes into view, so opening a submission visibly does something.
    await review.waitFor()
    await page.waitForFunction(() => document.activeElement?.classList.contains('feedback-review'))
    await page.waitForFunction(() => { const box = document.querySelector('.feedback-review').getBoundingClientRect(); return box.top >= 0 && box.top < window.innerHeight - 200 })
    const thread = review.getByRole('list', { name: 'Review thread' })
    await thread.getByText('Curator triage').waitFor()
    await thread.getByText('Actionable', { exact: true }).waitFor()
    await thread.getByText('web/src/Composer.tsx:10-20').waitFor()
    // Model output: an http(s) link is a link, anything else is only text.
    assert.equal(await thread.getByRole('link', { name: 'flex-wrap' }).getAttribute('rel'), 'noreferrer noopener')
    assert.equal(await thread.getByRole('link', { name: 'Unsafe link' }).count(), 0)
    await thread.getByText('Unsafe link').waitFor()
    await review.getByRole('button', { name: 'Open screenshot 1 of 3' }).click()
    const lightbox = page.getByRole('dialog', { name: 'Screenshot 1 of 3' })
    await lightbox.getByRole('img').evaluate((image) => image.decode())
    await page.keyboard.press('Escape')
  })

  await check('a message to the curator gets its reply in the thread, and Mark ready carries the direction', async () => {
    const review = page.getByRole('region', { name: /^Bug from Fixture user/ })
    const composer = review.getByLabel('Message to the curator')
    assert.equal(await review.getByRole('button', { name: 'Send', exact: true }).isDisabled(), true, 'an empty message is not sent')
    await composer.fill('Does it happen in landscape too?')
    await review.getByRole('button', { name: 'Send', exact: true }).click()
    await review.getByRole('list', { name: 'Review thread' }).getByText('Checked: it also happens in landscape.').waitFor()
    await review.getByRole('list', { name: 'Review thread' }).getByText('Does it happen in landscape too?').waitFor()
    // Send disabled itself (the message is empty again): keyboard focus returns to the message, not to the top of the page.
    await page.waitForFunction(() => document.activeElement?.labels?.[0]?.textContent === 'Message to the curator').catch(() => assert.fail('focus returns to the message field'))
    const sent = admin.server.items.find((item) => item.body.startsWith('The send'))
    assert.equal(sent.reviewState, 'in_discussion')
    assert.ok(admin.server.requests.some((request) => request === `POST /api/admin/feedback/${sent.id}/messages`))
    assert.equal(await review.getByRole('button', { name: 'Mark ready' }).isDisabled(), true, 'a direction is required')
    await review.getByLabel(/Your direction/).fill('Fix in the next release; keep the desktop layout.')
    await review.getByRole('button', { name: 'Mark ready' }).click()
    await review.getByText('Marked ready; it goes into the overview.').waitFor()
    // The forms of an open review are gone: focus goes to the panel.
    await page.waitForFunction(() => document.activeElement?.classList.contains('feedback-review')).catch(() => assert.fail('focus stays in the review panel'))
    assert.equal(sent.reviewState, 'ready')
    assert.equal(sent.direction, 'Fix in the next release; keep the desktop layout.')
    await review.getByRole('button', { name: 'Reopen' }).waitFor()
    assert.equal(await review.getByLabel('Message to the curator').count(), 0, 'a ready review takes no messages')
    await page.getByRole('tablist', { name: 'Feedback by review state' }).getByRole('tab', { name: /^Ready/ }).click()
    await page.waitForFunction(() => document.querySelectorAll('.feedback-table tbody tr').length === 1)
    const settingsNav = page.getByRole('navigation', { name: 'Primary navigation' }).getByRole('button', { name: /^Settings/ })
    await settingsNav.getByLabel('1 feedback awaiting review').waitFor()
  })

  await check('a typed note is asked about before Close or a Settings section drops it', async () => {
    const review = page.getByRole('region', { name: /^Bug from Fixture user/ })
    const note = review.getByLabel('Note for Administrators')
    const saved = await note.inputValue()
    await note.fill(saved + ' Check the tablet layout too.')
    await review.getByRole('button', { name: 'Close' }).click()
    const ask = page.getByRole('dialog', { name: 'Discard unsaved changes?' })
    await ask.getByRole('button', { name: 'Keep editing' }).click()
    assert.equal(await note.inputValue(), saved + ' Check the tablet layout too.')
    await page.getByRole('navigation', { name: 'Settings sections' }).getByRole('button', { name: /^Rules/ }).click()
    await ask.getByRole('button', { name: 'Keep editing' }).click()
    assert.equal(await note.inputValue(), saved + ' Check the tablet layout too.')
    await review.getByRole('button', { name: 'Close' }).click()
    await ask.getByRole('button', { name: 'Discard' }).click()
    await review.waitFor({ state: 'detached' })
  })

  await check('the overview shows the topic with its attribution and the direction verbatim; a decision reaches the submitter', async () => {
    await page.getByRole('tablist', { name: 'Feedback by review state' }).getByRole('tab', { name: /^Overview/ }).click()
    const card = page.getByRole('article', { name: 'Composer hidden on phones' })
    await card.waitFor()
    await card.getByText('Fix in the next release; keep the desktop layout.').waitFor()
    await card.getByRole('button', { name: /Fixture user \(/ }).first().waitFor()
    await card.getByText('web/src/Composer.tsx:10-20').waitFor()
    await card.getByText('Priority 60 (High)').waitFor()
    // A submission opened from the card closes back to the link that opened it.
    await card.locator('.feedback-topic-members').getByRole('button', { name: /The send button hides/ }).click()
    await page.getByRole('region', { name: /^Bug from Fixture user/ }).getByRole('button', { name: 'Close' }).click()
    await page.waitForFunction(() => document.activeElement?.closest('.feedback-topic-members') !== null).catch(() => assert.fail('Close returns to the card’s link'))
    await page.getByLabel('Sort by').selectOption('reports')
    await card.getByLabel('Decision').selectOption('planned')
    await card.getByRole('button', { name: 'Save decision' }).click()
    await page.getByText(/is Planned; its submissions show it/).waitFor()
    // The changed topic is drawn again as a new card: focus goes to that card's Decision field.
    await page.waitForFunction(() => document.activeElement?.tagName === 'SELECT' && document.activeElement.closest('.feedback-topic-card')?.querySelector('h4')?.textContent === 'Composer hidden on phones')
      .catch(() => assert.fail('focus stays in the topic card'))
    assert.equal(admin.server.topics[0].status, 'planned')
    await page.getByRole('article', { name: 'Composer hidden on phones' }).getByText('Planned', { exact: true }).first().waitFor()
    // Refresh, like a change in the review panel, reads the topics again behind the chosen order and filters.
    await page.getByRole('combobox', { name: 'Category', exact: true }).selectOption('bug')
    const reread = page.waitForResponse(response => new URL(response.url()).pathname === '/api/admin/feedback/topics')
    await page.getByRole('region', { name: 'Review submissions' }).getByRole('button', { name: 'Refresh', exact: true }).click()
    await reread
    await card.waitFor()
    assert.equal(await page.getByLabel('Sort by').inputValue(), 'reports')
    assert.equal(await page.getByRole('combobox', { name: 'Category', exact: true }).inputValue(), 'bug')
    // The submitter sees Planned in Account → Feedback.
    await page.getByRole('navigation', { name: 'Primary navigation' }).getByRole('button', { name: /^Account/ }).click()
    await page.getByRole('button', { name: /^Feedback What you sent/ }).click()
    await page.getByRole('button', { name: /Bug · .*Planned The send button hides/ }).waitFor()
  })

  await check('Settings → Providers offers the Feedback curation role and warns that this provider is outside the network', async () => {
    await page.getByRole('navigation', { name: 'Primary navigation' }).getByRole('button', { name: /^Settings/ }).click()
    await page.locator('.provider-card-select').filter({ hasText: 'Fixture provider' }).click()
    const warning = page.getByRole('note').filter({ hasText: 'Outside your network.' })
    await warning.getByText(/it would receive/).waitFor()
    const choose = page.getByRole('button', { name: 'Set feedback curation' })
    const review = page.getByRole('dialog', { name: 'Send feedback outside your network?' })
    await choose.click()
    await review.getByText('https://fixture.example/v1', { exact: true }).waitFor()
    await review.getByText(/text and screenshots/).waitFor()
    await review.getByRole('button', { name: 'Cancel' }).click()
    assert.deepEqual(curationRoleRequests, [])
    await choose.click()
    const request = page.waitForRequest(r => r.method() === 'PUT' && new URL(r.url()).pathname === `/api/providers/default-feedback-curation/${providerId}`)
    await review.getByRole('button', { name: 'Confirm provider' }).click()
    assert.deepEqual((await request).postDataJSON(), { name: 'Fixture provider', type: 'tensorfold', model: 'fixture-model',
      baseUrl: 'https://fixture.example/v1', leavesNetwork: true })
    await page.getByRole('button', { name: 'Clear feedback curation' }).waitFor()
    await warning.getByText(/it receives/).waitFor()
    assert.deepEqual(curationRoleRequests, [`PUT /api/providers/default-feedback-curation/${providerId}`])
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
