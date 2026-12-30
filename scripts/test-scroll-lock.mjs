// Transcript bottom lock (useChatHistory, chatScroll.ts): a transcript follows its newest content until the reader
// deliberately scrolls away (wheel, touch, keys, scrollbar), layout changes never let go of it, returning to the bottom
// locks it again, and a conversation opens at its bottom. Part 1 drives the hook alone with controlled layout changes;
// part 2 the production App with a chat against isolated HTTP and event-stream fixtures. Coding conversations and subagent
// transcripts are covered in test-coding-ui.mjs. No production data or providers.
import assert from 'node:assert/strict'
import fs from 'node:fs/promises'
import { createRequire } from 'node:module'
import { randomUUID } from 'node:crypto'
import { fileURLToPath } from 'node:url'
import { conversationList } from './conversation-list-fixture.mjs'
import { fixtureRoutes, installSessionRoutes, installFetchEventStreams } from './session-test-fixture.mjs'
import { sectionPool } from './smoke-pool-fixture.mjs'

const root = fileURLToPath(new URL('../', import.meta.url)).replace(/\/$/, '')
const require = createRequire(root + '/web/package.json')
const { createServer } = await import(require.resolve('vite'))
const { chromium } = await import(root + '/src/Harness.BrowserRuntime/node_modules/playwright/index.mjs')
const name = `.scroll-lock-check-${randomUUID()}.html`
const htmlPath = root + '/web/' + name

// Part 1: the hook in a fixed-height column. Every layout change a transcript sees is a prop: streamed text, a reasoning
// block (live, then durable and collapsed), a started tool call replaced by its result row, a card, an image without
// dimensions, rows released at the top, the composer's height and the hook's activity (a view switched away and back).
// A layout read after each commit stands in for what the App does at any time (pointer hit tests, effects, measured
// controls): it lets the browser clamp the scroll position, and queue that scroll event, before the next frame.
const html = `<!doctype html><html><head><meta charset="utf-8"><link rel="stylesheet" href="/src/styles.css"><style>
html,body{height:100%;margin:0;overflow:hidden}#root{width:900px;height:100%;margin:auto;display:flex;flex-direction:column}
.column{flex:1 1 0;min-height:0;display:flex;flex-direction:column}.row{height:64px;border-bottom:1px solid #8884;box-sizing:border-box}
.durable{min-height:64px}.composer{flex:none;background:#8882}
</style></head><body><div id="root"></div><script type="module">
import { createElement as h } from 'react'
import { createRoot } from 'react-dom/client'
import { flushSync } from 'react-dom'
import { useChatHistory } from '/src/useChatHistory.ts'
const root = createRoot(document.getElementById('root'))
const rowsOf = (from, to) => Array.from({ length: to - from }, (_, i) => ({ key: 'row-' + (from + i), kind: 'message' }))
const initial = () => ({ conversation: 'c-' + Math.random(), rows: rowsOf(0, 40), partial: 120, reasoning: null, durable: [],
  toolStart: false, card: false, image: null, composer: 120, active: true, hidden: false, hasEarlier: false })
let props = initial(), api = null, follows = 0
const pending = { resolve: null }
function View(p) {
  const history = useChatHistory(p.rows, p.conversation, p.hasEarlier, () => new Promise((resolve) => { pending.resolve = resolve }),
    null, () => { follows++ })
  api = history
  const scroller = { className: 'messages', ref: history.scrollerRef, tabIndex: 0, style: p.hidden ? { display: 'none' } : undefined }
  return h('div', { className: 'column' },
    p.active ? h('div', scroller, h('div', { ref: history.contentRef },
      history.hasOlder && h('div', { className: 'history-loader' }, h('button', { id: 'older', onClick: history.loadOlder }, 'Load older history')),
      h('div', { 'data-transcript-history': '' },
        history.rows.map((row) => h('div', { key: row.key, className: 'row', 'data-transcript-key': row.key }, row.key)),
        p.durable.map((item) => h('div', { key: item.key, className: 'durable', 'data-transcript-key': item.key },
          h('details', null, h('summary', null, item.label), h('div', { style: { height: '300px' } }, 'Body'))))),
      p.reasoning && h('article', { className: 'reasoning-bubble partial-reasoning' }, h('details', { open: p.reasoning.open },
        h('summary', null, 'Reasoning'), h('div', { style: { height: p.reasoning.height + 'px' } }, 'Thinking'))),
      h('div', { className: 'partial', style: { height: p.partial + 'px' } }, 'Streaming response'),
      p.toolStart && h('article', { className: 'tool-bubble tool-call-started', style: { height: '90px' } }, 'exec started'),
      p.card && h('article', { className: 'card', style: { height: '240px' } }, 'Device confirmation'),
      p.image && h('img', { alt: 'Generated image', src: p.image }))) : h('p', null, 'Another view'),
    h('div', { className: 'composer', style: { height: p.composer + 'px' } }, 'Composer'))
}
const frames = () => new Promise((resolve) => requestAnimationFrame(() => requestAnimationFrame(resolve)))
const box = () => document.querySelector('.messages')
window.harness = {
  frames,
  rowsOf,
  async mount() { props = initial(); flushSync(() => root.render(h(View, props))); await frames(); await frames() },
  // One commit with a layout read in the same task, then two frames for the observers and scroll events.
  async set(patch) {
    props = { ...props, ...(typeof patch === 'function' ? patch(props) : patch) }
    flushSync(() => root.render(h(View, props)))
    document.body.getBoundingClientRect()
    void document.querySelector('.messages')?.scrollHeight
    await frames(); await frames()
  },
  async grow(by = 400) { await this.set((p) => ({ partial: p.partial + by })) },
  // Streamed growth and a move up by \`by\` in one task, before any observer or scroll event.
  async moveWhileGrowing(by) {
    props = { ...props, partial: props.partial + 200 }
    flushSync(() => root.render(h(View, props)))
    box().scrollTop -= by
    await frames(); await frames()
  },
  gap() { const b = box(); return b.scrollHeight - b.clientHeight - b.scrollTop },
  top() { return box().scrollTop },
  // The first row at or below the scroller's top and its offset there.
  anchor() {
    const b = box(), top = b.getBoundingClientRect().top
    const row = [...b.querySelectorAll('[data-transcript-key]')].find((item) => item.getBoundingClientRect().bottom > top)
    return { key: row.dataset.transcriptKey, offset: Math.round(row.getBoundingClientRect().top - top) }
  },
  load() { api.loadOlder() },
  older(count) { props = { ...props, rows: [...rowsOf(-count, 0), ...props.rows], hasEarlier: false }; pending.resolve(true)
    flushSync(() => root.render(h(View, props))) },
  follows: () => follows,
  loading: () => api.loadingOlder,
}
window.ready = true
</script></body></html>`

// Part 2 fixture: two conversations of 30 runs each (one window), the first with a running turn.
const owner = 'fixture-user', agentId = '11111111-1111-4111-8111-111111111111'
const id = (prefix, n) => `${prefix}-0000-4000-8000-${String(n).padStart(12, '0')}`
const at = (n, seconds) => new Date(Date.UTC(2026, 9, 1) + n * 60_000 + seconds * 1000).toISOString()
const paragraph = 'The transcript records validated results with enough detail to compare the proposed change against its baseline.'
const run = (conversationId, runId, n, status) => ({ id: runId, ownerUserId: owner, conversationId, status, createdAt: at(n, 0),
  startedAt: at(n, 0), completedAt: status === 'running' ? null : at(n, 30), error: null, promptTokens: null,
  completionTokens: null, totalTokens: null, cachedPromptTokens: null, cacheWritePromptTokens: null, providerMetrics: null,
  providerId: 'provider-a', providerName: 'Fixture provider', providerModel: 'fixture-model', providerReasoningEffort: null })
const tool = (conversationId, runId, toolId, n, k, sequence) => ({ id: toolId, ownerUserId: owner, agentId, conversationId, runId, sequence: k,
  runSequence: sequence, providerCallId: `call-${n}-${k}`, providerTurnId: `turn-${n}`, providerToolName: 'exec',
  providerArgumentsJson: '{"command":"ls"}', command: 'ls', status: 'succeeded', stdout: `listing ${n}.${k}`, stderr: '', error: null, exitCode: 0,
  requestedAt: at(n, 1 + k), startedAt: at(n, 1 + k), completedAt: at(n, 1 + k), question: null })
function history(conversationId, prefix, runCount, { running = false } = {}) {
  const runs = [], messages = [], tools = [], reasoning = []
  for (let n = 1; n <= runCount; n++) {
    const runId = id(prefix + '1', n), last = n === runCount
    runs.push(run(conversationId, runId, n, running && last ? 'running' : 'succeeded'))
    messages.push({ id: id(prefix + '2', 2 * n), conversationId, runId, runSequence: 0, role: 'user', content: `Question ${n}`, createdAt: at(n, 1) })
    if (running && last) continue
    tools.push(tool(conversationId, runId, id(prefix + '3', n), n, 1, 1))
    messages.push({ id: id(prefix + '2', 2 * n + 1), conversationId, runId, runSequence: 2, role: 'assistant',
      content: `Reply ${n}. ${paragraph} ${paragraph}`, createdAt: at(n, 20) })
  }
  return { conversationId, prefix, runs, messages, tools, reasoning }
}
const toolRow = ({ stdout, stderr, ...row }) => ({ ...row, stdoutBytes: stdout.length, stderrBytes: 0 })
const snapshot = (data) => {
  const complete = data.messages.length <= 50 && data.runs.length <= 100 && data.tools.length <= 100
  return { conversationId: data.conversationId, agentId, messages: data.messages.slice(-50), runs: data.runs.slice(-100),
    reasoningMessages: data.reasoning, toolExecutions: data.tools.slice(-100).map(toolRow), execJobs: [], interactiveSessions: [],
    compactions: [], taskLedger: null, coverage: { messagesComplete: complete, reasoningComplete: true, runsComplete: complete,
      toolsComplete: complete, compactionsComplete: true, historyComplete: complete } }
}
// The server's history windows over whole runs (FeatureEndpoints.HistoryWindow): the newest runs holding at most 200 items,
// then older windows before a run; the live snapshot holds the newest 50 messages and 100 runs and tools.
const windowItems = 200
function historyRoute(data, tail, url) {
  const index = new Map(data.runs.map((item, i) => [item.id, i]))
  const from = url.searchParams.get('fromRunId'), before = url.searchParams.get('beforeRunId')
  const inWindow = (runId) => (from === null || index.get(runId) >= index.get(from)) && (before === null || index.get(runId) < index.get(before))
  if (tail === 'history-window') {
    let items = 0, start = null
    for (let i = (before === null ? data.runs.length : index.get(before)) - 1; i >= 0; i--) {
      items += [...data.messages, ...data.tools].filter((row) => row.runId === data.runs[i].id).length
      if (items > windowItems) break
      start = i
    }
    return { json: { fromRunId: start === null || start === 0 ? null : data.runs[start].id, fromRunSequence: null } }
  }
  if (tail === 'messages') return { json: data.messages.filter((row) => inWindow(row.runId)) }
  if (tail === 'runs') return { json: data.runs.filter((row) => inWindow(row.id)) }
  if (tail === 'tool-executions') return { json: data.tools.filter((row) => inWindow(row.runId)).map(toolRow) }
  if (tail === 'reasoning-messages') return { json: data.reasoning.filter((row) => inWindow(row.runId)).map(({ content, ...row }) => ({ ...row, contentBytes: content.length })) }
  return null
}
const settings = { reservedCompletionTokens: 4096, foregroundExecTimeoutSeconds: 120, backgroundExecTimeoutSeconds: 3600,
  interactiveSessionLimit: 4, archiveSummaryTargetCharacters: 4000, recentSummaryTargetCharacters: 8000,
  compactionEnableThinking: false,
  taskLedgerEnabled: true, taskLedgerMaximumContinuations: 3, goalMaximumFollowUps: 50, compactionPromptCaching: true, memoryPromptCaching: true, skillLearningPromptCaching: true, revision: 7 }
const provider = { id: 'provider-a', name: 'Fixture provider', type: 'tensorfold', baseUrl: 'http://fixture/v1', model: 'fixture-model',
  requestTimeoutSeconds: 60, enabled: true, displayOrder: 0, embeddingDimensions: null, configuration: { baseUrl: 'http://fixture/v1' },
  isDefaultChat: true, isDefaultCompaction: false, isDefaultMemoryCurator: false, isDefaultEmbedding: false,
  isDefaultSpeechToText: false, isDefaultTextToSpeech: false, isDefaultImageGeneration: false,
  isDefaultSkillLearning: false, credential: { configured: false, kind: 'none', username: null } }

// Fetch-based event streams become fake sources the script drives.
const fakeStreams = () => {
  const sources = []
  window.EventSource = class extends EventTarget {
    static CONNECTING = 0; static OPEN = 1; static CLOSED = 2
    constructor(url) {
      super(); this.url = url; this.readyState = 1; sources.push(this)
      // The server answers a connection with the conversation's live snapshot.
      queueMicrotask(async () => {
        this.onopen?.(new Event('open'))
        const value = await window.__connected(url)
        if (value && this.readyState === 1) this.dispatchEvent(new MessageEvent('conversation-state', { data: value }))
      })
    }
    close() { this.readyState = 2 }
  }
  window.__streams = {
    emit(type, value) {
      let delivered = 0
      for (const source of sources) if (source.readyState === 1 && source.url.includes(`/conversations/${value.conversationId}/`)) {
        source.dispatchEvent(new MessageEvent(type, { data: JSON.stringify(value) })); delivered++
      }
      return delivered
    },
  }
}

// The four Part 1 variants and Part 2 run concurrently (scripts/smoke-pool-fixture.mjs), each in its own context.
const failures = [], checks = [], sections = sectionPool()
let browser, autoscroller, server, ownsHtml = false
// A null label skips the check (one that does not apply to the browser's middle-button behavior).
const check = async (label, run) => {
  if (label === null) return
  try { await run(); checks.push(label) } catch (error) { failures.push(new Error(`${label}: ${error.message}`)) }
}
const locked = (gap, label) => assert.ok(Math.abs(gap) <= 1, `${label}: ${gap.toFixed(2)} px from the bottom`)

try {
  await fs.writeFile(htmlPath, html, { flag: 'wx' }); ownsHtml = true
  server = await createServer({ root: root + '/web', configFile: root + '/web/vite.config.ts', server: { host: '127.0.0.1', port: 0 }, logLevel: 'error' })
  await server.listen()
  const origin = 'http://127.0.0.1:' + server.httpServer.address().port
  // With scrollbars shown, so that one can be dragged.
  browser = await chromium.launch({ headless: true, executablePath: process.env.HARNESS_TEST_CHROMIUM_EXECUTABLE || undefined,
    ignoreDefaultArgs: ['--hide-scrollbars'], args: ['--js-flags=--expose-gc'] })
  // Chromium autoscrolls on a middle press on Windows only (MiddleClickAutoscroll), as this one does: the middle-button
  // checks run again in it.
  autoscroller = await chromium.launch({ headless: true, executablePath: process.env.HARNESS_TEST_CHROMIUM_EXECUTABLE || undefined,
    ignoreDefaultArgs: ['--hide-scrollbars'], args: ['--js-flags=--expose-gc', '--enable-blink-features=MiddleClickAutoscroll'] })
  const middleChecks = ['the middle button held', 'a middle click', 'no page errors'], toggleCheck = 'a middle click toggles autoscroll'

  // Part 1, at 100 % and at a fractional device scale, without and with middle-button autoscroll.
  for (const [scale, autoscroll] of [[1, false], [1.5, false], [1, true], [1.5, true]]) sections.add(async () => {
    const context = await (autoscroll ? autoscroller : browser).newContext({ viewport: { width: 1100, height: 800 }, deviceScaleFactor: scale, hasTouch: true })
    const page = await context.newPage()
    page.setDefaultTimeout(10_000)
    const errors = []
    page.on('pageerror', (error) => errors.push(error.message))
    await page.goto(`${origin}/${name}`)
    await page.waitForFunction(() => window.ready)
    const harness = (method, ...args) => page.evaluate(([method, args]) => window.harness[method](...args), [method, args])
    const gap = () => harness('gap')
    // Escape stops any autoscroll a check left toggled, which would take the next press.
    const mount = async () => { if (autoscroll) await page.keyboard.press('Escape'); await harness('mount'); locked(await gap(), 'opened') }
    // A function patch runs in the page on the current props.
    const set = (patch) => typeof patch === 'function' ? page.evaluate(`window.harness.set(${patch})`) : harness('set', patch)
    const grow = (by) => harness('grow', by)
    const label = (text) => (autoscroll ? middleChecks.some((prefix) => text.startsWith(prefix)) : !text.startsWith(toggleCheck))
      ? `${text} (scale ${scale}${autoscroll ? ', autoscroll' : ''})` : null
    const followsGrowth = async (what) => { await grow(); locked(await gap(), `${what}, then more content`) }
    const scroller = page.locator('.messages')
    // The middle of the scrollbar thumb, from the scroller's geometry, for the checks that drag it: a press 12 px above
    // the bottom could land on the scrollbar's down-arrow button, whose auto-repeat moved the reading position after the
    // release. Checks that keep the button down without dragging press there on purpose: a held thumb follows the pointer.
    const thumbPoint = () => scroller.evaluate((element) => {
      const box = element.getBoundingClientRect(), width = element.offsetWidth - element.clientWidth
      const track = element.clientHeight - 2 * width
      const thumb = Math.max(2 * width, track * element.clientHeight / element.scrollHeight)
      const top = width + (track - thumb) * element.scrollTop / Math.max(1, element.scrollHeight - element.clientHeight)
      return { x: box.right - width / 2, y: box.top + top + thumb / 2 }
    })
    const wheel = async (deltaY) => { await scroller.hover(); await page.mouse.wheel(0, deltaY); await page.waitForTimeout(400); await harness('frames') }

    await check(label('a transcript opens at its bottom and follows streamed content'), async () => {
      await mount()
      for (let i = 0; i < 5; i++) { await grow(37 + i * 11); locked(await gap(), `stream ${i}`) }
    })
    await check(label('a reasoning block opening, growing, finishing and collapsing into its durable row keeps the lock'), async () => {
      await mount()
      await set({ reasoning: { open: true, height: 200 } }); locked(await gap(), 'reasoning opened')
      await set({ reasoning: { open: true, height: 640 } }); locked(await gap(), 'reasoning grew')
      // It finishes: the live block goes and its durable row arrives collapsed, much shorter.
      await set((p) => ({ reasoning: null, durable: [...p.durable, { key: 'reasoning-1', label: 'Reasoning' }] }))
      locked(await gap(), 'reasoning finished')
      await followsGrowth('reasoning finished')
    })
    await check(label('a tool call starting and returning keeps the lock'), async () => {
      await mount()
      await set({ toolStart: true }); locked(await gap(), 'tool call started')
      await set((p) => ({ toolStart: false, partial: 40, durable: [...p.durable, { key: 'tool-1', label: 'exec' }] }))
      locked(await gap(), 'tool call returned')
      await followsGrowth('tool call returned')
    })
    await check(label('a card appearing and going keeps the lock'), async () => {
      await mount()
      await set({ card: true }); locked(await gap(), 'card shown')
      await set({ card: false }); locked(await gap(), 'card gone')
      await followsGrowth('card gone')
    })
    await check(label('an image loading after it mounted keeps the lock'), async () => {
      await mount()
      const image = 'data:image/svg+xml,' + encodeURIComponent('<svg xmlns="http://www.w3.org/2000/svg" width="400" height="360"><rect width="400" height="360" fill="teal"/></svg>')
      await set({ image })
      await page.waitForFunction(() => document.querySelector('.messages img')?.complete)
      await harness('frames'); await harness('frames')
      locked(await gap(), 'image loaded')
      await followsGrowth('image loaded')
    })
    await check(label('the reader collapsing and opening a durable block keeps the lock'), async () => {
      await mount()
      await set((p) => ({ durable: [...p.durable, { key: 'reasoning-2', label: 'Reasoning' }], partial: 40 }))
      const summary = page.locator('[data-transcript-key="reasoning-2"] summary')
      await summary.click(); await harness('frames'); await harness('frames')
      locked(await gap(), 'block opened')
      await summary.click(); await harness('frames'); await harness('frames')
      locked(await gap(), 'block collapsed')
      await followsGrowth('block collapsed')
    })
    await check(label('older rows released at the top and the composer resizing keep the lock'), async () => {
      await mount()
      await set((p) => ({ rows: p.rows.slice(10) })); locked(await gap(), 'rows released')
      await set({ composer: 260 }); locked(await gap(), 'composer grew')
      await set({ composer: 60 }); locked(await gap(), 'composer shrank')
      await followsGrowth('composer shrank')
    })
    await check(label('resizing the window keeps the lock'), async () => {
      await mount()
      await page.setViewportSize({ width: 1100, height: 600 }); await harness('frames'); locked(await gap(), 'window shrank')
      await page.setViewportSize({ width: 1100, height: 900 }); await harness('frames'); locked(await gap(), 'window grew')
      await followsGrowth('window grew')
      await page.setViewportSize({ width: 1100, height: 800 })
    })
    await check(label('wheel up lets go and keeps the reading position through growth; wheel down to the bottom locks again'), async () => {
      await mount()
      await wheel(-300)
      const reading = await harness('anchor')
      assert.ok(await gap() > 100, 'the wheel moved the transcript')
      await grow(); await set({ reasoning: { open: true, height: 300 } }); await set({ reasoning: null })
      assert.deepEqual(await harness('anchor'), reading, 'the reading position stayed')
      await wheel(5000)
      locked(await gap(), 'wheel to the bottom')
      await followsGrowth('wheel to the bottom')
    })
    await check(label('returning to the bottom while content streams locks again'), async () => {
      await mount()
      await wheel(-400)
      await scroller.hover()
      for (let i = 0; i < 10; i++) { await page.mouse.wheel(0, 150); await grow(30) }
      await page.waitForTimeout(400)
      await followsGrowth('scrolled down while streaming')
    })
    await check(label('keyboard paging lets go; End locks again'), async () => {
      await mount()
      await scroller.focus()
      await page.keyboard.press('PageUp'); await page.waitForTimeout(400)
      const reading = await harness('anchor')
      await grow()
      assert.deepEqual(await harness('anchor'), reading, 'the reading position stayed')
      await page.keyboard.press('End'); await page.waitForTimeout(400)
      await followsGrowth('End')
    })
    // The headless shell scrolls for neither synthesized touch gestures nor scrollbar drags, so these press for real and
    // move the transcript as the drag would, in the same task as streamed growth: only the input can tell them apart.
    await check(label('a move while content streams, with no input, is the layout\'s and keeps the lock'), async () => {
      await mount()
      await harness('moveWhileGrowing', 300)
      locked(await gap(), 'moved while growing')
    })
    await check(label('a touch drag lets go'), async () => {
      await mount()
      const cdp = await context.newCDPSession(page)
      const box = await scroller.boundingBox()
      const x = Math.round(box.x + box.width / 2), y = Math.round(box.y + 100)
      await cdp.send('Input.dispatchTouchEvent', { type: 'touchStart', touchPoints: [{ x, y }] })
      await cdp.send('Input.dispatchTouchEvent', { type: 'touchMove', touchPoints: [{ x, y: y + 150 }] })
      await harness('moveWhileGrowing', 300)
      await cdp.send('Input.dispatchTouchEvent', { type: 'touchEnd', touchPoints: [] })
      await harness('frames')
      const reading = await harness('anchor')
      assert.ok(await gap() > 100, 'the drag moved the transcript')
      await grow()
      assert.deepEqual(await harness('anchor'), reading, 'the reading position stayed')
      await cdp.detach()
    })
    await check(label('dragging the scrollbar lets go'), async () => {
      await mount()
      const width = await scroller.evaluate((element) => element.offsetWidth - element.clientWidth)
      assert.ok(width > 0, 'the transcript shows a scrollbar')
      { const thumb = await thumbPoint(); await page.mouse.move(thumb.x, thumb.y) }
      await page.mouse.down()
      await harness('moveWhileGrowing', 300)
      await page.mouse.up()
      await harness('frames')
      const reading = await harness('anchor')
      assert.ok(await gap() > 100, 'the drag moved the transcript')
      await grow()
      assert.deepEqual(await harness('anchor'), reading, 'the reading position stayed')
    })
    // A press may wait before it moves (holding the thumb, middle-button autoscroll): it is the reader's until released.
    for (const [name, at, button] of [['the scrollbar', 'scrollbar', 'left'], ['the middle button', 'content', 'middle']])
      await check(label(`${name} held before it moves lets go`), async () => {
        await mount()
        const box = await scroller.boundingBox()
        const thumb = await thumbPoint()
        await page.mouse.move(at === 'scrollbar' ? thumb.x : box.x + box.width / 2, at === 'scrollbar' ? thumb.y : box.y + box.height - 12)
        await page.mouse.down({ button })
        await page.waitForTimeout(500)
        await harness('moveWhileGrowing', 300)
        await page.mouse.up({ button })
        await harness('frames')
        const reading = await harness('anchor')
        assert.ok(await gap() > 100, 'the move was kept')
        await grow()
        assert.deepEqual(await harness('anchor'), reading, 'the reading position stayed')
      })
    await check(label('a released press, or one whose window loses focus or opens a context menu, holds nothing after it'), async () => {
      // A native context menu (a right press, Ctrl+click on macOS) takes the release, and the window keeps its focus.
      for (const end of ['up', 'blur', 'contextmenu']) {
        await mount()
        const box = await scroller.boundingBox()
        const width = await scroller.evaluate((element) => element.offsetWidth - element.clientWidth)
        await page.mouse.move(box.x + box.width - width / 2, box.y + box.height - 12)
        await page.mouse.down()
        if (end === 'up') await page.mouse.up()
        else if (end === 'blur') await page.evaluate(() => window.dispatchEvent(new Event('blur')))
        else await scroller.dispatchEvent('contextmenu')
        await page.waitForTimeout(400)
        await harness('moveWhileGrowing', 300)
        locked(await gap(), `moved while growing after ${end}`)
        if (end !== 'up') await page.mouse.up()
      }
    })
    // Click-to-toggle autoscroll: a middle press released within 15 px of where it was pressed, on each axis, keeps
    // scrolling after the release, in steps too small to leave the bottom on their own, until a press or key ends it. The
    // browser takes that press or key down: the page hears only its release.
    const middleClick = async (x, y, dx = 0, dy = 0) => {
      await page.mouse.move(x, y); await page.mouse.down({ button: 'middle' })
      if (dx || dy) await page.mouse.move(x + dx, y + dy)
      await page.mouse.up({ button: 'middle' })
    }
    await check(label(`${toggleCheck}: it is the reader's until the press or key that ends it`), async () => {
      const box = await scroller.boundingBox(), x = box.x + box.width / 2, y = box.y + box.height / 2
      for (const [dx, dy] of [[0, 0], [10, -14]]) {
        await mount()
        await middleClick(x, y, dx, dy)
        await page.waitForTimeout(600)
        await harness('moveWhileGrowing', 300)
        assert.ok(await gap() > 100, `the autoscroll move was kept (released ${dx}, ${dy} px away)`)
        const reading = await harness('anchor')
        await grow()
        assert.deepEqual(await harness('anchor'), reading, 'the reading position stayed')
      }
      // The wheel does not stop autoscroll.
      await mount()
      await middleClick(x, y)
      await page.mouse.wheel(0, 100)
      await page.waitForTimeout(400)
      await harness('moveWhileGrowing', 300)
      assert.ok(await gap() > 100, 'the autoscroll move after a wheel was kept')
      for (const end of ['click', 'Escape']) {
        await mount()
        await middleClick(x, y)
        if (end === 'click') { await page.mouse.down(); await page.mouse.up() } else await page.keyboard.press('Escape')
        await page.waitForTimeout(400)
        await harness('moveWhileGrowing', 300)
        locked(await gap(), `moved while growing after the ${end} that ends autoscroll`)
        await followsGrowth(`after the ${end} that ends autoscroll`)
      }
      // A press that moved further autoscrolls only while held, also when it comes back before its release.
      await mount()
      await page.mouse.move(x, y); await page.mouse.down({ button: 'middle' })
      await page.mouse.move(x, y + 40); await page.mouse.move(x, y); await page.mouse.up({ button: 'middle' })
      await page.waitForTimeout(400)
      await harness('moveWhileGrowing', 300)
      locked(await gap(), 'moved while growing after a middle press that moved away and back')
    })
    // A middle click that starts no autoscroll (other platforms, a link, a transcript that cannot scroll) gets auxclick.
    await check(label('a middle click that starts no autoscroll holds nothing after its release'), async () => {
      for (const at of autoscroll ? ['link', 'short'] : ['content', 'link', 'short']) {
        await mount()
        if (at === 'short') await set(() => ({ rows: window.harness.rowsOf(0, 2) }))
        const point = await page.evaluate((at) => {
          const b = document.querySelector('.messages')
          const row = [...b.querySelectorAll('[data-transcript-key]')].at(-1)
          let target = row
          if (at === 'link') {
            target = document.createElement('a'); target.href = '#middle'; target.textContent = 'link'
            target.addEventListener('auxclick', (event) => event.preventDefault()); row.append(target)
          }
          const r = target.getBoundingClientRect(); return { x: r.x + Math.min(r.width / 2, 20), y: r.y + r.height / 2 }
        }, at)
        await middleClick(point.x, point.y)
        await page.waitForTimeout(400)
        if (at === 'short') { await grow(1500); locked(await gap(), 'grown to scroll after a middle click on a transcript that could not') }
        else {
          await harness('moveWhileGrowing', 300)
          locked(await gap(), `moved while growing after a middle click on the ${at}`)
          await followsGrowth(`a middle click on the ${at}`)
        }
      }
    })
    await check(label('a press held while the transcript is switched away and back holds nothing after it'), async () => {
      await mount()
      const box = await scroller.boundingBox()
      const width = await scroller.evaluate((element) => element.offsetWidth - element.clientWidth)
      await page.mouse.move(box.x + box.width - width / 2, box.y + box.height - 12)
      await page.mouse.down()
      await set({ active: false }); await set({ active: true })
      await page.mouse.up()
      await page.waitForTimeout(400)
      await harness('moveWhileGrowing', 300)
      locked(await gap(), 'moved while growing after the switch')
      await followsGrowth('after the switch')
    })
    // The browser cancels a touch's pointer when it takes the touch over as a pan; the touch itself stays down. The headless
    // shell pans for no synthesized touch, so the check sends that pointercancel.
    await check(label('a touch drag from the transcript\'s margin, paused before it moves, lets go'), async () => {
      await mount()
      const cdp = await context.newCDPSession(page)
      const box = await scroller.boundingBox()
      const x = Math.round(box.x + 8), y = Math.round(box.y + 100)
      assert.ok(await scroller.evaluate((element, [x, y]) => document.elementFromPoint(x, y) === element, [x, y]), 'the touch is on the margin')
      await cdp.send('Input.dispatchTouchEvent', { type: 'touchStart', touchPoints: [{ x, y }] })
      await cdp.send('Input.dispatchTouchEvent', { type: 'touchMove', touchPoints: [{ x, y: y + 10 }] })
      await scroller.dispatchEvent('pointercancel', { pointerType: 'touch', isPrimary: true })
      await page.waitForTimeout(500)
      await harness('moveWhileGrowing', 300)
      await cdp.send('Input.dispatchTouchEvent', { type: 'touchEnd', touchPoints: [] })
      await harness('frames')
      const reading = await harness('anchor')
      assert.ok(await gap() > 100, 'the drag moved the transcript')
      await grow()
      assert.deepEqual(await harness('anchor'), reading, 'the reading position stayed')
      await cdp.detach()
    })
    await check(label('switching the view away and back keeps the lock, or the reading position'), async () => {
      await mount()
      await set({ active: false }); await set({ active: true })
      locked(await gap(), 'back to a locked transcript')
      await wheel(-300)
      const reading = await harness('anchor')
      await set({ active: false }); await set({ active: true })
      assert.deepEqual(await harness('anchor'), reading, 'the reading position came back')
    })
    await check(label('hiding the transcript and showing it again (a phone\'s rail pane) keeps the lock, or the reading position'), async () => {
      await mount()
      await set({ hidden: true }); await set({ hidden: false })
      locked(await gap(), 'shown again')
      await followsGrowth('shown again')
      await wheel(-300)
      const reading = await harness('anchor')
      await set({ hidden: true }); await set({ hidden: false })
      assert.deepEqual(await harness('anchor'), reading, 'the reading position came back')
    })
    await check(label('Load older history keeps the reading position, and the transcript locks again at the bottom'), async () => {
      await mount()
      await set({ hasEarlier: true })
      await wheel(-600)
      const reading = await harness('anchor')
      await harness('load'); await harness('frames')
      await page.evaluate(() => window.harness.older(20)); await harness('frames'); await harness('frames')
      assert.deepEqual(await harness('anchor'), reading, 'the reading position stayed through the prepend')
      await grow()
      assert.deepEqual(await harness('anchor'), reading, 'and through growth below')
      await wheel(20_000)
      await followsGrowth('back at the bottom after loading older history')
    })
    await check(label('the layout clamping the view to the bottom during Load older history neither locks it nor cancels the load'), async () => {
      await mount()
      await set({ hasEarlier: true })
      await harness('load'); await harness('frames')
      // The live tail shrinks while the older rows load: the browser clamps the position up to the new bottom.
      await set({ partial: 40 })
      assert.equal(await harness('loading'), true, 'the load is still running')
      const reading = await harness('anchor')
      await page.evaluate(() => window.harness.older(20)); await harness('frames'); await harness('frames')
      assert.deepEqual(await harness('anchor'), reading, 'the reading position stayed through the prepend')
      await grow()
      assert.deepEqual(await harness('anchor'), reading, 'and through growth below')
    })
    await check(label('a touch whose row goes before the finger lifts lets the lock follow again'), async () => {
      await mount()
      await set({ toolStart: true })
      const cdp = await context.newCDPSession(page)
      const box = await page.locator('.tool-call-started').boundingBox()
      const x = Math.round(box.x + 50), y = Math.round(box.y + 20)
      await cdp.send('Input.dispatchTouchEvent', { type: 'touchStart', touchPoints: [{ x, y }] })
      // The tool call returns under the finger: the touched node leaves the document, and the touch's end goes to it.
      await set({ toolStart: false })
      await cdp.send('Input.dispatchTouchEvent', { type: 'touchEnd', touchPoints: [] })
      await cdp.detach()
      await page.waitForTimeout(400); await harness('frames')
      for (let i = 0; i < 3; i++) await followsGrowth(`growth ${i} after the touch`)
    })
    await check(label('an unmounted transcript\'s nodes are not held'), async () => {
      await mount()
      await wheel(-300)
      await page.evaluate(() => { const b = document.querySelector('.messages'); window.unmounted = [new WeakRef(b), new WeakRef(b.querySelector('[data-transcript-key]'))] })
      await set({ active: false })
      // A GC run from a task, without a stack: a synchronous gc() called from script scans the native stack
      // conservatively (V8 StackState::kMayContainHeapPointers), so a stale pointer there sometimes keeps the
      // detached nodes, which nothing references, for that collection.
      for (let i = 0; i < 3; i++) { await page.evaluate(() => gc({ type: 'major', execution: 'async' })); await page.waitForTimeout(50) }
      const held = await page.evaluate(() => window.unmounted.map((ref) => ref.deref() !== undefined))
      await set({ active: true })
      assert.deepEqual(held, [false, false], '[scroller, reading row] still reachable')
    })
    await check(label('switching conversations opens the next one at its bottom'), async () => {
      await mount()
      await wheel(-500)
      await set({ conversation: 'other', rows: page ? await page.evaluate(() => window.harness.rowsOf(100, 130)) : [] })
      locked(await gap(), 'switched')
      await followsGrowth('switched')
    })
    await check(label('no page errors'), () => assert.deepEqual(errors, []))
    await context.close()
  })

  // Part 2: the production App with a chat.
  sections.add(async () => {
    const live = history('22222222-2222-4222-8222-222222222222', 'aaaaaaa', 60, { running: true })
    const other = history('33333333-3333-4333-8333-333333333333', 'bbbbbbb', 60)
    const short = history('55555555-5555-4555-8555-555555555555', 'ccccccc', 2)
    const all = [[live, 'Live conversation'], [other, 'Other conversation'], [short, 'Short conversation']]
    // The live conversation is the newest, so the App opens it.
    const conversations = all.map(([data, title], index) => ({ id: data.conversationId, ownerUserId: owner, agentId, title, providerId: 'provider-a',
      providerName: 'Fixture provider', selectedModel: 'fixture-model', reasoningEffort: null, projectId: null, parentConversationId: null,
      lastActivityAt: at(60 - index, 0) }))
    const context = await browser.newContext({ viewport: { width: 1400, height: 900 } })
    const page = await context.newPage()
    page.setDefaultTimeout(15_000)
    const errors = []
    page.on('pageerror', (error) => errors.push(error.message))
    await page.addInitScript(installFetchEventStreams)
    await page.addInitScript(fakeStreams)
    // Something lays the page out after each commit and before the next frame, as the reader's pointer hit tests do.
    await page.addInitScript(() => addEventListener('DOMContentLoaded', () => new MutationObserver(() => document.body.getBoundingClientRect())
      .observe(document.body, { subtree: true, childList: true, characterData: true, attributes: true })))
    await page.route(fixtureRoutes(origin), async (route) => {
      const url = new URL(route.request().url())
      if (url.origin !== origin) { errors.push('Unexpected external request'); return route.abort() }
      const p = url.pathname
      if (p === '/api/agents') return route.fulfill({ json: [{ id: agentId, ownerUserId: owner, name: 'Fixture agent', systemPrompt: '' }] })
      if (p === '/api/projects') return route.fulfill({ json: [] })
      if (p === '/api/conversations') return route.fulfill({ json: conversationList(url, conversations) })
      for (const [data] of all) {
        const prefix = `/api/conversations/${data.conversationId}/`
        if (!p.startsWith(prefix)) continue
        const tail = p.slice(prefix.length)
        const response = historyRoute(data, tail, url)
        // The history read answers after the connection's snapshot, as it usually does.
        if (response) { await new Promise((resolve) => setTimeout(resolve, 60)); return route.fulfill(response) }
        // The conversation's contexts answer after its history: their loading line below the transcript then goes.
        if (tail === 'execution-scopes') { await new Promise((resolve) => setTimeout(resolve, 250)); return route.fulfill({ json: { selectionRequired: false, scopes: [] } }) }
        if (tail === 'context-estimate') return route.fulfill({ status: 503, json: { error: 'No estimate' } })
        return route.fulfill({ json: [] })
      }
      if (p === '/api/providers') return route.fulfill({ json: [{ ...provider, scope: 'instance' }] })
      if (p === '/api/admin/providers') return route.fulfill({ json: { providers: [provider], unavailableDefaultRoles: [] } })
      if (p === '/api/provider-plugins') return route.fulfill({ json: [{ type: 'tensorfold', displayName: 'TensorFold', capabilities: 1,
        capabilityNames: ['health'], supportedPurposes: ['chat'], configurationFields: [] }] })
      if (p === '/api/runtime-settings') return route.fulfill({ json: settings })
      if (p === '/api/providers/provider-a/models') return route.fulfill({ json: { providerId: 'provider-a', providerType: 'tensorfold',
        availability: 'available', error: null, models: [{ id: 'fixture-model', name: null, displayName: null, description: null,
          contextMaximum: 8192, supportedReasoningEfforts: null, defaultReasoningEffort: null, inputModalities: ['text'], isDefault: true }] } })
      return route.fulfill({ json: [] })
    })
    await installSessionRoutes(page)
    await page.exposeFunction('__connected', (url) => {
      const data = all.find(([item]) => url.includes(`/conversations/${item.conversationId}/events`))?.[0]
      return data ? JSON.stringify(snapshot(data)) : null
    })
    const transcript = page.locator('.messages')
    const rail = page.locator('[data-view="chat"] .workspace-rail')
    const frames = () => page.evaluate(() => new Promise((resolve) => requestAnimationFrame(() => requestAnimationFrame(resolve))))
    const gap = () => transcript.evaluate((element) => element.scrollHeight - element.clientHeight - element.scrollTop)
    const settle = async () => { await transcript.hover({ position: { x: 300, y: 200 } }); await frames(); await frames(); await page.waitForTimeout(100); await frames() }
    const emit = async (type, value) => {
      assert.ok(await page.evaluate(([type, value]) => window.__streams.emit(type, value), [type, value]) > 0, `${type} delivered`)
      await settle()
    }
    // Opens a conversation and waits until its contexts' loading line is gone.
    const open = async (title, last) => {
      await rail.getByRole('button', { name: new RegExp('^' + title) }).click()
      await transcript.getByText(last).first().waitFor()
      await page.getByText('Loading conversation contexts…').waitFor({ state: 'detached' })
      await settle()
    }
    // One more finished turn in a conversation the App shows.
    const grow = async (data) => {
      const n = data.runs.length + 1, runId = id(data.prefix + '1', n)
      data.runs.push(run(data.conversationId, runId, n, 'succeeded'))
      data.messages.push({ id: id(data.prefix + '2', 2 * n), conversationId: data.conversationId, runId, runSequence: 0, role: 'user', content: `Question ${n}`, createdAt: at(n, 1) },
        { id: id(data.prefix + '2', 2 * n + 1), conversationId: data.conversationId, runId, runSequence: 2, role: 'assistant', content: `Reply ${n}. ${paragraph}`, createdAt: at(n, 20) })
      await emit('conversation-state', snapshot(data))
      await transcript.getByText(`Reply ${n}.`).waitFor()
      await settle()
    }
    const runId = live.runs.at(-1).id
    const delta = (sequence, text, extra = {}) => ({ conversationId: live.conversationId, runId, sequence, text, reset: false, complete: false, ...extra })

    await page.goto(origin)
    await transcript.getByText('Question 60').first().waitFor()
    await settle()
    await check('the App opens a conversation at its bottom', async () => locked(await gap(), 'opened'))

    await check('a live turn keeps the lock through reasoning, a tool call and its result, and the reply', async () => {
      await emit('conversation-state', snapshot(live))
      let sequence = 1
      for (let i = 0; i < 6; i++) { await emit('assistant-delta', delta(sequence++, `${paragraph} `.repeat(3), { reasoning: true })); locked(await gap(), `reasoning ${i}`) }
      // The reasoning finishes: its live block goes, and the snapshot brings its durable row (collapsed) and a tool call.
      await emit('assistant-reset', delta(sequence++, null, { reset: true, complete: true, reasoning: true }))
      locked(await gap(), 'reasoning finished')
      const reasoningRow = { id: id('aaaaaaa4', 1), conversationId: live.conversationId, runId, runSequence: 1, content: `${paragraph} `.repeat(18),
        createdAt: at(60, 2) }
      live.reasoning.push(reasoningRow)
      await emit('tool-call-started', { conversationId: live.conversationId, runId, sequence: 2, providerCallId: 'call-live-1', name: 'exec' })
      locked(await gap(), 'tool call started')
      await emit('conversation-state', snapshot(live))
      locked(await gap(), 'durable reasoning row')
      live.tools.push({ ...tool(live.conversationId, runId, id('aaaaaaa3', 99), 60, 1, 2), providerCallId: 'call-live-1', stdout: 'x\n'.repeat(5) })
      await emit('conversation-state', snapshot(live))
      locked(await gap(), 'tool call returned')
      for (let i = 0; i < 6; i++) { await emit('assistant-delta', delta(sequence++, `${paragraph}\n\n`)); locked(await gap(), `reply ${i}`) }
    })

    await check('in the App, wheel up lets go through live growth and wheel down to the bottom locks again', async () => {
      await transcript.hover(); await page.mouse.wheel(0, -400); await page.waitForTimeout(400)
      const before = await transcript.evaluate((element) => element.scrollTop)
      assert.ok(await gap() > 100)
      await emit('assistant-delta', delta(100, `${paragraph}\n\n`.repeat(3)))
      assert.equal(await transcript.evaluate((element) => element.scrollTop), before, 'the reading position stayed')
      await transcript.hover(); await page.mouse.wheel(0, 20_000); await page.waitForTimeout(400)
      await emit('assistant-delta', delta(101, `${paragraph}\n\n`.repeat(3)))
      locked(await gap(), 'back at the bottom, then more reply')
    })

    await check('switching conversations opens each one at its bottom, also after scrolling away', async () => {
      await open('Other conversation', 'Reply 60.')
      locked(await gap(), 'switched to the other conversation')
      await grow(other)
      locked(await gap(), 'the other conversation grew')
      await transcript.hover(); await page.mouse.wheel(0, -600); await page.waitForTimeout(400)
      await open('Short conversation', 'Reply 2.')
      locked(await gap(), 'switched to the short conversation')
      await open('Live conversation', 'Question 60')
      locked(await gap(), 'switched back to the live conversation')
      await open('Other conversation', 'Reply 61.')
      locked(await gap(), 'switched back to the conversation scrolled away from')
    })

    await check('leaving the Chat page and coming back keeps the lock', async () => {
      await page.getByRole('banner').getByRole('button', { name: 'Settings', exact: true }).click()
      await transcript.waitFor({ state: 'detached' })
      await page.getByRole('banner').getByRole('button', { name: 'Chat', exact: true }).click()
      await transcript.getByText('Reply 61.').first().waitFor()
      await settle()
      locked(await gap(), 'back on the Chat page')
    })
    await check('no unexpected page errors (App)', () => assert.deepEqual(errors, []))
    await context.close()
  })
  await sections.settle()
  console.log(JSON.stringify({ checks, browser: browser.version() }, null, 2))
} catch (error) { failures.push(error) } finally {
  await sections.settle().catch(() => {})
  const cleanup = await Promise.allSettled([browser?.close(), autoscroller?.close(), server?.close(), ownsHtml ? fs.unlink(htmlPath) : undefined])
  for (const result of cleanup) if (result.status === 'rejected') failures.push(result.reason)
}
if (failures.length) {
  for (const failure of failures) console.error('FAIL', failure.message)
  console.error(`${checks.length} passed, ${failures.length} failed`)
  throw new AggregateError(failures, 'Scroll lock checks failed.')
}
