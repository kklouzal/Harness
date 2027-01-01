// A tool call that the provider is still writing: the built app against scripts/latency-fixture.mjs,
// whose event stream sends a scripted call piece by piece, as ConversationEvents.cs does. No provider, no persisted data.
import assert from 'node:assert/strict'
import { fileURLToPath } from 'node:url'
import { chatId, latencyFixture } from './latency-fixture.mjs'
import { webAppBuild } from './web-build-fixture.mjs'

const root = fileURLToPath(new URL('../', import.meta.url)).replace(/\/$/, '')
const { chromium } = await import(root + '/src/Harness.BrowserRuntime/node_modules/playwright/index.mjs')
const app = await webAppBuild('harness-live-tool-calls-')
const passed = [], failures = [], chat = chatId(0)
let browser, fixture

const check = async (name, run) => {
  try { await run(); passed.push(name) } catch (error) { failures.push(new Error(`${name}: ${error.message}`, { cause: error })) }
}

/** The conversation as the server has it: a run that a scripted provider answers with tool calls. */
function turn(content) {
  const run = fixture.start(chat, content), data = fixture.conversation(chat)
  let calls = 0
  fixture.publish(chat)
  return {
    /** Starts a call. `write(text)` sends its next piece, `end` how it ended; `record` is the durable row of a kept one. */
    call(name, providerCallId = `live-${run.id}-${calls + 1}`) {
      const number = ++calls
      let offset = 0
      const send = (text, ended = null) => {
        fixture.emit(chat, 'tool-call-delta', { conversationId: chat, runId: run.id, call: number, providerCallId, name, offset, text, ended })
        offset += text.length
      }
      return {
        write: (text) => send(text),
        async pieces(text, size) { for (let at = 0; at < text.length; at += size) { send(text.slice(at, at + size)); await new Promise((resolve) => setTimeout(resolve, 4)) } },
        named(id) { providerCallId = id; send('') },
        end: (ended) => send('', ended),
        skip(characters) { offset += characters },
        record(status = 'running') {
          const at = new Date().toISOString()
          const row = { id: crypto.randomUUID(), ownerUserId: data.tools[0].ownerUserId, agentId: data.tools[0].agentId, conversationId: chat, runId: run.id, sequence: number, runSequence: number,
            providerCallId, providerTurnId: 'turn-live', providerToolName: name, command: name, status, stdout: '', stderr: '', error: null, exitCode: null,
            requestedAt: at, startedAt: at, completedAt: status === 'running' ? null : at }
          data.tools.push(row)
          return row
        },
      }
    },
    finish() { Object.assign(data.runs.at(-1), { status: 'succeeded', completedAt: new Date().toISOString() }); fixture.publish(chat) },
  }
}

try {
  await app.build()
  fixture = await latencyFixture(app.output, { chats: 3, longItems: 60 })
  browser = await chromium.launch({ headless: true, executablePath: process.env.HARNESS_TEST_CHROMIUM_EXECUTABLE || undefined })
  const context = await browser.newContext({ ignoreHTTPSErrors: true, viewport: { width: 1400, height: 1000 } })
  const page = await context.newPage(), errors = []
  page.setDefaultTimeout(15_000)
  await page.addInitScript(() => { if (location.protocol === 'https:') localStorage.setItem('harness:client-upgrade', '1') })
  page.on('pageerror', (error) => errors.push(error.message))
  await page.goto(fixture.origin)
  const transcript = page.locator('.messages'), live = transcript.locator('.tool-group-composing'), summary = live.locator('summary')
  await transcript.getByText('Answer 10 of chat 0').first().waitFor()
  const frames = () => page.evaluate(() => new Promise((resolve) => requestAnimationFrame(() => requestAnimationFrame(resolve))))
  const gap = () => transcript.evaluate((element) => element.scrollHeight - element.clientHeight - element.scrollTop)

  await check('a call shows with its first piece, grows, and turns into its recorded row in the same place', async () => {
    const run = turn('Write the file.'), call = run.call('file_create')
    call.write('')
    await summary.filter({ hasText: /^Writing file_create…$/ }).waitFor()
    call.write('{"path":"src/que')
    await summary.filter({ hasText: /^Writing file_create · src\/que$/ }).waitFor()
    const collapsed = await live.boundingBox()
    call.write('ue.ts","content":"export const queue = [')
    await summary.filter({ hasText: 'src/queue.ts' }).waitFor()
    await summary.click()
    const text = live.locator('pre')
    await text.filter({ hasText: 'content: export const queue = [' }).waitFor()
    call.write(']\\nexport const size = 0\\n')
    await text.filter({ hasText: 'export const queue = []\nexport const size = 0' }).waitFor()
    await call.pieces(Array.from({ length: 80 }, (_, line) => `// line ${line}\\n`).join(''), 24)
    await text.filter({ hasText: '// line 79' }).waitFor()
    await summary.filter({ hasText: /characters/ }).waitFor()
    await frames()
    assert.ok(await text.evaluate((element) => element.scrollHeight - element.clientHeight - element.scrollTop) < 2, 'its text stays at the end')
    assert.ok(await gap() < 2, 'the transcript stays at the end')
    call.write('"}')
    call.end('kept')
    await live.getByText('file_create · written').waitFor()
    const before = await live.boundingBox(), box = await text.boundingBox()
    call.record()
    fixture.publish(chat)
    await live.waitFor({ state: 'detached' })
    const row = transcript.locator('.tool-group').last(), kept = row.locator('pre.written-arguments')
    await kept.filter({ hasText: '// line 79' }).waitFor()
    await frames()
    const after = await row.boundingBox(), afterBox = await kept.boundingBox()
    assert.ok(Math.abs(after.y - before.y) < 24 && Math.abs(after.height - before.height) < 48 && Math.abs(after.width - before.width) < 2,
      `the row stayed in place: ${JSON.stringify([before, after])}`)
    assert.ok(Math.abs(afterBox.height - box.height) < 2, 'its text kept its height')
    assert.ok(collapsed.height < 60, 'one line while closed')
    run.finish()
  })

  await check('what was solid stays so when lines close and when the recorded row takes the place', async () => {
    const run = turn('Write the other file.'), call = run.call('file_create')
    // New letters are painted in the frame after the text came; before it nothing is faint yet.
    const solid = async () => { await frames(); await page.waitForFunction(() => CSS.highlights.size === 0) }
    // Every letter that the page paints weaker from now on, taken where it does so: a busy machine skips frames.
    const watch = () => page.evaluate(() => {
      const add = window.__add ??= Highlight.prototype.add, faint = window.__faint = new Set()
      Highlight.prototype.add = function (range) {
        for (const letter of range.startContainer.data.slice(range.startOffset, range.endOffset)) faint.add(letter)
        return add.call(this, range)
      }
    })
    const faint = () => page.evaluate(() => [...window.__faint].join(''))
    call.write('')
    await summary.filter({ hasText: 'Writing file_create…' }).click()
    call.write(`{"content":"${'a line\\n'.repeat(288)}QQQQ`)
    await live.locator('pre').filter({ hasText: 'QQQQ' }).waitFor()
    await solid()
    assert.equal(await live.locator('.written-chunk').count(), 0)
    await watch()
    call.write('YYYY'.repeat(10))
    await live.locator('.written-chunk').waitFor()
    call.write('ZZZZ')
    await live.locator('pre').filter({ hasText: 'YZZZZ' }).waitFor()
    await solid()
    assert.match(await faint(), /^Y?Z$/, 'only new letters fade')
    await watch()
    call.end('kept')
    call.record()
    fixture.publish(chat)
    await live.waitFor({ state: 'detached' })
    await transcript.locator('.tool-group').last().locator('pre.written-arguments').filter({ hasText: 'YZZZZ' }).waitFor()
    await frames()
    assert.equal(await faint(), '', 'the recorded row shows the text as it was')
    run.finish()
  })

  await check('several calls at once: a late ID, one that comes to nothing, one that is kept', async () => {
    const run = turn('Two things.'), first = run.call('exec', null), second = run.call('file_read')
    first.write('{"command":"npm te')
    second.write('{"path":"a.ts"')
    await summary.filter({ hasText: /^Writing 2 tool calls · file_read · a\.ts$/ }).waitFor()
    first.named('late-id')
    first.write('st"}')
    second.end('dropped')
    await summary.filter({ hasText: /^Writing exec · npm test$/ }).waitFor()
    first.end('kept')
    first.record('succeeded')
    fixture.publish(chat)
    await live.waitFor({ state: 'detached' })
    run.finish()
  })

  await check('a file of 400,000 characters touches only its own row and leaves a bounded page', async () => {
    const run = turn('A long file.'), call = run.call('file_create')
    call.write('{"path":"long.txt","content":"')
    await summary.click()
    await frames()
    await page.evaluate(() => {
      const row = document.querySelector('.tool-group-composing')
      window.__outside = 0
      // The cat at "working…" moves by its own clock, not with the pieces.
      window.__watch = new MutationObserver((records) => { for (const { target } of records) if (!row.contains(target) && !target.parentElement?.closest('.working-figure')) window.__outside++ })
      window.__watch.observe(document.querySelector('.messages'), { subtree: true, childList: true, characterData: true, attributes: true, attributeFilter: ['class', 'open'] })
    })
    await call.pieces(Array.from({ length: 16_000 }, (_, line) => `this is line ${line}\\n`).join(''), 1_600)
    await live.locator('pre').filter({ hasText: 'this is line 15999' }).waitFor()
    assert.equal(await page.evaluate(() => { window.__watch.disconnect(); return window.__outside }), 0, 'changes outside the row')
    const text = await live.locator('pre').innerText()
    assert.ok(text.length < 60_000, `${text.length} characters on the page`)
    assert.ok(text.includes('this is line 0\n') && /[\d,]+ characters not shown/.test(text), 'its beginning stays and the gap is told')
    call.end('dropped')
    await live.waitFor({ state: 'detached' })
    run.finish()
  })

  await check('someone who opens the conversation in the middle sees the call so far, with what is missing', async () => {
    const run = turn('Reopened.'), call = run.call('file_create')
    call.write('{"path":"half.txt","content":"start')
    await summary.filter({ hasText: 'half.txt' }).waitFor()
    await page.reload()
    await transcript.getByText('Reopened.').first().waitFor()
    // The server tells a new stream the call from its beginning, without the part it no longer has.
    const again = run.call('file_create')
    again.write('{"path":"half.txt","content":"start')
    again.skip(12_000)
    again.write(' and the end')
    await summary.filter({ hasText: 'half.txt' }).click()
    await live.locator('pre').filter({ hasText: /start\s*… 12,000 characters not shown …\s*and the end/ }).waitFor()
    run.finish()
    await live.waitFor({ state: 'detached' })
  })

  await check('no page errors', () => assert.deepEqual(errors, []))
  console.log(JSON.stringify({ passed, browser: browser.version() }, null, 2))
} catch (error) { failures.push(error) } finally {
  for (const result of await Promise.allSettled([browser?.close(), fixture?.close(), app.dispose()]))
    if (result.status === 'rejected') failures.push(result.reason)
}
if (failures.length) {
  for (const failure of failures) console.error('FAIL', failure.message)
  throw new AggregateError(failures, 'Live tool call checks failed.')
}
