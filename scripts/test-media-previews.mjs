import assert from 'node:assert/strict'
import fs from 'node:fs/promises'
import { createRequire } from 'node:module'
import { spawnSync } from 'node:child_process'
import { randomUUID } from 'node:crypto'
import { fileURLToPath } from 'node:url'
import { fixtureRoutes } from './session-test-fixture.mjs'
const root = fileURLToPath(new URL('../', import.meta.url)).replace(/\/$/, '')
const require = createRequire(root + '/web/package.json')
const { createServer } = await import(require.resolve('vite'))
const { chromium } = await import(root + '/src/Harness.BrowserRuntime/node_modules/playwright/index.mjs')
const htmlName = `.media-preview-check-${randomUUID()}.html`
const htmlPath = root + '/web/' + htmlName
const html = `<!doctype html><html><head><link rel="stylesheet" href="/src/styles.css"></head><body>
<button id="retry">Retry case</button><button id="toggle">Expand/collapse</button><button id="image">Image</button><button id="video">Video</button><button id="audio">Audio</button><button id="old">Old</button><button id="broken">Broken</button><button id="slow">Slow</button><button id="slow-switch">Slow switch</button><main id="root"></main>
<script type="module">
import { sessionTransport } from '/src/sessionTransport.ts'
sessionTransport.bind({ sessionContext: 'fixture-context', userId: 'fixture-user' })
import {createElement} from 'react';import{createRoot}from'react-dom/client';import{ToolMediaPreview}from'/src/toolMediaPreview.ts';
const root=createRoot(document.getElementById('root'));let expanded=false;let id='image';
function render(){root.render(createElement(ToolMediaPreview,{tool:{id,providerToolName:id==='audio'?'cloak_capture':'media_view',status:'succeeded'},expanded}));}
document.getElementById('toggle').onclick=()=>{expanded=!expanded;render()};for(const name of ['image','video','audio','old','broken','slow','slow-switch','retry'])document.getElementById(name).onclick=()=>{id=name;render()};render();window.ready=true;
</script></body></html>`
// A generate_audio clip in the transcript: inline right after its call, between the text before and after it, not repeated
// on the message it is published with, and started by itself only when the transcript saw the call finish while visible.
const transcriptName = `.media-transcript-check-${randomUUID()}.html`
const transcriptPath = root + '/web/' + transcriptName
const transcriptHtml = `<!doctype html><html><head><link rel="stylesheet" href="/src/styles.css"></head><body><main id="root"></main>
<script type="module">
import { sessionTransport } from '/src/sessionTransport.ts'
sessionTransport.bind({ sessionContext: 'fixture-context', userId: 'fixture-user' })
import { createElement } from 'react'; import { createRoot } from 'react-dom/client'
import { MaintenanceFailureNotices } from '/src/MaintenanceFailureNotices.tsx'
import { ChatTranscript } from '/src/ChatTranscript.tsx'; import { prepareTranscript } from '/src/transcriptView.ts'
// Headless Chromium has no audio output to play through: play() records the start and the clip plays until finish(name).
window.plays = []; window.overlaps = []
const state = (element, paused, ended) => {
  Object.defineProperty(element, 'paused', { configurable: true, get: () => paused })
  Object.defineProperty(element, 'ended', { configurable: true, get: () => ended })
}
HTMLMediaElement.prototype.play = function () {
  window.plays.push(this.getAttribute('src'))
  if (window.refuseNext) { window.refuseNext = false; return Promise.reject(new Error('Autoplay denied')) }
  window.overlaps.push([...document.querySelectorAll('audio')].filter((other) => other !== this && !other.paused && !other.ended).length)
  state(this, false, false)
  return Promise.resolve()
}
window.finish = (name) => {
  const element = [...document.querySelectorAll('audio')].find((audio) => audio.getAttribute('src').includes('/' + name + '/'))
  state(element, true, true)
  element.dispatchEvent(new Event('ended'))
}
const at = '2026-11-08T00:00:00.000Z', run = 'run-1', conversation = 'conversation-1'
const message = (id, runSequence, content, attachments = []) => ({ id, conversationId: conversation, runId: run, runSequence,
  role: 'assistant', content, createdAt: at, attachments })
const file = (id, fileName, kind, mediaType, sourceToolExecutionId) => ({ id, fileName, kind, mediaType, previewable: false,
  byteLength: 3, sha256: 'a'.repeat(64), workspacePath: 'outbox/' + fileName, createdAt: at, sourceToolExecutionId })
const tool = (status, completedAt = at, id = 'clip-tool', runSequence = 2) => ({ id, ownerUserId: 'owner', agentId: 'agent',
  conversationId: conversation, runId: run, sequence: 1, runSequence, providerCallId: 'call-' + id, providerTurnId: 'turn-' + id,
  providerToolName: 'generate_audio', command: null, status, error: null, exitCode: status === 'succeeded' ? 0 : null, requestedAt: at,
  startedAt: at, completedAt: status === 'succeeded' ? completedAt : null, question: null, stdout: '', stderr: '' })
const before = message('before', 1, 'The bard lifts her lute.')
const after = message('after', 3, 'The tavern falls silent.', [file('clip', 'music.ogg', 'audio', 'audio/ogg', 'clip-tool'),
  file('notes', 'notes.txt', 'file', 'text/plain', 'other-tool')])
const none = new Set(), noop = () => false
const root = createRoot(document.getElementById('root'))
const transcript = (key, rows) => root.render(createElement(ChatTranscript, { key, rows, runs: [],
  questionByTerminalMessageId: new Map(), activeQuestionId: null, queuedQuestionIds: none, deferredQuestionIds: none,
  presentedQuestionIds: none, expandReasoningBlocks: false, reasoningContent: null, toolOutput: null, answerQuestion: noop,
  dismissQuestion: () => {}, questionAction: null, assistantName: 'Nova', editTurn: null, subagentLinks: null, mcpResourceLinks: null }))
window.show = (status, withTool = true, key = 'a', completedAt = at) =>
  transcript(key, prepareTranscript(withTool ? [before, after] : [after], withTool ? [tool(status, completedAt)] : []))
// Two clips of one turn whose calls finish together.
window.showPair = (status, key, completedAt) => transcript(key, prepareTranscript([
  message('pair-before', 1, 'Fanfare, then a drumroll.'),
  message('pair-after', 4, 'The crowd cheers.', [file('fanfare', 'fanfare.ogg', 'audio', 'audio/ogg', 'fanfare-tool'),
    file('drum', 'drum.ogg', 'audio', 'audio/ogg', 'drum-tool')])],
  [tool(status, completedAt, 'fanfare-tool', 2), tool(status, completedAt, 'drum-tool', 3)]))
window.trio = (key, status, skipFirst = false) => transcript(key, prepareTranscript(
  [message('trio-intro', 1, key)],
  ['first','second','third'].slice(skipFirst ? 1 : 0).map((name, index) =>
    tool(status, new Date().toISOString(), name, index + 2))))
window.showNotice = (chat, failureId) => root.render(createElement('section', { className: 'workspace-content' },
  createElement(MaintenanceFailureNotices, { conversationId: chat, failures: [{
    executionScopeId: 'scope', failureId, kind: 'conversation', state: 'resolved', diagnostic: 'Saved snapshot',
    resolvedAt: at, failureCount: 1,
  }] }), createElement('textarea', { id: 'message' })))
window.order = () => [...document.querySelectorAll('[data-transcript-history] article[data-role] p, [data-transcript-history] audio, .message-attachments strong')]
  .map((node) => node.tagName === 'AUDIO' ? 'clip' : node.tagName === 'STRONG' ? 'file:' + node.textContent : node.textContent)
window.ready = true
</script></body></html>`
let server, browser, ownsHtml = false, ownsTranscript = false
const failuresToReport = []
const gates = new Map()
try {
  await fs.writeFile(htmlPath, html, { flag: 'wx' })
  ownsHtml = true
  await fs.writeFile(transcriptPath, transcriptHtml, { flag: 'wx' })
  ownsTranscript = true
  const png = spawnSync('ffmpeg', ['-nostdin','-v','error','-i',root+'/tests/Harness.Server.Tests/Fixtures/video-view.mp4','-frames:v','1','-f','image2pipe','-vcodec','png','pipe:1'], { maxBuffer: 1024*1024, timeout: 10_000, killSignal: 'SIGKILL' })
  if (png.error) throw png.error
  assert.equal(png.status, 0, png.stderr.toString())
  const video = await fs.readFile(root+'/tests/Harness.Server.Tests/Fixtures/video-view.webm')
  const wav = spawnSync('ffmpeg', ['-nostdin','-v','error','-f','lavfi','-i','sine=frequency=440:duration=0.25',
    '-ar','48000','-ac','2','-c:a','pcm_s16le','-f','wav','pipe:1'], { maxBuffer: 1024*1024, timeout: 10_000, killSignal: 'SIGKILL' })
  if (wav.error) throw wav.error
  assert.equal(wav.status, 0, wav.stderr.toString())
  server = await createServer({ root: root+'/web', server: { host:'127.0.0.1', port:0 }, logLevel:'error' })
  await server.listen()
  browser = await chromium.launch({ headless:true, executablePath: process.env.HARNESS_TEST_CHROMIUM_EXECUTABLE || undefined })
  const page = await browser.newPage()
  page.setDefaultTimeout(15_000)
  const origin = 'http://127.0.0.1:' + server.httpServer.address().port
  const requests=[];const errors=[]
  const dismissals = []
  let rejectDismissal = false
  page.on('pageerror', error=>errors.push(error.message))
  await page.route(fixtureRoutes(origin), async route=>{
    const url=new URL(route.request().url())
    if (url.origin !== origin) {
      errors.push(`Unexpected external request: ${url.origin}`)
      return route.abort()
    }
    if (url.pathname.includes('/maintenance-failures/')) {
      const version = url.searchParams.get('expectedFailureId')
      dismissals.push([route.request().method(), url.pathname, version])
      const reject = rejectDismissal
      if (gates.has(version)) await gates.get(version).promise
      return reject ? route.fulfill({ status: 409, json: { error: 'Notice changed.' } }) : route.fulfill({ status: 204 })
    }
    if (!url.pathname.startsWith('/api/tool-executions/')) return route.continue()
    requests.push(url.pathname)
    if (url.pathname.endsWith('/audio')) return route.fulfill({contentType:'audio/wav',body:wav.stdout})
    const id=url.pathname.split('/')[3]
    if(!url.pathname.endsWith('/content')) {
      if(id.startsWith('slow')) await gates.get(id).promise
      if (id === 'retry' && requests.filter(path => path === url.pathname).length === 1)
        return route.fulfill({ status: 503, json: { error: 'Offline' } })
      if(id==='old') return route.fulfill({status:404})
      return route.fulfill({json:{kind:id==='video'?'video':id==='audio'?'audio':'image',mediaType:id==='video'?'video/x-matroska':id==='audio'?'audio/wav':'image/png',byteLength:100}})
    }
    return route.fulfill({contentType:id==='video'?'video/x-matroska':id==='audio'?'audio/wav':'image/png',body:id==='video'?video:id==='audio'?wav.stdout:id==='broken'?Buffer.from('bad'):png.stdout})
  })
  await page.goto(origin + '/' + htmlName)
  await page.waitForFunction(()=>window.ready)
  assert.equal(requests.length,0)
  await page.locator('#toggle').click()
  await page.waitForFunction(()=>document.querySelector('img')?.naturalWidth===64)
  assert.equal(requests.filter(path=>path==='/api/tool-executions/image/media').length,1)
  await page.locator('#toggle').click()
  assert.equal(await page.locator('img').count(),0)
  await page.locator('#video').click()
  assert.equal(requests.some(path=>path.includes('/video/')),false)
  await page.locator('#toggle').click()
  await page.waitForFunction(()=>document.querySelector('video')?.readyState>=1)
  assert.equal(await page.locator('video').evaluate(video=>video.controls&&video.paused&&!video.autoplay),true)
  await page.locator('#audio').click()
  await page.waitForFunction(()=>document.querySelector('audio')?.readyState>=1)
  assert.equal(await page.locator('audio').evaluate(audio=>audio.controls&&audio.paused&&!audio.autoplay&&audio.duration>0),true)
  await page.locator('#old').click()
  await page.getByText('No saved preview is available for this call.').waitFor()
  await page.locator('#broken').click()
  await page.getByText('Your browser could not display this media. You can download the saved file.').waitFor()
  assert.ok(await page.getByText('Download viewed media').getAttribute('href'))
  await page.locator('#retry').click()
  await page.getByText('Media preview could not be loaded.').waitFor()
  const retry = page.getByRole('button', { name: 'Retry preview' })
  await retry.waitFor()
  assert.equal(requests.filter(path => path === '/api/tool-executions/retry/media').length, 1)
  await retry.click()
  await page.waitForFunction(() => document.querySelector('img')?.naturalWidth === 64)
  assert.equal(requests.filter(path => path === '/api/tool-executions/retry/media').length, 2)
  assert.ok(await page.evaluate(() => document.activeElement.contains(document.querySelector('img')) && document.activeElement !== document.body))
  async function cancelPending(id, action) {
    let release
    const promise = new Promise(resolve => { release = resolve })
    gates.set(id, { promise, release })
    const [request] = await Promise.all([
      page.waitForRequest(request => new URL(request.url()).pathname === `/api/tool-executions/${id}/media`),
      page.locator('#' + id).click(),
    ])
    // Install the event waiter before unmounting; do not infer cancellation from a delay.
    await Promise.all([
      page.waitForEvent('requestfailed', { predicate: candidate => candidate === request }),
      action().then(() => {
        // Interception can delay the cancellation notification until the route resolves.
        release()
      }),
    ])
  }
  await cancelPending('slow', () => page.locator('#toggle').click())
  await page.waitForFunction(()=>document.querySelector('#root').childElementCount===0)
  await page.locator('#image').click()
  await page.locator('#toggle').click()
  await page.waitForFunction(()=>document.querySelector('img')?.naturalWidth===64)
  await cancelPending('slow-switch', () => page.locator('#image').click())
  await page.waitForFunction(()=>document.querySelector('img')?.naturalWidth===64)
  assert.equal(await page.locator('img').getAttribute('src'), '/api/tool-executions/image/media/content?sessionContext=fixture-context')
  assert.deepEqual(errors,[])

  await page.goto(origin + '/' + transcriptName)
  await page.waitForFunction(()=>window.ready)
  const clipOrder = ['The bard lifts her lute.', 'clip', 'The tavern falls silent.', 'file:notes.txt']
  // History: the clip sits at its call, its message does not repeat it, and nothing plays by itself.
  await page.evaluate(()=>window.show('succeeded'))
  await page.waitForFunction(()=>document.querySelector('audio')?.readyState>=1)
  assert.deepEqual(await page.evaluate(()=>window.order()), clipOrder)
  assert.equal(await page.locator('audio').evaluate(audio=>audio.controls&&!audio.autoplay&&audio.getAttribute('src')), '/api/tool-executions/clip-tool/audio?sessionContext=fixture-context')
  assert.deepEqual(await page.evaluate(()=>window.plays), [])
  // A live run: the call finishes while the transcript is shown, and the clip starts at that point.
  await page.evaluate(()=>window.show('running', true, 'live'))
  assert.equal(await page.locator('audio').count(), 0)
  assert.deepEqual(await page.evaluate(()=>window.order()), ['The bard lifts her lute.', 'The tavern falls silent.', 'file:music.ogg', 'file:notes.txt'])
  await page.evaluate(()=>window.show('succeeded', true, 'live', new Date().toISOString()))
  await page.waitForFunction(()=>window.plays.length===1)
  assert.deepEqual(await page.evaluate(()=>window.order()), clipOrder)
  assert.deepEqual(await page.evaluate(()=>window.plays), ['/api/tool-executions/clip-tool/audio?sessionContext=fixture-context'])
  // A reconnect: the snapshot reports a call that finished while the page was away. Shown, not started.
  await page.evaluate(()=>window.show('running', true, 'reconnect'))
  await page.evaluate(()=>window.show('succeeded', true, 'reconnect'))
  await page.locator('audio').waitFor()
  await page.waitForTimeout(200)
  assert.equal(await page.evaluate(()=>window.plays.length), 1)
  // Two clips whose calls finish together play one after the other, in call order, never over each other.
  await page.evaluate(()=>window.showPair('running', 'pair'))
  await page.evaluate(()=>window.showPair('succeeded', 'pair', new Date().toISOString()))
  await page.waitForFunction(()=>window.plays.length>=2)
  await page.waitForTimeout(100)
  assert.equal(await page.evaluate(()=>window.plays.length), 2)
  await page.evaluate(()=>window.finish('fanfare-tool'))
  await page.waitForFunction(()=>window.plays.length===3)
  assert.deepEqual(await page.evaluate(()=>window.plays.slice(1)), ['/api/tool-executions/fanfare-tool/audio?sessionContext=fixture-context',
    '/api/tool-executions/drum-tool/audio?sessionContext=fixture-context'])
  assert.deepEqual(await page.evaluate(()=>window.overlaps), [0, 0, 0])
  // The same while the page is hidden: shown, not started.
  await page.evaluate(()=>{ Object.defineProperty(document, 'visibilityState', { configurable: true, get: () => 'hidden' }); window.show('running', true, 'hidden') })
  await page.evaluate(()=>window.show('succeeded', true, 'hidden', new Date().toISOString()))
  await page.locator('audio').waitFor()
  assert.equal(await page.evaluate(()=>window.plays.length), 3)
  // A window that no longer holds the call shows the clip with its message instead.
  await page.evaluate(()=>window.show('succeeded', false, 'window'))
  assert.deepEqual(await page.evaluate(()=>window.order()), ['The tavern falls silent.', 'file:music.ogg', 'file:notes.txt'])
  // A delayed predecessor cannot start a clip after visibility changes, after a manual takeover,
  // after failure or after removal. Name each new transcript so the running render commits first.
  await page.evaluate(() => { delete document.visibilityState })
  async function trio(key, refuse = false) {
    await page.evaluate(key => window.trio(key, 'running'), key)
    await page.getByText(key, { exact: true }).waitFor()
    await page.evaluate(({ key, refuse }) => {
      window.plays = []; window.overlaps = []; window.refuseNext = refuse
      window.trio(key, 'succeeded')
    }, { key, refuse })
    await page.waitForFunction(() => window.plays.length >= 1)
  }
  const played = () => page.evaluate(() => window.plays.map(path => path.split('/')[3]))
  await trio('three in order')
  await page.evaluate(() => window.finish('first'))
  await page.evaluate(() => window.finish('second'))
  assert.deepEqual(await played(), ['first', 'second', 'third'])
  assert.deepEqual(await page.evaluate(() => window.overlaps), [0, 0, 0])

  await trio('hide while queued')
  await page.evaluate(() => {
    Object.defineProperty(document, 'visibilityState', { configurable: true, get: () => 'hidden' })
    window.finish('first')
    delete document.visibilityState
  })
  assert.deepEqual(await played(), ['first'])

  await trio('manual takeover')
  await page.evaluate(async () => {
    const [first, second] = document.querySelectorAll('audio')
    Object.defineProperty(first, 'paused', { configurable: true, value: true })
    await second.play()
    second.dispatchEvent(new Event('play'))
    window.finish('second')
    window.finish('first')
  })
  assert.deepEqual(await played(), ['first', 'second'])

  await trio('autoplay refused', true)
  assert.equal(await page.locator('audio').count(), 3)
  await page.evaluate(() => window.finish('first'))
  assert.deepEqual(await played(), ['first'])

  await trio('remove predecessor')
  await page.evaluate(() => {
    window.detached = document.querySelector('audio')
    window.trio('remove predecessor', 'succeeded', true)
  })
  await page.waitForFunction(() => !window.detached.isConnected)
  await page.evaluate(() => window.detached.dispatchEvent(new Event('ended')))
  assert.deepEqual(await played(), ['first'])

  await trio('recover media')
  await page.evaluate(() => document.querySelector('audio').dispatchEvent(new Event('error')))
  await retry.waitFor()
  assert.equal(await page.getByText('Download generated audio').getAttribute('href'),
    '/api/tool-executions/first/audio?sessionContext=fixture-context')
  await retry.click()
  await page.waitForFunction(() => document.querySelector('audio')?.readyState >= 1)
  assert.equal(await page.evaluate(() => document.activeElement === document.querySelector('audio')), true)
  assert.deepEqual(await played(), ['first'])

  // A delayed clipboard denial after changing conversations must not attempt another write.
  await page.evaluate(() => {
    window.copies = []
    Object.defineProperty(navigator, 'clipboard', { configurable: true, value: {
      writeText: text => new Promise((resolve, reject) => { window.copies.push(text); window.deny = reject })
    } })
    document.execCommand = command => { window.copies.push(command); return true }
  })
  const copy = page.getByRole('button', { name: 'Copy reply as Markdown' }).first()
  await copy.click()
  await copy.evaluate(button => button.click())
  assert.deepEqual(await page.evaluate(() => window.copies), ['recover media'])
  await page.evaluate(() => window.show('succeeded', false, 'replace-copy'))
  await page.getByText('The tavern falls silent.', { exact: true }).waitFor()
  await page.evaluate(() => window.deny(new Error('Denied')))
  assert.deepEqual(await page.evaluate(() => window.copies), ['recover media'])

  // Same timestamp, new UUID. Neither a late refusal nor stale same-version snapshots may leak across episodes.
  const firstId = '00000000-0000-4000-8000-000000000001', nextId = '00000000-0000-4000-8000-000000000002'
  const showNotice = (chat, version) => page.evaluate(([chat, id]) => window.showNotice(chat, id), [chat, version])
  const dismiss = page.locator('.maintenance-dismiss')
  await showNotice('chat-1', firstId)
  rejectDismissal = true
  let resume
  const wait = new Promise(resolve => { resume = resolve })
  gates.set(firstId, { promise: wait, release: resume })
  const firstResponse = page.waitForResponse(response => response.url().includes(firstId))
  await dismiss.click()
  await page.getByText('Dismissing…').waitFor()
  await dismiss.evaluate(button => button.click())
  await showNotice('chat-1', nextId)
  await page.getByText('Dismiss', { exact: true }).waitFor()
  resume()
  await firstResponse
  await dismiss.click()
  await page.getByRole('alert').filter({ hasText: 'Notice changed.' }).waitFor()
  assert.equal(await dismiss.evaluate(button => document.activeElement === button), true)
  await showNotice('chat-2', nextId)
  await page.getByRole('alert').waitFor({ state: 'detached' })
  rejectDismissal = false
  await dismiss.click()
  await dismiss.waitFor({ state: 'detached' })
  await showNotice('chat-2', nextId)
  await page.evaluate(() => new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve))))
  assert.equal(await dismiss.count(), 0)
  await showNotice('chat-2', firstId)
  await dismiss.waitFor()
  assert.deepEqual(dismissals, [
    ['DELETE', '/api/conversations/chat-1/maintenance-failures/scope/conversation', firstId],
    ['DELETE', '/api/conversations/chat-1/maintenance-failures/scope/conversation', nextId],
    ['DELETE', '/api/conversations/chat-2/maintenance-failures/scope/conversation', nextId],
  ])
  assert.deepEqual(errors,[])
  console.log('Chromium preview smoke passed: collapsed lazy loading; exact image; playable WebM video and captured WAV without autoplay; old snapshot state; decode fallback; cancellation on collapse and keyed switch; a generated clip inline at its call, not repeated on its message, started only when a visible live run finished it (not on a reconnect), one clip after another.')
} catch (error) {
  failuresToReport.push(error)
} finally {
  for (const gate of gates.values()) gate.release()
  // Run every cleanup even if another cleanup fails, retaining the original failure.
  const cleanup = await Promise.allSettled([
    browser?.close(),
    server?.close(),
    ownsHtml ? fs.unlink(htmlPath) : undefined,
    ownsTranscript ? fs.unlink(transcriptPath) : undefined,
  ])
  for (const result of cleanup) if (result.status === 'rejected') failuresToReport.push(result.reason)
}
if (failuresToReport.length) throw new AggregateError(failuresToReport, 'Media preview regression check failed.')
