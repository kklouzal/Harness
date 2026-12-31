import assert from 'node:assert/strict'
import test from 'node:test'
import {
  commandExecutionPath,
  commandExecutionRequest,
  commandListPath,
  commandResultNotice,
  completeSlashCommand,
  composerSubmission,
  createCommandCatalog,
  decodeCommandListing,
  decodeCommandResult,
  findSlashCommand,
  initialSlashMenuState,
  matchSlashCommands,
  parseSlashCommand,
  slashMenuKey,
  slashMenuQuery,
  slashMenuReducer,
  slashMenuView,
  type CommandListing,
  type SlashMenuKey,
  type SlashMenuState,
} from './slashCommands.ts'

const command = (name: string, extra: Record<string, unknown> = {}) => ({
  name, description: `Run ${name}`, argumentHint: null, source: 'builtin', kind: 'control', aliases: [], path: null, mcp: null, ...extra,
})
const listingBody = {
  commands: [
    command('new'), command('stop', { aliases: ['cancel'] }), command('model', { argumentHint: '[exact-model-id]' }),
    command('status'), command('init', { kind: 'turn' }),
    command('review', { source: 'workspace', kind: 'turn', path: '.harness/commands/review.md', argumentHint: '[focus]' }),
  ],
  diagnostics: [{ source: 'workspace', path: '.harness/commands/Bad.md', name: 'Bad', severity: 'error', message: 'Command names must match the grammar.' }],
}
const listing: CommandListing = decodeCommandListing(structuredClone(listingBody))
const conversation = {
  id: 'conversation-1', ownerUserId: 'user-1', agentId: 'agent-1', title: 'Chat', providerId: 'provider-1',
  providerName: 'Provider', selectedModel: 'model-b', reasoningEffort: null, projectId: null, parentConversationId: null,
}

test('parses /name arguments with case-insensitive names and the rest after whitespace as arguments', () => {
  assert.deepEqual(parseSlashCommand('/model gpt-x'), { name: 'model', arguments: 'gpt-x' })
  assert.deepEqual(parseSlashCommand('/MODEL  gpt-x  high '), { name: 'model', arguments: 'gpt-x  high ' })
  assert.deepEqual(parseSlashCommand('/review\nfirst line\nsecond'), { name: 'review', arguments: 'first line\nsecond' })
  assert.deepEqual(parseSlashCommand('/status'), { name: 'status', arguments: null })
  assert.deepEqual(parseSlashCommand('/status   '), { name: 'status', arguments: null })
  assert.deepEqual(parseSlashCommand('/a_b-9'), { name: 'a_b-9', arguments: null })
  assert.deepEqual(parseSlashCommand(`/${'a'.repeat(32)} x`), { name: 'a'.repeat(32), arguments: 'x' })
})

test('slash text outside the command grammar is not a command', () => {
  for (const draft of ['', '/', 'status', ' /status', '/etc/hosts is broken', '/-flag', '/_x', '/status!', '/stätus',
    `/${'a'.repeat(33)}`, '//comment', '/ status'])
    assert.equal(parseSlashCommand(draft), null, draft)
})

test('finds commands by name or alias and filters by case-insensitive prefix in listing order', () => {
  assert.equal(findSlashCommand(listing, 'cancel')?.name, 'stop')
  assert.equal(findSlashCommand(listing, 'STATUS')?.name, 'status')
  assert.equal(findSlashCommand(listing, 'sta'), null)
  assert.deepEqual(matchSlashCommands(listing.commands, '').map((item) => item.name), ['new', 'stop', 'model', 'status', 'init', 'review'])
  assert.deepEqual(matchSlashCommands(listing.commands, 'S').map((item) => item.name), ['stop', 'status'])
  assert.deepEqual(matchSlashCommands(listing.commands, 'ca').map((item) => item.name), ['stop'])
  assert.deepEqual(matchSlashCommands(listing.commands, 'x'), [])
  assert.equal(completeSlashCommand(listing.commands[2]!), '/model ')
})

test('the menu opens only while the whole draft is the leading /token', () => {
  assert.equal(slashMenuQuery('/'), '')
  assert.equal(slashMenuQuery('/MoD'), 'mod')
  assert.equal(slashMenuQuery('/model '), null)
  assert.equal(slashMenuQuery('/model x'), null)
  assert.equal(slashMenuQuery('text /model'), null)
  assert.equal(slashMenuQuery('/a.b'), null)
})

test('submission runs only listed commands without files and fetches an unknown listing first', () => {
  assert.deepEqual(composerSubmission('hello', null, 0), { kind: 'message' })
  assert.deepEqual(composerSubmission('/etc/hosts', null, 0), { kind: 'message' })
  assert.deepEqual(composerSubmission('/status', null, 0), { kind: 'load-commands', name: 'status' })
  assert.deepEqual(composerSubmission('/Cancel now', listing, 0), { kind: 'command', invocation: { name: 'cancel', arguments: 'now' } })
  assert.deepEqual(composerSubmission('/model gpt-x', listing, 0), { kind: 'command', invocation: { name: 'model', arguments: 'gpt-x' } })
  assert.deepEqual(composerSubmission('/unlisted text', listing, 0), { kind: 'message' })
  assert.deepEqual(composerSubmission('/unlisted text', listing, 2), { kind: 'message' })
  assert.deepEqual(composerSubmission('/status', listing, 1), { kind: 'attachments-staged', name: 'status' })
  assert.deepEqual(commandExecutionRequest({ name: 'model', arguments: null }, 'request-1'), { name: 'model', arguments: null, requestId: 'request-1' })
  assert.equal(commandListPath('a b'), '/api/commands?conversation_id=a%20b')
  assert.equal(commandExecutionPath('a/b'), '/api/conversations/a%2Fb/commands')
})

const key = (name: string, extra: Partial<SlashMenuKey> = {}): SlashMenuKey =>
  ({ key: name, shiftKey: false, modified: false, composing: false, ...extra })
const focused = slashMenuReducer(initialSlashMenuState, { type: 'focus' })

test('menu view requires focus, an enabled composer and an undismissed token draft', () => {
  assert.equal(slashMenuView(initialSlashMenuState, '/s', true, 2).open, false)
  assert.equal(slashMenuView(focused, '/s', false, 2).open, false)
  assert.equal(slashMenuView(focused, 'hello', true, 2).open, false)
  assert.deepEqual(slashMenuView(focused, '/s', true, 2), { open: true, query: 's', activeIndex: 0 })
  assert.deepEqual(slashMenuView(focused, '/x', true, 0), { open: true, query: 'x', activeIndex: -1 })
  assert.equal(slashMenuView(slashMenuReducer(focused, { type: 'blur' }), '/s', true, 2).open, false)
})

test('arrow keys move the active option with wrapping and typing resets it', () => {
  let state: SlashMenuState = focused
  const press = (name: string, count = 3, draft = '/') => {
    const view = slashMenuView(state, draft, true, count)
    const outcome = slashMenuKey(view, count, draft, key(name))
    assert.equal(outcome.handled, true)
    if (outcome.handled && outcome.action) state = slashMenuReducer(state, outcome.action)
    return outcome
  }
  press('ArrowDown'); assert.equal(slashMenuView(state, '/', true, 3).activeIndex, 1)
  press('ArrowDown'); press('ArrowDown'); assert.equal(slashMenuView(state, '/', true, 3).activeIndex, 0)
  press('ArrowUp'); assert.equal(slashMenuView(state, '/', true, 3).activeIndex, 2)
  // A narrower match list clamps; a different query starts at its first match.
  assert.equal(slashMenuView(state, '/', true, 2).activeIndex, 1)
  assert.equal(slashMenuView(state, '/s', true, 3).activeIndex, 0)
})

test('Enter and Tab complete the active option; Escape dismisses until the draft changes', () => {
  let state = slashMenuReducer(focused, { type: 'activate', query: 's', index: 1 })
  const view = slashMenuView(state, '/s', true, 2)
  assert.deepEqual(slashMenuKey(view, 2, '/s', key('Enter')), { handled: true, action: null, complete: 1 })
  assert.deepEqual(slashMenuKey(view, 2, '/s', key('Tab')), { handled: true, action: null, complete: 1 })
  const escape = slashMenuKey(view, 2, '/s', key('Escape'))
  assert.ok(escape.handled && escape.action)
  state = slashMenuReducer(state, escape.action)
  assert.equal(slashMenuView(state, '/s', true, 2).open, false)
  assert.equal(slashMenuView(state, '/st', true, 1).open, true)
})

test('menu keys never consume composition, modifiers, Shift+Enter or keys without options', () => {
  const view = slashMenuView(focused, '/s', true, 2)
  assert.deepEqual(slashMenuKey(view, 2, '/s', key('Enter', { composing: true })), { handled: false })
  assert.deepEqual(slashMenuKey(view, 2, '/s', key('ArrowDown', { composing: true })), { handled: false })
  assert.deepEqual(slashMenuKey(view, 2, '/s', key('Escape', { composing: true })), { handled: false })
  assert.deepEqual(slashMenuKey(view, 2, '/s', key('Enter', { shiftKey: true })), { handled: false })
  assert.deepEqual(slashMenuKey(view, 2, '/s', key('Tab', { shiftKey: true })), { handled: false })
  assert.deepEqual(slashMenuKey(view, 2, '/s', key('Enter', { modified: true })), { handled: false })
  assert.deepEqual(slashMenuKey(view, 2, '/s', key('a')), { handled: false })
  const empty = slashMenuView(focused, '/x', true, 0)
  assert.deepEqual(slashMenuKey(empty, 0, '/x', key('Enter')), { handled: false })
  assert.deepEqual(slashMenuKey(empty, 0, '/x', key('Tab')), { handled: false })
  assert.deepEqual(slashMenuKey(empty, 0, '/x', key('ArrowDown')), { handled: false })
  assert.equal(slashMenuKey(empty, 0, '/x', key('Escape')).handled, true)
  const closed = slashMenuView(initialSlashMenuState, '/s', true, 2)
  assert.deepEqual(slashMenuKey(closed, 2, '/s', key('Enter')), { handled: false })
})

test('decodes a valid command listing with diagnostics', () => {
  assert.deepEqual(listing.commands[1], { name: 'stop', description: 'Run stop', argumentHint: null, source: 'builtin', kind: 'control', aliases: ['cancel'], path: null, mcp: null })
  assert.deepEqual(listing.diagnostics, listingBody.diagnostics)
})

test('rejects malformed command listings', () => {
  const variants: unknown[] = [null, [], {}, { commands: [] }, { diagnostics: [] }]
  for (const change of [{ name: 'Model' }, { name: '' }, { description: null }, { argumentHint: 3 }, { source: 'remote' },
    { kind: 'macro' }, { aliases: 'cancel' }, { aliases: ['Bad'] }, { path: 1 }, { mcp: undefined }])
    variants.push({ ...listingBody, commands: [command('model', change)] })
  variants.push({ ...listingBody, commands: [command('stop'), command('stop')] })
  variants.push({ ...listingBody, commands: [command('stop', { aliases: ['cancel'] }), command('cancel')] })
  for (const change of [{ severity: 'fatal' }, { message: ' ' }, { path: 5 }, { source: 'remote' }, { name: 3 }])
    variants.push({ ...listingBody, diagnostics: [{ ...listingBody.diagnostics[0], ...change }] })
  for (const variant of variants) assert.throws(() => decodeCommandListing(variant), JSON.stringify(variant))
})

const mcpPrompt = { serverId: '10000000-0000-4000-8000-000000000201', serverName: 'github', prompt: 'review_pr',
  arguments: [{ name: 'repo', title: null, description: null, required: true }, { name: 'focus', title: null, description: null, required: false }], completions: true }
const mcpCommand = (extra: Record<string, unknown> = {}) => command('github-review', { source: 'mcp', kind: 'turn', description: 'github: Review a pull request',
  argumentHint: 'repo=<…> [focus=<…>]', mcp: mcpPrompt, ...extra })

test('MCP prompt commands carry their server prompt, exactly for source mcp', () => {
  const decoded = decodeCommandListing({ commands: [command('new'), mcpCommand()], diagnostics: [
    { source: 'mcp', path: null, name: 'github-triage', severity: 'warning', message: 'The prompt triage collides with /github-triage.' }] })
  assert.deepEqual(decoded.commands[1]!.mcp, mcpPrompt)
  assert.equal(decoded.diagnostics[0]!.source, 'mcp')
  assert.equal(findSlashCommand(decoded, 'github-review')?.mcp?.prompt, 'review_pr')
  for (const change of [{ mcp: null }, { mcp: undefined }, { kind: 'control' }, { aliases: ['gr'] }, { path: '.harness/commands/x.md' },
    { mcp: { ...mcpPrompt, serverName: 'Git Hub' } }, { mcp: { ...mcpPrompt, arguments: [{ name: 'a b', title: null, description: null, required: true }] } },
    { mcp: { ...mcpPrompt, completions: 'yes' } }])
    assert.throws(() => decodeCommandListing({ commands: [mcpCommand(change)], diagnostics: [] }), /invalid data/, JSON.stringify(change))
  // Only an mcp command has MCP metadata.
  assert.throws(() => decodeCommandListing({ commands: [command('review', { mcp: mcpPrompt })], diagnostics: [] }), /invalid data/)
})

const reply = { command: 'status', outcome: 'reply', disposition: 'command_status', tone: 'info',
  message: 'Harness status\nConversation: Chat', conversation: null, turn: null }

test('decodes reply, turn and conversation command results', () => {
  assert.deepEqual(decodeCommandResult(reply), reply)
  assert.deepEqual(commandResultNotice('conversation-1', decodeCommandResult(reply)),
    { conversationId: 'conversation-1', tone: 'info', text: 'Harness status\nConversation: Chat', pending: false })
  const selected = decodeCommandResult({ ...reply, command: 'model', disposition: 'command_model_changed', tone: 'success', conversation })
  assert.deepEqual(selected.conversation, { ...conversation, channelChatter: false, branchedFrom: null })
  const turn = { message: { id: 'message-1' }, run: { id: 'run-1' } }
  const admitted = decodeCommandResult({ command: 'init', outcome: 'turn', disposition: 'command_turn_admitted', tone: 'info', message: null, conversation: null, turn })
  assert.equal(admitted.turn, turn)
  assert.equal(commandResultNotice('conversation-1', admitted), null)
  const created = decodeCommandResult({ command: 'new', outcome: 'conversation', disposition: 'command_conversation_created', tone: 'success',
    message: null, conversation: { ...conversation, id: 'conversation-2' }, turn: null })
  assert.equal(created.conversation?.id, 'conversation-2')
})

test('a /btw answer becomes a side answer under its question; other replies stay status lines', () => {
  const answered = decodeCommandResult({ ...reply, command: 'btw', disposition: 'side_answer', message: 'It is **42**.' })
  assert.deepEqual(commandResultNotice('conversation-1', answered, { name: 'btw', arguments: ' what is the answer? ' }),
    { conversationId: 'conversation-1', tone: 'info', text: 'It is **42**.', pending: false, sideQuestion: 'what is the answer?' })
  const refused = decodeCommandResult({ ...reply, command: 'btw', disposition: 'side_question_busy', tone: 'warning',
    message: 'The conversation is working on a turn.' })
  assert.equal(commandResultNotice('conversation-1', refused, { name: 'btw', arguments: 'why?' })?.sideQuestion, undefined)
  assert.equal(commandResultNotice('conversation-1', decodeCommandResult(reply), { name: 'status', arguments: null })?.sideQuestion,
    undefined)
})

test('rejects malformed command results', () => {
  for (const change of [{ outcome: 'other' }, { command: 'Status' }, { tone: 'loud' }, { disposition: '' }, { message: null },
    { message: ' ' }, { turn: {} }, { turn: undefined }, { conversation: { id: 'x' } }, { conversation: undefined },
    { outcome: 'turn', turn: null }, { outcome: 'conversation' }])
    assert.throws(() => decodeCommandResult({ ...reply, ...change }), JSON.stringify(change))
  for (const value of [null, [], 'reply']) assert.throws(() => decodeCommandResult(value))
})

test('the catalog keeps only the most recently requested successful listing', async () => {
  const pending: Array<{ path: string; resolve(value: unknown): void; reject(reason: Error): void }> = []
  const request = ((path: string) => new Promise((resolve, reject) => pending.push({ path, resolve, reject }))) as never
  const catalog = createCommandCatalog(request)
  const first = catalog.load('a')
  const second = catalog.load('a')
  const other = catalog.load('b')
  assert.deepEqual(pending.map((item) => item.path), ['/api/commands?conversation_id=a', '/api/commands?conversation_id=a', '/api/commands?conversation_id=b'])
  pending[1]!.resolve(structuredClone(listingBody))
  await second
  assert.equal(catalog.latest('a')?.commands.length, 6)
  assert.equal(catalog.latest('b'), null)
  pending[0]!.resolve({ commands: [], diagnostics: [] })
  assert.equal((await first).commands.length, 0)
  assert.equal(catalog.latest('a')?.commands.length, 6, 'an older response never replaces a newer one')
  pending[2]!.resolve({ commands: [command('help')], diagnostics: [] })
  await other
  assert.equal(catalog.latest('a'), null)
  assert.equal(catalog.latest('b')?.commands[0]?.name, 'help')
  const failed = catalog.load('b')
  pending[3]!.reject(new Error('offline'))
  await assert.rejects(failed, /offline/)
  assert.equal(catalog.latest('b')?.commands[0]?.name, 'help', 'a failed read keeps the last listing')
  const malformed = catalog.load('b')
  pending[4]!.resolve({ commands: 'none' })
  await assert.rejects(malformed, /invalid/)
})

test('Enter runs a command whose name or alias is typed in full; Tab still completes it', async () => {
  const { slashCommandIsTyped, commandExecutionRequest } = await import('./slashCommands.ts')
  const stop = { name: 'stop', description: 'Stop', argumentHint: null, source: 'builtin' as const, kind: 'control' as const, aliases: ['cancel'], path: null, mcp: null }
  assert.equal(slashCommandIsTyped(stop, 'stop'), true)
  assert.equal(slashCommandIsTyped(stop, 'cancel'), true)
  assert.equal(slashCommandIsTyped(stop, 'sto'), false)
  assert.equal(slashCommandIsTyped(undefined, 'stop'), false)
  const view = slashMenuView(focused, '/stop', true, 2)
  assert.deepEqual(slashMenuKey(view, 2, '/stop', key('Enter'), true), { handled: false })
  assert.deepEqual(slashMenuKey(view, 2, '/stop', key('Tab'), true), { handled: true, action: null, complete: 0 })
  // A prefix, or another option made active with the arrows, is completed first.
  assert.deepEqual(slashMenuKey(view, 2, '/stop', key('Enter'), false), { handled: true, action: null, complete: 0 })
  // A turn command continues the context chosen in the composer.
  assert.deepEqual(commandExecutionRequest({ name: 'init', arguments: null }, 'r1'), { name: 'init', arguments: null, requestId: 'r1' })
  assert.deepEqual(commandExecutionRequest({ name: 'init', arguments: null }, 'r1', 'run-9'), { name: 'init', arguments: null, requestId: 'r1', resumeRunId: 'run-9' })
})
