import assert from 'node:assert/strict'
import test from 'node:test'
import { isConversationState } from './appState.ts'
import { workingActivity, type ProviderProgress } from './providerTelemetry.ts'
import {
  MAX_LISTED_SUBAGENTS, childRunStatus, decodeLinkedSubagents, isActiveSubagent, isLiveSubagent, isSubagentList, isWorkingSubagent, teamBudgetLabel, isSubagentTool, mainStatus,
  subagentBranchLabel, subagentConversationTitle, subagentCounts, subagentEndReason, subagentReportIds, subagentStatusDescription, subagentStatusLabel, subagentTree, tokenCountLabel, type Subagent,
} from './subagents.ts'
import { decodeSubagentSettings, subagentSettingsError } from './subagentSettings.ts'
import {
  MAX_KEPT_TEAM_MESSAGES, decodeTeamMessagePage, teamMessagesPath, withNewestPage, withOlderPage, type TeamMessage, teamMessageTime,
} from './teamMessages.ts'

const parent = 'conversation-a'
const subagent = (overrides: Partial<Subagent> = {}): Subagent => ({
  id: 'task-1', conversationId: 'child-1', handle: 'parser-audit-1', title: 'Parser audit', status: 'running',
  createdAt: '2026-10-26T09:00:00.000000Z', startedAt: '2026-10-26T09:00:01Z', completedAt: null, retiresAt: null,
  promptTokens: 12_000, completionTokens: 900, outputTokensPerSecond: 42.25, error: null, parentHandle: null, depth: 1, waitingFor: null,
  ...overrides,
})
/** The server's marker of the Team tab's newest page: the newest message's time and id, and the retired member count. */
const teamMessagesVersion = '1794826800000000:10000000-0000-4000-8000-000000000001:0'

/** A member numbered n, created n minutes after 09:00 (a later one is newer). */
const member = (n: number, overrides: Partial<Subagent> = {}): Subagent => subagent({ id: `task-${n}`, conversationId: `child-${n}`,
  handle: `member-${n}`, createdAt: `2026-10-26T09:${String(n).padStart(2, '0')}:00Z`, ...overrides })

test('the snapshot subagent list decodes its bounded, newest-first contract', () => {
  const list = { items: [subagent({ id: 'task-2', conversationId: 'child-2', handle: 'tests-2', createdAt: '2026-10-26T09:01:00Z',
    status: 'queued', startedAt: null, outputTokensPerSecond: null }), subagent()], truncated: false, teamMessagesVersion }
  assert.equal(isSubagentList(list, parent), true)
  for (const status of ['queued', 'running', 'waiting', 'finished', 'failed', 'cancelled'] as const)
    assert.equal(isSubagentList({ items: [subagent({ status, waitingFor: status === 'waiting' ? 'reply' : null })], truncated: true, teamMessagesVersion }, parent), true, status)

  const rejects = (value: unknown, reason: string) => assert.equal(isSubagentList(value, parent), false, reason)
  rejects({ items: [], truncated: false, teamMessagesVersion }, 'an empty list is omitted, not sent')
  assert.equal(isSubagentList({ ...list, mainStopped: true }, parent), true)
  rejects({ ...list, mainStopped: 'yes' }, 'whether Main was stopped is yes or no')
  rejects({ items: [subagent()] }, 'truncated is required')
  rejects({ items: [subagent()], truncated: false }, 'the team messages version is required')
  rejects({ items: [subagent()], truncated: false, teamMessagesVersion: '' }, 'an empty version')
  rejects({ items: [subagent()], truncated: false, teamMessagesVersion: 'x'.repeat(101) }, 'a version above its bound')
  rejects({ items: [subagent()], truncated: false, teamMessagesVersion: 1 }, 'a version that is not text')
  rejects({ items: Array.from({ length: MAX_LISTED_SUBAGENTS + 1 }, (_, index) =>
    subagent({ id: `task-${index}`, conversationId: `child-${index}`, handle: `part-${index}` })), truncated: true, teamMessagesVersion }, 'more than the server bound')
  rejects({ items: [subagent(), subagent({ conversationId: 'child-2', handle: 'tests-2' })], truncated: false, teamMessagesVersion }, 'duplicate member')
  rejects({ items: [subagent(), subagent({ id: 'task-2', handle: 'tests-2' })], truncated: false, teamMessagesVersion }, 'duplicate child conversation')
  rejects({ items: [subagent(), subagent({ id: 'task-2', conversationId: 'child-2' })], truncated: false, teamMessagesVersion }, 'duplicate handle')
  rejects({ items: [subagent({ handle: 'Parser audit' })], truncated: false, teamMessagesVersion }, 'not a handle')
  rejects({ items: [subagent({ status: 'retired' })], truncated: false, teamMessagesVersion }, 'retired members leave the list')
  rejects({ items: [subagent({ promptTokens: -1 })], truncated: false, teamMessagesVersion }, 'negative tokens')
  rejects({ items: [subagent({ retiresAt: 'soon' })], truncated: false, teamMessagesVersion }, 'invalid retirement time')
  rejects({ items: [subagent({ conversationId: parent })], truncated: false, teamMessagesVersion }, 'a child is never its own parent')
  rejects({ items: [subagent({ createdAt: '2026-10-26T08:00:00Z' }), subagent({ id: 'task-2', conversationId: 'child-2', handle: 'tests-2' })],
    truncated: false, teamMessagesVersion }, 'oldest first')
  rejects({ items: [subagent({ status: 'blocked' as Subagent['status'] })], truncated: false, teamMessagesVersion }, 'unknown status')
  rejects({ items: [subagent({ title: '' })], truncated: false, teamMessagesVersion }, 'empty title')
  rejects({ items: [subagent({ title: 'x'.repeat(101) })], truncated: false, teamMessagesVersion }, 'title above its column bound')
  // The bound is in Unicode characters: 100 astral characters are 200 UTF-16 units and still valid.
  assert.equal(isSubagentList({ items: [subagent({ title: '\u{1F50E}'.repeat(100) })], truncated: false, teamMessagesVersion }, parent), true)
  rejects({ items: [subagent({ title: '\u{1F50E}'.repeat(101) })], truncated: false, teamMessagesVersion }, 'astral title above its column bound')
  rejects({ items: [subagent({ outputTokensPerSecond: -1 })], truncated: false, teamMessagesVersion }, 'negative rate')
  rejects({ items: [subagent({ outputTokensPerSecond: Number.NaN })], truncated: false, teamMessagesVersion }, 'non-finite rate')
  rejects({ items: [subagent({ error: 'e'.repeat(501) })], truncated: false, teamMessagesVersion }, 'error above its bound')
  rejects({ items: [subagent({ startedAt: 'later' })], truncated: false, teamMessagesVersion }, 'invalid timestamp')
})

test('team members carry their parent, depth and what a waiting one waits for', () => {
  const accepts = (items: Subagent[], reason: string) => assert.equal(isSubagentList({ items, truncated: false, teamMessagesVersion }, parent), true, reason)
  const rejects = (items: unknown[], reason: string) => assert.equal(isSubagentList({ items, truncated: false, teamMessagesVersion }, parent), false, reason)
  accepts([member(3, { parentHandle: 'member-2', depth: 3 }), member(2, { parentHandle: 'member-1', depth: 2 }), member(1)], 'a chain to depth 3')
  accepts([member(4, { parentHandle: 'member-3', depth: 4 })], 'an orphan whose parent is not listed, at the deepest level')
  accepts([member(1, { status: 'waiting', waitingFor: 'reply' })], 'waiting for a reply')
  accepts([member(1, { status: 'waiting', waitingFor: 'children' })], 'waiting for its subagents')
  accepts([member(1, { status: 'waiting', waitingFor: 'command' })], 'waiting for its command')
  rejects([member(1, { depth: 0 })], 'depth below 1')
  rejects([member(1, { depth: 5, parentHandle: 'member-9' })], 'depth above 4')
  rejects([member(1, { depth: 1.5 })], 'fractional depth')
  rejects([member(1, { depth: '1' as unknown as number })], 'depth as text')
  rejects([member(1, { parentHandle: 'member-9' })], 'depth 1 is created by Main')
  rejects([member(1, { depth: 2 })], 'a nested member names its parent')
  rejects([member(1, { depth: 2, parentHandle: 'Member 9' })], 'parent not a handle')
  rejects([member(1, { depth: 2, parentHandle: 'member-1' })], 'its own parent')
  rejects([member(2, { depth: 3, parentHandle: 'member-1' }), member(1)], 'a listed parent is one level up')
  rejects([member(1, { status: 'waiting' })], 'waiting says what for')
  rejects([member(1, { status: 'running', waitingFor: 'reply' })], 'only a waiting member waits for something')
  rejects([member(1, { status: 'waiting', waitingFor: 'parent' as Subagent['waitingFor'] })], 'unknown waiting reason')
  const { parentHandle: _parent, ...withoutParent } = member(1)
  rejects([withoutParent], 'parentHandle is required')
  // The transcript lookup decodes the same shape.
  assert.throws(() => decodeLinkedSubagents({ items: [member(1, { depth: 2 })] }, parent), /invalid response/)
  assert.equal(decodeLinkedSubagents({ items: [member(2, { depth: 2, parentHandle: 'member-1', status: 'waiting', waitingFor: 'children' })] },
    parent)[0]!.waitingFor, 'children')
})

test('the team tree lists each member under its parent, newest first at each level, orphans at the top', () => {
  // Newest first, as the server lists them: 7 (under 2), 6 (orphan of retired member-5), 4 (under 3), 3 (under 1), 2, 1.
  const items = [member(7, { parentHandle: 'member-2', depth: 2 }), member(6, { parentHandle: 'member-5', depth: 3 }),
    member(4, { parentHandle: 'member-3', depth: 3 }), member(3, { parentHandle: 'member-1', depth: 2 }), member(2), member(1)]
  assert.equal(isSubagentList({ items, truncated: true, teamMessagesVersion }, parent), true)
  assert.deepEqual(subagentTree(items).map(entry => [entry.subagent.handle, entry.level, entry.orphanOf]), [
    ['member-6', 1, 'member-5'], ['member-2', 1, null], ['member-7', 2, null], ['member-1', 1, null], ['member-3', 2, null],
    ['member-4', 3, null]])
  assert.deepEqual(subagentTree([]), [])
})

const TEAM = '1b4e28ba-2fa1-4d3b-a3f5-ef19b5a7633'
const teamMessage = (n: number, overrides: Partial<TeamMessage> = {}): TeamMessage => ({ id: `${TEAM}${n.toString(16)}`, kind: 'message',
  number: null, sender: 'main', senderRetired: false, recipients: ['parser-audit-1'], replyTo: null, body: `Message ${n}`,
  createdAt: `2026-10-26T09:${String(n).padStart(2, '0')}:00.000000Z`, ...overrides })

test('team message pages decode their bounded, oldest-first contract', () => {
  const items = [teamMessage(1, { kind: 'task', recipients: ['parser-audit-1'] }),
    teamMessage(2, { kind: 'post', number: 1, sender: 'parser-audit-1', recipients: [] }),
    teamMessage(3, { kind: 'post', number: 2, sender: 'tests-2', senderRetired: true, recipients: ['parser-audit-1'], replyTo: 1 }),
    teamMessage(4, { kind: 'post', number: 3, sender: 'main', recipients: [], replyTo: 2 }),
    teamMessage(5, { sender: 'tests-2', recipients: ['main', 'parser-audit-1'], body: 'x'.repeat(60_000) })]
  assert.deepEqual(decodeTeamMessagePage({ items, hasMore: true }), { items, hasMore: true })
  assert.deepEqual(decodeTeamMessagePage({ items: [], hasMore: false }), { items: [], hasMore: false })
  // 60,000 characters, what an agent may send whole, is the bound in code points: astral ones count once.
  decodeTeamMessagePage({ items: [teamMessage(1, { body: '\u{1F50E}'.repeat(60_000) })], hasMore: false })
  const rejects = (value: unknown, reason: string) => assert.throws(() => decodeTeamMessagePage(value), /invalid/, reason)
  const page = (...overrides: Partial<TeamMessage>[]) => ({ items: overrides.map((item, index) => teamMessage(index + 1, item)), hasMore: false })
  rejects(null, 'not an object')
  rejects({ items }, 'hasMore is required')
  rejects({ items: null, hasMore: false }, 'items is required')
  rejects({ items: Array.from({ length: 101 }, (_, index) => teamMessage(index + 1, { createdAt: '2026-10-26T09:00:00Z' })), hasMore: true },
    'more than a page')
  rejects(page({ kind: 'post', recipients: [] }), 'a post without a number')
  rejects(page({ kind: 'post', number: 0, recipients: [] }), 'post numbers are positive')
  rejects(page({ kind: 'task', number: 1 }), 'a task with a number')
  rejects(page({ number: 1 }), 'a message with a number')
  rejects(page({ replyTo: 1 }), 'only posts reply')
  rejects(page({ kind: 'post', number: 2, replyTo: 2, recipients: [] }), 'a reply refers to an earlier post')
  rejects(page({ kind: 'post', number: 1, recipients: ['main'] }), 'only a reply is pushed')
  rejects(page({ kind: 'post', number: 3, replyTo: 1, recipients: ['main', 'tests-2'] }), 'a reply is pushed to its post’s author only')
  rejects(page({ kind: 'task', recipients: ['main'] }), 'a task creates a member')
  rejects(page({ kind: 'task', recipients: ['a-1', 'b-2'] }), 'a task creates one member')
  rejects(page({ recipients: [] }), 'a message has recipients')
  rejects(page({ recipients: ['a-1', 'a-1'] }), 'duplicate recipient')
  rejects(page({ sender: 'Parser audit' }), 'sender not a handle')
  rejects(page({ sender: 'MAIN' }), 'main is lowercase')
  rejects(page({ recipients: ['parser-audit'] }), 'recipient not a handle')
  rejects(page({ senderRetired: true }), 'main never retires')
  rejects(page({ body: '' }), 'empty body')
  rejects(page({ body: 'x'.repeat(60_001) }), 'body above its bound')
  rejects(page({ kind: 'note' as TeamMessage['kind'] }), 'unknown kind')
  rejects(page({ id: 'message-1' }), 'id not a UUID')
  rejects(page({ createdAt: 'yesterday' }), 'invalid timestamp')
  rejects({ items: [teamMessage(1), teamMessage(1)], hasMore: false }, 'duplicate message')
  rejects({ items: [teamMessage(2), teamMessage(1)], hasMore: false }, 'newest first')
  rejects(page({ kind: 'post', number: 1, recipients: [] }, { kind: 'post', number: 1, recipients: [] }), 'duplicate post number')
  assert.equal(teamMessagesPath('c 1', null), '/api/conversations/c%201/team/messages')
  assert.equal(teamMessagesPath('c', { createdAt: '2026-10-26T09:00:00.000001Z', id: '0b7c6f8e-5d0a-4a4e-9a51-3c1f2e7d9b10' }),
    '/api/conversations/c/team/messages?before=2026-10-26T09%3A00%3A00.000001Z&beforeId=0b7c6f8e-5d0a-4a4e-9a51-3c1f2e7d9b10')
})

test('the held team messages keep loaded older pages while the newest page overlaps them', () => {
  const range = (from: number, to: number) => Array.from({ length: to - from + 1 }, (_, index) => teamMessage(from + index))
  const ids = (value: { items: TeamMessage[] }) => value.items.map(item => item.body)
  const held = withOlderPage({ items: range(11, 20), hasMore: true }, { items: range(1, 10), hasMore: false })
  assert.deepEqual(ids(held), range(1, 20).map(item => item.body))
  assert.equal(held.hasMore, false)
  const advanced = withNewestPage(held, { items: range(15, 24), hasMore: true })
  assert.deepEqual(ids(advanced), range(1, 24).map(item => item.body), 'overlap: the older pages stay')
  assert.equal(advanced.hasMore, false, 'nothing older than the held ones')
  assert.deepEqual(withNewestPage(held, { items: range(40, 49), hasMore: true }), { items: range(40, 49), hasMore: true },
    'a gap: the newest page replaces them')
  assert.deepEqual(withNewestPage(held, { items: range(1, 3), hasMore: false }), { items: range(1, 3), hasMore: false }, 'a complete page')
  assert.deepEqual(withNewestPage(null, { items: range(1, 3), hasMore: true }), { items: range(1, 3), hasMore: true })
  // Bounded: the newest are kept and older ones stay loadable.
  const many = Array.from({ length: MAX_KEPT_TEAM_MESSAGES }, (_, index) => teamMessage(index + 100, { createdAt: '2026-10-26T10:00:00Z' }))
  const bounded = withOlderPage({ items: many, hasMore: true }, { items: range(1, 5), hasMore: false })
  assert.equal(bounded.items.length, MAX_KEPT_TEAM_MESSAGES)
  assert.equal(bounded.items[0], many[0])
  assert.equal(bounded.hasMore, true)
})

test('an isolated member carries its branch and unmerged work; the list labels its merge state', () => {
  const work = { commits: 2, files: 3, insertions: 40, deletions: 5 }
  const branch = 'harness/sub/add-tests-0000/parser-audit-1'
  assert.equal(isSubagentList({ items: [subagent({ branch, branchStatus: 'active', unmerged: work })], truncated: false, teamMessagesVersion }, parent), true)
  assert.equal(isSubagentList({ items: [subagent({ branch: null, branchStatus: null, unmerged: null })], truncated: false, teamMessagesVersion }, parent), true)
  for (const [change, reason] of [[{ branch: 'harness/add-tests' }, 'not a member branch'], [{ branchStatus: 'gone' }, 'unknown branch state'],
    [{ unmerged: { commits: 1, files: -1, insertions: 0, deletions: 0 } }, 'negative count']] as const)
    assert.equal(isSubagentList({ items: [subagent({ branch, ...change } as Partial<Subagent>)], truncated: false, teamMessagesVersion }, parent), false, reason)
  assert.equal(subagentBranchLabel(subagent()), null)
  assert.equal(subagentBranchLabel(subagent({ branch, branchStatus: 'active', unmerged: work })), '3 files unmerged')
  assert.equal(subagentBranchLabel(subagent({ branch, branchStatus: 'active', unmerged: { ...work, files: 1 } })), '1 file unmerged')
  assert.equal(subagentBranchLabel(subagent({ branch, branchStatus: 'active', unmerged: null })), 'nothing to merge')
  assert.equal(subagentBranchLabel(subagent({ branch, branchStatus: 'parked', unmerged: work })), 'branch parked')
})

test('conversation snapshots accept an optional valid subagents section only', () => {
  const state = { conversationId: parent, agentId: 'agent-a', messages: [], reasoningMessages: [], runs: [], toolExecutions: [],
    execJobs: [], interactiveSessions: [], compactions: [], taskLedger: null }
  assert.equal(isConversationState(state, parent), true)
  assert.equal(isConversationState({ ...state, subagents: { items: [subagent()], truncated: false, teamMessagesVersion } }, parent), true)
  assert.equal(isConversationState({ ...state, subagents: { items: [subagent({ conversationId: parent })], truncated: false, teamMessagesVersion } }, parent), false)
  assert.equal(isConversationState({ ...state, subagents: null }, parent), false)
})

test('Main reports its own run, waits while children work, and is idle before any run', () => {
  const run = (status: 'queued' | 'running' | 'succeeded' | 'failed' | 'cancelled') => ({ status })
  assert.equal(mainStatus(null, null, []), 'idle')
  assert.equal(mainStatus(run('running'), run('running'), [subagent()]), 'running')
  assert.equal(mainStatus(run('queued'), run('queued'), []), 'queued')
  assert.equal(mainStatus(run('succeeded'), null, [subagent({ status: 'queued' })]), 'waiting')
  assert.equal(mainStatus(run('succeeded'), null, [subagent({ status: 'finished' })]), 'finished')
  assert.equal(mainStatus(run('failed'), null, [subagent({ status: 'waiting' })]), 'failed')
  assert.equal(mainStatus(run('cancelled'), null, []), 'cancelled')
  // Stopped, it waits for nobody: no report of a subagent that goes on resumes it.
  assert.equal(mainStatus(run('cancelled'), null, [subagent()], true), 'cancelled')
  assert.equal(mainStatus(run('succeeded'), null, [subagent()], true), 'finished')
  assert.equal(mainStatus(run('running'), run('running'), [subagent()], false), 'running')
  // One that was stopped is 'running' until its command has ended, and is at work no more.
  assert.deepEqual([subagent(), subagent({ status: 'running', error: 'Stopped by the user.' }), subagent({ status: 'queued', error: 'Provider returned HTTP 500.' }),
    subagent({ status: 'waiting' }), subagent({ status: 'cancelled' })].map(isWorkingSubagent), [true, false, true, true, false])
  assert.equal(isActiveSubagent('waiting'), false)
  assert.equal(isActiveSubagent('queued'), true)
})

test('a waiting member is live (the server\'s active states), though Main does not wait for it', () => {
  for (const status of ['queued', 'running', 'waiting'] as const) assert.equal(isLiveSubagent(status), true, status)
  for (const status of ['finished', 'failed', 'cancelled', 'retired', 'idle'] as const) assert.equal(isLiveSubagent(status), false, status)
})

test('the closed list counts the members that work, wait, are done or were stopped; a failure has its own button there', () => {
  const texts = (...statuses: Subagent['status'][]) => subagentCounts(statuses.map(status => ({ status }))).map(({ text }) => text)
  assert.deepEqual(texts('running', 'queued', 'waiting', 'finished', 'retired', 'cancelled', 'failed'), ['1 working', '2 waiting', '2 done', '1 stopped'])
  assert.deepEqual(texts('finished'), ['1 done'], 'a state that nobody is in is left out')
  assert.deepEqual(texts('failed'), [])
  assert.deepEqual(texts(), [])
})

test('entries label status and explain waiting', () => {
  assert.equal(subagentStatusLabel('finished'), 'Finished')
  assert.equal(subagentStatusLabel('retired'), 'Retired')
  assert.equal(subagentStatusLabel('idle'), 'Idle')
  assert.match(subagentStatusDescription('waiting', null)!, /subagent reports/)
  assert.equal(subagentStatusDescription('waiting', { parentHandle: null, waitingFor: 'reply' }),
    'Asked the main conversation a question and waits for its reply.')
  assert.equal(subagentStatusDescription('waiting', { parentHandle: 'parser-audit-1', waitingFor: 'reply' }),
    'Asked parser-audit-1 a question and waits for its reply.')
  assert.equal(subagentStatusDescription('waiting', { parentHandle: 'parser-audit-1', waitingFor: 'children' }),
    'Waits for the reports of its own subagents.')
  assert.equal(subagentStatusDescription('waiting', { parentHandle: 'parser-audit-1', waitingFor: 'command' }),
    'Waits for a command that runs in the background.')
  assert.match(subagentStatusDescription('waiting', 'unknown')!, /reply .* for its own subagents.* or for a command/)
  assert.equal(tokenCountLabel(950), '950')
  assert.equal(tokenCountLabel(12_340), '12.3k')
  assert.equal(tokenCountLabel(1_250_000), '1.25M')
  assert.equal(subagentStatusDescription('running', null), undefined)
})

test('the live tail activity text is shown only when nothing more specific is', () => {
  const progress: ProviderProgress = { conversationId: parent, runId: 'run-1', sequence: 1, reset: false, phase: 'input_processing',
    totalInputTokens: 100, cachedInputTokens: 0, processedInputTokens: 50, elapsedMilliseconds: 0 }
  const running = { id: 'run-1', status: 'running' as const }
  const activity = (more: Partial<Parameters<typeof workingActivity>[0]>) => workingActivity({ activeRun: running, shownElsewhere: false,
    thinking: false, callsWritten: 0, toolsRunning: 0, waitsForSubagents: false, providerProgress: null, ...more })
  assert.equal(activity({ activeRun: null }), null)
  assert.equal(activity({ activeRun: { ...running, status: 'queued' } })!.text, 'Waiting to start…')
  assert.equal(activity({ shownElsewhere: true }), null)
  const reading = activity({ providerProgress: progress })!
  assert.match(reading.text, /^Processing input · 50 \/ 100 tokens/)
  assert.equal(reading.scene, 'reading')
  assert.equal(activity({ providerProgress: { ...progress, runId: 'run-0' } })!.text, 'Waiting for provider output…')
  // What is known to go on now names the scene: a call being written, tools at work, thinking, subagents that report later.
  assert.deepEqual(activity({ thinking: true, callsWritten: 2, toolsRunning: 1 }), { scene: 'writing', text: 'Writing 2 tool calls…' })
  assert.deepEqual(activity({ thinking: true, toolsRunning: 1 }), { scene: 'tool', text: 'Running a tool…' })
  assert.deepEqual(activity({ thinking: true }), { scene: 'thinking', text: 'Thinking…' })
  assert.equal(activity({ activeRun: null, waitsForSubagents: true })!.scene, 'team')
})

test('transcript links: the lookup decodes any number of members, retired ones too; reports name their handles', () => {
  assert.deepEqual(decodeLinkedSubagents({ items: [] }, parent), [])
  assert.deepEqual(decodeLinkedSubagents({ items: [subagent({ status: 'retired', completedAt: '2026-10-26T09:05:00Z' })] }, parent).map(item => item.id), ['task-1'])
  for (const invalid of [null, { items: null }, { items: [subagent({ conversationId: parent })] }, { items: [subagent(), subagent()] },
    { items: [subagent(), subagent({ id: 'task-2', handle: 'tests-2' })] }])
    assert.throws(() => decodeLinkedSubagents(invalid, parent), /invalid response/)
  const first = '1b4e28ba-2fa1-4d3b-a3f5-ef19b5a7633b', second = '6ec0bd7f-11c0-43da-975e-2a8ad9ebae0b'
  const report = (id: string) => `[Harness subagent result]\nSubagent: ${id}\nStatus: succeeded\n\nDone.`
  assert.deepEqual(subagentReportIds(report(first)), [first])
  assert.deepEqual(subagentReportIds(`${report(first)}\n\n${report(second.toUpperCase())}\n${report(first)}`), [first, second])
  assert.deepEqual(subagentReportIds('Subagent: ' + first), [], 'only the Harness report header names a delegation')
  assert.deepEqual(subagentReportIds(`${report('parser-audit-2')}\n\n${report('tests-12')}`), ['parser-audit-2', 'tests-12'])
  assert.deepEqual(subagentReportIds(report('Not a handle')), [])
  assert.equal(isSubagentTool('subagent_wait'), true)
  assert.equal(isSubagentTool('subagent'), true)
  assert.equal(isSubagentTool('team'), true)
  assert.equal(isSubagentTool('exec'), false)
  assert.equal(isSubagentTool(null), false)
})

test('a child shown outside the list takes its title from its conversation and its status from its run', () => {
  assert.equal(subagentConversationTitle('[Subagent] Parser audit'), 'Parser audit')
  assert.equal(subagentConversationTitle('Renamed'), 'Renamed')
  assert.equal(childRunStatus(null), null)
  assert.equal(childRunStatus({ id: 'r', status: 'running' }), 'running')
  assert.equal(childRunStatus({ id: 'r', status: 'succeeded' }), 'finished')
  assert.equal(childRunStatus({ id: 'r', status: 'cancelled' }), 'cancelled')
})

test('subagent settings decode their bounded limits and validate a draft', () => {
  const settings = { activeChildrenPerAgent: 4, creationsPerRun: 32, activationMinutes: 60, retirementMinutes: 60, waitTimeoutMinutes: 60,
    maxDepth: 1, activeMembersPerTeam: 8, messagesPerTurn: 200, messagesPerActivation: 20, teamTokenBudget: 0, revision: 3 }
  assert.deepEqual(decodeSubagentSettings(settings), settings)
  const automatic = { ...settings, activeChildrenPerAgent: 0, activeMembersPerTeam: 0 }
  assert.deepEqual(decodeSubagentSettings(automatic), automatic)
  for (const teamTokenBudget of [50_000, 1_234_567, 50_000_000])
    assert.equal(decodeSubagentSettings({ ...settings, teamTokenBudget }).teamTokenBudget, teamTokenBudget)
  for (const invalid of [null, { ...settings, revision: -1 }, { ...settings, activeChildrenPerAgent: 65 }, { ...settings, activeChildrenPerAgent: -1 }, { ...settings, retirementMinutes: 4 },
    { ...settings, creationsPerRun: 1.5 }, { ...settings, waitTimeoutMinutes: '60' }, { ...settings, maxDepth: 0 }, { ...settings, maxDepth: 5 },
    { ...settings, activeMembersPerTeam: 65 }, { ...settings, messagesPerTurn: 9 }, { ...settings, messagesPerTurn: 2001 },
    { ...settings, messagesPerActivation: 0 }, { ...settings, messagesPerActivation: 201 }, { ...settings, teamTokenBudget: 1 },
    { ...settings, teamTokenBudget: 49_999 }, { ...settings, teamTokenBudget: 50_000_001 }, { ...settings, teamTokenBudget: -1 },
    { ...settings, maxDepth: undefined }])
    assert.throws(() => decodeSubagentSettings(invalid), /invalid/, JSON.stringify(invalid))
  const draft = { activeChildrenPerAgent: '4', creationsPerRun: '32', activationMinutes: '60', retirementMinutes: '60', waitTimeoutMinutes: '60',
    maxDepth: '1', activeMembersPerTeam: '8', messagesPerTurn: '200', messagesPerActivation: '20', teamTokenBudget: '0' }
  assert.equal(subagentSettingsError(draft), null)
  assert.equal(subagentSettingsError({ ...draft, teamTokenBudget: '50000' }), null)
  assert.equal(subagentSettingsError({ ...draft, teamTokenBudget: '50000000' }), null)
  assert.match(subagentSettingsError({ ...draft, activationMinutes: '241' })!, /Activation time limit .* 5 to 240/)
  assert.match(subagentSettingsError({ ...draft, activeChildrenPerAgent: '' })!, /Active subagents/)
  assert.equal(subagentSettingsError({ ...draft, activeChildrenPerAgent: '0', activeMembersPerTeam: '64' }), null)
  assert.match(subagentSettingsError({ ...draft, activeChildrenPerAgent: '65' })!, /Active subagents .* 0 \(automatic\) or from 1 to 64/)
  assert.equal(subagentSettingsError({ ...draft, maxDepth: '5' }), 'Maximum nesting depth must be a whole number from 1 to 4.')
  assert.match(subagentSettingsError({ ...draft, messagesPerTurn: '9' })!, /Team messages per user turn .* 10 to 2000/)
  for (const teamTokenBudget of ['1', '49999', '50000001', '-1', '1e5', ''])
    assert.equal(subagentSettingsError({ ...draft, teamTokenBudget }),
      'Team token budget per turn must be a whole number 0 (unlimited) or from 50,000 to 50,000,000.', teamTokenBudget)
})

test('a team message shows its time, and its date too when it is from another day', () => {
  const now = new Date('2026-11-11T18:00:00Z')
  assert.equal(teamMessageTime('2026-11-11T16:05:00Z', now, 'en-US', 'America/Phoenix'), '09:05 AM')
  assert.equal(teamMessageTime('2026-11-10T16:05:00Z', now, 'en-US', 'America/Phoenix'), 'Nov 10, 09:05 AM')
  // The day is the viewer's: 05:30 UTC on the 11th is still the 10th in Phoenix.
  assert.equal(teamMessageTime('2026-11-11T05:30:00Z', now, 'en-US', 'America/Phoenix'), 'Nov 10, 10:30 PM')
  assert.equal(teamMessageTime('2026-11-11T05:30:00Z', now, 'en-US', 'UTC'), '05:30 AM')
})

test('the team list carries the turn\'s token use against a set budget, and says when it is used up', () => {
  const parent = '10000000-0000-4000-8000-0000000000aa'
  const list = (teamTokens?: unknown) => ({ items: [subagent()], truncated: false, teamMessagesVersion: '1:a:0', ...(teamTokens === undefined ? {} : { teamTokens }) })
  assert.equal(isSubagentList(list(), parent), true)
  assert.equal(isSubagentList(list(null), parent), true)
  assert.equal(isSubagentList(list({ used: 49_000, budget: 50_000 }), parent), true)
  for (const bad of [{ used: -1, budget: 50_000 }, { used: 1, budget: 0 }, { used: 1 }, 'x'])
    assert.equal(isSubagentList(list(bad), parent), false, JSON.stringify(bad))
  assert.deepEqual(teamBudgetLabel({ used: 49_000, budget: 50_000 }), { text: 'turn budget 49k / 50k tok', exhausted: false })
  assert.deepEqual(teamBudgetLabel({ used: 51_200, budget: 50_000 }), { text: 'turn budget 51.2k / 50k tok', exhausted: true })
})

test('an ended member says in a few words why it stopped, when the server gave a known reason', () => {
  const ended = (status: Subagent['status'], error: string | null) => subagentEndReason({ status, error })
  assert.equal(ended('cancelled', 'Stopped by the user.'), 'stopped by you')
  assert.equal(ended('cancelled', "Stopped: the team's token budget for this turn is used up."), 'token budget used up')
  assert.equal(ended('cancelled', 'Subagent activation exceeded its time limit.'), 'time limit')
  assert.equal(ended('cancelled', 'Cancelled by its parent.'), 'by its parent')
  assert.equal(ended('cancelled', 'Parent run failed, was cancelled, or its execution authority was revoked.'), 'its parent stopped')
  assert.equal(ended('failed', 'Provider returned HTTP 500.'), null)
  assert.equal(ended('cancelled', null), null)
  assert.equal(ended('finished', 'Stopped by the user.'), null)
})
