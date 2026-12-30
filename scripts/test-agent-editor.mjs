// Actual AgentsWorkspace in Chromium with held HTTP receipts. Uses only owned
// loopback fixtures; never calls production, providers or a database.
import assert from 'node:assert/strict'
import fs from 'node:fs/promises'
import { randomUUID } from 'node:crypto'
import { createRequire } from 'node:module'
import { fileURLToPath } from 'node:url'
import { defaultActiveMemoryView, noHeartbeat, noInstructionFiles } from './companion-test-fixture.mjs'
import { sectionPool } from './smoke-pool-fixture.mjs'
import { fixtureRoutes } from './session-test-fixture.mjs'

const root = fileURLToPath(new URL('../', import.meta.url)).replace(/\/$/, '')
const require = createRequire(root + '/web/package.json')
const { createServer } = await import(require.resolve('vite'))
const { chromium } = await import(root + '/src/Harness.BrowserRuntime/node_modules/playwright/index.mjs')
const htmlName = `.agent-editor-check-${randomUUID()}.html`
const htmlPath = root + '/web/' + htmlName
const agentA = '11111111-1111-4111-8111-111111111111'
const agentB = '22222222-2222-4222-8222-222222222222'
// As decodeAgent publishes them: an agent without a step limit has stepLimit null, and one whose commands never move by themselves backgroundAfterSeconds null.
const initialAgents = [
  { id: agentA, ownerUserId: 'fixture-user', name: 'Alpha agent', systemPrompt: 'Original alpha instructions.', stepLimit: null, backgroundAfterSeconds: null, subagentNumber: -1, gender: null },
  { id: agentB, ownerUserId: 'fixture-user', name: 'Beta agent', systemPrompt: 'Original beta instructions.', stepLimit: null, backgroundAfterSeconds: null, subagentNumber: -1, gender: null },
]
const agentWrite = pathname => pathname.startsWith('/api/agents') && !/\/(active-memory|instruction-files|heartbeat|heartbeat\/run|cron-delivery-channels)$/.test(pathname)
const provider = (id, name, extra = {}) => ({ id, name, type: 'openai-compatible', enabled: true, useFor: null, isDefaultChat: false, model: 'gemma4', ...extra })
const chatProviders = [provider('local', 'Local server', { isDefaultChat: true }), provider('hosted', 'Hosted models')]
const chatPlugins = [{ type: 'openai-compatible', displayName: 'OpenAI-compatible', capabilities: 0, capabilityNames: [], supportedPurposes: ['chat'], configurationFields: [] }]
const planning = '44444444-4444-4444-8444-444444444401'
// The server's heartbeat of one agent: its row, one beat, and what the card asks for around it.
function heartbeatServer() {
  const state = { row: null, reads: 0, saves: [], runs: 0, stops: 0, reply: null, conflictNext: false, hold: null }
  const view = () => ({ ...noHeartbeat, conversations: [{ id: planning, title: 'Planning' }], heartbeat: state.row })
  const save = body => {
    state.saves.push(body)
    if (state.conflictNext) { state.conflictNext = false; return { status: 409, json: { error: 'The heartbeat changed. Reload it and try again.' } } }
    state.row = { jobId: '55555555-5555-4555-8555-555555555501', revision: (state.row?.revision ?? -1) + 1, enabled: body.enabled, pausedByFailures: false,
      prompt: body.prompt, intervalSeconds: body.intervalSeconds, activeFrom: body.activeFrom, activeUntil: body.activeUntil, activeDays: body.activeDays,
      providerId: body.providerId, providerName: chatProviders.find(item => item.id === body.providerId).name, model: body.model, reasoningEffort: body.reasoningEffort,
      conversationId: body.conversationId, conversationTitle: body.conversationId ? 'Planning' : null, conversationMissing: false, deliveryBinding: null,
      nextRunAt: body.enabled ? '2099-01-01T14:00:00Z' : null, waiting: null, lastRun: state.row?.lastRun ?? null, lastReply: state.row?.lastReply ?? null }
    return { json: view() }
  }
  const beat = (status, reply, extra = {}) => Object.assign(state.row, { lastReply: reply, lastRun: { id: 'beat', status, createdAt: '2026-12-29T14:00:00Z',
    scheduledFor: '2026-12-29T14:00:00Z', startedAt: '2026-12-29T14:00:00Z', completedAt: status === 'running' ? null : '2026-12-29T14:01:00Z',
    cancellationRequestedAt: null, timedOutAt: null, error: null, delivery: status === 'running' ? null : reply === 'NO_REPLY' ? 'nothing' : 'delivered', ...extra } })
  const answer = (method, pathname, body) => {
    if (pathname.endsWith('/heartbeat')) { if (method === 'PUT') return save(body); state.reads++; return { json: view() } }
    if (pathname.endsWith('/heartbeat/run')) { state.runs++; beat('running', null); return { status: 204, body: '' } }
    if (/^\/api\/cron-jobs\/[^/]+\/cancel$/.test(pathname)) { state.stops++; beat('cancelled', null, { delivery: 'nothing' }); return { status: 204, body: '' } }
    if (pathname.endsWith('/cron-delivery-channels')) return { json: { items: [{ id: '66666666-6666-4666-8666-666666666601', displayName: 'Ops room', channelName: 'ops', thread: false, unavailable: null, memoryLookupsBlocked: false }] } }
    const models = /^\/api\/providers\/([^/]+)\/models$/.exec(pathname)
    return models && { json: { providerId: models[1], providerType: 'openai-compatible', availability: 'available', error: null, media: null, models: models[1] === 'local'
      ? [{ id: 'gemma4', name: null, displayName: 'Gemma 4', description: null, contextMaximum: 131072, isDefault: true, supportedReasoningEfforts: ['none', 'low'], defaultReasoningEffort: 'low', inputModalities: null }]
      : [{ id: 'large', name: null, displayName: 'Large', description: null, contextMaximum: 200000, isDefault: false, supportedReasoningEfforts: null, defaultReasoningEffort: null, inputModalities: null }] } }
  }
  return { state, beat, answer }
}
const html = `<!doctype html><html><head><meta charset="utf-8"><link rel="stylesheet" href="/src/styles.css"></head><body>
<div id="root"></div><script type="module">
import { sessionTransport } from '/src/sessionTransport.ts'
sessionTransport.bind({ sessionContext: 'fixture-context', userId: 'fixture-user' })
import { createElement as h, StrictMode, useMemo, useRef, useState } from 'react'
import { createRoot } from 'react-dom/client'
import { AgentsWorkspace } from '/src/AgentsWorkspace.tsx'
function Fixture() {
  const [agents, setAgents] = useState(window.initialAgents)
  const [agentMutations, setAgentMutations] = useState(new Set())
  const agentMutationsRef = useRef(new Set())
  const [active, setActive] = useState(true)
  const [acknowledgements, setAcknowledgements] = useState(0)
  const [navigation, setNavigation] = useState([])
  const [editingQueuedTurn, setEditingQueuedTurn] = useState(window.recover === 'queued' ? { conversationId: 'beta-chat' } : null)
  const [editingTurn, setEditingTurn] = useState(window.recover === 'sent' ? { conversationId: 'beta-chat' } : null)
  const controls = useMemo(() => ({
    selectedAgentIdRef: { current: window.initialAgents[0].id },
    directory: { held: () => [], remove() {} }, composerSessionRef: { current: { drafts: {}, queues: {},
      conversations: window.recover ? { 'beta-chat': { agentId: window.initialAgents[1].id } } : {} } },
    setEditingQueuedTurn, setEditingTurn,
    agentMutationsRef, setAgents,
    setSelectedConversationId() {}, setComposerDrafts() {}, setQueuedTurnsByConversation() {},
    setComposerConversations() {}, setComposerSkills() {}, resetConversationState() {},
    setPendingAttachmentWork() {},
    openMemoryStatus(id) { setNavigation(value => [...value, 'memory:' + id]) },
    startConversation(id) { setNavigation(value => [...value, 'conversation:' + id]) },
    acknowledgeContextControlChange() { setAcknowledgements(value => value + 1) },
    tryAcquireAgentMutation(id) {
      if (agentMutationsRef.current.has(id)) return false
      agentMutationsRef.current = new Set([...agentMutationsRef.current, id])
      setAgentMutations(agentMutationsRef.current)
      return true
    },
    releaseAgentMutation(id) {
      agentMutationsRef.current = new Set([...agentMutationsRef.current].filter(value => value !== id))
      setAgentMutations(agentMutationsRef.current)
    },
  }), [])
  return h('div', { className: 'app-shell' },
    h('button', { type: 'button', onClick: () => setActive(value => !value) }, 'Toggle Agents visibility'),
    h('pre', { id: 'fixture-agents', hidden: true }, JSON.stringify(agents)),
    h('output', { id: 'fixture-acknowledgements', hidden: true }, acknowledgements),
    h('output', { id: 'fixture-recovery', hidden: true }, (editingTurn ?? editingQueuedTurn)?.conversationId ?? ''),
    h('output', { id: 'fixture-navigation', hidden: true }, navigation.join(' ')),
    h('main', { id: 'workspace' }, h(AgentsWorkspace, { active, controls, agents, loadingAgents: false, agentMutations,
      conversations: [], composerSession: { drafts: {}, queues: {}, conversations: {} }, pendingAttachmentWork: null,
      providers: window.chatProviders, providerPlugins: window.chatPlugins })))
}
createRoot(document.getElementById('root')).render(h(StrictMode, null, h(Fixture)))
</script></body></html>`

let server, browser, ownsHtml = false
// Scenarios run concurrently (scripts/smoke-pool-fixture.mjs), each in its own context with its own fixture state;
// results keep their order. A gate is owned by its scenario (`owned`) and by the run (`gates`).
const results = [], scenarios = sectionPool()
const gates = new Set()
function gate(owned) {
  let release
  const promise = new Promise(resolve => { release = resolve })
  const entry = { promise, release: () => { gates.delete(entry); owned.delete(entry); release() } }
  gates.add(entry); owned.add(entry)
  return entry
}

function scenario(...args) {
  const index = results.length
  results.push(null)
  scenarios.add(() => runScenario(index, ...args))
}

async function runScenario(index, name, body, recover = null) {
  const page = await browser.newPage({ viewport: { width: 1400, height: 1000 } })
  page.setDefaultTimeout(10_000)
  const errors = [], writes = [], owned = new Set()
  let agents = structuredClone(initialAgents), held = null, invalid = false, failed = false, gone = false, createdCount = 0
  // The Instruction files section's read: a body, or a status to fail with; `reads` counts them.
  const instructions = { reply: null, reads: 0 }
  const heartbeat = heartbeatServer()
  const origin = `http://127.0.0.1:${server.httpServer.address().port}`
  page.on('pageerror', error => errors.push(error.message))
  page.on('console', message => {
    if (message.type() === 'error' && !/Failed to load resource/.test(message.text())) errors.push(message.text())
  })
  await page.addInitScript(data => Object.assign(window, data), { initialAgents, recover, chatProviders, chatPlugins })
  await page.route(fixtureRoutes(origin), async route => {
    const request = route.request(), url = new URL(request.url())
    if (url.origin !== origin) { errors.push(`External request: ${url.origin}`); return route.abort() }
    // The editor's Active memory section reads its own settings (scripts/test-active-memory.mjs covers it); these
    // scenarios count only agent writes.
    if (/^\/api\/agents\/[^/]+\/active-memory$/.test(url.pathname) && request.method() === 'GET')
      return route.fulfill({ json: defaultActiveMemoryView })
    const instructionRead = /^\/api\/agents\/([^/]+)\/instruction-files$/.exec(url.pathname)
    if (instructionRead && request.method() === 'GET') {
      instructions.reads++
      return typeof instructions.reply === 'number'
        ? route.fulfill({ status: instructions.reply, json: { error: 'Controlled instruction files failure.' } })
        : route.fulfill({ json: instructions.reply ?? noInstructionFiles(instructionRead[1]) })
    }
    if (!agentWrite(url.pathname)) {
      if (heartbeat.state.hold && request.method() === 'PUT') await heartbeat.state.hold.promise
      const answer = heartbeat.answer(request.method(), url.pathname, request.method() === 'PUT' ? request.postDataJSON() : null)
      if (answer) return route.fulfill(answer)
    }
    const write = { path: url.pathname, method: request.method(), body: request.postDataJSON() }
    writes.push(write)
    const pending = held
    if (pending) { held = null; await pending.promise }
    if (failed) { failed = false; return route.fulfill({ status: 503, json: { error: 'Controlled agent save failure.' } }) }
    if (invalid) { invalid = false; return route.fulfill({ status: 200, contentType: 'application/json', body: '{' }) }
    // As the server answers for an agent that no longer exists: 404 with no body.
    if (gone) { gone = false; return route.fulfill({ status: 404, body: '' }) }
    if (write.path === '/api/agents' && write.method === 'POST') {
      const created = { id: `30000000-0000-4000-8000-${String(++createdCount).padStart(12, '0')}`, ownerUserId: 'fixture-user', ...write.body }
      agents.push(created)
      return route.fulfill({ status: 201, json: created })
    }
    const match = /^\/api\/agents\/([^/]+)$/.exec(write.path)
    if (match && write.method === 'PUT') {
      agents = agents.map(agent => agent.id === match[1] ? { ...agent, ...write.body } : agent)
      return route.fulfill({ json: agents.find(agent => agent.id === match[1]) })
    }
    if (match && write.method === 'DELETE') {
      agents = agents.filter(agent => agent.id !== match[1])
      return route.fulfill({ status: 204, body: '' })
    }
    errors.push(`Unexpected API: ${write.method} ${write.path}`)
    return route.fulfill({ status: 404, json: { error: 'Unexpected fixture route' } })
  })
  const select = name => page.getByRole('complementary', { name: 'Agent directory' }).getByRole('button').filter({ hasText: name }).click()
  const holdNext = () => { held = gate(owned); return held }
  const waitForWrite = count => page.waitForFunction(() => document.querySelector('button[type="submit"]') !== null)
    .then(async () => {
      // A routed request is the admission barrier; no wall-clock delay is used.
      if (writes.length < count) await page.waitForRequest(request => agentWrite(new URL(request.url()).pathname))
      assert.equal(writes.length, count)
    })
  const releaseAndSettle = async pending => {
    const response = page.waitForResponse(value => agentWrite(new URL(value.url()).pathname))
    pending.release()
    await response
    await page.waitForFunction(() => !document.body.textContent.includes('Saving…') && !document.body.textContent.includes('Creating…'))
  }
  const cache = () => page.locator('#fixture-agents').textContent().then(JSON.parse)
  try {
    await page.goto(`${origin}/${htmlName}`)
    await page.locator('#edit-agent-name').waitFor()
    await body({ page, writes, select, holdNext, waitForWrite, releaseAndSettle, cache, instructions, heartbeat,
      invalidateNext: () => { invalid = true }, failNext: () => { failed = true }, goneNext: () => { gone = true }, own: () => gate(owned) })
    assert.deepEqual(errors, [])
    results[index] = { check: name, passed: true }
  } catch (error) {
    results[index] = { check: name, passed: false, error: error.stack }
  } finally {
    for (const pending of [...owned]) pending.release()
    await page.close()
  }
}

try {
  await fs.writeFile(htmlPath, html, { flag: 'wx' }); ownsHtml = true
  server = await createServer({ root: root + '/web', server: { host: '127.0.0.1', port: 0 }, logLevel: 'error' })
  await server.listen()
  browser = await chromium.launch({ headless: true, executablePath: process.env.HARNESS_TEST_CHROMIUM_EXECUTABLE || undefined })

  await scenario('searching agents keeps the current draft and clears back to the directory', async ({ page, writes }) => {
    const rail = page.getByRole('complementary', { name: 'Agent directory' })
    const search = rail.getByRole('searchbox', { name: 'Search agents by name' })
    await page.locator('#edit-agent-prompt').fill('Keep my draft')
    await search.fill(' BETA ')
    await rail.getByRole('button', { name: /Beta agent/ }).waitFor()
    assert.equal(await rail.getByRole('button', { name: /Alpha agent/ }).count(), 0)
    await search.fill('Missing')
    await rail.getByRole('button', { name: 'Clear search' }).click()
    assert.equal(await search.inputValue(), '')
    assert.equal(await search.evaluate(input => input === document.activeElement), true)
    await rail.getByRole('button', { name: /Alpha agent/ }).waitFor()
    assert.equal(await page.locator('#edit-agent-prompt').inputValue(), 'Keep my draft')
    assert.equal(writes.length, 0)
  })

  await scenario('saving an agent preserves newer name and prompt edits while publishing the accepted cache', async ({ page, writes, holdNext, waitForWrite, releaseAndSettle, cache }) => {
    await page.locator('#edit-agent-name').fill('Submitted alpha')
    await page.locator('#edit-agent-prompt').fill('Submitted instructions.')
    const pending = holdNext()
    await page.getByRole('button', { name: 'Save changes', exact: true }).click()
    await waitForWrite(1)
    await page.locator('#edit-agent-name').fill('Next alpha draft')
    await page.locator('#edit-agent-prompt').fill('Next instructions draft.')
    await releaseAndSettle(pending)
    // PUT replaces every editable field, so the (unchanged, unlimited) step limit and the (unset) gender are sent too.
    assert.deepEqual(writes[0].body, { name: 'Submitted alpha', systemPrompt: 'Submitted instructions.', stepLimit: null, backgroundAfterSeconds: null, subagentNumber: -1, gender: null })
    assert.equal((await cache()).find(agent => agent.id === agentA).name, 'Submitted alpha')
    assert.equal(await page.locator('#edit-agent-name').inputValue(), 'Next alpha draft')
    assert.equal(await page.locator('#edit-agent-prompt').inputValue(), 'Next instructions draft.')
    assert.equal(await page.getByText('Unsaved changes', { exact: true }).count(), 1)
    assert.equal(await page.locator('#fixture-acknowledgements').textContent(), '1')
    await page.getByRole('button', { name: 'Save changes', exact: true }).click()
    await page.getByText('Saved.', { exact: true }).waitFor()
    assert.equal((await cache()).find(agent => agent.id === agentA).name, 'Next alpha draft')
    assert.equal(writes.length, 2)
  })

  await scenario('the step limit is blank for unlimited, validated before saving, and saved with the agent', async ({ page, writes, cache }) => {
    const save = page.getByRole('button', { name: 'Save changes', exact: true })
    const limit = page.locator('#edit-agent-step-limit')
    assert.equal(await limit.inputValue(), '')
    await limit.fill('0')
    await page.getByRole('alert').filter({ hasText: 'Enter a whole number from 1 to 10,000' }).waitFor()
    assert.equal(await save.isDisabled(), true)
    await limit.fill('25')
    assert.equal(await page.getByText('Unsaved changes', { exact: true }).count(), 1)
    await save.click()
    await page.getByText('Saved.', { exact: true }).waitFor()
    assert.deepEqual(writes[0].body, { name: 'Alpha agent', systemPrompt: 'Original alpha instructions.', stepLimit: 25, backgroundAfterSeconds: null, subagentNumber: -1, gender: null })
    assert.equal((await cache()).find(agent => agent.id === agentA).stepLimit, 25)
    assert.equal(await limit.inputValue(), '25')
    // Clearing it saves an explicit null: unlimited again.
    await limit.fill('')
    await save.click()
    await page.getByText('Saved.', { exact: true }).waitFor()
    assert.equal(writes[1].body.stepLimit, null)
    assert.equal(writes.length, 2)
  })

  await scenario('the number of subagents is chosen from Automatic, None and 1 to 32 and saved with the agent', async ({ page, writes, cache }) => {
    const save = page.getByRole('button', { name: 'Save changes', exact: true })
    const field = page.getByLabel('Subagents at work at the same time')
    assert.equal(await field.locator('option:checked').textContent(), 'Automatic')
    assert.deepEqual((await field.locator('option').allTextContents()).slice(0, 3), ['Automatic', 'None', '1'])
    assert.equal(await field.locator('option').last().textContent(), '32')
    await field.selectOption({ label: 'None' })
    await save.click()
    await page.getByText('Saved.', { exact: true }).waitFor()
    assert.equal(writes[0].body.subagentNumber, 0)
    assert.equal((await cache()).find(agent => agent.id === agentA).subagentNumber, 0)
    assert.equal(await field.locator('option:checked').textContent(), 'None')
    assert.equal(await save.isDisabled(), true)
  })

  await scenario('the time before commands move to the background is blank for never, validated and saved with the agent', async ({ page, writes, cache }) => {
    const save = page.getByRole('button', { name: 'Save changes', exact: true })
    const after = page.getByLabel('Move to the background after (seconds)')
    assert.equal(await after.inputValue(), '')
    await after.fill('4')
    await page.getByRole('alert').filter({ hasText: 'Enter a whole number from 5 to 86,400 seconds' }).waitFor()
    assert.equal(await save.isDisabled(), true)
    await after.fill('60')
    await save.click()
    await page.getByText('Saved.', { exact: true }).waitFor()
    assert.equal(writes[0].body.backgroundAfterSeconds, 60)
    assert.equal((await cache()).find(agent => agent.id === agentA).backgroundAfterSeconds, 60)
    await after.fill('')
    await save.click()
    await page.getByText('Saved.', { exact: true }).waitFor()
    assert.equal(writes[1].body.backgroundAfterSeconds, null)
    assert.equal(writes.length, 2)
  })

  await scenario('gender is one labelled choice, saved with the agent and cleared by Not set', async ({ page, writes, cache, select }) => {
    const save = page.getByRole('button', { name: 'Save changes', exact: true })
    const gender = page.getByRole('combobox', { name: 'Gender', exact: true })
    assert.equal(await gender.inputValue(), '')
    assert.deepEqual(await gender.locator('option').allTextContents(), ['Not set', 'Female (she/her)', 'Male (he/him)'])
    await gender.selectOption({ label: 'Female (she/her)' })
    assert.equal(await page.getByText('Unsaved changes', { exact: true }).count(), 1)
    await save.click()
    await page.getByText('Saved.', { exact: true }).waitFor()
    assert.equal(writes[0].body.gender, 'female')
    assert.equal((await cache()).find(agent => agent.id === agentA).gender, 'female')
    assert.equal(await gender.inputValue(), 'female')
    // Choosing the saved value again is not a change; another agent shows its own (not set).
    await gender.selectOption({ label: 'Male (he/him)' })
    await gender.selectOption({ label: 'Female (she/her)' })
    assert.equal(await page.getByText('Up to date', { exact: true }).count(), 1)
    await select('Beta agent')
    assert.equal(await gender.inputValue(), '')
    await select('Alpha agent')
    assert.equal(await gender.inputValue(), 'female')
    await gender.selectOption({ label: 'Not set' })
    await save.click()
    await page.getByText('Saved.', { exact: true }).waitFor()
    assert.equal(writes[1].body.gender, null)
    assert.equal(writes.length, 2)
  })

  await scenario('leaving A for B and returning to A fences the original editor completion', async ({ page, select, holdNext, waitForWrite, releaseAndSettle, cache }) => {
    await page.locator('#edit-agent-name').fill('Submitted alpha')
    const pending = holdNext()
    await page.getByRole('button', { name: 'Save changes', exact: true }).click()
    await waitForWrite(1)
    await select('Beta agent')
    await page.locator('#edit-agent-name').filter({ visible: true }).waitFor()
    assert.equal(await page.locator('#edit-agent-name').inputValue(), 'Beta agent')
    await select('Alpha agent')
    assert.equal(await page.locator('#edit-agent-name').inputValue(), 'Alpha agent')
    await releaseAndSettle(pending)
    assert.equal((await cache()).find(agent => agent.id === agentA).name, 'Submitted alpha')
    assert.equal(await page.locator('#edit-agent-name').inputValue(), 'Alpha agent')
    assert.equal(await page.getByText('Saved.', { exact: true }).count(), 0)
    assert.equal(await page.getByText('Unsaved changes', { exact: true }).count(), 1)
  })

  await scenario('creating an agent preserves the next create draft and submits it only on another explicit save', async ({ page, writes, holdNext, waitForWrite, releaseAndSettle, cache }) => {
    await page.locator('#agent-create-toggle').click()
    await page.locator('#new-agent-name').fill('Submitted new agent')
    await page.locator('#new-agent-prompt').fill('Submitted creation instructions.')
    const pending = holdNext()
    await page.getByRole('button', { name: 'Create agent', exact: true }).click()
    await waitForWrite(1)
    await page.locator('#new-agent-name').fill('Next new agent')
    await page.locator('#new-agent-prompt').fill('Next creation instructions.')
    await releaseAndSettle(pending)
    assert.equal((await cache()).length, 3)
    assert.equal(await page.locator('#new-agent-name').inputValue(), 'Next new agent')
    assert.equal(await page.locator('#new-agent-prompt').inputValue(), 'Next creation instructions.')
    assert.equal(await page.locator('#edit-agent-name').inputValue(), 'Alpha agent')
    assert.equal(await page.locator('#agent-create-panel').isVisible(), true)
    assert.equal(writes.length, 1)
    await page.getByRole('button', { name: 'Create agent', exact: true }).click()
    await page.waitForFunction(() => document.querySelector('#agent-create-panel').hidden)
    assert.equal((await cache()).length, 4)
    assert.equal(writes[1].body.name, 'Next new agent')
    assert.equal(await page.locator('#edit-agent-name').inputValue(), 'Next new agent')
  })

  await scenario('a rejected save stays visible in its editor without replacing newer typing', async ({ page, failNext, holdNext, waitForWrite, releaseAndSettle, cache }) => {
    await page.locator('#edit-agent-name').fill('Submitted alpha')
    const pending = holdNext(); failNext()
    await page.getByRole('button', { name: 'Save changes', exact: true }).click()
    await waitForWrite(1)
    await page.locator('#edit-agent-name').fill('Newer alpha draft')
    await releaseAndSettle(pending)
    await page.getByRole('alert').filter({ hasText: 'Controlled agent save failure.' }).waitFor()
    assert.equal(await page.locator('#edit-agent-name').inputValue(), 'Newer alpha draft')
    assert.equal((await cache()).find(agent => agent.id === agentA).name, 'Alpha agent')
  })

  await scenario('an old failed save cannot publish an error into a reopened same-ID editor', async ({ page, select, failNext, holdNext, waitForWrite, releaseAndSettle }) => {
    await page.locator('#edit-agent-name').fill('Submitted alpha')
    const pending = holdNext(); failNext()
    await page.getByRole('button', { name: 'Save changes', exact: true }).click()
    await waitForWrite(1)
    await select('Beta agent'); await select('Alpha agent')
    await releaseAndSettle(pending)
    assert.equal(await page.locator('#edit-agent-name').inputValue(), 'Alpha agent')
    assert.equal(await page.getByRole('alert').count(), 0)
  })

  await scenario('creating an agent preserves an already dirty editor', async ({ page, cache }) => {
    await page.locator('#edit-agent-prompt').fill('Do not lose this draft.')
    await page.locator('#agent-create-toggle').click()
    await page.locator('#new-agent-name').fill('Assistant B')
    await page.getByRole('button', { name: 'Create agent', exact: true }).click()
    await page.getByText(/Created “Assistant B”/).waitFor()
    assert.equal((await cache()).some(agent => agent.name === 'Assistant B'), true)
    assert.equal(await page.locator('#edit-agent-name').inputValue(), 'Alpha agent')
    assert.equal(await page.locator('#edit-agent-prompt').inputValue(), 'Do not lose this draft.')
  })

  await scenario('accepted creation cannot select over another agent editor', async ({ page, select, holdNext, waitForWrite, releaseAndSettle }) => {
    await page.locator('#agent-create-toggle').click()
    await page.locator('#new-agent-name').fill('Submitted new agent')
    const pending = holdNext()
    await page.getByRole('button', { name: 'Create agent', exact: true }).click()
    await waitForWrite(1)
    await select('Beta agent')
    await releaseAndSettle(pending)
    assert.equal(await page.locator('#edit-agent-name').inputValue(), 'Beta agent')
  })

  await scenario('reopening the create form survives an earlier receipt while consumed submitted text is cleared', async ({ page, holdNext, waitForWrite, releaseAndSettle }) => {
    await page.locator('#agent-create-toggle').click()
    await page.locator('#new-agent-name').fill('Submitted new agent')
    const pending = holdNext()
    await page.getByRole('button', { name: 'Create agent', exact: true }).click()
    await waitForWrite(1)
    await page.getByRole('button', { name: 'Close new agent form' }).click()
    await page.locator('#agent-create-toggle').click()
    await releaseAndSettle(pending)
    assert.equal(await page.locator('#agent-create-panel').isVisible(), true)
    assert.equal(await page.locator('#new-agent-name').inputValue(), '')
    assert.equal(await page.locator('#edit-agent-name').inputValue(), 'Alpha agent')
  })

  await scenario('malformed JSON after a creation acknowledgement is reported as created and consumes its submitted draft', async ({ page, writes, invalidateNext }) => {
    await page.locator('#agent-create-toggle').click()
    await page.locator('#new-agent-name').fill('Acknowledged agent')
    invalidateNext()
    await page.getByRole('button', { name: 'Create agent', exact: true }).click()
    await page.getByRole('alert').filter({ hasText: 'The agent was created, but its response could not be read.' }).waitFor()
    assert.equal(await page.locator('#new-agent-name').inputValue(), '')
    assert.equal(writes.length, 1)
  })

  await scenario('malformed JSON after an update acknowledgement invalidates context and reports saved', async ({ page, invalidateNext }) => {
    await page.locator('#edit-agent-name').fill('Acknowledged update')
    invalidateNext()
    await page.getByRole('button', { name: 'Save changes', exact: true }).click()
    await page.getByRole('alert').filter({ hasText: 'The agent was saved, but its response could not be read.' }).waitFor()
    assert.equal(await page.locator('#fixture-acknowledgements').textContent(), '1')
  })

  await scenario('selecting another agent asks before discarding unsaved edits; Keep editing keeps both, Discard switches', async ({ page, select, writes }) => {
    const prompt = page.getByRole('dialog', { name: 'Discard unsaved changes?' })
    const current = () => page.locator('[aria-label="Agent directory"] [aria-current="true"]').textContent()
    // A clean editor switches without asking.
    await select('Beta agent')
    assert.equal(await page.locator('#edit-agent-name').inputValue(), 'Beta agent')
    assert.equal(await prompt.count(), 0)
    await select('Alpha agent')
    assert.equal(await page.locator('#edit-agent-name').inputValue(), 'Alpha agent')
    await page.locator('#edit-agent-name').fill('Unsaved alpha')
    await page.locator('#edit-agent-prompt').fill('Unsaved instructions.')
    await select('Beta agent')
    await prompt.waitFor()
    assert.equal(await page.evaluate(() => document.activeElement?.textContent), 'Keep editing')
    await prompt.getByRole('button', { name: 'Keep editing', exact: true }).click()
    await prompt.waitFor({ state: 'detached' })
    assert.equal(await page.locator('#edit-agent-name').inputValue(), 'Unsaved alpha')
    assert.equal(await page.locator('#edit-agent-prompt').inputValue(), 'Unsaved instructions.')
    assert.match(await current(), /Alpha agent/)
    // Escape also keeps editing.
    await select('Beta agent')
    await prompt.waitFor()
    await page.keyboard.press('Escape')
    await prompt.waitFor({ state: 'detached' })
    assert.equal(await page.locator('#edit-agent-name').inputValue(), 'Unsaved alpha')
    await select('Beta agent')
    await prompt.getByRole('button', { name: 'Discard', exact: true }).click()
    await prompt.waitFor({ state: 'detached' })
    assert.equal(await page.locator('#edit-agent-name').inputValue(), 'Beta agent')
    assert.match(await current(), /Beta agent/)
    await select('Alpha agent')
    assert.equal(await prompt.count(), 0)
    assert.equal(await page.locator('#edit-agent-name').inputValue(), 'Alpha agent')
    assert.equal(writes.length, 0)
  })

  await scenario('displayed prompt limits agree with the actual48KiB UTF8 admission boundary', async ({ page }) => {
    await page.locator('#edit-agent-prompt').fill('é'.repeat(24 * 1024))
    assert.equal(await page.locator('#edit-agent-prompt').getAttribute('aria-invalid'), 'false')
    assert.match(await page.locator('.agent-prompt-surface').textContent(), /49,152 \/ 49,152 UTF-8 bytes \(48 KiB\)/)
    await page.locator('#edit-agent-prompt').fill('é'.repeat(24 * 1024) + 'a')
    assert.equal(await page.locator('#edit-agent-prompt-error').textContent(), 'System prompt exceeds 48 KiB of UTF-8 text; shorten it to save.')
    assert.equal(await page.getByRole('button', { name: 'Save changes', exact: true }).isDisabled(), true)
    await page.locator('#agent-create-toggle').click()
    assert.match(await page.locator('#new-agent-prompt-size').textContent(), /49,152 UTF-8 bytes \(48 KiB\)/)
  })

  await scenario('saving an agent that was deleted elsewhere says so and keeps the edits', async ({ page, goneNext, writes }) => {
    await page.locator('#edit-agent-prompt').fill('Edits worth keeping.')
    goneNext()
    await page.getByRole('button', { name: 'Save changes', exact: true }).click()
    const alert = page.getByRole('alert').filter({ hasText: 'This agent no longer exists' })
    await alert.waitFor()
    assert.equal(await alert.textContent(), 'This agent no longer exists; it was deleted in another tab or session. Copy any edits you want to keep, then reload Harness.')
    assert.equal(await page.getByText('404', { exact: false }).count(), 0)
    assert.equal(await page.locator('#edit-agent-prompt').inputValue(), 'Edits worth keeping.')
    assert.equal(writes.length, 1)
  })

  for (const kind of ['queued', 'sent']) await scenario(`agent deletion clears only its own recovered ${kind} edit, including after another deletion elsewhere`, async ({ page, goneNext, writes, cache }) => {
    const zone = page.getByRole('region', { name: 'Delete Alpha agent' })
    assert.match(await zone.textContent(), /Removes its conversations and history, its memory \(wiki pages and saved memories\), its Cron jobs and its channel bindings\. Shared skills stay in the Skill Library\./)
    await zone.getByRole('button', { name: 'Delete Alpha agent', exact: true }).click()
    assert.match(await zone.getByRole('status').textContent(), /Permanently delete agent “Alpha agent” with all of its conversations and history, its memory, its Cron jobs and its channel bindings\? This cannot be undone\./)
    goneNext()
    await zone.getByRole('button', { name: 'Confirm delete', exact: true }).click()
    await page.locator('#edit-agent-name').and(page.locator('[value="Beta agent"]')).waitFor()
    assert.deepEqual((await cache()).map(agent => agent.name), ['Beta agent'])
    assert.equal(await page.getByRole('alert').count(), 0)
    assert.equal(await page.locator('#fixture-recovery').textContent(), 'beta-chat')
    const beta = page.getByRole('region', { name: 'Delete Beta agent' })
    await beta.getByRole('button', { name: 'Delete Beta agent', exact: true }).click()
    await beta.getByRole('button', { name: 'Confirm delete', exact: true }).click()
    await page.getByText('No agents yet.', { exact: false }).waitFor()
    assert.equal(await page.locator('#fixture-recovery').textContent(), '')
    assert.deepEqual(writes.map(write => write.method + ' ' + write.path), [`DELETE /api/agents/${agentA}`, `DELETE /api/agents/${agentB}`])
  }, kind)

  await scenario('Open Memory status targets the edited agent and preserves its draft', async ({ page, select, writes }) => {
    await select('Beta agent')
    await page.locator('#edit-agent-prompt').fill('Unsaved draft')
    await page.getByRole('button', { name: 'Open Memory status', exact: true }).click()
    assert.equal(await page.locator('#fixture-navigation').textContent(), `memory:${agentB}`)
    assert.equal(await page.locator('#edit-agent-prompt').inputValue(), 'Unsaved draft')
    assert.deepEqual(writes, [])
  })

  await scenario('New chat starts a conversation with the edited agent in Chat and keeps the draft', async ({ page, select, writes }) => {
    await select('Beta agent')
    await page.locator('#edit-agent-name').fill('Beta draft')
    await page.getByRole('button', { name: 'New chat', exact: true }).click()
    assert.equal(await page.locator('#fixture-navigation').textContent(), `conversation:${agentB}`)
    assert.equal(await page.locator('#edit-agent-name').inputValue(), 'Beta draft')
    assert.equal(writes.length, 0)
  })

  await scenario('a name another agent has is flagged in both forms and still saves', async ({ page, writes }) => {
    const hint = 'Another agent already has this name. Agent lists show names only, so the two would look the same.'
    assert.equal(await page.locator('#edit-agent-name-taken').count(), 0)
    await page.locator('#edit-agent-name').fill('  beta AGENT ')
    assert.equal(await page.locator('#edit-agent-name-taken').textContent(), hint)
    assert.equal(await page.locator('#edit-agent-name').getAttribute('aria-describedby'), 'edit-agent-name-taken')
    await page.locator('#edit-agent-name').fill('Alpha agent')
    assert.equal(await page.locator('#edit-agent-name-taken').count(), 0)
    await page.locator('#agent-create-toggle').click()
    await page.locator('#new-agent-name').fill('Alpha agent')
    assert.equal(await page.locator('#new-agent-name-taken').textContent(), hint)
    await page.getByRole('form', { name: 'Create agent' }).getByRole('button', { name: 'Create agent', exact: true }).click()
    await page.locator('#new-agent-name-taken').waitFor({ state: 'detached' })
    assert.deepEqual(writes.map(write => write.body.name), ['Alpha agent'])
  })

  await scenario('at phone width the system prompt stays inside its section', async ({ page, select }) => {
    await page.setViewportSize({ width: 390, height: 844 })
    // A phone shows one pane at a time: opening the agent from the directory shows its editor.
    if (!await page.locator('#edit-agent-prompt').isVisible()) await select('Alpha agent')
    await page.locator('#edit-agent-prompt').waitFor({ state: 'visible' })
    const box = async selector => page.locator(selector).evaluate(element => { const r = element.getBoundingClientRect(); return { top: r.top, bottom: r.bottom } })
    const surface = await box('.agent-prompt-surface'), prompt = await box('#edit-agent-prompt'), next = await box('[aria-labelledby="agent-limits-title"]')
    assert.ok(prompt.bottom <= surface.bottom, JSON.stringify({ surface, prompt }))
    assert.ok(surface.bottom <= next.top, JSON.stringify({ surface, next }))
    // The gender choice fits inside its section, without a horizontal page scroll.
    const gender = await page.locator('.agent-gender-surface').evaluate(element => {
      const r = element.getBoundingClientRect(), c = element.querySelector('select').getBoundingClientRect()
      return { inside: c.width > 0 && c.left >= r.left && c.right <= r.right, scroll: document.documentElement.scrollWidth <= window.innerWidth }
    })
    assert.deepEqual(gender, { inside: true, scroll: true })
    await page.setViewportSize({ width: 320, height: 568 })
    const chat = await box('.content-form .workspace-header .secondary-button')
    const save = await box('.content-form .workspace-header button[type="submit"]')
    assert.ok(chat.top < save.bottom && save.top < chat.bottom, 'the two editor actions share a row on small phones')
  })

  await scenario('Instruction files lists what runs are given, shows file text as plain text on demand, and says when it cannot read', async ({ page, writes, instructions }) => {
    const section = page.getByRole('region', { name: 'Instruction files' })
    await section.getByText('No instruction file at the workspace root').waitFor()
    assert.match(await section.textContent(), new RegExp(`/workspaces/${agentA}`))
    const text = '# Rules\n<img src=x onerror="window.injected=1"> **bold** [link](https://example.invalid)\n'
    instructions.reply = { available: true, workspacePath: `/workspaces/${agentA}`, deliveryLimitBytes: 32768, files: [
      { name: 'AGENTS.md', conversations: true, members: false, sizeBytes: 40000, omittedBytes: 7232, modifiedAt: '2026-11-10T12:00:00Z', content: text, problem: null },
      { name: 'SUBAGENTS.md', conversations: false, members: true, sizeBytes: null, omittedBytes: null, modifiedAt: null, content: null, problem: 'it is not valid UTF-8 text' }] }
    await section.getByRole('button', { name: 'Refresh' }).click()
    await section.getByText('40,000 bytes: the first 32,768 bytes are delivered').waitFor()
    await section.getByText('Not delivered: it is not valid UTF-8 text.').waitFor()
    assert.deepEqual(await section.locator('.instruction-file-head').allTextContents(),
      ['AGENTS.mdConversations (subagent members get SUBAGENTS.md instead)', 'SUBAGENTS.mdSubagent members only'])
    // Collapsed until asked for, opened from the keyboard, and never markup.
    const delivered = section.getByLabel('Delivered text of AGENTS.md')
    assert.equal(await delivered.isVisible(), false)
    await section.getByText('Show the delivered text of AGENTS.md').focus()
    await page.keyboard.press('Enter')
    await delivered.waitFor()
    assert.equal(await delivered.textContent(), text)
    assert.equal(await delivered.locator('*').count(), 0)
    assert.equal(await page.evaluate(() => window.injected), undefined)
    assert.equal(await section.locator('details').count(), 1)

    instructions.reply = { available: false, workspacePath: `/workspaces/${agentA}`, deliveryLimitBytes: 32768, files: [] }
    await section.getByRole('button', { name: 'Refresh' }).click()
    await section.getByText('The workspace cannot be read right now').waitFor()
    assert.equal(await section.locator('.instruction-file-list').count(), 0)

    instructions.reply = 503
    await section.getByRole('button', { name: 'Refresh' }).click()
    await section.getByRole('alert').getByText('Controlled instruction files failure.').waitFor()
    instructions.reply = null
    await section.getByRole('alert').getByRole('button', { name: 'Retry' }).click()
    await section.getByText('No instruction file at the workspace root').waitFor()
    await section.getByRole('alert').waitFor({ state: 'detached' })
    // No read is an agent write, and the draft is untouched.
    assert.ok(instructions.reads >= 5, String(instructions.reads))
    assert.deepEqual(writes, [])
    assert.equal(await page.getByRole('button', { name: 'Save changes' }).isDisabled(), true)
  })

  const heartbeatCard = page => page.getByRole('region', { name: /^Heartbeat/ })
  await scenario('the heartbeat is off until it is set up, and it and its agent are saved apart', async ({ page, writes, heartbeat, select }) => {
    const card = heartbeatCard(page), save = card.getByRole('button', { name: 'Save heartbeat', exact: true })
    const on = card.getByRole('checkbox', { name: /^Run the heartbeat/ }), prompt = card.getByLabel('Heartbeat prompt')
    await on.waitFor()
    assert.equal(await on.isChecked(), false)
    // Off and never saved: only the switch.
    assert.equal(await prompt.count(), 0)
    await on.check()
    await card.getByRole('combobox', { name: 'Model' }).locator('option', { hasText: 'Gemma 4' }).waitFor({ state: 'attached' })
    // An empty prompt is refused at its field; nothing is sent.
    await save.click()
    await card.getByRole('alert').filter({ hasText: 'Write what the agent should check.' }).waitFor()
    assert.equal(await prompt.evaluate(field => field === document.activeElement), true)
    await prompt.fill('Look at the build server.\nTell me which build failed.')
    await card.getByLabel('Run every').fill('30')
    await card.getByLabel('Interval unit').selectOption('minutes')
    await card.getByLabel('From').fill('08:00')
    await save.click()
    await card.getByRole('alert').filter({ hasText: 'Set both times' }).waitFor()
    await card.getByLabel('Until').fill('22:00')
    await card.getByRole('checkbox', { name: 'Saturday' }).press('Space')
    await card.getByRole('checkbox', { name: 'Sunday' }).press('Space')
    await card.getByLabel('Send reports to').selectOption({ label: 'Planning' })
    assert.deepEqual(await card.getByLabel('Send reports to').locator('option').allTextContents(), ['Run history only', 'Planning', 'Ops room (#ops)'])
    assert.equal(heartbeat.state.saves.length, 0)
    // The agent's own draft is another one: saving either leaves the other as it is.
    await page.locator('#edit-agent-prompt').fill('Agent draft.')
    await card.getByLabel('Run every').press('Enter')
    await card.getByText('Saved.', { exact: true }).waitFor()
    assert.deepEqual(heartbeat.state.saves, [{ enabled: true, prompt: 'Look at the build server.\nTell me which build failed.', intervalSeconds: 1800, activeFrom: '08:00',
      activeUntil: '22:00', activeDays: 31, providerId: 'local', model: 'gemma4', reasoningEffort: null, conversationId: planning, deliveryBindingId: null, expectedRevision: null }])
    assert.deepEqual(writes, [])
    assert.equal(await page.locator('#edit-agent-prompt').inputValue(), 'Agent draft.')
    await card.getByText(/^Next beat /).waitFor()
    assert.equal(await card.locator('.status-chip').textContent(), 'On')

    await prompt.fill('Heartbeat draft.')
    await page.getByRole('button', { name: 'Save changes', exact: true }).click()
    await page.locator('.content-form .workspace-header').getByText('Saved.', { exact: true }).waitFor()
    assert.deepEqual(writes.map(write => Object.keys(write.body).sort()), [['backgroundAfterSeconds', 'gender', 'name', 'stepLimit', 'subagentNumber', 'systemPrompt']])
    assert.equal(await prompt.inputValue(), 'Heartbeat draft.')
    assert.equal(heartbeat.state.saves.length, 1)
    // An unsaved heartbeat is asked about before another agent is opened.
    await select('Beta agent')
    await page.getByRole('dialog', { name: 'Discard unsaved changes?' }).getByRole('button', { name: 'Keep editing', exact: true }).click()
    assert.equal(await prompt.inputValue(), 'Heartbeat draft.')
    // Someone else saved meanwhile: the draft stays, the card says so, and the next save goes on top of it.
    heartbeat.state.conflictNext = true
    heartbeat.state.row.revision = 7
    await save.click()
    await card.getByRole('alert').filter({ hasText: 'The heartbeat changed.' }).waitFor()
    await card.getByText('The heartbeat changed since you started editing.', { exact: false }).waitFor()
    assert.equal(await prompt.inputValue(), 'Heartbeat draft.')
    await save.click()
    await card.getByText('Saved.', { exact: true }).waitFor()
    assert.equal(heartbeat.state.saves.at(-1).expectedRevision, 7)
  })

  await scenario('a heartbeat saved while its view is left is no unsaved change afterwards, and a refused one shows why', async ({ page, heartbeat, own }) => {
    const card = heartbeatCard(page), save = card.getByRole('button', { name: 'Save heartbeat', exact: true })
    const on = card.getByRole('checkbox', { name: /^Run the heartbeat/ }), prompt = card.getByLabel('Heartbeat prompt')
    const visibility = page.getByRole('button', { name: 'Toggle Agents visibility' })
    // Switched off again with other edits left: the fields stay, so the reason is seen.
    await on.check()
    await card.getByLabel('Run every').fill('5')
    await on.uncheck()
    await save.click()
    await card.getByRole('alert').filter({ hasText: 'Write what the agent should check.' }).waitFor()
    await on.check()
    await prompt.fill('Look at the build server.')
    heartbeat.state.hold = own()
    await save.click()
    await card.getByText('Saving…').first().waitFor()
    await visibility.click()
    await card.waitFor({ state: 'detached' })
    const saved = page.waitForResponse(response => response.request().method() === 'PUT')
    heartbeat.state.hold.release()
    await saved
    heartbeat.state.hold = null
    await visibility.click()
    await card.getByText(/^Next beat /).waitFor()
    assert.equal(await prompt.inputValue(), 'Look at the build server.')
    assert.equal(await card.getByText('Unsaved changes').count(), 0)
    assert.equal(await card.getByText('The heartbeat changed since you started editing.', { exact: false }).count(), 0)
  })

  await scenario('a beat is run and stopped by hand, and the last one is shown with its report', async ({ page, heartbeat, writes }) => {
    const card = heartbeatCard(page)
    heartbeat.answer('PUT', '/api/agents/a/heartbeat', { enabled: false, prompt: 'Look at the build server.', intervalSeconds: 3600, activeFrom: null, activeUntil: null,
      activeDays: null, providerId: 'local', model: 'gemma4', reasoningEffort: null, conversationId: null })
    await page.reload()
    const last = card.getByRole('group', { name: 'Last beat' })
    await last.getByText('None yet').waitFor()
    // Off, a beat can still be tried.
    await card.getByRole('button', { name: 'Run now', exact: true }).click()
    const stop = card.getByRole('button', { name: 'Stop', exact: true })
    await stop.waitFor()
    assert.equal(await card.locator('.status-chip').textContent(), 'Running')
    assert.equal(await stop.evaluate(button => button === document.activeElement), true)
    await stop.click()
    await last.getByText('It was stopped.').waitFor()
    assert.deepEqual([heartbeat.state.runs, heartbeat.state.stops], [1, 1])

    heartbeat.beat('succeeded', 'NO_REPLY')
    await page.reload()
    await last.getByText('Nothing new to report.').waitFor()
    heartbeat.beat('succeeded', '<img src=x onerror="window.injected=1"> Build 7 failed.')
    await page.reload()
    assert.equal(await last.getByLabel('Last report').textContent(), '<img src=x onerror="window.injected=1"> Build 7 failed.')
    assert.equal(await page.evaluate(() => window.injected), undefined)
    heartbeat.beat('failed', null, { error: 'The provider refused the key.' })
    heartbeat.state.row.pausedByFailures = true
    await page.reload()
    await last.getByText('The provider refused the key.').waitFor()
    assert.equal(await card.locator('.status-chip').textContent(), 'Paused after failures')
    await card.getByText('It failed five times in a row', { exact: false }).waitFor()
    assert.deepEqual(writes, [])
  })

  await scenario('the heartbeat card stays inside its section at phone width', async ({ page, heartbeat, select }) => {
    heartbeat.answer('PUT', '/api/agents/a/heartbeat', { enabled: true, prompt: 'Look at the build server.', intervalSeconds: 1800, activeFrom: '08:00', activeUntil: '22:00',
      activeDays: 31, providerId: 'local', model: 'gemma4', reasoningEffort: 'low', conversationId: planning })
    heartbeat.beat('succeeded', 'Build 7 failed: ' + 'a-long-path/'.repeat(30))
    for (const width of [390, 320]) {
      await page.setViewportSize({ width, height: 844 })
      await page.reload()
      if (!await page.locator('#edit-agent-prompt').isVisible()) await select('Alpha agent')
      const card = heartbeatCard(page)
      await card.getByLabel('Last report').waitFor()
      const inside = await card.evaluate(section => {
        const box = section.getBoundingClientRect()
        return { outside: [...section.querySelectorAll('*')].filter(node => { const r = node.getBoundingClientRect(); return r.width > 1 && (r.left < box.left - 1 || r.right > box.right + 1) }).map(node => node.className || node.tagName),
          scroll: document.documentElement.scrollWidth <= window.innerWidth }
      })
      assert.deepEqual(inside, { outside: [], scroll: true }, 'at ' + width)
    }
  })
  await scenarios.settle()
} finally {
  await scenarios.settle().catch(() => {})
  for (const pending of [...gates]) pending.release()
  await browser?.close()
  await server?.close()
  if (ownsHtml) await fs.unlink(htmlPath)
}
console.log(JSON.stringify({ chromium: browser?.version(), results, passed: results.filter(result => result.passed).length,
  failed: results.filter(result => !result.passed).length }, null, 2))
if (results.some(result => !result.passed)) process.exitCode = 1
