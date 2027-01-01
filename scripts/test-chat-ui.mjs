// What a person does and sees in the chat that only a browser can show: the popups at the message box, text that fades in as it is
// written, and the figure beside "<agent> working…". The built app runs against scripts/latency-fixture.mjs.
import assert from 'node:assert/strict'
import { fileURLToPath } from 'node:url'
import { chatId, latencyFixture } from './latency-fixture.mjs'
import { webAppBuild } from './web-build-fixture.mjs'

const root = fileURLToPath(new URL('../', import.meta.url)).replace(/\/$/, '')
const { chromium } = await import(root + '/src/Harness.BrowserRuntime/node_modules/playwright/index.mjs')
const app = await webAppBuild('harness-chat-ui-')
const passed = [], failures = []
let browser, fixture

const check = async (name, run) => {
  try { await run(); passed.push(name) } catch (error) { failures.push(new Error(`${name}: ${error.message}`, { cause: error })) }
}
/** A page with chat `n` open. */
async function openChat(n, { viewport = { width: 1280, height: 900 }, ...options } = {}) {
  const context = await browser.newContext({ ignoreHTTPSErrors: true, viewport, ...options })
  const page = await context.newPage(), errors = []
  page.setDefaultTimeout(10_000)
  await page.addInitScript(() => { if (location.protocol === 'https:') localStorage.setItem('harness:client-upgrade', '1') })
  page.on('pageerror', (error) => errors.push(error.message))
  await page.goto(fixture.origin + '/?conversation=' + chatId(n))
  await page.locator('.messages [data-transcript-key]').first().waitFor()
  await page.locator('#message').waitFor()
  return { page, close: async () => { await context.close(); assert.deepEqual(errors, []) } }
}
/** Presses a point of an element, given as parts of its width and height. */
const pressAt = async (page, target, x, y) => {
  const box = await target.boundingBox()
  await page.mouse.click(box.x + box.width * x, box.y + box.height * y)
}

try {
  await app.build()
  fixture = await latencyFixture(app.output)
  browser = await chromium.launch({ headless: true, executablePath: process.env.HARNESS_TEST_CHROMIUM_EXECUTABLE || undefined })

  {
    const { page, close } = await openChat(1)
    const button = page.getByRole('button', { name: 'Conversation display options' })
    const panel = page.getByRole('dialog', { name: 'Conversation display options' })
    await check('a press anywhere in the display options sets an option or does nothing, and never closes them', async () => {
      await button.click()
      for (const name of ['Expand Reasoning', 'Show Injections', 'Expand Tools']) {
        const box = panel.getByRole('checkbox', { name }), row = panel.locator('label').filter({ hasText: name })
        for (const x of [0.02, 0.5, 0.98]) {
          const before = await box.isChecked()
          await pressAt(page, row, x, 0.5)
          assert.equal(await box.isChecked(), !before, `${name} at ${x}`)
        }
        await box.click()
      }
      const on = () => panel.getByRole('checkbox').evaluateAll((boxes) => boxes.map((box) => box.checked))
      const before = await on()
      await pressAt(page, panel.locator('.composer-popover-heading strong'), 0.5, 0.5)
      await pressAt(page, panel, 0.5, 0.02)
      await pressAt(page, panel, 0.01, 0.5)
      assert.equal(await panel.isVisible(), true)
      assert.deepEqual(await on(), before)
    })
    await check('the display options close with Done, Escape, a press outside and when the keyboard leaves them', async () => {
      await panel.getByRole('button', { name: 'Done' }).click()
      await panel.waitFor({ state: 'detached' })
      await button.click(); await pressAt(page, panel, 0.5, 0.02)
      await page.keyboard.press('Escape'); await panel.waitFor({ state: 'detached' })
      assert.equal(await button.evaluate((element) => element === document.activeElement), true)
      await button.click(); await page.locator('.messages').click({ position: { x: 20, y: 20 } }); await panel.waitFor({ state: 'detached' })
      await button.click(); await panel.getByRole('checkbox', { name: 'Expand Tools' }).focus()
      await page.keyboard.press('Tab'); await panel.waitFor({ state: 'detached' })
    })
    await check('a press on the text of the skill picker leaves it open', async () => {
      await page.getByRole('button', { name: 'Attach a skill' }).click()
      const picker = page.getByRole('dialog', { name: 'Attach a skill' })
      await pressAt(page, picker.locator('.composer-popover-heading strong'), 0.5, 0.5)
      await pressAt(page, picker, 0.5, 0.02)
      assert.equal(await picker.isVisible(), true)
      await page.keyboard.press('Escape'); await picker.waitFor({ state: 'detached' })
    })
    await close()
  }
  await check('a press on the text of the conversation settings leaves them open', async () => {
    const { page, close } = await openChat(1, { viewport: { width: 390, height: 800 } })
    // A phone holds the header's controls back behind its own button.
    const settings = page.getByRole('button', { name: /^Conversation settings/ }), more = page.getByRole('button', { name: /Conversation controls/ })
    if (!await settings.isVisible()) await more.click()
    await settings.click()
    const sheet = page.getByRole('dialog', { name: 'Conversation settings' })
    await pressAt(page, sheet.locator('.conversation-settings-heading strong'), 0.5, 0.5)
    await pressAt(page, sheet, 0.5, 0.02)
    assert.equal(await sheet.isVisible(), true)
    await page.keyboard.press('Escape'); await sheet.waitFor({ state: 'hidden' })
    await close()
  })

  // A message with files, and calls that made or viewed media: all of it can go into the next message, without an upload.
  {
    const id = chatId(8), data = fixture.conversation(id), run = data.runs.at(-1), copies = []
    const file = (n, fileName, kind, mediaType) => ({ id: `f000000${n}-0000-4000-8000-000000000001`, fileName, kind, mediaType, previewable: kind !== 'file', byteLength: 70,
      sha256: 'b'.repeat(64), workspacePath: 'inbox/' + fileName, createdAt: run.createdAt })
    const photo = file(1, 'kettle.png', 'image', 'image/png'), notes = file(2, 'notes.pdf', 'file', 'application/pdf')
    data.messages.findLast((message) => message.role === 'user').attachments = [photo, notes]
    const [made, viewed, clip] = data.tools.slice(-3)
    Object.assign(made, { providerToolName: 'image_generate', providerArgumentsJson: '{"prompt":"a teal kettle"}' })
    Object.assign(viewed, { providerToolName: 'media_view', providerArgumentsJson: '{"path":"kettle.png"}' })
    Object.assign(clip, { providerToolName: 'generate_audio', providerArgumentsJson: '{"prompt":"a kettle"}' })
    const { page, close } = await openChat(8)
    const picture = '<svg xmlns="http://www.w3.org/2000/svg" width="320" height="200"><rect width="320" height="200" fill="teal"/><circle cx="160" cy="110" r="60" fill="white"/></svg>'
    await page.route(/\/(preview|image|media\/content)(\?|$)/, (route) => route.fulfill({ contentType: 'image/svg+xml', body: picture }))
    const sound = Buffer.alloc(244)
    sound.write('RIFF'); sound.writeUInt32LE(236, 4); sound.write('WAVEfmt ', 8); sound.writeUInt32LE(16, 16); sound.writeUInt16LE(1, 20); sound.writeUInt16LE(1, 22)
    sound.writeUInt32LE(8000, 24); sound.writeUInt32LE(16_000, 28); sound.writeUInt16LE(2, 32); sound.writeUInt16LE(16, 34); sound.write('data', 36); sound.writeUInt32LE(200, 40)
    await page.route(/\/tool-executions\/[^/]+\/audio(\?|$)/, (route) => route.fulfill({ contentType: 'audio/wav', body: sound }))
    await page.route(/\/tool-executions\/[^/]+\/media$/, (route) => route.fulfill({ json: { kind: 'image', mediaType: 'image/png', byteLength: 70 } }))
    let answer = null, staged = 0
    await page.route(/\/attachments\/copy$/, async (route) => {
      const source = route.request().postDataJSON()
      copies.push(source)
      if (answer) return route.fulfill(answer)
      const of = [photo, notes].find((item) => item.id === source.attachmentId) ?? { ...photo, fileName: 'viewed-media.png' }
      return route.fulfill({ status: 201, json: { ...of, id: `f1000000-0000-4000-8000-${String(++staged).padStart(12, '0')}` } })
    })
    await page.reload()
    const files = page.getByRole('list', { name: 'Message files' }).last(), ready = page.getByRole('list', { name: 'Files ready to send' })
    const box = page.locator('#message'), hint = page.locator('.file-drop')
    const names = () => ready.locator('strong').allTextContents()
    /** Drags with the mouse, as a person does; `during` runs over the target before the button is let go. */
    const drag = async (source, target, during) => {
      await source.scrollIntoViewIfNeeded()
      // The chat moves while a picture finds its size.
      for (const image of await page.locator('.messages img').all()) await image.evaluate(async (element) => { element.loading = 'eager'; await element.decode() })
      await source.hover()
      await page.mouse.down()
      const to = await target.boundingBox()
      await page.mouse.move(to.x + to.width / 2, to.y + to.height / 2, { steps: 6 })
      await page.mouse.move(to.x + to.width / 2 + 3, to.y + to.height / 2)
      await during?.()
      await page.mouse.up()
    }
    await check('a picture and a file of a message are dragged into the message box, with the hint that files have, and nothing is uploaded', async () => {
      await box.fill('Look again')
      await drag(files.getByRole('button', { name: 'kettle.png', exact: true }), box, () => hint.getByText('Drop files to attach them to your message').waitFor())
      await ready.getByText('kettle.png').waitFor()
      assert.equal(await hint.isVisible(), false)
      await drag(files.getByText('notes.pdf', { exact: true }), page.locator('.messages'))
      await ready.getByText('notes.pdf').waitFor()
      assert.deepEqual(copies, [{ attachmentId: photo.id }, { attachmentId: notes.id }])
      assert.equal(await box.inputValue(), 'Look again')
      // The same file once more is one more file, as when it is uploaded twice.
      await drag(files.getByRole('link', { name: 'Download notes.pdf' }), box)
      await page.waitForFunction(() => document.querySelectorAll('.staged-attachments li').length === 3)
      assert.deepEqual(await names(), ['kettle.png', 'notes.pdf', 'notes.pdf'])
      assert.equal(await page.evaluate(() => location.pathname), '/')
    })
    await check('what a tool made or viewed is attached by its call, with a button too', async () => {
      copies.length = 0
      await page.getByRole('button', { name: 'Conversation display options' }).click()
      await page.getByRole('checkbox', { name: 'Expand Tools' }).check()
      await page.keyboard.press('Escape')
      for (const tool of ['image_generate', 'media_view']) await page.locator('.tool-bubble summary').filter({ hasText: tool }).last().click()
      await page.getByRole('button', { name: 'Viewed image' }).last().waitFor()
      await drag(page.getByRole('button', { name: 'Generated image' }).last(), box)
      await page.waitForFunction(() => document.querySelectorAll('.staged-attachments li').length === 4)
      await page.locator('.viewed-media-actions').last().getByRole('button', { name: 'Attach to your message' }).press('Enter')
      await page.locator('.viewed-media-actions').last().getByRole('button', { name: 'Attached' }).waitFor()
      await page.locator('.attach-clip').last().click()
      await page.waitForFunction(() => document.querySelectorAll('.staged-attachments li').length === 6)
      assert.deepEqual(copies, [made, viewed, clip].map((tool) => ({ toolExecutionId: tool.id })))
    })
    await check('the viewer attaches the picture it shows, and a refusal is told where the button is', async () => {
      copies.length = 0
      answer = { status: 413, json: { error: 'A turn may stage at most 6 files.' } }
      await files.getByRole('button', { name: 'kettle.png', exact: true }).click()
      const viewer = page.getByRole('dialog', { name: 'kettle.png' })
      await viewer.getByRole('button', { name: 'Attach to your message' }).click()
      await viewer.getByRole('alert').getByText('A turn may stage at most 6 files.').waitFor()
      answer = null
      await viewer.getByRole('button', { name: 'Attach to your message' }).click()
      await viewer.getByRole('button', { name: 'Attached' }).waitFor()
      await page.keyboard.press('Escape')
      await viewer.waitFor({ state: 'detached' })
      assert.deepEqual(copies, [{ attachmentId: photo.id }, { attachmentId: photo.id }])
      // A drop has no place of its own for it: the message box says it.
      answer = { status: 404, json: { error: 'This file no longer exists or is not yours.' } }
      await drag(files.getByText('notes.pdf', { exact: true }), box)
      await page.locator('.attachment-error', { hasText: 'This file no longer exists or is not yours.' }).waitFor()
      answer = null
    })
    await check('while a sent message is edited neither the drop nor the button attaches, and both say why; text and links are never attached', async () => {
      copies.length = 0
      // An edit starts without staged files.
      await page.route(/\/attachments\/f100000[^/]*$/, (route) => route.fulfill({ status: 204 }))
      for (const remove = ready.getByRole('button', { name: /^Remove / }); await remove.count() > 0;) {
        const left = await remove.count()
        await remove.first().click()
        await page.waitForFunction((left) => document.querySelectorAll('.staged-attachments li').length < left, left)
      }
      const message = page.locator('article[data-role="user"]').last()
      await message.getByRole('button', { name: 'Edit' }).click()
      await page.getByRole('textbox', { name: /^Edit sent message/ }).waitFor()
      await drag(files.getByText('notes.pdf', { exact: true }), box, () => hint.getByText('Finish or cancel your edit before attaching files').waitFor())
      await files.getByRole('button', { name: 'Attach notes.pdf to your message' }).click()
      await files.getByRole('alert').getByText(/An edited message is sent without files/).waitFor()
      await page.getByRole('button', { name: 'Cancel edit', exact: true }).click()
      const words = page.locator('article[data-role="user"] .message-body, article[data-role="user"] .plain-message-body').last()
      await words.selectText()
      await drag(words, box, async () => { await page.waitForTimeout(100); assert.equal(await hint.isVisible(), false) })
      assert.deepEqual(copies, [])
    })
    await check('a file of a shown subagent goes to the message for the main agent', async () => {
      const started = new Date(Date.now() - 60_000).toISOString()
      fixture.conversation(chatId(9)).messages.findLast((message) => message.role === 'user').attachments = [notes]
      data.subagents = { items: [{ id: 'e0000000-0000-4000-8000-000000000001', conversationId: chatId(9), handle: 'reader-1', title: 'Read the notes', status: 'finished', createdAt: started, startedAt: started,
        completedAt: new Date().toISOString(), retiresAt: null, promptTokens: 1_000, completionTokens: 100, outputTokensPerSecond: null, error: null, parentHandle: null, depth: 1, waitingFor: null }],
      truncated: false, teamMessagesVersion: '1' }
      fixture.publish(id)
      await page.locator('.subagent-entries').getByRole('button', { name: /Read the notes/ }).click()
      const transcript = page.getByRole('region', { name: 'Subagent transcript' })
      const copied = page.waitForRequest(/\/attachments\/copy$/)
      await transcript.getByRole('button', { name: 'Attach notes.pdf to your message' }).click()
      assert.ok((await copied).url().includes(`/conversations/${id}/`))
      await transcript.getByRole('button', { name: 'Attached for the main agent' }).waitFor()
      await page.getByRole('button', { name: 'Back to Main' }).click()
      await ready.getByText('notes.pdf').waitFor()
    })
    await close()
  }

  // In each frame, as it is drawn (a size observer runs after the frame's callbacks): the text of the streamed element, and the
  // letters of it that are not solid yet.
  const watchFade = (page, selector) => page.evaluate((selector) => {
    const seen = window.__fade = { frames: [], most: 0, elements: 0 }
    const look = () => {
      const element = document.querySelector(selector)
      const weak = new Set()
      if (element) {
        const starts = new Map(), walker = document.createTreeWalker(element, NodeFilter.SHOW_TEXT)
        let text = ''
        while (walker.nextNode()) { starts.set(walker.currentNode, text.length); text += walker.currentNode.data }
        for (const [name, highlight] of CSS.highlights) if (name.startsWith('arriving-')) for (const range of highlight)
          if (starts.has(range.startContainer)) for (let at = range.startOffset; at < range.endOffset; at++) weak.add(starts.get(range.startContainer) + at)
        seen.frames.push({ text, weak: [...weak] })
        seen.most = Math.max(seen.most, weak.size)
      }
    }
    const clock = document.body.appendChild(document.createElement('i'))
    clock.style.cssText = 'position:fixed;top:0;left:0;height:1px;visibility:hidden;width:1px'
    const drawn = new ResizeObserver(look)
    drawn.observe(clock)
    const tick = () => { clock.style.width = clock.style.width === '1px' ? '2px' : '1px'; window.__looking = requestAnimationFrame(tick) }
    tick()
  }, selector)
  const fadeSeen = (page) => page.evaluate(() => { cancelAnimationFrame(window.__looking); return window.__fade })
  const solid = (page) => page.waitForFunction(() => CSS.highlights.size === 0)
  const ends = (page, selector, end) => page.waitForFunction(([selector, end]) => document.querySelector(selector)?.textContent.endsWith(end), [selector, end])

  await check('new letters fade in once, in the order of the text, and nothing is left of it', async () => {
    const { page, close } = await openChat(2)
    const id = chatId(2)
    fixture.start(id, 'Write'); fixture.publish(id)
    await page.getByRole('article', { name: /working/ }).waitFor()
    await watchFade(page, '.partial-assistant .assistant-message-body')
    const text = Array.from({ length: 60 }, (_, n) => 'word' + n).join(' ')
    await fixture.stream(id, text, { size: 6, interval: 20 })
    await ends(page, '.partial-assistant .assistant-message-body', 'word59')
    await solid(page)
    const { frames, most } = await fadeSeen(page)
    assert.ok(most >= 5, 'letters fade in: ' + most)
    const done = new Set()
    for (const { text: shown, weak } of frames) {
      const faint = new Set(weak)
      // What is behind the last solid letter fades; what was solid once stays so.
      for (let at = 0; at < shown.length; at++) if (!faint.has(at)) done.add(at); else assert.equal(done.has(at), false, 'letter ' + at + ' fades again')
    }
    assert.equal(await page.locator('.partial-assistant .assistant-message-body').textContent(), text)
    assert.equal(await page.locator('.partial-assistant .assistant-message-body *').count(), 1, 'one paragraph and no element for the fade')
    await close()
  })

  await check('Markdown that changes its meaning on the way does not fade twice, and the result is that of the whole text', async () => {
    const { page, close } = await openChat(3)
    const id = chatId(3)
    fixture.start(id, 'Write'); fixture.publish(id)
    await page.getByRole('article', { name: /working/ }).waitFor()
    const body = '.partial-assistant .assistant-message-body'
    await watchFade(page, body)
    // Letters that occur once, so that a letter is the same one wherever Markdown moves it. The code block's Copy has an o and a p.
    const text = 'ABC **DEF GHI** `JKL` [MNO](/z)\n\n- PQR\n- STU\n\n| V | W |\n| - | - |\n| X | Y |\n\n```\nabc def\n```\n\n> ghi **jkl** mno\n\npqr'
    await fixture.stream(id, text, { size: 3, interval: 25 })
    await ends(page, body, 'pqr')
    await solid(page)
    const { frames } = await fadeSeen(page), done = new Set()
    for (const { text: shown, weak } of frames) {
      const faint = new Set(weak.map((at) => shown[at]))
      for (const letter of shown) if (/[A-Ya-nqr]/.test(letter)) {
        if (!faint.has(letter)) done.add(letter); else assert.equal(done.has(letter), false, letter + ' fades again')
      }
    }
    // The ink of a fading letter is the colour of the text it stands in.
    assert.deepEqual(await page.evaluate((body) => {
      const probe = document.body.appendChild(document.createElement('i')), element = document.querySelector(body)
      const wrong = [element, ...element.querySelectorAll('*')].filter((part) => !part.closest('button') && [...part.childNodes].some((node) => node.nodeType === 3 && node.data.trim())).filter((part) => {
        probe.style.color = getComputedStyle(part).getPropertyValue('--arriving-ink')
        return getComputedStyle(probe).color !== getComputedStyle(part).color
      }).map((part) => part.tagName)
      probe.remove()
      return wrong
    }, body), [])
    const streamed = await page.locator(body).innerHTML()
    const run = fixture.conversation(id).runs.at(-1)
    fixture.conversation(id).messages.push({ id: 'b0000003-0000-4000-8000-000000009999', conversationId: id, runId: run.id, runSequence: 1, role: 'assistant', content: text, createdAt: new Date().toISOString() })
    run.status = 'succeeded'; run.completedAt = new Date().toISOString()
    fixture.publish(id)
    await page.locator('.partial-assistant').waitFor({ state: 'detached' })
    const plain = (html) => html.replace(/\s+/g, ' ')
    assert.equal(plain(await page.locator('.messages .assistant-message-body').last().innerHTML()), plain(streamed))
    await close()
  })

  await check('thinking fades in too; text that was there, a long piece, reduced motion and forced colours do not', async () => {
    const id = chatId(5)
    fixture.start(id, 'Think'); const run = fixture.conversation(id).runs.at(-1)
    const think = (sequence, text, reset = false) => fixture.emit(id, 'assistant-delta', { conversationId: id, runId: run.id, sequence, text, reset, complete: false, reasoning: true })
    const thinking = '.partial-reasoning .plain-message-body'
    for (const [name, options, first, fades] of [['thinking', {}, 'Let me see', true], ['there before', {}, 'Known since before this page was opened, so it stands there at once.', false],
      ['reduced motion', { reducedMotion: 'reduce' }, 'Let me see', false], ['forced colours', { forcedColors: 'active' }, 'Let me see', false]]) {
      const { page, close } = await openChat(5, options)
      if (await page.locator('.messages [data-expand-reasoning]').count() === 0) {
        await page.getByRole('button', { name: 'Conversation display options' }).click()
        const expand = page.getByRole('checkbox', { name: 'Expand Reasoning' })
        if (!await expand.isChecked()) await expand.click()
        await page.keyboard.press('Escape')
      }
      await watchFade(page, thinking)
      think(0, '', true); think(1, first)
      await ends(page, thinking, first.slice(-6))
      await page.waitForTimeout(100)
      assert.equal((await page.evaluate(() => window.__fade.most)) > 0, fades, name)
      await solid(page)
      if (name === 'there before') {
        think(2, ' x'.repeat(400)); await page.waitForTimeout(150)
        assert.equal(await page.evaluate(() => window.__fade.most), 0, 'a long piece')
      }
      await fadeSeen(page); await close()
    }
    run.status = 'succeeded'; run.completedAt = new Date().toISOString()
  })

  await check('the figure moves in a box of one size, follows the work, and is no news to a screen reader', async () => {
    const { page, close } = await openChat(6)
    const id = chatId(6), run = fixture.start(id, 'Work')
    fixture.publish(id)
    const box = page.getByRole('article', { name: /working/ }), figure = box.locator('.working-figure')
    await figure.waitFor()
    assert.equal(await figure.getAttribute('aria-hidden'), 'true')
    const sample = (milliseconds) => page.evaluate(async (milliseconds) => {
      const figure = document.querySelector('.working-figure'), texts = new Set(), sizes = new Set()
      for (const end = performance.now() + milliseconds; performance.now() < end;) {
        texts.add(figure.textContent)
        const size = figure.closest('article').getBoundingClientRect()
        sizes.add([size.width, size.height].join('x'))
        await new Promise((resolve) => requestAnimationFrame(resolve))
      }
      return { texts: [...texts], sizes: [...sizes] }
    }, milliseconds)
    const waiting = await sample(2_500)
    assert.ok(waiting.texts.length >= 3, 'it moves')
    assert.equal(waiting.sizes.length, 1, 'nothing around it moves: ' + waiting.sizes)
    assert.ok(await figure.evaluate((element) => element.scrollWidth <= element.clientWidth && element.scrollHeight <= element.clientHeight), 'every row fits')
    // Every character has the width of every other one: the font has them all.
    assert.equal(await figure.evaluate((element) => {
      const probe = element.cloneNode(); probe.style.cssText = 'contain:none;width:auto;display:inline-block;position:fixed'; document.body.append(probe)
      const widths = new Set([...'/\\_()o.-O><^~\'|=@zZ! x'].map((letter) => { probe.textContent = letter.repeat(40); return Math.round(probe.getBoundingClientRect().width * 10) }))
      probe.remove(); return widths.size
    }), 1)
    fixture.emit(id, 'provider-progress', { conversationId: id, runId: run.id, sequence: 1, reset: false, phase: 'input_processing', totalInputTokens: 900, cachedInputTokens: 0, processedInputTokens: 300, elapsedMilliseconds: 0 })
    await box.getByText(/300 \/ 900/).waitFor()
    await page.waitForFunction(() => document.querySelector('.working-figure').textContent.includes('.--.'))
    fixture.emit(id, 'assistant-reset', { conversationId: id, runId: run.id, sequence: 0, text: '', reset: true, complete: false, reasoning: true })
    fixture.emit(id, 'assistant-delta', { conversationId: id, runId: run.id, sequence: 1, text: 'Hm', reset: false, complete: false, reasoning: true })
    await box.getByText('Thinking…').waitFor()
    assert.equal((await box.getByRole('status').textContent()).includes('Thinking'), false, 'only the headline is announced')
    await fixture.stream(id, 'The answer itself moves.', { size: 24 })
    await box.waitFor({ state: 'detached' })
    run.status = 'succeeded'; run.completedAt = new Date().toISOString()
    await close()
  })

  await check('the figure stands still out of sight and with reduced motion', async () => {
    const id = chatId(7), run = fixture.start(id, 'Work')
    const moves = (page) => page.evaluate(async () => {
      const figure = document.querySelector('.working-figure')
      let changes = 0
      const observer = new MutationObserver((records) => { changes += records.length })
      observer.observe(figure, { characterData: true, childList: true, subtree: true })
      await new Promise((resolve) => setTimeout(resolve, 2_000))
      observer.disconnect()
      return changes
    })
    const calm = await openChat(7, { reducedMotion: 'reduce' })
    await calm.page.locator('.working-figure').waitFor()
    assert.equal(await moves(calm.page), 0)
    await calm.close()
    const { page, close } = await openChat(7)
    await page.locator('.working-figure').waitFor()
    assert.ok(await moves(page) > 0)
    await page.locator('.messages').hover()
    await page.mouse.wheel(0, -3_000)
    await page.waitForFunction(() => document.querySelector('.working-figure').getBoundingClientRect().top > document.querySelector('.messages').getBoundingClientRect().bottom)
    await page.waitForTimeout(200)
    assert.equal(await moves(page), 0)
    await close()
    run.status = 'succeeded'; run.completedAt = new Date().toISOString()
  })
} catch (error) {
  failures.push(error)
} finally {
  await browser?.close()
  await fixture?.close()
  await app.dispose()
}
console.log(JSON.stringify({ passed, failures: failures.map((failure) => failure.message) }, null, 2))
if (failures.length) throw new AggregateError(failures, 'Chat checks failed.')
