// Times what a person waits for in the web app against scripts/latency-fixture.mjs, as medians and p90 of repeated runs. It
// asserts nothing (scripts/test-latency.mjs protects the gains by counting). Build first (npm --prefix web run build), then:
//   node scripts/measure-web-latency.mjs [--dist DIR]... [--repeat N] [--only REGEX] [--json FILE]
// Several --dist directories (for example before and after a change) take turns, so that load on this machine meets both alike.
import fs from 'node:fs/promises'
import path from 'node:path'
import { fileURLToPath } from 'node:url'
import { answer, chatId, latencyFixture } from './latency-fixture.mjs'

const root = fileURLToPath(new URL('../', import.meta.url)).replace(/\/$/, '')
const { chromium } = await import(root + '/src/Harness.BrowserRuntime/node_modules/playwright/index.mjs')
const argv = process.argv.slice(2)
const values = (name) => argv.flatMap((item, i) => item === name ? [argv[i + 1]] : [])
const dists = values('--dist').length ? values('--dist') : [root + '/web/dist']
const repeat = Number(values('--repeat')[0] ?? 5), only = new RegExp(values('--only')[0] ?? '')

// A middle-class phone on a slow mobile connection, as Lighthouse emulates one.
const PHONE = { cpu: 4, viewport: { width: 412, height: 823 }, network: { offline: false, latency: 150, downloadThroughput: 1.6e6 / 8, uploadThroughput: 750e3 / 8 } }
const DESK = { cpu: 1, viewport: { width: 1400, height: 1000 }, network: null }
const PHONE_WIFI = { ...PHONE, network: null }

const samples = new Map() // dist -> metric -> numbers
const note = (dist, metric, value) => {
  const metrics = samples.get(dist) ?? samples.set(dist, new Map()).get(dist)
  metrics.set(metric, [...metrics.get(metric) ?? [], value])
}

// Runs in the page: resolves with the time of the frame after `find()` first holds, counted from the first pointer or key event.
const watch = () => {
  window.__frames = []; window.__long = []
  new PerformanceObserver((list) => { for (const entry of list.getEntries()) window.__long.push([entry.startTime, entry.duration]) }).observe({ type: 'longtask', buffered: true })
  const act = (event) => { if (window.__acted === undefined) window.__acted = event.timeStamp }
  for (const type of ['pointerdown', 'keydown']) window.addEventListener(type, act, true)
  window.__until = (source) => {
    const find = new Function('return ' + source)
    return new Promise((resolve, reject) => {
      const last = performance.now() + 30_000
      const look = () => {
        if (find()) setTimeout(() => resolve(performance.now() - (window.__acted ?? 0)), 0)
        else if (performance.now() > last) reject(new Error('Never shown: ' + source))
        else requestAnimationFrame(look)
      }
      requestAnimationFrame(look)
    })
  }
}
// The last reply of a chat, as its transcript shows it.
const lastReply = (fixture, id) => {
  const text = fixture.conversation(id).messages.at(-1).content.slice(0, 40)
  return `[...document.querySelectorAll('.messages [data-transcript-key]')].at(-1)?.textContent.includes(${JSON.stringify(text)})`
}

async function open(browser, fixture, device, context) {
  const own = context ?? await browser.newContext({ ignoreHTTPSErrors: true, viewport: device.viewport })
  const page = await own.newPage()
  const cdp = await own.newCDPSession(page)
  if (device.network) { await cdp.send('Network.enable'); await cdp.send('Network.emulateNetworkConditions', device.network) }
  if (device.cpu > 1) await cdp.send('Emulation.setCPUThrottlingRate', { rate: device.cpu })
  await page.addInitScript(watch)
  // Not a browser's first visit ever, which the upgrade entry (clientUpgrade.ts) loads twice.
  await page.addInitScript(() => { if (location.protocol === 'https:') localStorage.setItem('harness:client-upgrade', '1') })
  page.on('pageerror', (error) => console.error('page error', error.message))
  return { page, context: own, cdp }
}
const showChat = async (page, fixture, id) => {
  await page.goto(fixture.origin, { waitUntil: 'commit' })
  return page.evaluate((source) => window.__until(source), lastReply(fixture, id))
}
const settle = (page) => page.waitForTimeout(700)
const timed = async (page, act, until) => {
  await page.evaluate(() => { window.__acted = undefined })
  const done = page.evaluate((source) => window.__until(source), until)
  await act()
  return done
}

/** What the page has to do, and how evenly it draws, while `act` runs in the longest chat with a run at work. */
async function busy(browser, fixture, say, act) {
  const { page, context, cdp } = await open(browser, fixture, PHONE_WIFI)
  const id = chatId(0)
  await showChat(page, fixture, id); await settle(page)
  fixture.start(id, 'Write it'); fixture.publish(id); await settle(page)
  await cdp.send('Performance.enable')
  const metrics = async () => Object.fromEntries((await cdp.send('Performance.getMetrics')).metrics.map(({ name, value }) => [name, value]))
  const before = await metrics()
  await page.evaluate(() => {
    window.__long.length = 0; window.__frames = []
    let last = performance.now(); window.__sampling = true
    const frame = (now) => { window.__frames.push(now - last); last = now; if (window.__sampling) requestAnimationFrame(frame) }
    requestAnimationFrame(frame)
  })
  await act(page)
  const after = await metrics()
  const seen = await page.evaluate(() => { window.__sampling = false; return { frames: window.__frames, long: window.__long.map(([, duration]) => duration) } })
  say('script ms', (after.ScriptDuration - before.ScriptDuration) * 1000)
  say('layout+style ms', (after.LayoutDuration + after.RecalcStyleDuration - before.LayoutDuration - before.RecalcStyleDuration) * 1000)
  say('task ms', (after.TaskDuration - before.TaskDuration) * 1000)
  say('frames over 50 ms', seen.frames.filter((frame) => frame > 50).length)
  say('longest frame', Math.max(...seen.frames))
  say('long tasks', seen.long.length)
  await context.close()
}

const scenarios = {
  async 'open cold, desktop'(browser, fixture, say) { await opened(browser, fixture, DESK, say) },
  async 'open cold, slow phone'(browser, fixture, say) { await opened(browser, fixture, PHONE, say) },
  async 'switch, desktop'(browser, fixture, say) { await switched(browser, fixture, DESK, say) },
  async 'switch, phone cpu'(browser, fixture, say) { await switched(browser, fixture, { ...PHONE_WIFI, viewport: DESK.viewport }, say) },
  async 'switch, slow phone network'(browser, fixture, say) { await switched(browser, fixture, { ...PHONE, viewport: DESK.viewport }, say) },
  async 'views, desktop'(browser, fixture, say) {
    const { page, context } = await open(browser, fixture, DESK)
    await showChat(page, fixture, chatId(0)); await settle(page)
    for (const [name, hash] of [['Settings', 'settings'], ['Agents', 'agents'], ['Memory Wiki', 'memory-wiki'], ['Cron', 'cron']]) {
      const until = `!document.querySelector('.messages') && document.querySelector('main h2')?.getClientRects().length > 0 && location.hash.includes('${hash}')
        && ![...document.querySelectorAll('main [aria-busy=true]')].some((busy) => busy.getClientRects().length > 0 && /^Loading .*…$/.test(busy.innerText.trim()))`
      const go = () => page.locator('.shell-header, header').first().getByRole('button', { name, exact: true }).first().click()
      say(name + ' first', await timed(page, go, until)); await settle(page)
      say('back to chat', await timed(page, () => page.locator('.shell-header, header').first().getByRole('button', { name: 'Chat', exact: true }).first().click(), lastReply(fixture, chatId(0)))); await settle(page)
    }
    await context.close()
  },
  async 'send'(browser, fixture, say) {
    const { page, context } = await open(browser, fixture, DESK)
    await showChat(page, fixture, chatId(0)); await settle(page)
    const text = 'Please check the new build ' + Math.random()
    await page.locator('#message').fill(text)
    const shown = `[...document.querySelectorAll('.messages *')].some((element) => element.childElementCount === 0 && element.textContent === ${JSON.stringify(text)})`
    // The box empties in the commit that takes the message; what the transcript shows then is the second time.
    const cleared = page.evaluate((source) => window.__until(source), `document.querySelector('#message').value === ''`)
    say('message in the transcript', await timed(page, () => page.locator('#message').press('Enter'), shown))
    say('message box emptied', await cleared)
    await context.close()
  },
  async 'stream 20,000 characters, phone cpu'(browser, fixture, say) {
    const text = answer(3, 20_000)
    await busy(browser, fixture, say, async (page) => {
      const start = performance.now()
      await fixture.stream(chatId(0), text, { size: 24, interval: 16 })
      await page.waitForFunction((end) => document.querySelector('.partial-assistant')?.textContent.includes(end), text.slice(-12).split('\n').at(-1).replace(/[|`*]/g, '').trim().slice(-6))
      say('whole answer shown after ms', performance.now() - start)
    })
  },
  async 'stream 200 tokens a second for 10 s, phone cpu'(browser, fixture, say) {
    const text = answer(3, 8_000)
    await busy(browser, fixture, say, async (page) => {
      await fixture.stream(chatId(0), text, { size: 4, interval: 5 })
      await page.waitForFunction((end) => document.querySelector('.partial-assistant')?.textContent.includes(end), text.slice(-12).split('\n').at(-1).replace(/[|`*]/g, '').trim().slice(-6))
    })
  },
  async 'a file of 200,000 characters, its end written at 200 tokens a second for 10 s, phone cpu'(browser, fixture, say) {
    await busy(browser, fixture, say, async (page) => {
      const id = chatId(0), runId = fixture.conversation(id).runs.at(-1).id
      let offset = 0
      const write = (text) => { fixture.emit(id, 'tool-call-delta', { conversationId: id, runId, call: 1, providerCallId: 'long', name: 'file_create', offset, text, ended: null }); offset += text.length }
      const lines = (from, count) => Array.from({ length: count }, (_, at) => `  const value${from + at} = await read(input.items[${from + at}], { signal })\\n`).join('')
      write('{"path":"src/long.ts","content":"')
      await page.locator('.tool-group-composing summary').first().click()
      write(lines(1_000, 3_100)); await page.waitForTimeout(500)
      const end = lines(4_100, 134), start = performance.now()
      for (let at = 0, sent = 0; at < end.length; at += 4) {
        write(end.slice(at, at + 4))
        const wait = start + ++sent * 5 - performance.now()
        if (wait > 0) await new Promise((resolve) => setTimeout(resolve, wait))
      }
      await page.waitForFunction(() => document.querySelector('.written-arguments')?.textContent.includes('value4233 ='))
    })
  },
  async 'team of 32 subagents at work for 10 s, phone cpu'(browser, fixture, say) {
    await busy(browser, fixture, say, async (page) => {
      const team = fixture.team(chatId(0), 32)
      for (let n = 0; n < 100; n++) { await page.waitForTimeout(100); team.step(n) }
    })
  },
  async 'type in the longest chat, phone cpu'(browser, fixture, say) {
    const { page, context } = await open(browser, fixture, PHONE_WIFI)
    await showChat(page, fixture, chatId(0)); await settle(page)
    await page.locator('#message').click()
    const costs = await page.evaluate(async () => {
      // The synchronous cost of one key: React handles input inside the event, layout is then forced as the next frame would.
      const box = document.querySelector('#message'), set = Object.getOwnPropertyDescriptor(HTMLTextAreaElement.prototype, 'value').set, costs = []
      for (let i = 0; i < 40; i++) {
        await new Promise((resolve) => requestAnimationFrame(() => setTimeout(resolve, 30)))
        const start = performance.now()
        set.call(box, box.value + 'word '[i % 5]); box.dispatchEvent(new InputEvent('input', { bubbles: true }))
        await new Promise((resolve) => queueMicrotask(resolve)); document.body.getBoundingClientRect()
        costs.push(performance.now() - start)
      }
      return costs
    })
    for (const cost of costs) say('one key', cost)
    await context.close()
  },
}
async function opened(browser, fixture, device, say) {
  const { page, context, cdp } = await open(browser, fixture, device)
  for (const pass of ['cold', 'warm']) {
    const from = fixture.requests.length
    say(pass + ' last reply', await showChat(page, fixture, chatId(0)))
    const paint = await page.evaluate(() => performance.getEntriesByType('paint').find((entry) => entry.name === 'first-contentful-paint')?.startTime)
    say(pass + ' first paint', paint ?? NaN)
    say(pass + ' requests until then', fixture.requests.length - from)
    await page.waitForTimeout(device.network ? 2500 : 800)
    say(pass + ' requests', fixture.requests.length - from)
    say(pass + ' kB', fixture.requests.slice(from).reduce((sum, item) => sum + item.bytes, 0) / 1000)
    await page.goto('about:blank')
  }
  await context.close()
}
async function switched(browser, fixture, device, say) {
  const { page, context } = await open(browser, fixture, device)
  await showChat(page, fixture, chatId(0)); await settle(page)
  const row = (n) => page.getByText(fixture.conversations[n].title, { exact: true }).first()
  const go = async (n) => timed(page, () => row(n).click(), lastReply(fixture, chatId(n)))
  for (const n of [1, 2, 3]) { say('new chat', await go(n)); await settle(page) }
  say('known long chat', await go(0)); await settle(page)
  for (const n of [1, 2, 3]) { say('known chat', await go(n)); await settle(page) }
  await context.close()
}

const browser = await chromium.launch({ headless: true, executablePath: process.env.HARNESS_TEST_CHROMIUM_EXECUTABLE || undefined })
try {
  for (let round = 0; round < repeat; round++) for (const dist of round % 2 ? [...dists].reverse() : dists) for (const [name, run] of Object.entries(scenarios)) {
    if (!only.test(name)) continue
    const fixture = await latencyFixture(path.resolve(dist)), started = performance.now()
    try { await run(browser, fixture, (metric, value) => note(dist, name + ': ' + metric, value)) }
    catch (error) { console.log(name, 'failed:', error.message) } finally { await fixture.close() }
    if (argv.includes('--progress')) console.log(`round ${round + 1}, ${path.basename(dist)}, ${name}: ${Math.round((performance.now() - started) / 1000)} s`)
  }
} finally { await browser.close() }
const at = (sorted, part) => sorted[Math.min(sorted.length - 1, Math.floor(sorted.length * part))]
const report = Object.fromEntries([...samples].map(([dist, metrics]) => [dist, Object.fromEntries([...metrics].map(([metric, list]) => {
  const sorted = [...list].sort((left, right) => left - right)
  return [metric, { median: Math.round(at(sorted, 0.5) * 10) / 10, p90: Math.round(at(sorted, 0.9) * 10) / 10, n: list.length }]
}))]))
if (values('--json')[0]) await fs.writeFile(values('--json')[0], JSON.stringify(report, null, 1))
for (const metric of new Set([...samples.values()].flatMap((metrics) => [...metrics.keys()])))
  console.log(metric.padEnd(74), ...dists.map((dist) => { const cell = report[dist]?.[metric]; return cell ? `${cell.median} / ${cell.p90}`.padStart(18) : ''.padStart(18) }))
