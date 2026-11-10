import assert from 'node:assert/strict'
import test from 'node:test'
import { isConversationState } from './appState.ts'
import { providerActivityText, type ProviderProgress } from './providerTelemetry.ts'
import {
  MAX_LISTED_SUBAGENTS, childRunStatus, decodeLinkedSubagents, isActiveSubagent, isSubagentList, isSubagentTool, mainStatus,
  subagentBranchLabel, subagentConversationTitle, subagentReportIds, subagentStatusDescription, subagentStatusLabel, tokenCountLabel,
  type Subagent,
} from './subagents.ts'
import { decodeSubagentSettings, subagentSettingsError } from './subagentSettings.ts'

const parent = 'conversation-a'
const subagent = (overrides: Partial<Subagent> = {}): Subagent => ({
  id: 'task-1', conversationId: 'child-1', handle: 'parser-audit-1', title: 'Parser audit', status: 'running',
  createdAt: '2026-10-26T09:00:00.000000Z', startedAt: '2026-10-26T09:00:01Z', completedAt: null, retiresAt: null,
  promptTokens: 12_000, completionTokens: 900, outputTokensPerSecond: 42.25, error: null, ...overrides,
})

test('the snapshot subagent list decodes its bounded, newest-first contract', () => {
  const list = { items: [subagent({ id: 'task-2', conversationId: 'child-2', handle: 'tests-2', createdAt: '2026-10-26T09:01:00Z',
    status: 'queued', startedAt: null, outputTokensPerSecond: null }), subagent()], truncated: false }
  assert.equal(isSubagentList(list, parent), true)
  for (const status of ['queued', 'running', 'waiting', 'finished', 'failed', 'cancelled'] as const)
    assert.equal(isSubagentList({ items: [subagent({ status })], truncated: true }, parent), true, status)

  const rejects = (value: unknown, reason: string) => assert.equal(isSubagentList(value, parent), false, reason)
  rejects({ items: [], truncated: false }, 'an empty list is omitted, not sent')
  rejects({ items: [subagent()] }, 'truncated is required')
  rejects({ items: Array.from({ length: MAX_LISTED_SUBAGENTS + 1 }, (_, index) =>
    subagent({ id: `task-${index}`, conversationId: `child-${index}`, handle: `part-${index}` })), truncated: true }, 'more than the server bound')
  rejects({ items: [subagent(), subagent({ conversationId: 'child-2', handle: 'tests-2' })], truncated: false }, 'duplicate member')
  rejects({ items: [subagent(), subagent({ id: 'task-2', handle: 'tests-2' })], truncated: false }, 'duplicate child conversation')
  rejects({ items: [subagent(), subagent({ id: 'task-2', conversationId: 'child-2' })], truncated: false }, 'duplicate handle')
  rejects({ items: [subagent({ handle: 'Parser audit' })], truncated: false }, 'not a handle')
  rejects({ items: [subagent({ status: 'retired' })], truncated: false }, 'retired members leave the list')
  rejects({ items: [subagent({ promptTokens: -1 })], truncated: false }, 'negative tokens')
  rejects({ items: [subagent({ retiresAt: 'soon' })], truncated: false }, 'invalid retirement time')
  rejects({ items: [subagent({ conversationId: parent })], truncated: false }, 'a child is never its own parent')
  rejects({ items: [subagent({ createdAt: '2026-10-26T08:00:00Z' }), subagent({ id: 'task-2', conversationId: 'child-2', handle: 'tests-2' })],
    truncated: false }, 'oldest first')
  rejects({ items: [subagent({ status: 'blocked' as Subagent['status'] })], truncated: false }, 'unknown status')
  rejects({ items: [subagent({ title: '' })], truncated: false }, 'empty title')
  rejects({ items: [subagent({ title: 'x'.repeat(101) })], truncated: false }, 'title above its column bound')
  // The bound is in Unicode characters: 100 astral characters are 200 UTF-16 units and still valid.
  assert.equal(isSubagentList({ items: [subagent({ title: '\u{1F50E}'.repeat(100) })], truncated: false }, parent), true)
  rejects({ items: [subagent({ title: '\u{1F50E}'.repeat(101) })], truncated: false }, 'astral title above its column bound')
  rejects({ items: [subagent({ outputTokensPerSecond: -1 })], truncated: false }, 'negative rate')
  rejects({ items: [subagent({ outputTokensPerSecond: Number.NaN })], truncated: false }, 'non-finite rate')
  rejects({ items: [subagent({ error: 'e'.repeat(501) })], truncated: false }, 'error above its bound')
  rejects({ items: [subagent({ startedAt: 'later' })], truncated: false }, 'invalid timestamp')
})

test('an isolated member carries its branch and unmerged work; the list labels its merge state', () => {
  const work = { commits: 2, files: 3, insertions: 40, deletions: 5 }
  const branch = 'harness/sub/add-tests-0000/parser-audit-1'
  assert.equal(isSubagentList({ items: [subagent({ branch, branchStatus: 'active', unmerged: work })], truncated: false }, parent), true)
  assert.equal(isSubagentList({ items: [subagent({ branch: null, branchStatus: null, unmerged: null })], truncated: false }, parent), true)
  for (const [change, reason] of [[{ branch: 'harness/add-tests' }, 'not a member branch'], [{ branchStatus: 'gone' }, 'unknown branch state'],
    [{ unmerged: { commits: 1, files: -1, insertions: 0, deletions: 0 } }, 'negative count']] as const)
    assert.equal(isSubagentList({ items: [subagent({ branch, ...change } as Partial<Subagent>)], truncated: false }, parent), false, reason)
  assert.equal(subagentBranchLabel(subagent()), null)
  assert.equal(subagentBranchLabel(subagent({ branch, branchStatus: 'active', unmerged: work })), '3 files unmerged')
  assert.equal(subagentBranchLabel(subagent({ branch, branchStatus: 'active', unmerged: { ...work, files: 1 } })), '1 file unmerged')
  assert.equal(subagentBranchLabel(subagent({ branch, branchStatus: 'active', unmerged: null })), 'nothing to merge')
  assert.equal(subagentBranchLabel(subagent({ branch, branchStatus: 'parked', unmerged: work })), 'branch parked')
})

test('conversation snapshots accept an optional valid subagents section only', () => {
  const state = { conversationId: parent, agentId: 'agent-a', messages: [], reasoningMessages: [], runs: [], toolExecutions: [],
    execJobs: [], interactiveSessions: [], compactions: [], goalLedger: null }
  assert.equal(isConversationState(state, parent), true)
  assert.equal(isConversationState({ ...state, subagents: { items: [subagent()], truncated: false } }, parent), true)
  assert.equal(isConversationState({ ...state, subagents: { items: [subagent({ conversationId: parent })], truncated: false } }, parent), false)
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
  assert.equal(isActiveSubagent('waiting'), false)
  assert.equal(isActiveSubagent('queued'), true)
})

test('entries label status and explain waiting', () => {
  assert.equal(subagentStatusLabel('finished'), 'Finished')
  assert.equal(subagentStatusLabel('retired'), 'Retired')
  assert.equal(subagentStatusLabel('idle'), 'Idle')
  assert.match(subagentStatusDescription('waiting', true)!, /subagent reports/)
  assert.match(subagentStatusDescription('waiting', false)!, /question/)
  assert.equal(tokenCountLabel(950), '950')
  assert.equal(tokenCountLabel(12_340), '12.3k')
  assert.equal(tokenCountLabel(1_250_000), '1.25M')
  assert.equal(subagentStatusDescription('running', false), undefined)
})

test('the live tail activity text is shown only when nothing more specific is', () => {
  const progress: ProviderProgress = { conversationId: parent, runId: 'run-1', sequence: 1, reset: false, phase: 'input_processing',
    totalInputTokens: 100, cachedInputTokens: 0, processedInputTokens: 50, elapsedMilliseconds: 0 }
  const running = { id: 'run-1', status: 'running' as const }
  assert.equal(providerActivityText({ activeRun: null, goalAnalysisActive: false, otherActivityVisible: false, providerProgress: null }), null)
  assert.equal(providerActivityText({ activeRun: { ...running, status: 'queued' }, goalAnalysisActive: false, otherActivityVisible: false,
    providerProgress: null }), 'Waiting to start…')
  assert.equal(providerActivityText({ activeRun: running, goalAnalysisActive: false, otherActivityVisible: true, providerProgress: null }), null)
  assert.equal(providerActivityText({ activeRun: running, goalAnalysisActive: true, otherActivityVisible: true, providerProgress: null }),
    'Processing goal ledger…')
  assert.match(providerActivityText({ activeRun: running, goalAnalysisActive: false, otherActivityVisible: false, providerProgress: progress })!,
    /^Processing input · 50 \/ 100 tokens/)
  assert.equal(providerActivityText({ activeRun: running, goalAnalysisActive: false, otherActivityVisible: false,
    providerProgress: { ...progress, runId: 'run-0' } }), 'Waiting for provider output…')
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
  const settings = { activeChildrenPerAgent: 4, creationsPerRun: 32, activationMinutes: 60, retirementMinutes: 60, waitTimeoutMinutes: 60, revision: 3 }
  assert.deepEqual(decodeSubagentSettings(settings), settings)
  for (const invalid of [null, { ...settings, revision: -1 }, { ...settings, activeChildrenPerAgent: 17 }, { ...settings, retirementMinutes: 4 },
    { ...settings, creationsPerRun: 1.5 }, { ...settings, waitTimeoutMinutes: '60' }])
    assert.throws(() => decodeSubagentSettings(invalid), /invalid/)
  const draft = { activeChildrenPerAgent: '4', creationsPerRun: '32', activationMinutes: '60', retirementMinutes: '60', waitTimeoutMinutes: '60' }
  assert.equal(subagentSettingsError(draft), null)
  assert.match(subagentSettingsError({ ...draft, activationMinutes: '241' })!, /Activation time limit .* 5 to 240/)
  assert.match(subagentSettingsError({ ...draft, activeChildrenPerAgent: '' })!, /Active subagents/)
})
