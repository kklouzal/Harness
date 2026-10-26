import assert from 'node:assert/strict'
import test from 'node:test'
import type { CodingCheckpoint, PullRequest, RewindOutcome, StorageReport } from './codingApi.ts'
import {
  branchStatusPresentation, checkpointGroupTitle, checkpointLabel, diffBlocks, effectiveMode, groupCheckpoints, modeSwitchBusyText,
  modeSwitchReducer, orderEntries, pullRequestPresentation, reconcilePendingRewind, rewindSummary, storageUsage, type ModeSwitch,
} from './codingModel.ts'

const id = (n: number) => `00000000-0000-4000-8000-${String(n).padStart(12, '0')}`
const checkpoint = (sequence: number, kind: CodingCheckpoint['kind'], runId: string | null, label: string | null = null): CodingCheckpoint => ({
  id: id(sequence), sequence, kind, runId, runSequence: null, label, commit: 'a'.repeat(40), filesChanged: 1, insertions: 1,
  deletions: 0, omittedFiles: [], available: true, createdAt: '2026-10-26T10:00:00Z',
})

test('checkpoints group by run, newest first, with lone base and milestones', () => {
  const runA = id(900), runB = id(901)
  const groups = groupCheckpoints([
    checkpoint(7, 'snapshot', runB),
    checkpoint(6, 'turn', runA, 'Coder: Add the parser'),
    checkpoint(5, 'snapshot', runA),
    checkpoint(4, 'snapshot', runA),
    checkpoint(3, 'milestone', null, 'Before refactor'),
    checkpoint(1, 'base', null),
  ])
  assert.deepEqual(groups.map(group => group.items.map(item => item.sequence)), [[7], [6, 5, 4], [3], [1]])
  assert.deepEqual(groups.map(group => checkpointGroupTitle(group, runB)),
    ['Current turn (in progress)', 'Coder: Add the parser', 'Before refactor', 'Branch start'])
  assert.equal(checkpointGroupTitle(groups[0]!, null), 'Turn without a commit')
  const turn = groups[1]!
  assert.equal(turn.turn?.sequence, 6)
  assert.deepEqual(turn.items.map(item => checkpointLabel(item, turn)), ['Turn commit', 'Step 2', 'Step 1'])
})

test('a run split across pages stays one group', () => {
  const run = id(900)
  const first = [checkpoint(9, 'turn', run, 'Coder: x'), checkpoint(8, 'snapshot', run)]
  const groups = groupCheckpoints([...first, checkpoint(7, 'snapshot', run), checkpoint(1, 'base', null)])
  assert.deepEqual(groups.map(group => group.items.length), [3, 1])
})

const pullRequest = (state: PullRequest['state']): PullRequest => ({
  conversationId: id(1), projectId: id(2), remoteBranch: 'harness/p/x', number: state ? 4 : null,
  url: state ? 'https://github.com/o/r/pull/4' : null, state, headCommit: null, mergeCommit: null, mergedAt: null, closedAt: null,
  pushedCommit: null, pushedAt: null, forcedAt: null, pendingCommit: null, pushError: null, pollError: null, mergeSettled: false,
})

test('branch and pull-request badges', () => {
  assert.deepEqual(branchStatusPresentation('active', null), { label: 'Active', tone: 'info' })
  assert.deepEqual(branchStatusPresentation('active', pullRequest('open')), { label: 'PR #4 open', tone: 'positive' })
  assert.deepEqual(branchStatusPresentation('active', pullRequest('merged')), { label: 'Merged', tone: 'merged' })
  assert.deepEqual(branchStatusPresentation('merged', null), { label: 'Merged', tone: 'merged' })
  assert.deepEqual(branchStatusPresentation('abandoned', pullRequest('closed')), { label: 'Abandoned', tone: 'neutral' })
  assert.equal(pullRequestPresentation(pullRequest('closed')).label, '#4 Closed')
  assert.equal(pullRequestPresentation(pullRequest(null)).label, 'Not opened')
})

test('a confirmed mode switch shows until the snapshot reaches its revision', () => {
  assert.deepEqual(effectiveMode({ mode: 'build', modeRevision: 3 }, { mode: 'plan', revision: 4 }), { mode: 'plan', revision: 4 })
  assert.deepEqual(effectiveMode({ mode: 'build', modeRevision: 5 }, { mode: 'plan', revision: 4 }), { mode: 'build', revision: 5 })
  assert.deepEqual(effectiveMode({ mode: 'plan', modeRevision: 1 }, null), { mode: 'plan', revision: 1 })
})

test('switching to Plan with running jobs asks once, then cancels them', () => {
  let state: ModeSwitch = { status: 'idle' }
  state = modeSwitchReducer(state, { type: 'request', target: 'plan' })
  assert.deepEqual(state, { status: 'pending', target: 'plan', cancelRunning: false })
  assert.equal(modeSwitchReducer(state, { type: 'request', target: 'build' }), state, 'one switch at a time')
  state = modeSwitchReducer(state, { type: 'running_jobs', jobs: [id(5), id(6)], terminals: [id(7)] })
  assert.deepEqual(state, { status: 'jobs', target: 'plan', jobs: [id(5), id(6)], terminals: [id(7)] })
  state = modeSwitchReducer(state, { type: 'request', target: 'plan', cancelRunning: true })
  assert.deepEqual(state, { status: 'pending', target: 'plan', cancelRunning: true })
  const refusedAgain = modeSwitchReducer(state, { type: 'running_jobs', jobs: [id(5)], terminals: [] })
  assert.equal(refusedAgain.status, 'failed')
  const reopened = modeSwitchReducer(state, { type: 'running_jobs', jobs: [], terminals: [id(8)] })
  assert.deepEqual(reopened, { status: 'failed', target: 'plan', message: 'A terminal was opened meanwhile; switching was refused again.' })
  assert.deepEqual(modeSwitchReducer(state, { type: 'succeeded' }), { status: 'idle' })
  assert.deepEqual(modeSwitchReducer({ status: 'jobs', target: 'plan', jobs: [], terminals: [] }, { type: 'dismiss' }), { status: 'idle' })
  assert.deepEqual(modeSwitchReducer(modeSwitchReducer({ status: 'idle' }, { type: 'request', target: 'build' }),
    { type: 'failed', message: 'A turn is running.' }), { status: 'failed', target: 'build', message: 'A turn is running.' })
  assert.deepEqual(modeSwitchReducer({ status: 'idle' }, { type: 'succeeded' }), { status: 'idle' }, 'stale completions are ignored')
})

test('the Plan refusal names what still has write access and how it stops', () => {
  assert.deepEqual(modeSwitchBusyText(1, 0), { description: '1 background command is still running with write access.',
    action: 'Cancel 1 job and switch' })
  assert.deepEqual(modeSwitchBusyText(0, 2), { description: '2 terminals are open with write access.', action: 'Close 2 terminals and switch' })
  assert.deepEqual(modeSwitchBusyText(2, 1), { description: '2 background commands and 1 terminal still have write access.',
    action: 'Stop them and switch' })
})

test('a pending rewind lasts while the server can redo it', () => {
  const outcome: RewindOutcome = { rewindId: id(1), scope: 'files_and_conversation', state: 'pending',
    checkpoint: checkpoint(4, 'snapshot', id(9)), restoredFiles: ['a', 'b'], branchResetTo: null, conversationHiddenAtNextMessage: true }
  const local = { conversationId: id(3), outcome }
  assert.equal(reconcilePendingRewind(local, id(3), true), local)
  assert.equal(reconcilePendingRewind(local, id(3), false), null)
  assert.deepEqual(reconcilePendingRewind(local, id(4), true), { conversationId: id(4), outcome: null })
  assert.match(rewindSummary(local), /checkpoint #4 \(2 files restored\).*hidden when you send your next message/)
  assert.match(rewindSummary({ ...local, outcome: { ...outcome, scope: 'files', conversationHiddenAtNextMessage: false } }), /transcript is kept/)
  assert.match(rewindSummary({ conversationId: id(3), outcome: null }), /Redo restores/)
})

test('storage usage uses the server quota total', () => {
  const report: StorageReport = { measurement: { historyBytes: 40, worktreeBytes: 50, dependencyBytes: 30, cacheBytes: 20, worktrees: 2,
    truncated: false, measuredAt: '2026-10-26T10:00:00Z' }, measuredAt: null, refreshRequested: false, snapshotCount: 0, softQuotaBytes: 100,
  disk: null, warnings: [] }
  assert.deepEqual(storageUsage(report), { usedBytes: 110, ratio: 1.1, overQuota: true })
  assert.deepEqual(storageUsage({ ...report, softQuotaBytes: 110 }).overQuota, false)
  assert.deepEqual(storageUsage({ ...report, measurement: null }), { usedBytes: null, ratio: null, overQuota: false })
})

test('directories list first and diff blocks are proportional', () => {
  const entries = orderEntries([{ name: 'b.ts', type: 'file', mode: '100644', size: 1 }, { name: 'src', type: 'directory', mode: '040000', size: null },
    { name: 'link', type: 'symlink', mode: '120000', size: 4 }])
  assert.deepEqual(entries.map(entry => entry.name), ['src', 'b.ts', 'link'])
  assert.deepEqual(diffBlocks(0, 0), ['none', 'none', 'none', 'none', 'none'])
  assert.deepEqual(diffBlocks(2, 1), ['add', 'add', 'remove', 'none', 'none'])
  assert.deepEqual(diffBlocks(100, 1), ['add', 'add', 'add', 'add', 'remove'])
  assert.deepEqual(diffBlocks(1, 100), ['add', 'remove', 'remove', 'remove', 'remove'])
})
