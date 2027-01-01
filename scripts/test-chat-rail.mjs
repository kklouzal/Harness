// Chat's conversation list in the built app: moving projects, their conversations and chats by mouse, touch and keyboard, the
// list's width and shutting it, and the projects that stay open. Runs against scripts/chat-rail-fixture.mjs, a stand-in server.
import assert from 'node:assert/strict'
import { fileURLToPath } from 'node:url'
import { chatId } from './latency-fixture.mjs'
import { chatRailFixture, codingId, projectId } from './chat-rail-fixture.mjs'
import { webAppBuild } from './web-build-fixture.mjs'

const root = fileURLToPath(new URL('../', import.meta.url)).replace(/\/$/, '')
const { chromium } = await import(root + '/src/Harness.BrowserRuntime/node_modules/playwright/index.mjs')
const app = await webAppBuild('harness-chat-rail-')
const passed = [], failures = [], fixtures = []
let browser

const check = async (name, run) => {
  try { await run(); passed.push(name) } catch (error) { failures.push(new Error(`${name}: ${error.message}`, { cause: error })) }
}
const eventually = async (read, expected, what) => {
  let last
  for (const end = performance.now() + 6_000; performance.now() < end; await new Promise((resolve) => setTimeout(resolve, 20))) {
    last = await read()
    if (JSON.stringify(last) === JSON.stringify(expected)) return
  }
  assert.deepEqual(last, expected, what)
}
const start = async (options) => { const fixture = await chatRailFixture(app.output, options); fixtures.push(fixture); return fixture }

/** A page of `fixture`; `state` is what an earlier page of the same browser kept. */
async function open(fixture, { viewport = { width: 1300, height: 1000 }, touch = false, state } = {}) {
  const context = await browser.newContext({ ignoreHTTPSErrors: true, viewport, hasTouch: touch, ...(state ? { storageState: state } : {}) })
  const page = await context.newPage(), errors = []
  page.setDefaultTimeout(10_000)
  await page.addInitScript(() => {
    if (location.protocol !== 'https:') return
    localStorage.setItem('harness:client-upgrade', '1')
    // Every width that the list was painted with.
    window.__widths = []
    const frame = () => { const rail = document.querySelector('.conversation-rail'); if (rail) window.__widths.push(rail.parentElement.dataset.rail ?? Math.round(rail.getBoundingClientRect().width)); if (window.__widths.length < 200) requestAnimationFrame(frame) }
    requestAnimationFrame(frame)
  })
  page.on('pageerror', (error) => errors.push(error.message))
  await page.goto(fixture.app.origin)
  if (viewport.width > 720) await page.locator('.conversation-row').first().waitFor({ state: 'attached' })
  return { page, errors, context, close: async () => { assert.deepEqual(errors, []); await context.close() } }
}
const listOf = (page, list) => page.locator(`[data-reorder-list="${list}"]`)
const shownIn = (page, list) => listOf(page, list).evaluate((element) => [...element.querySelectorAll(':scope > [data-reorder-id]')].map((row) => row.dataset.reorderId))
const grip = (page, id) => page.locator(`[data-reorder-id="${id}"]`).locator('xpath=descendant-or-self::*[@data-reorder-grip]').first()
const middle = async (locator) => { await locator.scrollIntoViewIfNeeded(); const box = await locator.boundingBox(); return { x: box.x + box.width / 2, y: box.y + box.height / 2, bottom: box.y + box.height - 2, top: box.y + 2 } }
/** Drags with the mouse and holds: the caller lets go. `to` is a row, and the row lands below it, or above it with `above`. */
async function drag(page, id, to, above = false) {
  const from = await middle(grip(page, id))
  await page.mouse.move(from.x, from.y); await page.mouse.down()
  const target = await middle(page.locator(`[data-reorder-id="${to}"]`))
  await page.mouse.move(from.x, from.y + 8, { steps: 2 })
  await page.mouse.move(target.x, above ? target.top : target.bottom, { steps: 6 })
  await page.locator('.reorder-picture').waitFor()
}
const gate = () => { let open; const opened = new Promise((resolve) => { open = resolve }); return { open, opened } }
const selected = (page) => page.locator('.conversation-row[aria-current="true"]').getAttribute('data-reorder-id')
const rail = (page) => page.getByRole('complementary', { name: 'Conversations' })
const divider = (page) => page.getByRole('separator', { name: 'Width of the conversation list' })
const railWidth = (page) => page.locator('.conversation-rail').evaluate((element) => Math.round(element.getBoundingClientRect().width))

try {
  await app.build()
  browser = await chromium.launch({ headless: true, executablePath: process.env.HARNESS_TEST_CHROMIUM_EXECUTABLE || undefined })

  {
    const fixture = await start()
    const { page, close, context } = await open(fixture)
    const chats = Array.from({ length: 8 }, (_, n) => chatId(n))

    await check('each section has its own New button, and the list its name without a heading in the way', async () => {
      await rail(page).waitFor()
      assert.equal(await rail(page).getByRole('heading', { name: 'Conversations' }).evaluate((element) => element.getBoundingClientRect().height), 1)
      const top = await page.getByRole('searchbox').evaluate((element) => element.getBoundingClientRect().top - element.closest('.workspace-rail').getBoundingClientRect().top)
      assert.ok(top < 20, 'the search box is ' + top + ' px down')
      for (const [region, name] of [['Projects', 'New project'], ['Chats', 'New conversation']]) {
        const button = page.getByRole('region', { name: region }).getByRole('button', { name, exact: true }).first()
        assert.equal(await button.textContent(), 'New')
        assert.equal(await button.locator('svg').count(), 1)
      }
      await page.getByRole('button', { name: 'New project', exact: true }).click()
      await page.getByRole('dialog').waitFor(); await page.keyboard.press('Escape')
    })

    await check('a chat dragged with the mouse shows in its place at once, and is not opened by it', async () => {
      const saved = gate(), before = await selected(page), from = fixture.app.requests.length
      fixture.state.refuse = saved.opened
      await drag(page, chats[3], chats[0], true)
      assert.equal(await page.locator('[data-reordering]:not(html)').getAttribute('data-reorder-id'), chats[3])
      await page.mouse.up()
      const order = [chats[3], chats[0], chats[1], chats[2], ...chats.slice(4)]
      assert.deepEqual(await shownIn(page, 'chats'), order)
      saved.open(null); fixture.state.refuse = null
      await page.getByRole('button', { name: 'Sort chats by latest activity' }).waitFor()
      assert.deepEqual(await shownIn(page, 'chats'), order)
      assert.deepEqual(fixture.order('chats'), order)
      assert.equal(await selected(page), before)
      assert.equal(await page.locator('.reorder-picture, .reorder-line').count(), 0)
      assert.equal(fixture.app.requests.slice(from).filter(({ method, path }) => method === 'PUT' && path === '/api/list-orders/chats').length, 1)
      // A click still opens at once, with what it shows asked for at the press.
      const row = await middle(grip(page, chats[4])), pressed = fixture.app.requests.length
      await page.mouse.move(row.x, row.y); await page.mouse.down()
      await eventually(async () => fixture.app.requests.slice(pressed).some(({ path }) => path === `/api/conversations/${chats[4]}/history`), true, 'the press reads the chat')
      await page.mouse.up()
      await eventually(() => selected(page), chats[4], 'the click opens the chat')
    })

    await check('a move that is not saved goes back, with a message', async () => {
      const order = await shownIn(page, 'chats'), answer = gate()
      fixture.state.refuse = answer.opened
      await drag(page, chats[0], chats[6]); await page.mouse.up()
      assert.notDeepEqual(await shownIn(page, 'chats'), order)
      answer.open({ status: 409, json: { error: 'The list has changed. Try again.' } })
      await page.getByRole('alert').filter({ hasText: 'The order was not saved. The list has changed. Try again.' }).waitFor()
      assert.deepEqual(await shownIn(page, 'chats'), order)
      fixture.state.refuse = null
      await page.getByRole('alert').getByRole('button', { name: 'Dismiss' }).click()
    })

    await check('Escape, and letting go where the row was, move nothing and send nothing', async () => {
      const order = await shownIn(page, 'chats'), from = fixture.app.requests.length
      await drag(page, chats[0], chats[6]); await page.keyboard.press('Escape')
      await page.locator('.reorder-picture').waitFor({ state: 'detached' }); await page.mouse.up()
      await drag(page, chats[0], chats[0]); await page.mouse.up()
      assert.deepEqual(await shownIn(page, 'chats'), order)
      assert.equal(await selected(page), chats[4])
      assert.equal(fixture.app.requests.slice(from).filter(({ path }) => path.startsWith('/api/list-orders/')).length, 0)
    })

    await check('Alt with the arrow keys moves the focused row, says where it is, and keeps the focus', async () => {
      const order = await shownIn(page, 'chats'), row = grip(page, order[1])
      assert.equal(await row.getAttribute('aria-keyshortcuts'), 'Alt+ArrowUp Alt+ArrowDown')
      const name = await row.locator('strong').textContent()
      await row.focus()
      await page.keyboard.press('Alt+ArrowDown'); await page.keyboard.press('Alt+ArrowDown'); await page.keyboard.press('Alt+ArrowUp')
      await page.getByRole('status').filter({ hasText: `Moved ${name} to place 3 of 8.` }).waitFor({ state: 'attached' })
      const moved = [order[0], order[2], order[1], ...order.slice(3)]
      assert.deepEqual(await shownIn(page, 'chats'), moved)
      assert.equal(await page.evaluate(() => document.activeElement.dataset.reorderId), order[1])
      await eventually(async () => fixture.order('chats'), moved, 'the server has the same order')
      // Without Alt the arrows are the page's.
      await page.keyboard.press('ArrowUp')
      assert.deepEqual(await shownIn(page, 'chats'), moved)
    })

    await check('projects move among projects and a project\'s conversations within it', async () => {
      const [station, recipes] = [projectId(0), projectId(1)]
      await grip(page, station).click()
      await listOf(page, station).locator('[data-reorder-id]').first().waitFor()
      const projects = await shownIn(page, 'projects'), coding = [0, 1, 2].map((n) => codingId(0, n))
      assert.deepEqual(await shownIn(page, station), coding)
      // Dropped far outside of its own list, into the chats: it stays in the project.
      await drag(page, coding[0], chats[0]); await page.mouse.up()
      assert.deepEqual(await shownIn(page, station), [coding[1], coding[2], coding[0]])
      await page.getByRole('button', { name: 'Sort conversations of Weather station by latest activity' }).waitFor()
      await drag(page, station, projects.filter((id) => id !== station)[0], true); await page.mouse.up()
      assert.equal((await shownIn(page, 'projects'))[0], station)
      assert.equal(await grip(page, station).getAttribute('aria-expanded'), 'true', 'a drag does not close the project')
      await eventually(async () => fixture.order('projects').slice(0, 2), [station, recipes], 'the projects are saved')
      assert.deepEqual(fixture.order(station), [coding[1], coding[2], coding[0]])
    })

    await check('a second page shows every move, and moves in both at once end in one order', async () => {
      const second = await open(fixture)
      assert.deepEqual(await shownIn(second.page, 'chats'), fixture.order('chats'))
      const order = fixture.order('chats')
      await grip(page, order[7]).focus(); await grip(second.page, order[0]).focus()
      await Promise.all([...Array.from({ length: 4 }, () => page.keyboard.press('Alt+ArrowUp')), ...Array.from({ length: 3 }, () => second.page.keyboard.press('Alt+ArrowDown'))])
      for (const each of [page, second.page]) await eventually(async () => JSON.stringify(await shownIn(each, 'chats')) === JSON.stringify(fixture.order('chats')) && fixture.order('chats')[0] !== order[0], true, 'both pages show the server\'s order')
      assert.deepEqual([...await shownIn(page, 'chats')].sort(), [...order].sort())
      await second.close()
    })

    await check('in the person\'s own order a turn moves nothing and a new chat comes in at the top', async () => {
      const order = await shownIn(page, 'chats'), now = new Date().toISOString()
      fixture.app.conversations.find(({ id }) => id === order[5]).lastActivityAt = now
      fixture.announce({ change: 'activity', conversationId: order[5], at: now })
      const made = { ...fixture.app.conversations[0], id: chatId(900), title: 'Made on another device', createdAt: now, lastActivityAt: now }
      fixture.app.conversations.push(made)
      fixture.announce({ change: 'created', agentId: made.agentId, conversationId: made.id })
      await eventually(() => shownIn(page, 'chats'), [made.id, ...order], 'the new chat leads')
    })

    await check('Sort by latest activity asks once more, then the list goes by activity again', async () => {
      const sort = page.getByRole('button', { name: 'Sort chats by latest activity' })
      await sort.click()
      await page.getByRole('button', { name: 'Confirm sorting by latest activity' }).click()
      await sort.waitFor({ state: 'detached' })
      const byActivity = [...fixture.app.conversations].sort((left, right) => right.lastActivityAt.localeCompare(left.lastActivityAt) || (left.id < right.id ? 1 : -1)).map(({ id }) => id)
      await eventually(() => shownIn(page, 'chats'), byActivity, 'by activity')
    })

    await check('what is open and closed stays over another view, a reload and a new visit', async () => {
      const [station, recipes] = [projectId(0), projectId(1)]
      const open = async (page) => Object.fromEntries(await page.locator('.project-toggle').evaluateAll((toggles) => toggles.map((toggle) => [toggle.closest('[data-reorder-id]').dataset.reorderId, toggle.getAttribute('aria-expanded')])))
      await grip(page, recipes).click(); await grip(page, projectId(4)).click(); await grip(page, projectId(4)).click(); await grip(page, station).click()
      const expected = { ...await open(page), [recipes]: 'true', [station]: 'false', [projectId(4)]: 'false' }
      assert.deepEqual(await open(page), expected)
      await page.getByRole('button', { name: 'Help', exact: true }).first().click()
      await rail(page).waitFor({ state: 'detached' })
      await page.getByRole('button', { name: /^Chat/ }).first().click()
      await rail(page).waitFor()
      await eventually(() => open(page), expected, 'after another view')
      await page.reload(); await rail(page).waitFor(); await page.locator('.project-toggle').first().waitFor()
      await eventually(() => open(page), expected, 'after a reload')
      await listOf(page, recipes).locator('[data-reorder-id]').first().waitFor()
      // Another visit of this browser, with a project that is gone meanwhile.
      const visit = await open_(fixture, await context.storageState())
      await eventually(() => open(visit.page), expected, 'in a new visit')
      fixture.state.projects = fixture.state.projects.filter(({ id }) => id !== projectId(4))
      await visit.page.reload(); await visit.page.locator('.project-toggle').first().waitFor()
      await eventually(() => visit.page.evaluate(() => Object.entries(localStorage).filter(([key]) => key.includes('coding-rail.projects')).map(([, value]) => Object.keys(JSON.parse(value)).length)), [2], 'the project that is gone is forgotten')
      await visit.close()
    })
    await close()
  }

  {
    const fixture = await start({ chats: 120, projects: 0 })
    const { page, close } = await open(fixture)
    await check('without a project the section says so beside its New button', async () => {
      await page.getByRole('region', { name: 'Projects' }).getByText('No projects yet.').waitFor()
      await page.getByRole('region', { name: 'Projects' }).getByRole('button', { name: 'New project' }).waitFor()
    })
    await check('a move below the last loaded chat stays there, and the older pages follow in the same order', async () => {
      const loaded = await shownIn(page, 'chats')
      assert.equal(loaded.length, 50)
      await grip(page, loaded[48]).focus(); await page.keyboard.press('Alt+ArrowDown')
      const order = [...loaded.slice(0, 48), loaded[49], loaded[48]]
      assert.deepEqual((await shownIn(page, 'chats')).slice(0, 50), order)
      await page.getByRole('button', { name: 'Sort chats by latest activity' }).waitFor()
      await eventually(async () => (await shownIn(page, 'chats')).slice(0, 50), order, 'the saved order')
      while (await page.getByRole('button', { name: 'Show older' }).count()) { await page.getByRole('button', { name: 'Show older' }).click(); await page.waitForTimeout(150) }
      assert.deepEqual(await shownIn(page, 'chats'), fixture.order('chats'))
      assert.equal(new Set(fixture.order('chats')).size, 120)
    })
    await check('a list longer than its box scrolls while a row is held at its edge', async () => {
      const [first] = await shownIn(page, 'chats'), box = page.locator('.conversation-rail > .workspace-list')
      await box.evaluate((element) => { element.scrollTop = 0 })
      const from = await middle(grip(page, first)), bounds = await box.boundingBox()
      await page.mouse.move(from.x, from.y); await page.mouse.down()
      await page.mouse.move(from.x, bounds.y + bounds.height - 4, { steps: 5 })
      await page.waitForFunction(() => document.querySelector('.conversation-rail > .workspace-list').scrollTop > 400)
      await page.mouse.up()
      assert.ok((await shownIn(page, 'chats')).indexOf(first) > 15)
    })
    await close()
  }

  {
    const fixture = await start()
    const { page, close, context } = await open(fixture, { viewport: { width: 1024, height: 768 }, touch: true })
    const session = await context.newCDPSession(page)
    const touch = (type, x, y) => session.send('Input.dispatchTouchEvent', { type, touchPoints: type === 'touchEnd' ? [] : [{ x, y }] })
    await check('a finger that stays takes the row; one that moves at once scrolls', async () => {
      const order = await shownIn(page, 'chats'), box = page.locator('.conversation-rail > .workspace-list')
      const row = await middle(grip(page, order[3])), top = await box.evaluate((element) => element.scrollTop)
      await touch('touchStart', row.x, row.y)
      for (let y = 10; y <= 120; y += 10) await touch('touchMove', row.x, row.y - y)
      await touch('touchEnd')
      await page.waitForTimeout(500)
      assert.deepEqual(await shownIn(page, 'chats'), order)
      assert.notEqual(await box.evaluate((element) => element.scrollTop), top)
      const held = await middle(grip(page, order[1])), target = await middle(grip(page, order[3])), before = await selected(page)
      await touch('touchStart', held.x, held.y)
      await page.locator('.reorder-picture').waitFor()
      const still = await box.evaluate((element) => element.scrollTop)
      for (let step = 1; step <= 5; step++) await touch('touchMove', held.x, held.y + (target.bottom - held.y) * step / 5)
      await page.waitForTimeout(100)
      await touch('touchEnd')
      await eventually(() => shownIn(page, 'chats'), [order[0], order[2], order[3], order[1], ...order.slice(4)], 'the row is moved')
      assert.equal(await box.evaluate((element) => element.scrollTop), still)
      await page.waitForTimeout(400)
      assert.equal(await selected(page), before)
    })
    await close()
  }

  {
    const fixture = await start()
    const { page, close, context } = await open(fixture)
    const pull = async (page, to, up = true) => {
      const from = await divider(page).boundingBox()
      await page.mouse.move(from.x + 3, from.y + from.height / 2); await page.mouse.down()
      await page.mouse.move(to, from.y + from.height / 2, { steps: 8 })
      if (up) await page.mouse.up()
      await page.waitForTimeout(50)
    }
    const usual = await railWidth(page)
    await check('the divider changes the width with the mouse, without a change in the transcript', async () => {
      await page.locator('.messages article').first().waitFor()
      await page.waitForTimeout(500)
      await page.evaluate(() => { window.__changed = 0; new MutationObserver((records) => { window.__changed += records.length }).observe(document.querySelector('.messages'), { childList: true, characterData: true, subtree: true }) })
      const frame = await page.locator('.workspace-frame').boundingBox()
      await pull(page, frame.x + 360)
      assert.ok(Math.abs(await railWidth(page) - 360) <= 4, 'the list is ' + await railWidth(page) + ' px wide')
      assert.equal(await divider(page).getAttribute('aria-valuenow'), String(await railWidth(page)))
      assert.equal(await page.evaluate(() => window.__changed), 0)
      await pull(page, 1_250)
      const widest = await railWidth(page)
      assert.ok(widest > 400 && widest <= 576, 'the widest is ' + widest)
      assert.ok(await page.locator('.workspace-content').evaluate((element) => element.getBoundingClientRect().width) >= 380)
      assert.equal(await divider(page).getAttribute('aria-valuemax'), String(widest))
    })
    await check('the arrow keys do the same, Home and End go to the ends, and a double click gives the usual width', async () => {
      await divider(page).focus(); await page.keyboard.press('Home')
      assert.equal(await railWidth(page), 208)
      await page.keyboard.press('ArrowRight')
      assert.equal(await railWidth(page), 224)
      await page.keyboard.press('ArrowLeft'); await page.keyboard.press('ArrowLeft')
      assert.equal(await divider(page).getAttribute('aria-valuetext'), 'Closed')
      assert.equal(await divider(page).getAttribute('aria-valuenow'), '0')
      await page.keyboard.press('Enter')
      assert.equal(await railWidth(page), 208)
      await divider(page).dblclick({ position: { x: 3, y: 200 } })
      assert.equal(await railWidth(page), usual)
    })
    await check('pulled far to the left the list is shut: nothing of it can be reached, and the handle shows who waits', async () => {
      const frame = await page.locator('.workspace-frame').boundingBox()
      await pull(page, frame.x + 300)
      const width = await railWidth(page)
      await pull(page, frame.x + 60)
      assert.equal(await page.locator('.workspace-frame').getAttribute('data-rail'), 'shut')
      assert.equal(await page.getByRole('searchbox').count(), 0)
      assert.equal(await rail(page).count(), 0)
      const content = await page.locator('.workspace-content').boundingBox()
      assert.ok(content.x - frame.x < 20, 'the conversation has the room')
      assert.ok((await divider(page).boundingBox()).width < 20, 'the handle is slim')
      await page.locator('#message').click()
      // From the handle, Tab goes on into the conversation.
      await divider(page).focus(); await page.keyboard.press('Tab')
      assert.equal(await page.evaluate(() => document.activeElement.closest('.workspace-rail') === null && document.activeElement.closest('.workspace-content') !== null), true)
      assert.equal(await page.locator('.rail-divider-waiting').count(), 0)
      const at = new Date().toISOString()
      fixture.state.approvals = [{ conversationId: chatId(2), agentId: fixture.app.conversations[0].agentId, conversationTitle: 'Letter to the school', agentName: 'Fixture agent', count: 1, createdAt: at, expiresAt: new Date(Date.now() + 600_000).toISOString() }]
      fixture.app.notify('attention-changed', {})
      await page.reload(); await page.locator('.rail-divider-waiting').waitFor()
      assert.equal(await divider(page).getAttribute('aria-description'), '1 device action needs approval')
      assert.deepEqual([...new Set(await page.evaluate(() => window.__widths))], ['shut'], 'shut from the first paint')
      // A press opens it as it was; the second click of a double click opens nothing in it.
      const chosen = await selected(page), handle = await divider(page).boundingBox()
      await page.mouse.dblclick(handle.x + 9, handle.y + 420)
      assert.equal(await railWidth(page), width)
      await page.waitForTimeout(300)
      assert.equal(await selected(page), chosen)
      await rail(page).waitFor()
      await page.reload(); await rail(page).waitFor()
      assert.deepEqual([...new Set(await page.evaluate(() => window.__widths))], [width], 'the chosen width from the first paint')
    })
    await check('Escape during the pull keeps the width, and a smaller window takes from the list', async () => {
      const width = await railWidth(page), frame = await page.locator('.workspace-frame').boundingBox()
      await pull(page, frame.x + 500, false); await page.keyboard.press('Escape'); await page.mouse.up()
      assert.equal(await railWidth(page), width)
      await pull(page, frame.x + 560)
      await page.setViewportSize({ width: 800, height: 900 })
      const edge = await divider(page).boundingBox(), panel = await page.locator('.jobs-inspector').boundingBox()
      assert.ok(panel.y > 700 && edge.y + edge.height <= panel.y + 1, 'the edge ends above the panel at the bottom')
      assert.ok(await page.locator('.workspace-content').evaluate((element) => element.getBoundingClientRect().width) >= 350)
      await page.setViewportSize({ width: 1300, height: 1000 })
      assert.ok(Math.abs(await railWidth(page) - 560) <= 4)
    })
    await check('a phone has no handle, and a shut list is still a page of its own there', async () => {
      await divider(page).focus(); await page.keyboard.press('Enter')
      const phone = await open(fixture, { viewport: { width: 390, height: 844 }, touch: true, state: await context.storageState() })
      await phone.page.getByRole('button', { name: /^Conversations/ }).first().click()
      await rail(phone.page).waitFor()
      assert.equal(await divider(phone.page).count(), 0)
      assert.ok(await railWidth(phone.page) > 350)
      await phone.close()
    })
    await close()
  }
} catch (error) {
  // Outside a check: without this the results so far would not be printed.
  failures.push(error)
} finally {
  await browser?.close()
  for (const fixture of fixtures) await fixture.app.close()
  await app.dispose()
}
console.log(JSON.stringify({ passed, failures: failures.map((failure) => failure.message) }, null, 2))
if (failures.length) throw new AggregateError(failures, 'Chat list checks failed.')

function open_(fixture, state) { return open(fixture, { state }) }
