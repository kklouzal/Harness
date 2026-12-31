// Protects what makes the web app quick by counting, never by timing: the requests and bytes of opening the app and a chat, what
// shows before an answer has come, and how much of the page one key or one piece of an answer touches. The built app (the real
// vite.config.ts) runs against scripts/latency-fixture.mjs: a chat of 5,000 rows, 300 chats. scripts/measure-web-latency.mjs times it.
import assert from 'node:assert/strict'
import fs from 'node:fs/promises'
import { createRequire } from 'node:module'
import os from 'node:os'
import path from 'node:path'
import { fileURLToPath, pathToFileURL } from 'node:url'
import { answer, chatId, latencyFixture } from './latency-fixture.mjs'

const root = fileURLToPath(new URL('../', import.meta.url)).replace(/\/$/, '')
const require = createRequire(root + '/web/package.json')
const { build } = await import(pathToFileURL(require.resolve('vite')).href)
const { chromium } = await import(root + '/src/Harness.BrowserRuntime/node_modules/playwright/index.mjs')
const output = await fs.mkdtemp(path.join(os.tmpdir(), 'harness-latency-'))
const passed = [], failures = []
let browser, fixture

const check = async (name, run) => {
  try { await run(); passed.push(name) } catch (error) { failures.push(new Error(`${name}: ${error.message}`, { cause: error })) }
}
const eventually = async (reached, what, milliseconds = 6_000) => {
  for (const end = performance.now() + milliseconds; performance.now() < end;) { if (await reached()) return; await new Promise((resolve) => setTimeout(resolve, 20)) }
  assert.fail('Never: ' + what)
}
/** A promise and what settles it, to hold an answer back. */
const gate = () => { let open; const opened = new Promise((resolve) => { open = resolve }); return { open, opened } }

async function newPage(viewport = { width: 1400, height: 1000 }) {
  const context = await browser.newContext({ ignoreHTTPSErrors: true, viewport })
  const page = await context.newPage(), errors = []
  page.setDefaultTimeout(15_000)
  // Not a browser's first visit ever, which the upgrade entry (clientUpgrade.ts) loads twice.
  await page.addInitScript(() => { if (location.protocol === 'https:') localStorage.setItem('harness:client-upgrade', '1') })
  page.on('pageerror', (error) => errors.push(error.message))
  return { page, errors, close: () => context.close() }
}
const messages = (page) => page.locator('.messages')
const lastReply = (id) => fixture.conversation(id).messages.at(-1).content.slice(0, 40)
const shows = (page, id) => messages(page).getByText(lastReply(id)).first().waitFor()
const row = (page, n) => page.getByText(fixture.conversations[n].title, { exact: true }).first()
const requestsOf = (id, from) => fixture.requests.slice(from).filter((request) => request.path.startsWith(`/api/conversations/${id}/`))
// The context estimate has a delay of its own, so it can come after a check has looked.
const tails = (id, from) => requestsOf(id, from).map((request) => request.path.slice(`/api/conversations/${id}/`.length))
  .filter((tail) => tail !== 'context-estimate').sort()
/** Long enough for a repeated read to be sent: the page has everything and asks for nothing more. */
const quiet = async (page) => {
  for (let last = -1; last !== fixture.requests.length;) { last = fixture.requests.length; await page.waitForTimeout(500) }
}
const OPENING = ['attachments', 'compactions', 'events', 'exec-jobs', 'execution-scopes', 'history', 'mcp', 'node-selection', 'pending-wake']

try {
  await build({ root: root + '/web', configFile: root + '/web/vite.config.ts', logLevel: 'error', build: { outDir: output, emptyOutDir: true } })
  fixture = await latencyFixture(output)
  browser = await chromium.launch({ headless: true, executablePath: process.env.HARNESS_TEST_CHROMIUM_EXECUTABLE || undefined })

  {
    const { page, errors, close } = await newPage()
    await check('the first visit loads few files, all named by the page itself, and within the budget', async () => {
      await page.goto(fixture.origin)
      await shows(page, chatId(0)); await quiet(page)
      const assets = fixture.requests.filter((request) => request.path.startsWith('/assets/'))
      // The command palette's code comes three seconds after the start.
      const start = assets.filter((request) => !/CommandPalette/.test(request.path))
      assert.ok(start.length <= 12, start.length + ' files: ' + start.map((request) => request.path).join(' '))
      const bytes = start.filter((request) => /\.(js|css)$/.test(request.path)).reduce((sum, request) => sum + request.bytes, 0)
      assert.ok(bytes < 460_000, bytes + ' bytes of code and styles as gzip')
      // Each file that the browser finds only inside another costs a phone one more round trip.
      const html = await fs.readFile(path.join(output, 'index.html'), 'utf8')
      const scripts = start.filter((request) => request.path.endsWith('.js')).map((request) => request.path)
      assert.deepEqual(scripts.filter((script) => !html.includes(script)), [])
    })

    await check('opening the app asks for each thing once, and for the chat without waiting for the lists', async () => {
      const from = fixture.requests.length, workspace = gate()
      fixture.intercept(({ path }) => path === '/api/client/bootstrap' || path === '/api/agents' ? workspace.opened.then(() => undefined) : undefined)
      await page.reload()
      await eventually(() => requestsOf(chatId(0), from).some((request) => request.path.endsWith('/history')), 'the history is asked for beside the workspace')
      workspace.open(); fixture.intercept(null)
      await shows(page, chatId(0)); await quiet(page)
      const paths = fixture.requests.slice(from).filter((request) => request.path.startsWith('/api/')).map((request) => request.method + ' ' + request.path + request.search)
      assert.deepEqual(paths.filter((path, index) => paths.indexOf(path) !== index), [], 'asked for twice')
      assert.deepEqual(tails(chatId(0), from), OPENING)
    })

    await check('a press on a chat asks for its history before the click, and the chat is read once', async () => {
      const from = fixture.requests.length, box = await row(page, 1).boundingBox()
      await page.mouse.move(box.x + 20, box.y + box.height / 2)
      await page.mouse.down()
      await eventually(() => tails(chatId(1), from).includes('history'), 'the history is asked for at the press')
      await page.mouse.up()
      await shows(page, chatId(1)); await quiet(page)
      // Its first snapshot is partial. The read holds every change before the connection, so nothing is read again.
      assert.deepEqual(tails(chatId(1), from), OPENING)
    })

    await check('a chat seen before shows without waiting for an answer, and keeps its rows when the read is refused', async () => {
      const answers = gate()
      fixture.intercept(() => answers.opened)
      await row(page, 0).click()
      await shows(page, chatId(0))
      assert.equal(await messages(page).getByText(lastReply(chatId(1))).count(), 0)
      // What it shows may be old: it says so while the answer is not there.
      await page.getByText('Checking for newer messages…').waitFor()
      answers.open({ status: 503, json: { error: 'Fixture outage.' } })
      await page.getByText(/Full conversation history could not be loaded/).waitFor()
      fixture.intercept(null)
      await shows(page, chatId(0))
    })

    const view = (name) => page.locator('#primary-navigation').getByRole('button', { name, exact: true })
    await check('the pointer on a view\'s button fetches its code, and the view then opens without a loading state', async () => {
      await page.evaluate(() => {
        window.__loading = 0
        new MutationObserver(() => { if (/Loading Devices…/.test(document.querySelector('main').textContent)) window.__loading++ })
          .observe(document.querySelector('main'), { subtree: true, childList: true })
      })
      await view('Devices').hover()
      await eventually(() => fixture.requests.some((request) => /\/assets\/DevicesView/.test(request.path)), 'the code is asked for before the click')
      await quiet(page)
      await view('Devices').click()
      await page.locator('main').getByRole('heading', { name: 'Devices', level: 2 }).first().waitFor()
      assert.equal(await page.evaluate(() => window.__loading), 0)
    })

    await check('back in Chat the newest rows show first, and then all of them', async () => {
      const rows = page.locator('[data-transcript-key]')
      await view('Chat').click(); await shows(page, chatId(0)); await quiet(page)
      const all = await rows.count()
      assert.ok(all > 100, all + ' rows')
      await view('Devices').click(); await messages(page).waitFor({ state: 'detached' })
      await page.evaluate(() => {
        window.__firstRows = null
        const look = new MutationObserver(() => {
          const count = document.querySelectorAll('[data-transcript-key]').length
          if (count > 0) { window.__firstRows = count; look.disconnect() }
        })
        look.observe(document.querySelector('main'), { subtree: true, childList: true })
      })
      await view('Chat').click()
      await eventually(async () => await rows.count() === all, 'every row is back')
      const first = await page.evaluate(() => window.__firstRows)
      assert.ok(first < 60, first + ' rows at once')
      await eventually(() => messages(page).evaluate((element) => element.scrollHeight - element.clientHeight - element.scrollTop < 2), 'at the newest row')
    })

    await check('a change made while the chat was away is read and shown', async () => {
      await row(page, 1).click(); await shows(page, chatId(1)); await quiet(page)
      fixture.start(chatId(0), 'Asked from another device')
      await row(page, 0).click()
      await messages(page).getByText('Asked from another device').waitFor()
    })

    await check('a chat seen before that is gone meanwhile shows nothing of it any more', async () => {
      const answers = gate(), gone = '/api/conversations/' + chatId(1) + '/'
      fixture.refuseStreams(true)
      fixture.intercept(({ path }) => path.startsWith(gone) ? answers.opened : undefined)
      await row(page, 1).click(); await shows(page, chatId(1))
      answers.open({ status: 404, json: { error: 'Not found.' } })
      await messages(page).getByText(lastReply(chatId(1))).waitFor({ state: 'detached' })
      await row(page, 0).click(); await shows(page, chatId(0))
      const again = gate()
      fixture.intercept(({ path }) => path.startsWith(gone) ? again.opened : undefined)
      await row(page, 1).click(); await messages(page).getByText(lastReply(chatId(0))).waitFor({ state: 'detached' })
      assert.equal(await messages(page).getByText(lastReply(chatId(1))).count(), 0)
      again.open(); fixture.intercept(null); fixture.refuseStreams(false)
      await row(page, 0).click(); await shows(page, chatId(0))
    })
    assert.deepEqual(errors, [])
    await close()
  }

  {
    const id = chatId(4)
    const { page, errors, close } = await newPage()
    await check('a first read that fails is asked again once when the connection has opened', async () => {
      const reply = gate(), from = fixture.requests.length
      await page.addInitScript(() => {
        const decode = TextDecoder.prototype.decode
        window.__received = ''
        TextDecoder.prototype.decode = function (...input) { const text = decode.apply(this, input); window.__received += text; return text }
      })
      // The read begun with the page, and the one the chat then sends itself.
      let refusals = 2
      fixture.intercept(({ path }) => path === `/api/conversations/${id}/history` && refusals > 0 ? (refusals--, reply.opened) : undefined)
      await page.goto(fixture.origin + '/?conversation=' + id)
      // Its baseline is partial: only a read brings the rest of the chat.
      await page.waitForFunction((id) => window.__received.includes('event: conversation-state') && window.__received.split('event: conversation-state').at(-1).includes(id), id)
      reply.open({ status: 503, json: { error: 'Fixture outage.' } })
      await shows(page, id); await quiet(page)
      assert.equal(tails(id, from).filter((tail) => tail === 'history').length, 3)
      assert.equal(await page.getByText(/Full conversation history could not be loaded/).count(), 0)
      fixture.intercept(null)
    })
    assert.deepEqual(errors, [])
    await close()
  }

  {
    const id = chatId(2)
    const { page, errors, close } = await newPage()
    await page.goto(fixture.origin + '/?conversation=' + id)
    await shows(page, id); await quiet(page)

    await check('a sent message shows at once, marked as being sent, and becomes the stored one without a second copy', async () => {
      const reply = gate(), text = 'A message on its way'
      fixture.intercept(({ path }) => path.endsWith('/turns') ? reply.opened : undefined)
      await page.locator('#message').fill(text)
      await page.locator('#message').press('Enter')
      const sending = messages(page).getByRole('article', { name: /sending/i })
      await sending.getByText(text).waitFor()
      await sending.getByRole('status').getByText(/Sending/).waitFor()
      assert.equal(await page.locator('#message').inputValue(), '')
      reply.open(); fixture.intercept(null)
      await sending.waitFor({ state: 'detached' })
      assert.equal(await messages(page).getByText(text, { exact: true }).count(), 1)
      const run = fixture.conversation(id).runs.at(-1)
      run.status = 'succeeded'; run.completedAt = new Date().toISOString()
      fixture.publish(id)
    })

    await check('a message the server refuses leaves the transcript and waits in the queue as failed', async () => {
      const reply = gate(), text = 'A message that is refused'
      await page.getByRole('button', { name: 'Send', exact: true }).waitFor()
      fixture.intercept(({ path }) => path.endsWith('/turns') ? reply.opened : undefined)
      await page.locator('#message').fill(text)
      await page.locator('#message').press('Enter')
      await messages(page).getByRole('article', { name: /sending/i }).getByText(text).waitFor()
      reply.open({ status: 422, json: { error: 'Fixture refusal.' } }); fixture.intercept(null)
      await page.locator('.queued-turn-list li').filter({ hasText: text }).filter({ hasText: 'Failed' }).waitFor()
      assert.equal(await messages(page).getByText(text).count(), 0)
      await page.getByRole('button', { name: 'Delete queued turn 1' }).click()
    })
    assert.deepEqual(errors, [])
    await close()
  }

  {
    const id = chatId(0)
    const { page, errors, close } = await newPage()
    await page.goto(fixture.origin + '/?conversation=' + id)
    await messages(page).getByText('Asked from another device').waitFor(); await quiet(page)
    /** The most elements one style recalculation touched while `act` ran. */
    const restyled = async (act) => {
      await browser.startTracing(page, { categories: ['devtools.timeline'] })
      await act()
      const { traceEvents } = JSON.parse((await browser.stopTracing()).toString())
      const counts = traceEvents.filter((event) => event.name === 'UpdateLayoutTree').map((event) => event.args.elementCount ?? 0)
      assert.ok(counts.length > 0, 'the trace holds style recalculations')
      return Math.max(...counts)
    }

    await check('a key in the message box restyles the box, not the chat', async () => {
      const all = await page.locator('*').count()
      assert.ok(all > 2_000, 'the page holds a long chat: ' + all)
      await page.locator('#message').click()
      const count = await restyled(async () => { await page.keyboard.type('typing here', { delay: 40 }) })
      assert.ok(count < 150, count + ' elements of ' + all)
    })

    await check('an arriving answer touches only itself', async () => {
      await page.evaluate(() => {
        window.__touched = new Set()
        new MutationObserver((records) => {
          for (const { target } of records) {
            const element = target instanceof Element ? target : target.parentElement
            window.__touched.add(element?.closest('.partial-assistant') ? 'answer' : element?.closest('[data-transcript-key]') ? 'other row' : 'around')
          }
        }).observe(document.querySelector('[data-transcript-history]'), { subtree: true, childList: true, characterData: true, attributes: true })
      })
      const text = answer(3, 4_000), count = await restyled(async () => {
        await fixture.stream(id, text, { size: 40, interval: 10 })
        await page.waitForFunction((end) => document.querySelector('.partial-assistant')?.textContent.includes(end), text.slice(-8).trim())
      })
      assert.equal((await page.evaluate(() => [...window.__touched])).includes('other row'), false)
      assert.ok(count < 400, count + ' elements restyled at once')
    })

    await check('a page that is back on a network reconnects at once and reads the chat once', async () => {
      let from = fixture.requests.length
      const streams = () => requestsOf(id, from).filter((request) => request.path.endsWith('/events')).length
      // The longest delays: after three failures in a row the next retry is four seconds away.
      await page.evaluate(() => { Math.random = () => 0.999 })
      fixture.refuseStreams(true); fixture.dropConnections()
      await eventually(() => streams() >= 3, 'the page retries', 15_000)
      fixture.refuseStreams(false)
      from = fixture.requests.length
      // Said until it is heard: the page may still be learning of the third failure.
      await eventually(async () => { await page.evaluate(() => window.dispatchEvent(new Event('online'))); return streams() === 1 }, 'the page reconnects without the delay', 2_500)
      await quiet(page)
      assert.equal(tails(id, from).filter((tail) => tail === 'history').length, 1)
      assert.equal(streams(), 1)
    })
    assert.deepEqual(errors, [])
    await close()
  }
} catch (error) {
  // Outside a check: without this the results so far would not be printed.
  failures.push(error)
} finally {
  await browser?.close()
  await fixture?.close()
  await fs.rm(output, { recursive: true, force: true })
}
console.log(JSON.stringify({ passed, failures: failures.map((failure) => failure.message) }, null, 2))
if (failures.length) throw new AggregateError(failures, 'Latency checks failed.')
