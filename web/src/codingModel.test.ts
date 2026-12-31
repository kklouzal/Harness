import assert from 'node:assert/strict'
import test from 'node:test'
import type { CodingCheckpoint, PendingRewindView, PullRequest, StorageReport } from './codingApi.ts'
import {
  branchStatusPresentation, checkpointDiffCaption, checkpointGroupTitle, checkpointLabel, checksPresentation, conversationRewindUnavailable, diffBlocks, effectiveMode,
  confirmsModeChange, gitConfigFacts, groupCheckpoints, milestoneDisabledReason, modeSwitchBusyText, modeSwitchReducer, observeStorage, orderEntries, pullRequestPresentation, rewindSummary, treeWait,
  decodeExecutionEnvironment, executionUnsupported, isFinishedConversation, quarantineNotice, readShowFinished, SHOW_FINISHED_KEY, storageSourceLabel, storageUsage, syncDisabledReason, syncOutcomeText, syncRequestText, tokenExpired, withPreparedMessage, writeShowFinished,
  type ModeSwitch,
} from './codingModel.ts'

const id = (n: number) => `00000000-0000-4000-8000-${String(n).padStart(12, '0')}`
const checkpoint = (sequence: number, kind: CodingCheckpoint['kind'], runId: string | null, label: string | null = null): CodingCheckpoint => ({
  id: id(sequence), sequence, kind, runId, runSequence: null, label, commit: 'a'.repeat(40), filesChanged: 1, insertions: 1,
  deletions: 0, omittedFiles: [], available: true, branchStart: false, createdAt: '2026-10-26T10:00:00Z',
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
    ['Current turn (in progress)', 'Coder: Add the parser', 'Milestone: Before refactor', 'Branch start'])
  assert.equal(checkpointGroupTitle(groups[0]!, null), 'Turn without a commit')
  const turn = groups[1]!
  assert.equal(turn.turn?.sequence, 6)
  assert.deepEqual(turn.items.map(item => checkpointLabel(item, turn)), ['Turn commit', 'Step 2', 'Step 1'])
})

test('a sync or milestone without a run is its own entry and restores files only', () => {
  const run = id(900)
  const groups = groupCheckpoints([
    checkpoint(5, 'sync', null, 'Synced with main'), checkpoint(4, 'milestone', null, 'Parser works'),
    checkpoint(3, 'milestone', run, 'By the agent'), checkpoint(2, 'turn', run, 'Coder: x'), checkpoint(1, 'base', null),
  ])
  assert.deepEqual(groups.map(group => group.items.map(item => item.sequence)), [[5], [4], [3, 2], [1]])
  assert.deepEqual(groups.map(group => checkpointGroupTitle(group, null)), ['Synced with main', 'Milestone: Parser works', 'Coder: x', 'Branch start'])
  assert.equal(checkpointLabel(checkpoint(6, 'sync', run), groups[2]!), 'Synced with the base branch')
  assert.deepEqual([5, 4, 3, 2, 1].map(sequence => conversationRewindUnavailable(groups.flatMap(group => group.items).find(item => item.sequence === sequence)!)), [
    'This sync was made outside any turn, so only its files can be restored.',
    'This milestone was saved outside any turn, so only its files can be restored.',
    null, null,
    'The branch start belongs to no turn, so only its files can be restored.',
  ])
})

test('the point a conversation was branched at is its own entry above the turns that came with it', () => {
  const run = id(900)
  const start = { ...checkpoint(4, 'turn', run, 'Branched here'), branchStart: true }
  const groups = groupCheckpoints([checkpoint(5, 'turn', id(901), 'Coder: y'), start, checkpoint(3, 'turn', run, 'Coder: x'), checkpoint(2, 'snapshot', run)])
  assert.deepEqual(groups.map(group => [checkpointGroupTitle(group, null), group.items.length]), [['Coder: y', 1], ['Branched here', 1], ['Coder: x', 2]])
  assert.equal(checkpointLabel(start, groups[1]!), 'Branched here')
  assert.equal(conversationRewindUnavailable(start), null)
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
  checks: null,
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

test('a mode receipt must prove the requested transition and still agree with live state', () => {
  const previous = { mode: 'plan' as const, revision: 7 }
  const applied = { mode: 'build' as const, revision: 8 }
  assert.equal(confirmsModeChange(previous, 'build', applied, previous), true)
  assert.equal(confirmsModeChange(previous, 'build', applied, applied), true)
  assert.equal(confirmsModeChange(previous, 'plan', previous, previous), true)
  assert.equal(confirmsModeChange(previous, 'build', { ...previous, revision: 8 }, previous), false)
  assert.equal(confirmsModeChange(previous, 'build', { ...applied, revision: 9 }, previous), false)
  assert.equal(confirmsModeChange(previous, 'build', applied, { ...previous, revision: 9 }), false)
  assert.equal(confirmsModeChange(previous, 'build', applied, { ...previous, revision: 8 }), false)
  assert.equal(confirmsModeChange(previous, 'build', applied, null), false)
})

test('switching to Plan with running jobs asks once, then cancels them', () => {
  let state: ModeSwitch = { status: 'idle' }
  state = modeSwitchReducer(state, { type: 'request', target: 'plan' })
  assert.deepEqual(state, { status: 'pending', target: 'plan', cancelRunning: false })
  assert.equal(modeSwitchReducer(state, { type: 'request', target: 'build' }), state, 'one switch at a time')
  state = modeSwitchReducer(state, { type: 'running_jobs', revision: 4, jobs: [id(5), id(6)], terminals: [id(7)] })
  assert.deepEqual(state, { status: 'jobs', target: 'plan', revision: 4, jobs: [id(5), id(6)], terminals: [id(7)] })
  state = modeSwitchReducer(state, { type: 'request', target: 'plan', cancelRunning: true })
  assert.deepEqual(state, { status: 'pending', target: 'plan', cancelRunning: true })
  assert.deepEqual(modeSwitchReducer(state, { type: 'conversation_changed' }), { status: 'idle' })
  const refusedAgain = modeSwitchReducer(state, { type: 'running_jobs', revision: 4, jobs: [id(5)], terminals: [] })
  assert.equal(refusedAgain.status, 'failed')
  const reopened = modeSwitchReducer(state, { type: 'running_jobs', revision: 4, jobs: [], terminals: [id(8)] })
  assert.deepEqual(reopened, { status: 'failed', target: 'plan', message: 'A terminal was opened meanwhile; switching was refused again.' })
  assert.deepEqual(modeSwitchReducer(state, { type: 'succeeded' }), { status: 'idle' })
  assert.deepEqual(modeSwitchReducer({ status: 'jobs', target: 'plan', revision: 4, jobs: [], terminals: [] }, { type: 'dismiss' }), { status: 'idle' })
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

test('the pending-rewind banner names the checkpoint and scope from the server record', () => {
  const rewind: PendingRewindView = { rewindId: id(1), scope: 'files_and_conversation', checkpointId: id(4), sequence: 4,
    restoredFileCount: 2, createdAt: '2026-10-26T10:00:00Z', redoable: true }
  assert.match(rewindSummary(rewind), /Files and conversation rewound to checkpoint #4 \(2 files restored\).*hidden when you send your next message; until then you can redo/)
  // The user's own sync or milestone after it ended the redo; the transcript part still waits for the next message.
  const moved = rewindSummary({ ...rewind, redoable: false })
  assert.match(moved, /hidden when you send your next message\. Redo is no longer possible/)
  assert.doesNotMatch(moved, /you can redo/)
  assert.match(rewindSummary({ ...rewind, scope: 'files', restoredFileCount: 1 }), /^Files rewound to checkpoint #4 \(1 file restored\).*transcript is kept/)
})

test('checkpoint diff captions follow the compared base', () => {
  assert.equal(checkpointDiffCaption('parent', 'turn'), 'Changes in this turn')
  assert.equal(checkpointDiffCaption('parent', 'milestone'), 'Changes in this milestone')
  assert.equal(checkpointDiffCaption('previous', 'snapshot'), 'Changes since the previous checkpoint')
  assert.equal(checkpointDiffCaption('checkpoint', 'snapshot'), 'Changes since the chosen checkpoint')
  assert.equal(checkpointDiffCaption('none', 'base'), 'Changes in this checkpoint')
})

test('checks chips summarize the head commit', () => {
  assert.deepEqual([checksPresentation({ state: 'failure', total: 4, failed: 1, partial: false }).label,
    checksPresentation({ state: 'failure', total: 4, failed: 1, partial: false }).tone], ['1 failing', 'danger'])
  assert.equal(checksPresentation({ state: 'success', total: 3, failed: 0, partial: false }).detail, 'All 3 checks passed.')
  assert.match(checksPresentation({ state: 'pending', total: 1, failed: 0, partial: true }).detail, /may not read check runs/)
  assert.equal(checksPresentation({ state: 'unavailable', total: 0, failed: 0, partial: true }).tone, 'warning')
  assert.equal(checksPresentation({ state: 'none', total: 0, failed: 0, partial: false }).label, 'No checks')
})

test('storage usage uses the server quota total', () => {
  const report: StorageReport = { location: { kind: 'local', state: 'online', reason: null, checkedAt: null, probeMilliseconds: null,
    source: null, settings: null, credential: null, gitConfig: null, differences: [] }, measurement: { historyBytes: 40, worktreeBytes: 50, dependencyBytes: 30, cacheBytes: 20, worktrees: 2,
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

test('share sources read as the mount helpers receive them', () => {
  const nfs = { kind: 'nfs' as const, server: 'nas.lan', export: '/srv/code', share: null, subdirectory: null, options: [] }
  assert.equal(storageSourceLabel(nfs), 'nas.lan:/srv/code')
  assert.equal(storageSourceLabel({ ...nfs, subdirectory: 'team/site' }), 'nas.lan:/srv/code/team/site')
  assert.equal(storageSourceLabel({ ...nfs, export: '/', subdirectory: 'team' }), 'nas.lan:/team')
  assert.equal(storageSourceLabel({ ...nfs, export: '/' }), 'nas.lan:/')
  assert.equal(storageSourceLabel({ ...nfs, server: 'fd00::5' }), '[fd00::5]:/srv/code')
  assert.equal(storageSourceLabel({ kind: 'smb', server: 'files.lan', export: null, share: 'projects', subdirectory: 'a', options: [] }), '//files.lan/projects/a')
  assert.deepEqual(gitConfigFacts({ 'core.symlinks': 'false', 'core.filemode': 'false', 'core.ignorecase': 'true' }), [
    'Symbolic links are checked out as small files holding the link target.', 'Executable bits are not stored; git ignores mode changes.',
    'File names are case-insensitive.'])
})

test('storage observations: refusals mark offline at once, and only a return to online counts as a recovery', () => {
  const offline = observeStorage(undefined, { type: 'refused', message: 'Project storage is offline: silent.' })
  assert.deepEqual([offline.state, offline.reason, offline.recoveries], ['offline', 'Project storage is offline: silent.', 0])
  const read = observeStorage(offline, { type: 'location', location: { state: 'offline', reason: 'The share did not answer a probe.', checkedAt: '2026-10-26T10:00:00Z' } })
  assert.equal(read.reason, 'The share did not answer a probe.')
  // A later refusal keeps the authoritative reason.
  assert.equal(observeStorage(read, { type: 'refused', message: 'again' }).reason, 'The share did not answer a probe.')
  const checking = observeStorage(read, { type: 'checking' })
  assert.equal(checking.checking, true)
  const failed = observeStorage(checking, { type: 'read_failed', message: 'Network down.' })
  assert.deepEqual([failed.state, failed.checking, failed.error], ['offline', false, 'Network down.'])
  const back = observeStorage(failed, { type: 'location', location: { state: 'online', reason: null, checkedAt: '2026-10-26T10:00:10Z' } })
  assert.deepEqual([back.state, back.error, back.recoveries], ['online', null, 1])
  assert.equal(observeStorage(back, { type: 'location', location: { state: 'online', reason: null, checkedAt: null } }).recoveries, 1)
  // The first read of a share is not a recovery.
  assert.equal(observeStorage(undefined, { type: 'location', location: { state: 'online', reason: null, checkedAt: null } }).recoveries, 0)
})

test('tree reads wait for the project and, on a share, for its first storage read; an offline share is never read', () => {
  const online = { type: 'location', location: { state: 'online', reason: null, checkedAt: null } } as const
  const checking = observeStorage(undefined, { type: 'checking' })
  assert.equal(checking.settled, false, 'a read in flight says nothing about the share yet')
  assert.equal(treeWait(null, null), 'project', 'the project list has not said where the project lives')
  assert.equal(treeWait(false, null), null, 'the workspace disk is always readable')
  assert.equal(treeWait(true, null), 'share')
  assert.equal(treeWait(true, checking), 'share')
  assert.equal(treeWait(true, observeStorage(checking, online)), null)
  assert.equal(treeWait(true, observeStorage(undefined, { type: 'location', location: { state: 'unknown', reason: null, checkedAt: null } })), null,
    'a share the server has not probed yet is left to its own gate')
  assert.equal(treeWait(true, observeStorage(undefined, { type: 'refused', message: 'offline' })), 'offline')
  assert.equal(treeWait(true, observeStorage(checking, { type: 'read_failed', message: 'Network down.' })), null,
    'a failed storage read leaves the decision to the tree routes, whose 503 marks the share offline')
})

test('a saved token whose expiry has passed is expired; no known expiry never is', () => {
  const now = Date.parse('2026-11-11T00:00:00Z')
  assert.equal(tokenExpired('2026-11-10T23:59:59Z', now), true)
  assert.equal(tokenExpired('2026-11-11T00:00:01Z', now), false)
  assert.equal(tokenExpired(null, now), false)
})

test('a prepared request joins the draft once, after what is already written', () => {
  const text = syncRequestText('main')
  assert.match(text, /^Bring the latest main into this branch with git_sync/)
  assert.equal(withPreparedMessage('', text), text)
  assert.equal(withPreparedMessage('  \n', text), text)
  assert.equal(withPreparedMessage('Also fix the tests.\n', text), `Also fix the tests.\n\n${text}`)
  assert.equal(withPreparedMessage(`Also fix the tests.\n\n${text}`, text), `Also fix the tests.\n\n${text}`)
})

test('finished conversations are the merged and abandoned ones; the rail remembers whether to show them', () => {
  assert.equal(isFinishedConversation('merged', null), true)
  assert.equal(isFinishedConversation('abandoned', null), true)
  assert.equal(isFinishedConversation('active', { state: 'merged', number: 4 }), true)
  assert.equal(isFinishedConversation('active', { state: 'open', number: 4 }), false)
  assert.equal(isFinishedConversation('parked', null), false)
  const stored = new Map<string, string>()
  const storage = { getItem: (key: string) => stored.get(key) ?? null, setItem: (key: string, value: string) => { stored.set(key, value) } }
  assert.equal(readShowFinished(storage), true, 'shown until the user hides them')
  writeShowFinished(storage, false)
  assert.equal(stored.get(SHOW_FINISHED_KEY), 'false')
  assert.equal(readShowFinished(storage), false)
  writeShowFinished(storage, true)
  assert.equal(readShowFinished(storage), true)
  assert.equal(readShowFinished({ getItem: () => { throw new Error('blocked') } }), true)
})

test('only an explicit unsupported execution status blocks project creation', () => {
  const stopped = { state: 'stopped', reason: 'execution_unsupported', operator_action_required: false }
  assert.equal(executionUnsupported(decodeExecutionEnvironment({ environment: stopped })), true)
  for (const environment of [
    { ...stopped, reason: null }, { ...stopped, reason: 'execution_capacity' },
    { ...stopped, state: 'unavailable' }, { ...stopped, state: 'ready', reason: null },
    { ...stopped, state: 'quarantined', reason: 'unclaimed_pod', operator_action_required: true },
    { ...stopped, state: 'quarantined', reason: null, operator_action_required: true },
    { state: 'stopped', reason: 'execution_unsupported' }, null,
  ]) assert.equal(executionUnsupported(decodeExecutionEnvironment({ environment })), false)
  assert.equal(executionUnsupported(null), false)
})

test('a quarantined environment says what waits and what an Administrator must do; any other state says nothing', () => {
  const quarantined = decodeExecutionEnvironment({ environment: { state: 'quarantined', reason: 'termination_unproved', operator_action_required: true } })
  assert.deepEqual(quarantined, { state: 'quarantined', reason: 'termination_unproved', operatorActionRequired: true })
  assert.match(quarantineNotice(quarantined)!, /^Your execution environment is quarantined: its previous Pod has not been confirmed stopped\. Commands, terminals and git wait/)
  assert.match(quarantineNotice(quarantined)!, /An Administrator must make sure that Pod has really ended/)
  assert.match(quarantineNotice({ state: 'quarantined', reason: 'unclaimed_pod', operatorActionRequired: true })!, /an earlier server start left behind/)
  assert.equal(quarantineNotice(decodeExecutionEnvironment({ environment: { state: 'ready', reason: null, operator_action_required: false } })), null)
  assert.equal(quarantineNotice(null), null)
  assert.equal(decodeExecutionEnvironment({ environment: { state: 'ready' } }), null)
  assert.equal(decodeExecutionEnvironment({}), null)
})

test('the bar\'s sync says why it cannot run and what a finished sync did', () => {
  const idle = { runActive: false, plan: false, offline: false }
  assert.equal(syncDisabledReason(idle, 'main'), null)
  assert.equal(syncDisabledReason({ ...idle, runActive: true }, 'main'), 'Sync with main once the current turn finishes.')
  assert.equal(syncDisabledReason({ ...idle, plan: true }, 'main'), 'Plan mode changes no files: switch to Build to bring in main.')
  // The share comes first: nothing else can be judged while it is offline.
  assert.equal(syncDisabledReason({ runActive: true, plan: true, offline: true }, 'main'), 'Syncing needs the repository, which is on the offline share.')
  assert.equal(syncOutcomeText({ status: 'synced' }, 'main'), 'Synced: this branch now contains the latest main.')
  assert.equal(syncOutcomeText({ status: 'up_to_date' }, 'trunk'), 'Already up to date with trunk.')
  assert.equal(syncOutcomeText({ status: 'conflicts', conflicts: ['a.ts'] }, 'main'), 'Sync with main stopped: 1 file conflicts with the latest main. Nothing was changed.')
  assert.equal(syncOutcomeText({ status: 'conflicts', conflicts: ['a.ts', 'b.ts'] }, 'main'), 'Sync with main stopped: 2 files conflict with the latest main. Nothing was changed.')
  assert.equal(syncOutcomeText({ status: 'conflicts', conflicts: [] }, 'main'), 'Sync with main stopped: some files conflict with the latest main. Nothing was changed.')
  assert.equal(syncOutcomeText({ status: 'failed', message: 'Cannot sync while…' }, 'main'), 'Cannot sync while…')
})

test('a milestone says why it cannot be saved', () => {
  const idle = { runActive: false, plan: false, offline: false }
  assert.equal(milestoneDisabledReason(idle), null)
  assert.equal(milestoneDisabledReason({ ...idle, runActive: true }), 'A milestone can be saved once the current turn finishes.')
  assert.equal(milestoneDisabledReason({ ...idle, plan: true }), 'Plan mode changes no files: switch to Build to save a milestone.')
  assert.equal(milestoneDisabledReason({ runActive: true, plan: true, offline: true }), 'Milestones can be saved again when the share answers.')
})
