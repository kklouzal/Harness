import assert from 'node:assert/strict'
import test from 'node:test'
import { ApiError } from './appApi.ts'
import {
  decodeDeletionCheck, codingConversationBody, codingPaths, decodeCheckpointDiff, defaultBranchBody, decodeCheckpointPage, decodeCodingConversations, decodeCodingDiff,
  decodeCodingSnapshot, decodeCodingState, decodeParkedDiff, decodeParkedMerge, decodeCodingTerminal, decodeCodingTerminals, decodeFileContent, decodeFileListing, decodeModeResult, decodeProblemsAnalyze,
  decodeProject, decodeProjectCreated, decodeProjectProblems, decodeProjectSources, workspaceFilePath,
  decodeProjects, decodePullRequestOpened, decodePullRequestRead, decodeRedoOutcome, decodeRewindOutcome, decodeStorageLocation, decodeStorageReport,
  decodeUpstream, decodeUpstreamSync, emptyProjectDraft, isCodingSnapshot, projectCreateBody, projectSettingsDraft, projectUpdateBody,
  MAX_TERMINAL_INPUT_BYTES, runningJobsRefusal, terminalInputBody, upstreamDraft, upstreamRequestBody,
  decodeMilestoneSaved, decodeSyncResult, syncConflicts,
} from './codingApi.ts'

const id = (n: number) => `00000000-0000-4000-8000-${String(n).padStart(12, '0')}`
const sha = (c: string) => c.repeat(40)
const stamp = '2026-10-26T10:00:00.123456Z'
const project = (overrides: Record<string, unknown> = {}) => ({
  id: id(1), name: 'Harness', defaultBranch: 'main', defaultAgentId: id(2), defaultProviderId: null, defaultModel: null,
  storageKind: 'local', storage: null, state: 'ready', mainCommit: sha('a'), softQuotaBytes: 10 * 1024 ** 3, revision: 3,
  language: { packs: null, formatOnEdit: null }, createdAt: stamp, updatedAt: stamp, ...overrides,
})
const branch = (overrides: Record<string, unknown> = {}) => ({
  conversationId: id(10), projectId: id(1), agentId: id(2), title: 'Add tests', branchName: 'harness/add-tests-0000',
  baseCommit: sha('a'), forkedFromCheckpointId: null, status: 'active', worktree: { state: 'present', error: null },
  mode: 'build', modeRevision: 1, syncOperation: null, lastActivityAt: stamp, createdAt: stamp, ...overrides,
})
const checkpoint = (sequence: number, overrides: Record<string, unknown> = {}) => ({
  id: id(100 + sequence), sequence, kind: 'snapshot', runId: id(50), runSequence: 4, label: null, commit: sha('b'),
  filesChanged: 2, insertions: 10, deletions: 1, omittedFiles: [], available: true, createdAt: stamp, ...overrides,
})
const diagnostic = (overrides: Record<string, unknown> = {}) => ({
  id: id(200), projectId: id(1), conversationId: null, runId: null, kind: 'storage_warning', code: 'project_quota',
  message: 'The project uses 11.0 GiB, above its soft quota of 10.0 GiB.', occurrences: 2, createdAt: stamp, lastSeenAt: stamp, ...overrides,
})
const snapshot = (overrides: Record<string, unknown> = {}) => ({
  projectId: id(1), projectName: 'Harness', branch: 'harness/add-tests-0000', base: 'main', mode: 'plan', modeRevision: 2,
  mainCommit: sha('a'), worktreeState: 'present', syncOperation: null, checkpointCount: 3, latestCheckpoint: checkpoint(3),
  pendingRewind: null, buildRequested: null, diagnostics: [diagnostic()],
  terminals: [{ id: id(400), mode: 'build', createdAt: stamp, cleanupError: null }], projectDiagnosticsRevision: null, ...overrides,
})
const row = (overrides: Record<string, unknown> = {}) => ({ ...branch(), ahead: 2, behind: 0, pullRequest: null, running: false,
  needsInput: false, ...overrides })
const pendingRewind = (overrides: Record<string, unknown> = {}) => ({ rewindId: id(400), scope: 'files_and_conversation',
  checkpointId: id(103), sequence: 3, restoredFileCount: 2, createdAt: stamp, redoable: true, ...overrides })

test('projects decode with their invariants', () => {
  assert.equal(decodeProjects([project(), project({ id: id(3), state: 'creating', mainCommit: null })]).length, 2)
  assert.throws(() => decodeProjects([project(), project()]), /invalid/)
  for (const change of [{ state: 'ready', mainCommit: null }, { state: 'creating' }, { storageKind: 'nfs' }, { defaultBranch: '-x' },
    { defaultModel: 'gpt', defaultProviderId: null }, { name: '' }, { name: 'x'.repeat(101) }, { revision: 0 }, { softQuotaBytes: 0 },
    { createdAt: 'yesterday' }, { id: 'project' }, { language: null }, { language: { packs: ['Python'], formatOnEdit: null } },
    { language: { packs: ['python', 'python'], formatOnEdit: null } }, { language: { packs: null, formatOnEdit: 'yes' } },
    { language: { packs: Array.from({ length: 17 }, (_, index) => `p${index}`), formatOnEdit: null } }])
    assert.throws(() => decodeProject(project(change)), JSON.stringify(change))
  assert.deepEqual(decodeProject(project({ language: { packs: ['python'], formatOnEdit: true } })).language, { packs: ['python'], formatOnEdit: true })
})

const nfsSettings = { kind: 'nfs', server: 'nas.lan', export: '/srv/code', share: null, subdirectory: 'team', options: ['vers=4.1'] }
const smbSettings = { kind: 'smb', server: 'files.lan', export: null, share: 'projects', subdirectory: null, options: [] }

test('remote projects carry their share settings, consistent with their storage kind', () => {
  assert.deepEqual(decodeProject(project({ storageKind: 'nfs', storage: nfsSettings })).storage, nfsSettings)
  assert.equal(decodeProject(project({ storageKind: 'smb', storage: smbSettings })).storage?.share, 'projects')
  assert.equal(decodeProject(project()).storage, null)
  for (const change of [{ storage: undefined }, { storageKind: 'local', storage: nfsSettings }, { storageKind: 'nfs', storage: null },
    { storageKind: 'nfs', storage: smbSettings }, { storageKind: 'nfs', storage: { ...nfsSettings, share: 'x' } },
    { storageKind: 'smb', storage: { ...smbSettings, share: null } }, { storageKind: 'nfs', storage: { ...nfsSettings, options: [1] } },
    { storageKind: 'nfs', storage: { ...nfsSettings, server: '' } }, { storageKind: 'cifs', storage: smbSettings }])
    assert.throws(() => decodeProject(project(change)), JSON.stringify(change))
})

test('project creation reports the copy', () => {
  const created = decodeProjectCreated({ project: project(), omittedFiles: ['big.bin'], import: {
    files: 3, directories: 1, symbolicLinks: 0, bytes: 900, skippedSpecial: 0, skippedRuntime: 2, skippedRepositories: 0 } })
  assert.equal(created.import?.skippedRuntime, 2)
  assert.equal(decodeProjectCreated({ project: project(), import: null, omittedFiles: [] }).import, null)
  assert.throws(() => decodeProjectCreated({ project: project(), import: { files: -1 }, omittedFiles: [] }))
  // A chat that moved in is the project's coding conversation; the server answers null for every other source.
  const plain = decodeProjectCreated({ project: project(), import: null, omittedFiles: [], conversation: null, worktreeError: null })
  assert.deepEqual([plain.conversation, plain.worktreeError], [null, null])
  const moved = decodeProjectCreated({ project: project(), import: null, omittedFiles: [], conversation: branch(), worktreeError: 'git worktree add failed' })
  assert.deepEqual([moved.conversation?.conversationId, moved.worktreeError], [branch().conversationId, 'git worktree add failed'])
  assert.throws(() => decodeProjectCreated({ project: project({ id: id(9) }), import: null, omittedFiles: [], conversation: branch(), worktreeError: null }))
})

test('the files a chat could bring into a project decode for that chat only', () => {
  const entry = (overrides = {}) => ({ path: 'projects/site', kind: 'directory', changedFiles: 2, mentioned: false, otherConversations: 0, suggested: true, ...overrides })
  const sources = (overrides = {}) => ({ conversationId: id(5), agentId: id(2), title: 'Site', refusal: null, truncated: false, entries: [entry()], ...overrides })
  assert.deepEqual(decodeProjectSources(sources(), id(5)), sources())
  assert.equal(decodeProjectSources(sources({ refusal: 'This conversation is still working.', entries: [] }), id(5)).refusal, 'This conversation is still working.')
  assert.throws(() => decodeProjectSources(sources(), id(6)))
  for (const change of [{ path: '' }, { kind: 'link' }, { changedFiles: -1 }, { mentioned: null }, { otherConversations: 1.5 }, { suggested: 'yes' }])
    assert.throws(() => decodeProjectSources(sources({ entries: [entry(change)] }), id(5)), JSON.stringify(change))
  assert.throws(() => decodeProjectSources(sources({ entries: [entry(), entry()] }), id(5)))
})

test('a typed workspace path is stored without its leading and trailing marks', () => {
  for (const [typed, path] of [[' ./projects/site/ ', 'projects/site'], ['a\\b', 'a/b'], ['/notes.md', 'notes.md'], ['.', ''], ['./', ''], ['', ''], ['.github', '.github'], ['..site', '..site']])
    assert.equal(workspaceFilePath(typed!), path)
  assert.throws(() => workspaceFilePath('a/../../b'), /inside the agent workspace/)
})

test('project create bodies validate the source and branch', () => {
  const draft = { ...emptyProjectDraft(id(2)), name: '  Site  ' }
  assert.deepEqual(projectCreateBody(draft), { name: 'Site', defaultBranch: 'main', defaultAgentId: id(2) })
  assert.deepEqual(projectCreateBody({ ...draft, source: 'import', importPath: '/src/app/' }).import, { agentId: id(2), path: 'src/app' })
  assert.deepEqual(projectCreateBody({ ...draft, source: 'import', importPath: '' }).import, { agentId: id(2), path: '.' })
  assert.equal(projectCreateBody({ ...draft, defaultAgentId: '' }).defaultAgentId, null)
  assert.throws(() => projectCreateBody({ ...draft, name: ' ' }), /project name/)
  assert.throws(() => projectCreateBody({ ...draft, defaultBranch: 'feature/x' }), /simple branch/)
  // CodingSchema.IsValidDefaultBranch, as for a rename: no *.lock, no "..", not HEAD, at most 63 characters.
  // `harness` would collide with the conversation branches (harness/<slug>): git cannot hold both refs.
  for (const defaultBranch of ['main.lock', 'a..b', 'HEAD', 'a'.repeat(64), '.main', 'main/', 'harness', 'Harness'])
    assert.throws(() => projectCreateBody({ ...draft, defaultBranch }), /simple branch/, defaultBranch)
  for (const defaultBranch of ['trunk', 'release-1.2_x', 'HEADS', 'a.lockfile', 'a'.repeat(63), 'harness-main'])
    assert.equal(projectCreateBody({ ...draft, defaultBranch }).defaultBranch, defaultBranch)
  assert.throws(() => projectCreateBody({ ...draft, source: 'import', importPath: 'a/../b' }), /relative path/)
  assert.throws(() => projectCreateBody({ ...draft, source: 'import', importAgentId: '' }), /agent/)
  // A chat brings chosen files at their own paths, or one folder as the project's root; none is a choice too.
  const chat = { ...draft, source: 'conversation' as const, conversationId: id(5) }
  assert.deepEqual(projectCreateBody(chat).import, { conversationId: id(5), paths: [] })
  assert.deepEqual(projectCreateBody({ ...chat, conversationPaths: ['site', 'a.py'] }).import, { conversationId: id(5), paths: ['site', 'a.py'] })
  assert.deepEqual(projectCreateBody({ ...chat, conversationPaths: ['site'], conversationRoot: 'site' }).import, { conversationId: id(5), path: 'site' })
  assert.throws(() => projectCreateBody({ ...chat, conversationId: '' }), /conversation/)
  assert.equal(projectCreateBody({ ...draft, addDefaultIgnores: true }).addDefaultIgnores, true)
  assert.equal('addDefaultIgnores' in projectCreateBody(draft), false)
  assert.equal('addDefaultIgnores' in projectCreateBody({ ...draft, source: 'clone', cloneUrl: 'https://github.com/a/b', addDefaultIgnores: true }), false)
})

test('a clone names its repository, sends a token only when given, and takes the repository default branch', () => {
  const draft = { ...emptyProjectDraft(id(2)), name: 'Site', source: 'clone' as const, cloneUrl: ' https://github.com/example/site.git ' }
  assert.deepEqual(projectCreateBody(draft), { name: 'Site', defaultAgentId: id(2), clone: { url: 'https://github.com/example/site.git' } })
  assert.deepEqual(projectCreateBody({ ...draft, cloneToken: ' github_pat_1 ', defaultBranch: 'not/simple' }).clone,
    { url: 'https://github.com/example/site.git', token: 'github_pat_1' })
  for (const url of ['https://gitlab.com/a/b', 'http://github.com/a/b', 'https://github.com/a', 'https://github.com/-a/b', 'https://github.com/a/b/'])
    assert.throws(() => projectCreateBody({ ...draft, cloneUrl: url }), /github\.com/, url)
  assert.throws(() => projectCreateBody({ ...draft, cloneToken: 'two words' }), /token/)
})

test('project updates replace the editable settings at a revision', () => {
  const draft = projectSettingsDraft(decodeProject(project()))
  const saved = { revision: 3, softQuotaBytes: 10 * 1024 ** 3 }
  assert.equal(draft.softQuotaGiB, '10')
  assert.deepEqual(projectUpdateBody({ ...draft, defaultProviderId: id(4), defaultModel: ' m ' }, saved), {
    revision: 3, name: 'Harness', defaultAgentId: id(2), defaultProviderId: id(4), defaultModel: 'm', softQuotaBytes: 10 * 1024 ** 3,
    language: { packs: null, formatOnEdit: null } })
  const selected = projectSettingsDraft(decodeProject(project({ language: { packs: ['typescript', 'python'], formatOnEdit: false } })))
  assert.deepEqual([selected.languagePacks, selected.formatOnEdit], [['python', 'typescript'], 'off'])
  assert.deepEqual(projectUpdateBody({ ...selected, formatOnEdit: 'on' }, saved).language, { packs: ['python', 'typescript'], formatOnEdit: true })
  assert.throws(() => projectUpdateBody({ ...selected, languagePacks: Array.from({ length: 17 }, (_, index) => `p${index}`) }, saved), /at most 16/)
  assert.throws(() => projectUpdateBody({ ...draft, defaultModel: 'm' }, saved), /provider/)
  assert.throws(() => projectUpdateBody({ ...draft, softQuotaGiB: '0' }, saved), /quota/)
  assert.throws(() => projectUpdateBody({ ...draft, softQuotaGiB: 'ten' }, saved), /quota/)
  // An unedited quota is sent back exactly, even when the two-decimal field cannot show it.
  for (const bytes of [1024 ** 2, Math.round(1.234 * 1024 ** 3), 1_073_742]) {
    const unedited = projectSettingsDraft(decodeProject(project({ softQuotaBytes: bytes })))
    assert.equal(projectUpdateBody(unedited, { revision: 3, softQuotaBytes: bytes }).softQuotaBytes, bytes, String(bytes))
  }
  assert.equal(projectUpdateBody({ ...draft, softQuotaGiB: '1.5' }, saved).softQuotaBytes, 1.5 * 1024 ** 3, 'an edited quota is the typed GiB')
})

test('coding conversations must belong to the listed project', () => {
  assert.equal(decodeCodingConversations([row(), row({ conversationId: id(11), status: 'merged', mode: 'plan' })], id(1)).length, 2)
  assert.throws(() => decodeCodingConversations([row({ projectId: id(9) })], id(1)))
  for (const change of [{ branchName: 'main' }, { status: 'deleted' }, { worktree: { state: 'gone', error: null } }, { mode: 'ask' },
    { syncOperation: 'cherry-pick' }, { modeRevision: 0 }, { baseCommit: 'abc' }])
    assert.throws(() => decodeCodingConversations([row(change)], id(1)), JSON.stringify(change))
})

test('conversation rows carry ahead/behind and their pull request', () => {
  const [listed, pending] = decodeCodingConversations([
    row({ pullRequest: { number: 7, state: 'open', url: 'https://github.com/kklouzal/Harness/pull/7' } }),
    row({ conversationId: id(11), ahead: null, behind: null }),
  ], id(1))
  assert.deepEqual([listed?.ahead, listed?.behind, listed?.pullRequest?.number], [2, 0, 7])
  assert.deepEqual([pending?.ahead, pending?.pullRequest], [null, null])
  for (const change of [{ ahead: null }, { behind: -1 }, { ahead: 1.5 }, { pullRequest: { number: 0, state: 'open', url: 'https://github.com/a/b/pull/0' } },
    { pullRequest: { number: 1, state: 'draft', url: 'https://github.com/a/b/pull/1' } }, { pullRequest: { number: 1, state: 'open', url: 'https://example.com/pull/1' } }])
    assert.throws(() => decodeCodingConversations([row(change)], id(1)), JSON.stringify(change))
  assert.throws(() => decodeCodingConversations([branch()], id(1)), 'a row without its branch details')
  assert.deepEqual(codingConversationBody({ title: ' ', agentId: id(2), forkFromCheckpointId: null, subagentNumber: 2 }),
    { title: null, agentId: id(2), forkFromCheckpointId: null, subagentNumber: 2 })
  assert.throws(() => codingConversationBody({ title: '', agentId: '', forkFromCheckpointId: null, subagentNumber: null }), /agent/)
})

test('conversation rows say whether a turn is working and whether a question waits', () => {
  const [idle, working, asking] = decodeCodingConversations([row(), row({ conversationId: id(11), running: true }),
    row({ conversationId: id(12), needsInput: true })], id(1))
  assert.deepEqual([idle?.running, idle?.needsInput], [false, false])
  assert.deepEqual([working?.running, working?.needsInput], [true, false])
  assert.deepEqual([asking?.running, asking?.needsInput], [false, true])
  for (const change of [{ running: undefined }, { needsInput: undefined }, { running: 1 }, { needsInput: 'yes' }, { running: null }])
    assert.throws(() => decodeCodingConversations([row(change)], id(1)), JSON.stringify(change))
})

test('maintenance\'s transient worktree states decode: a worktree being cleaned is present, one being removed is removed', () => {
  // The server reports `reclaiming` and `removing` while maintenance holds a worktree; one such row must not fail the list or the state frame.
  const rows = decodeCodingConversations([row({ worktree: { state: 'reclaiming', error: null } }),
    row({ conversationId: id(11), worktree: { state: 'removing', error: null } })], id(1))
  assert.deepEqual(rows.map(item => item.worktree.state), ['present', 'removed'])
  assert.equal(decodeCodingSnapshot(snapshot({ worktreeState: 'reclaiming' })).worktreeState, 'present')
  assert.equal(decodeCodingSnapshot(snapshot({ worktreeState: 'removing' })).worktreeState, 'removed')
  assert.equal(isCodingSnapshot(snapshot({ worktreeState: 'toString' })), false)
})

test('the snapshot coding section is strict and bounded', () => {
  assert.equal(decodeCodingSnapshot(snapshot()).mode, 'plan')
  // An isolated subagent's base is its parent's branch, as GET .../coding reports it; anything else is still refused.
  assert.equal(decodeCodingSnapshot(snapshot({ base: 'harness/add-the-coding-ui-1000' })).base, 'harness/add-the-coding-ui-1000')
  assert.equal(isCodingSnapshot(snapshot({ base: 'not a branch' })), false)
  assert.equal(isCodingSnapshot(snapshot({ checkpointCount: 0, latestCheckpoint: null })), true)
  for (const change of [{ checkpointCount: 0 }, { latestCheckpoint: null }, { diagnostics: Array.from({ length: 11 }, (_, n) => diagnostic({ id: id(300 + n) })) },
    { diagnostics: [diagnostic({ kind: 'unknown' })] }, { diagnostics: [diagnostic({ code: 'Bad-Code' })] }, { mode: 'Plan' },
    { worktreeState: 'deleted' }, { branch: 'main' }, { terminals: undefined }, { terminals: [{ id: 'x', mode: 'build', createdAt: stamp, cleanupError: null }] },
    { terminals: [1, 2, 3].map(n => ({ id: id(400 + n), mode: 'build', createdAt: stamp, cleanupError: null })) },
    { terminals: [{ id: id(400), mode: 'review', createdAt: stamp, cleanupError: null }] }, { mainCommit: 'main' },
    { pendingRewind: pendingRewind({ scope: 'all' }) }, { pendingRewind: pendingRewind({ sequence: 0 }) }, { pendingRewind: pendingRewind({ redoable: undefined }) }, { buildRequested: { questionId: 'q' } },
    { redoAvailable: true, pendingRewind: undefined }, { projectDiagnosticsRevision: undefined }, { projectDiagnosticsRevision: 0 },
    { projectDiagnosticsRevision: 1.5 }, { projectDiagnosticsRevision: '3' }, { projectDiagnosticsRevision: 2 ** 53 }])
    assert.equal(isCodingSnapshot(snapshot(change)), false, JSON.stringify(change))
  assert.equal(decodeCodingSnapshot(snapshot()).projectDiagnosticsRevision, null)
  assert.equal(decodeCodingSnapshot(snapshot({ projectDiagnosticsRevision: 7 })).projectDiagnosticsRevision, 7)
  assert.deepEqual(decodeCodingSnapshot(snapshot()).terminals, [{ id: id(400), mode: 'build', createdAt: stamp, cleanupError: null }])
  const rewound = decodeCodingSnapshot(snapshot({ pendingRewind: pendingRewind(), buildRequested: { questionId: id(500) } }))
  assert.deepEqual([rewound.pendingRewind?.sequence, rewound.pendingRewind?.scope, rewound.buildRequested?.questionId],
    [3, 'files_and_conversation', id(500)])
  assert.throws(() => decodeCodingSnapshot(snapshot({ latestCheckpoint: checkpoint(1, { kind: 'stash' }) })))
})

test('the live coding state names its conversation and plan path', () => {
  const state = decodeCodingState({ conversation: branch(), base: 'main', planPath: `.harness/plans/${id(10)}.md`, gitError: null,
    git: { head: 'harness/add-tests-0000', ahead: 2, behind: 1, changed: [{ status: ' M', path: 'a.ts' }], changedTruncated: false,
      conflicts: [], invariantViolations: [{ code: 'branch_switched', message: 'The worktree is on main.' }] },
    latestCheckpoint: null, pendingRewind: pendingRewind({ scope: 'files' }), buildRequested: null, diagnostics: [] }, id(10))
  assert.equal(state.git?.ahead, 2)
  assert.equal(state.git?.invariantViolations[0]?.code, 'branch_switched')
  assert.equal(state.pendingRewind?.scope, 'files')
  assert.throws(() => decodeCodingState({ conversation: branch(), base: 'main', planPath: '.harness/plans/other.md', git: null,
    gitError: null, latestCheckpoint: null, pendingRewind: null, buildRequested: null, diagnostics: [] }, id(10)))
  assert.throws(() => decodeCodingState({ conversation: branch(), base: 'main', planPath: `.harness/plans/${id(10)}.md`, gitError: null,
    git: { head: null, ahead: 0, behind: 0, changed: [{ status: 'M', path: 'a' }], changedTruncated: false, conflicts: [],
      invariantViolations: [] }, latestCheckpoint: null, pendingRewind: null, buildRequested: null, diagnostics: [] }, id(10)))
  assert.throws(() => decodeCodingState({ conversation: branch(), base: 'main', planPath: `.harness/plans/${id(10)}.md`, git: null,
    gitError: null, latestCheckpoint: null, pendingRewind: null, buildRequested: null, diagnostics: [] }, id(11)))
})

test('a branched conversation: its start, the plan it goes on with, and files that are not there yet', () => {
  const start = checkpoint(4, { kind: 'turn', label: 'Branched here', branchStart: true })
  assert.deepEqual(decodeCheckpointPage({ checkpoints: [start, checkpoint(3)], more: false }).checkpoints.map(item => item.branchStart), [true, false])
  const state = (earlierPlanPath: unknown) => decodeCodingState({ conversation: branch(), base: 'main', planPath: `.harness/plans/${id(10)}.md`,
    earlierPlanPath, gitError: null, git: null, latestCheckpoint: null, pendingRewind: null, buildRequested: null, diagnostics: [] }, id(10))
  assert.equal(state(`.harness/plans/${id(9)}.md`).earlierPlanPath, `.harness/plans/${id(9)}.md`)
  assert.equal(state(undefined).earlierPlanPath, null) // An older server omits it.
  assert.throws(() => state('../secrets.md'))
  assert.deepEqual([decodeCodingSnapshot(snapshot()).worktreeError, decodeCodingSnapshot(snapshot({ worktreeState: 'pending', worktreeError: 'The share is offline.' })).worktreeError],
    [null, 'The share is offline.'])
  assert.equal(isCodingSnapshot(snapshot({ worktreeError: 7 })), false)
})

test('isolated subagent branches: sub-branch names, squash syncs and parked branches decode', () => {
  const member = 'harness/sub/add-tests-0000/parser-fix-2'
  assert.equal(decodeCodingSnapshot(snapshot({ branch: member, syncOperation: 'squash', parkedBranches: 2 })).parkedBranches, 2)
  assert.equal(decodeCodingSnapshot(snapshot()).parkedBranches, 0) // An older server omits the count.
  assert.throws(() => decodeCodingSnapshot(snapshot({ parkedBranches: -1 })))
  assert.throws(() => decodeCodingSnapshot(snapshot({ branch: 'harness/sub/add-tests-0000/Parser' })))
  const parked = { conversationId: id(20), handle: 'parser-fix-2', title: 'Parser fix', branch: member, parkedAt: stamp,
    unmerged: { commits: 2, files: 3, insertions: 40, deletions: 5 } }
  const state = (overrides: Record<string, unknown>) => ({ conversation: branch(), base: 'main', planPath: `.harness/plans/${id(10)}.md`,
    gitError: null, git: null, latestCheckpoint: null, pendingRewind: null, buildRequested: null, diagnostics: [], ...overrides })
  assert.deepEqual(decodeCodingState(state({ parkedBranches: [parked] }), id(10)).parkedBranches, [parked])
  assert.deepEqual(decodeCodingState(state({}), id(10)).parkedBranches, [])
  // A member's own coding state: its base is its parent's branch.
  assert.equal(decodeCodingState(state({ base: 'harness/add-tests-0000', conversation: branch({ branchName: member, status: 'parked' }) }),
    id(10)).base, 'harness/add-tests-0000')
  for (const bad of [{ handle: 'Parser' }, { branch: 'main' }, { unmerged: { commits: -1, files: 0, insertions: 0, deletions: 0 } }, { parkedAt: 'x' }])
    assert.throws(() => decodeCodingState(state({ parkedBranches: [{ ...parked, ...bad }] }), id(10)), JSON.stringify(bad))
  assert.throws(() => decodeCodingState(state({ parkedBranches: [parked, parked] }), id(10)), 'each branch once')
  assert.deepEqual(decodeParkedMerge({ status: 'merged', commit: sha('c'), filesChanged: 1, insertions: 2, deletions: 0 }),
    { status: 'merged', commit: sha('c'), filesChanged: 1, insertions: 2, deletions: 0 })
  assert.throws(() => decodeParkedMerge({ status: 'conflicts', commit: null, filesChanged: 0, insertions: 0, deletions: 0 }))
  assert.equal(decodeParkedDiff({ branch: member, fromCommit: sha('a'), filesChanged: 1, insertions: 1, deletions: 0, patch: 'diff --git',
    truncated: false }).filesChanged, 1)
})

test('mode results and running-job refusals', () => {
  assert.deepEqual(decodeModeResult({ mode: 'plan', revision: 4 }), { mode: 'plan', revision: 4 })
  assert.throws(() => decodeModeResult({ mode: 'plan', revision: 0 }))
  assert.deepEqual(runningJobsRefusal({ error: 'x', runningJobs: [id(7)] }), { jobs: [id(7)], terminals: [] })
  assert.deepEqual(runningJobsRefusal({ error: 'x', runningJobs: [], openTerminals: [id(8)] }), { jobs: [], terminals: [id(8)] })
  assert.equal(runningJobsRefusal({ error: 'A turn is running.' }), null)
  assert.equal(runningJobsRefusal({ runningJobs: ['job'] }), null)
  assert.equal(runningJobsRefusal({ runningJobs: [id(7), id(7)] }), null)
  assert.equal(runningJobsRefusal({ runningJobs: [id(7)], openTerminals: [id(9), id(9)] }), null)
  assert.equal(runningJobsRefusal({ runningJobs: [], openTerminals: [id(5), id(6), id(7)] }), null)
  assert.equal(runningJobsRefusal({ runningJobs: Array.from({ length: 4097 }, (_, index) => id(index + 1)) }), null)
  assert.equal(runningJobsRefusal({ runningJobs: ['00000000-0000-0000-0000-000000000000'] }), null)
  assert.equal(runningJobsRefusal({ runningJobs: [], openTerminals: [] }), null)
  assert.equal(runningJobsRefusal({ runningJobs: [], openTerminals: ['terminal'] }), null)
})

test('checkpoint pages are newest first', () => {
  assert.equal(decodeCheckpointPage({ checkpoints: [checkpoint(3), checkpoint(2), checkpoint(1, { kind: 'base', runId: null })], more: false })
    .checkpoints.length, 3)
  assert.throws(() => decodeCheckpointPage({ checkpoints: [checkpoint(2), checkpoint(3)], more: false }))
  assert.throws(() => decodeCheckpointPage({ checkpoints: [checkpoint(2, { omittedFiles: [1] })], more: false }))
  const diff = decodeCheckpointDiff({ checkpoint: checkpoint(2), base: 'previous', from: id(101), fromCommit: sha('c'),
    diff: 'diff --git a/x b/x\n', truncated: false }, id(102))
  assert.equal(diff.from, id(101))
  const turn = decodeCheckpointDiff({ checkpoint: checkpoint(4, { kind: 'turn' }), base: 'parent', from: null, fromCommit: sha('a'),
    diff: '', truncated: false }, id(104))
  assert.deepEqual([turn.base, turn.fromCommit], ['parent', sha('a')])
  assert.equal(decodeCheckpointDiff({ checkpoint: checkpoint(1, { kind: 'base', runId: null }), base: 'none', from: null, fromCommit: null,
    diff: '', truncated: false }, id(101)).base, 'none')
  for (const change of [{ base: 'parent', from: id(101) }, { base: 'previous', from: null }, { base: 'none', fromCommit: sha('a') },
    { base: 'parent', fromCommit: null }, { base: 'start' }])
    assert.throws(() => decodeCheckpointDiff({ checkpoint: checkpoint(2), from: id(101), fromCommit: sha('c'), diff: '', truncated: false, ...change },
      id(102)), JSON.stringify(change))
  assert.throws(() => decodeCheckpointDiff({ checkpoint: checkpoint(2), base: 'none', from: null, fromCommit: null, diff: '', truncated: false }, id(103)))
})

test('diffs, rewinds and redo', () => {
  assert.equal(decodeCodingDiff({ from: sha('c'), filesChanged: 1, insertions: 2, deletions: 0, diff: '', truncated: true, omittedFiles: [] })
    .truncated, true)
  assert.throws(() => decodeCodingDiff({ from: 'main', filesChanged: 1, insertions: 2, deletions: 0, diff: '', truncated: false, omittedFiles: [] }))
  const outcome = { rewindId: id(400), scope: 'files_and_conversation', state: 'pending', checkpoint: checkpoint(2),
    restoredFiles: 1, branchResetTo: null, conversationHiddenAtNextMessage: true }
  // The server returns the restored path count (CodingEndpoints RewindAsync: outcome.RestoredPaths).
  assert.equal(decodeRewindOutcome(outcome, id(102), 'files_and_conversation').restoredFiles, 1)
  for (const restoredFiles of [['a.ts'], -1, 1.5, null])
    assert.throws(() => decodeRewindOutcome({ ...outcome, restoredFiles }, id(102), 'files_and_conversation'), JSON.stringify(restoredFiles))
  assert.throws(() => decodeRewindOutcome(outcome, id(102), 'files'))
  assert.throws(() => decodeRewindOutcome({ ...outcome, conversationHiddenAtNextMessage: false }, id(102), 'files_and_conversation'))
  assert.deepEqual(decodeRedoOutcome({ rewindId: id(400), state: 'redone' }), { rewindId: id(400), state: 'redone' })
  assert.throws(() => decodeRedoOutcome({ rewindId: id(400), state: 'pending' }))
})

test('file listings and contents', () => {
  const at = { ref: 'main' }, worktree = { worktree: id(10) }
  const listing = decodeFileListing({ commit: sha('d'), path: 'src', truncated: false, omitted: 0, entries: [
    { name: 'app', type: 'directory', mode: '040000', size: null }, { name: 'main.ts', type: 'file', mode: '100644', size: 12 }] }, 'src', at)
  assert.equal(listing.entries.length, 2)
  assert.throws(() => decodeFileListing({ commit: sha('d'), path: 'lib', truncated: false, omitted: 0, entries: [] }, 'src', at))
  assert.throws(() => decodeFileListing({ commit: sha('d'), path: '', truncated: false, omitted: 0,
    entries: [{ name: 'a/b', type: 'file', mode: '100644', size: 1 }] }, '', at))
  // Names are exact (no trimming or rewriting); names that are not UTF-8 are only counted.
  const odd = decodeFileListing({ commit: sha('d'), path: ' sub \\x', truncated: false, omitted: 2, entries: [
    { name: ' spaced ', type: 'file', mode: '100644', size: 1 }, { name: '-dash', type: 'file', mode: '100644', size: 1 }] }, ' sub \\x', at)
  assert.deepEqual([odd.path, odd.omitted, odd.entries.map(entry => entry.name)], [' sub \\x', 2, [' spaced ', '-dash']])
  assert.throws(() => decodeFileListing({ commit: sha('d'), path: '', truncated: false, entries: [] }, '', at), 'omitted is required')
  assert.throws(() => decodeFileListing({ commit: sha('d'), path: '', truncated: false, omitted: -1, entries: [] }, '', at))
  assert.throws(() => decodeFileListing({ commit: sha('d'), path: '', truncated: false, omitted: 0,
    entries: [{ name: '..', type: 'directory', mode: '040000', size: null }] }, '', at))
  assert.equal(decodeFileContent({ commit: sha('d'), path: 'a.png', size: 9, binary: true, content: null, truncated: false }, 'a.png', at).binary, true)
  assert.throws(() => decodeFileContent({ commit: sha('d'), path: 'a', size: 1, binary: true, content: 'x', truncated: false }, 'a', at))
  // The working tree is no commit's state: its reads carry no commit, and a branch read must.
  assert.equal(decodeFileListing({ commit: null, path: '', truncated: false, omitted: 0, entries: [] }, '', worktree).commit, null)
  assert.equal(decodeFileContent({ commit: null, path: 'a', size: 1, binary: false, content: 'x', truncated: false }, 'a', worktree).content, 'x')
  assert.throws(() => decodeFileListing({ commit: null, path: '', truncated: false, omitted: 0, entries: [] }, '', at))
  assert.throws(() => decodeFileListing({ commit: sha('d'), path: '', truncated: false, omitted: 0, entries: [] }, '', worktree))
})

const localLocation = { kind: 'local', state: 'online', reason: null, differences: [] }

test('storage reports', () => {
  const report = decodeStorageReport({ location: localLocation, measurement: { historyBytes: 10, worktreeBytes: 20, dependencyBytes: 5, cacheBytes: 3, worktrees: 1,
    truncated: false, measuredAt: stamp }, measuredAt: stamp, refreshRequested: false, snapshotCount: 4, softQuotaBytes: 100,
  disk: { totalBytes: 1000, freeBytes: 400 }, warnings: [diagnostic()] })
  assert.equal(report.warnings.length, 1)
  assert.equal(report.location.kind, 'local')
  assert.throws(() => decodeStorageReport({ location: localLocation, measurement: null, measuredAt: null, refreshRequested: false, snapshotCount: 0,
    softQuotaBytes: 100, disk: { totalBytes: 1, freeBytes: 2 }, warnings: [] }))
  assert.throws(() => decodeStorageReport({ measurement: null, measuredAt: null, refreshRequested: false, snapshotCount: 0,
    softQuotaBytes: 100, disk: null, warnings: [] }), /storage location/)
})

const smbLocation = (overrides: Record<string, unknown> = {}) => ({ kind: 'smb', state: 'offline', reason: 'The share did not answer a probe.',
  checkedAt: '2026-10-26T10:00:05.1234567+00:00', probeMilliseconds: null, source: '//files.lan/projects', settings: smbSettings,
  credential: { configured: true, username: 'coder', domain: 'LAN' }, gitConfig: { 'core.symlinks': 'true', 'core.filemode': 'false',
    'core.ignorecase': 'true' }, differences: ['SMB stores symbolic links as mfsymlinks files.'], ...overrides })

test('a remote location names its state, reason, credential view and probed git settings; the password never appears', () => {
  const location = decodeStorageLocation(smbLocation())
  assert.equal(location.state, 'offline')
  assert.deepEqual(location.credential, { configured: true, username: 'coder', domain: 'LAN' })
  assert.equal(location.gitConfig?.['core.filemode'], 'false')
  assert.equal(Object.keys(location.credential!).includes('password'), false)
  const online = decodeStorageLocation(smbLocation({ state: 'online', reason: null, probeMilliseconds: 12 }))
  assert.equal(online.probeMilliseconds, 12)
  const nfs = decodeStorageLocation({ ...smbLocation({ kind: 'nfs', settings: nfsSettings, credential: null, gitConfig: null }), state: 'unknown',
    reason: 'Not checked since the server started.', checkedAt: null })
  assert.equal(nfs.settings?.export, '/srv/code')
  // The longest NFS source the settings allow (bracketed IPv6, 1,024-character export and subdirectory), and the mount
  // failure that quotes it with 2,048 characters of mount output (ProjectStorage + MountManager).
  const longExport = '/' + Array.from({ length: 4 }, () => 'e'.repeat(255)).join('/')
  const longSubdirectory = [255, 255, 255, 254, 1].map(length => 's'.repeat(length)).join('/')
  const longSource = `[${'f'.repeat(4)}:${'0:'.repeat(5)}1]`.padEnd(255, '0') + ':' + longExport + '/' + longSubdirectory
  const longReason = `The share could not be mounted: Mounting ${longSource} failed: ${'x'.repeat(2048)}`
  assert.deepEqual([longExport.length, longSubdirectory.length, longSource.length], [1024, 1024, 2305])
  assert.equal(decodeStorageLocation({ ...smbLocation({ kind: 'nfs', settings: nfsSettings, credential: null }), source: longSource,
    reason: longReason }).reason, longReason)
  assert.throws(() => decodeStorageLocation(smbLocation({ source: 'x'.repeat(2306) })), 'source bound')
  assert.deepEqual(decodeStorageLocation(localLocation).settings, null)
  for (const change of [{ state: 'online' }, { state: 'offline', reason: null }, { state: 'broken' }, { kind: 'nfs' }, { credential: null },
    { credential: { configured: false, username: 'coder', domain: null } }, { credential: { configured: true, username: null, domain: null } },
    { gitConfig: { 'core.autocrlf': 'true' } }, { gitConfig: { 'core.symlinks': 'yes' } }, { differences: [''] }, { probeMilliseconds: -1 },
    { checkedAt: 'soon' }, { settings: null }])
    assert.throws(() => decodeStorageLocation(smbLocation(change)), JSON.stringify(change))
  assert.throws(() => decodeStorageLocation({ ...localLocation, state: 'offline', reason: 'x' }))
  assert.throws(() => decodeStorageLocation(smbLocation({ kind: 'nfs', settings: nfsSettings })), 'an NFS location has no credential')
})

const upstream = (overrides: Record<string, unknown> = {}) => ({
  projectId: id(1), configured: true, url: 'https://github.com/kklouzal/Harness', repositoryOwner: 'kklouzal', repositoryName: 'Harness',
  defaultBranch: 'main', branchPrefix: 'harness/harness/', defaultBranchPrefix: 'harness/harness/', autoUpdatePullRequests: true,
  fetchIntervalSeconds: 900, credentialConfigured: true, credentialUsable: true, credentialUpdatedAt: stamp, credentialExpiresAt: null,
  credentialStorageAvailable: true, revision: 2, lastFetch: { at: stamp, status: 'up_to_date', error: null, upstreamCommit: sha('a'),
    localCommit: sha('a'), nextAt: stamp }, ...overrides,
})

test('upstream views never carry a token and keep their invariants', () => {
  assert.equal(decodeUpstream(upstream(), id(1)).credentialUsable, true)
  const unset = decodeUpstream(upstream({ configured: false, url: null, repositoryOwner: null, repositoryName: null, defaultBranch: null,
    branchPrefix: null, credentialConfigured: false, credentialUsable: false, credentialUpdatedAt: null, revision: null, lastFetch: null }), id(1))
  assert.equal(upstreamDraft(unset).credentialAction, 'replace')
  for (const change of [{ configured: false }, { revision: null }, { credentialConfigured: false }, { fetchIntervalSeconds: 30 }])
    assert.throws(() => decodeUpstream(upstream(change), id(1)), JSON.stringify(change))
  // The settings link to `url`: only the address derived from the stored owner and name.
  for (const url of ['javascript:alert(1)', 'https://github.com.evil.example/kklouzal/Harness', 'https://evil.example/kklouzal/Harness',
    'http://github.com/kklouzal/Harness', 'https://github.com/kklouzal/Other', 'https://github.com/kklouzal/Harness.git',
    'https://github.com/kklouzal/Harness/'])
    assert.throws(() => decodeUpstream(upstream({ url }), id(1)), url)
  for (const change of [{ repositoryOwner: '-bad', url: 'https://github.com/-bad/Harness' },
    { repositoryName: 'x.git', url: 'https://github.com/kklouzal/x.git' }, { repositoryName: '..', url: 'https://github.com/kklouzal/..' }])
    assert.throws(() => decodeUpstream(upstream(change), id(1)), JSON.stringify(change))
  assert.throws(() => decodeUpstream({ ...upstream(), configured: false, revision: null, url: null }, id(1)), 'owner without an upstream')
  assert.throws(() => decodeUpstream(upstream(), id(2)))
})

test('upstream request bodies send the token only on replace', () => {
  const draft = upstreamDraft(decodeUpstream(upstream(), id(1)))
  const kept = upstreamRequestBody(draft, 2)
  assert.equal('token' in kept, false)
  assert.equal(kept.credentialAction, 'keep')
  assert.equal(upstreamRequestBody({ ...draft, credentialAction: 'replace', token: ' github_pat_x ' }, 2).token, 'github_pat_x')
  assert.throws(() => upstreamRequestBody({ ...draft, credentialAction: 'replace', token: '' }, 2), /token/)
  assert.throws(() => upstreamRequestBody({ ...draft, url: 'https://gitlab.com/a/b' }, 2), /github/)
  assert.throws(() => upstreamRequestBody({ ...draft, branchPrefix: 'harness' }, 2), /prefix/)
  assert.equal(upstreamRequestBody({ ...draft, url: 'https://github.com/a-b/c.git', fetchIntervalSeconds: null }, null).fetchIntervalSeconds, null)
  assert.equal(decodeUpstreamSync({ status: 'diverged', upstreamCommit: sha('a'), localCommit: sha('b'), message: 'Local main has commits.' }).status, 'diverged')
})

test('with no saved token the token is optional: a blank one keeps none', () => {
  // The form offers only "Token" then; the server fetches a public repository anonymously (action keep, no token).
  const draft = { ...upstreamDraft(decodeUpstream(upstream({ credentialConfigured: false, credentialUsable: false, credentialUpdatedAt: null }), id(1))),
    url: 'https://github.com/kklouzal/Harness' }
  assert.equal(draft.credentialAction, 'replace')
  const anonymous = upstreamRequestBody(draft, 2, false)
  assert.equal(anonymous.credentialAction, 'keep')
  assert.equal('token' in anonymous, false)
  const pasted = upstreamRequestBody({ ...draft, token: ' github_pat_y ' }, 2, false)
  assert.equal(pasted.credentialAction, 'replace')
  assert.equal(pasted.token, 'github_pat_y')
  // A saved token is replaced only by a pasted one.
  assert.throws(() => upstreamRequestBody(draft, 2, true), /token/)
})

const pullRequest = (overrides: Record<string, unknown> = {}) => ({
  conversationId: id(10), projectId: id(1), remoteBranch: 'harness/harness/add-tests-0000', number: 12,
  url: 'https://github.com/kklouzal/Harness/pull/12', state: 'open', headCommit: sha('e'), mergeCommit: null, mergedAt: null, closedAt: null,
  pushedCommit: sha('e'), pushedAt: stamp, forcedAt: null, pendingCommit: null, pushError: null, pollError: null, mergeSettled: false,
  checks: null, ...overrides,
})

test('pull requests', () => {
  assert.equal(decodePullRequestRead({ pullRequest: null }, id(10)), null)
  assert.equal(decodePullRequestRead({ pullRequest: pullRequest() }, id(10))?.number, 12)
  assert.equal(decodePullRequestRead({ pullRequest: pullRequest({ state: null, number: null, url: null,
    pushError: { code: 'permission_missing', message: 'Contents: write is missing.' } }) }, id(10))?.pushError?.code, 'permission_missing')
  assert.throws(() => decodePullRequestRead({}, id(10)))
  assert.throws(() => decodePullRequestRead({ pullRequest: pullRequest({ url: 'https://example.com/pull/12' }) }, id(10)))
  assert.throws(() => decodePullRequestRead({ pullRequest: pullRequest({ conversationId: id(11) }) }, id(10)))
  assert.equal(decodePullRequestOpened({ pullRequest: pullRequest(), created: true, push: 'created' }, id(10)).created, true)
  assert.throws(() => decodePullRequestOpened({ pullRequest: pullRequest(), created: true, push: 'rejected' }, id(10)))
})

test('pull request checks keep their state consistent with their counts', () => {
  const read = (checks: unknown) => decodePullRequestRead({ pullRequest: pullRequest({ checks }) }, id(10))?.checks
  assert.deepEqual(read({ state: 'failure', total: 5, failed: 2, partial: true }), { state: 'failure', total: 5, failed: 2, partial: true })
  assert.equal(read({ state: 'none', total: 0, failed: 0, partial: false })?.state, 'none')
  assert.equal(read({ state: 'unavailable', total: 0, failed: 0, partial: true })?.state, 'unavailable')
  for (const checks of [{ state: 'success', total: 2, failed: 1, partial: false }, { state: 'failure', total: 2, failed: 0, partial: false },
    { state: 'none', total: 1, failed: 0, partial: false }, { state: 'unavailable', total: 0, failed: 0, partial: false },
    { state: 'passed', total: 1, failed: 0, partial: false }, { state: 'failure', total: 1, failed: 2, partial: false }])
    assert.throws(() => read(checks), JSON.stringify(checks))
})

test('project terminals decode their open session and encode bounded input', () => {
  const session = { sessionId: id(501), status: 'running', exitCode: null, outputBytes: 2_500_000, rows: 30, columns: 120,
    startedAt: stamp, completedAt: null, error: null }
  const terminal = (overrides: Record<string, unknown> = {}) => ({ id: id(500), mode: 'plan', readOnly: true, state: 'open',
    createdAt: stamp, cleanupError: null, session, ...overrides })
  assert.equal(decodeCodingTerminal(terminal()).session?.outputBytes, 2_500_000, 'window offsets exceed the retained 1 MiB')
  assert.equal(decodeCodingTerminal(terminal({ state: 'unsettled', session: null, cleanupError: 'Cleanup is unconfirmed.' })).session, null)
  // CodingTerminalService.View maps the entry state and the runtime session apart: a starting or unsettled terminal
  // can carry a session; it is not shown as running, and a malformed one is still refused.
  for (const state of ['starting', 'unsettled'])
    assert.equal(decodeCodingTerminal(terminal({ state, cleanupError: state === 'unsettled' ? 'Cleanup is unconfirmed.' : null })).session, null, state)
  assert.throws(() => decodeCodingTerminal(terminal({ state: 'starting', session: { ...session, status: 'paused' } })), 'malformed session')
  for (const change of [{ readOnly: false }, { state: 'open', session: null }, { state: 'closed' }, { mode: 'review' },
    { session: { ...session, status: 'paused' } }, { session: { ...session, columns: 501 } }, { session: { ...session, sessionId: 'x' } }])
    assert.throws(() => decodeCodingTerminal(terminal(change)), JSON.stringify(change))
  assert.throws(() => decodeCodingTerminals([terminal(), terminal()]), 'duplicate terminals')
  assert.deepEqual(terminalInputBody(new TextEncoder().encode('ls -la\r')), { data: 'bHMgLWxhDQ==' })
  assert.equal(atob(terminalInputBody(new Uint8Array([0, 255, 3])).data), '\u0000\u00ff\u0003')
  assert.throws(() => terminalInputBody(new Uint8Array(0)))
  assert.throws(() => terminalInputBody(new Uint8Array(MAX_TERMINAL_INPUT_BYTES + 1)))
  assert.equal(codingPaths.terminalEvents(id(10), id(500), 1_048_577),
    `/api/conversations/${id(10)}/terminals/${id(500)}/events?offset=1048577`)
})

test('paths encode their parameters', () => {
  assert.equal(codingPaths.file(id(1), 'a b/c#.ts', { ref: 'harness/x' }), `/api/projects/${id(1)}/file?path=a%20b%2Fc%23.ts&ref=harness%2Fx`)
  assert.equal(codingPaths.files(id(1), 'src', { worktree: id(10) }), `/api/projects/${id(1)}/files?path=src&ref=worktree&conversationId=${id(10)}`)
  assert.deepEqual(defaultBranchBody(' trunk ', 4), { revision: 4, name: 'trunk' })
  for (const name of ['feature/x', 'a..b', 'x.lock', 'HEAD', '-x'])
    assert.throws(() => defaultBranchBody(name, 4), /simple branch/, name)
  assert.equal(codingPaths.diff(id(10), 'head', { path: 'x.ts' }), `/api/conversations/${id(10)}/diff?base=head&maxBytes=131072&path=x.ts`)
  assert.equal(codingPaths.checkpoints(id(10), 7), `/api/conversations/${id(10)}/checkpoints?limit=50&before=7`)
  // Check now probes the share only; Measure now also schedules the measurement (the server's default for refresh).
  assert.equal(codingPaths.projectDeletion(id(1)), `/api/projects/${id(1)}/deletion`)
  assert.equal(decodeDeletionCheck({ blocker: null }), null)
  assert.equal(decodeDeletionCheck({ blocker: 'The project is the target of 1 channel binding(s) (Site).' }), 'The project is the target of 1 channel binding(s) (Site).')
  assert.throws(() => decodeDeletionCheck({}), /deletion check/)
  assert.equal(codingPaths.storage(id(1)), `/api/projects/${id(1)}/storage`)
  assert.equal(codingPaths.storage(id(1), 'check'), `/api/projects/${id(1)}/storage?refresh=true&measure=false`)
  assert.equal(codingPaths.storage(id(1), 'measure'), `/api/projects/${id(1)}/storage?refresh=true`)
})

const totals = (overrides: Record<string, unknown> = {}) => ({ error: 1, warning: 1, information: 0, hint: 0, ...overrides })
const problemCheck = (overrides: Record<string, unknown> = {}) => ({ pack: 'python', check: 'ruff', status: 'ok', message: null,
  attemptedAt: stamp, durationMs: 840, analyzedAt: stamp, current: true, coverage: 'root', analyzedFiles: 12, truncated: false,
  totals: totals(), ...overrides })
const problem = (n: number, overrides: Record<string, unknown> = {}) => ({ id: String(n), severity: 'error', line: 3, column: 7,
  message: 'Undefined name `parse`.', source: 'ruff', code: 'F821', pack: 'python', check: 'ruff', ...overrides })
const problems = (overrides: Record<string, unknown> = {}) => ({ applies: true, activity: 'idle',
  analysis: { state: 'current', commit: sha('c'), uncommittedChanges: true, analyzedAt: stamp, filesChangedSince: false, revision: 4,
    files: 2, totals: totals() },
  checks: [problemCheck(), problemCheck({ check: 'language-server', status: 'unavailable', message: 'No reply.', analyzedAt: null,
    current: false, coverage: null, analyzedFiles: null, totals: totals({ error: 0, warning: 0 }) })],
  files: [{ path: 'src/app.py', problems: [problem(11)] }, { path: 'src/util/io.py', problems: [problem(12, { severity: 'warning', line: 0,
    column: 0, source: null, code: null })] }],
  nextCursor: 'NAp0cmVl_-', ...overrides })

test('project problems decode strictly, with their page bound', () => {
  const page = decodeProjectProblems(problems(), 200)
  assert.equal(page.analysis?.revision, 4)
  assert.deepEqual(page.files.map(file => [file.path, file.problems.map(item => [item.id, item.severity, item.line, item.column])]),
    [['src/app.py', [['11', 'error', 3, 7]]], ['src/util/io.py', [['12', 'warning', 0, 0]]]])
  assert.deepEqual(page.checks.map(check => [check.check, check.status, check.coverage]), [['ruff', 'ok', 'root'], ['language-server', 'unavailable', null]])
  assert.equal(page.nextCursor, 'NAp0cmVl_-')
  // A stale analysis says why only when files changed; it may also be stale for a check that is not current.
  assert.equal(decodeProjectProblems(problems({ analysis: { ...problems().analysis, state: 'stale', filesChangedSince: true } }), 200).analysis?.state, 'stale')
  assert.equal(decodeProjectProblems(problems({ analysis: { ...problems().analysis, state: 'stale' } }), 200).analysis?.filesChangedSince, false)
  assert.equal(decodeProjectProblems(problems({ activity: 'running' }), 200).activity, 'running')
  // The page carries at most the requested limit of problems.
  assert.throws(() => decodeProjectProblems(problems(), 1), /invalid/)
  assert.equal(decodeProjectProblems(problems(), 2).files.length, 2)
})

test('project problems: not analysed yet and no applicable pack carry no results', () => {
  const empty = { analysis: null, checks: [], files: [], nextCursor: null }
  assert.deepEqual(decodeProjectProblems(problems({ ...empty, activity: 'queued' }), 200),
    { applies: true, activity: 'queued', analysis: null, checks: [], files: [], nextCursor: null })
  assert.equal(decodeProjectProblems(problems({ ...empty, applies: false }), 200).applies, false)
  assert.deepEqual(decodeProjectProblems(problems({ files: [], nextCursor: null }), 200).files, [])
  for (const change of [{ applies: false }, { ...empty, checks: [problemCheck()] }, { ...empty, files: [{ path: 'a.py', problems: [problem(1)] }] },
    { ...empty, nextCursor: 'abc' }, { ...empty, applies: false, analysis: problems().analysis }])
    assert.throws(() => decodeProjectProblems(problems(change), 200), JSON.stringify(change))
})

test('project problems reject malformed shapes, enums and bounds', () => {
  const analysis = problems().analysis
  for (const change of [{ applies: 'yes' }, { activity: 'busy' }, { checks: undefined }, { files: {} }, { nextCursor: 'has space' },
    { nextCursor: 'x'.repeat(2049) }, { nextCursor: '' },
    { analysis: { ...analysis, state: 'old' } }, { analysis: { ...analysis, commit: 'main' } }, { analysis: { ...analysis, revision: 0 } },
    { analysis: { ...analysis, filesChangedSince: true } }, { analysis: { ...analysis, analyzedAt: 'today' } }, { analysis: { ...analysis, files: -1 } },
    { analysis: { ...analysis, totals: totals({ hint: -1 }) } }, { analysis: { ...analysis, totals: { error: 1, warning: 0, information: 0 } } },
    { checks: [problemCheck({ pack: 'Python' })] }, { checks: [problemCheck({ check: 'Ruff' })] }, { checks: [problemCheck({ status: 'crashed' })] },
    { checks: [problemCheck({ coverage: 'some' })] }, { checks: [problemCheck({ message: 'x'.repeat(1001) })] }, { checks: [problemCheck({ durationMs: -1 })] },
    { checks: [problemCheck({ analyzedFiles: 1.5 })] }, { checks: [problemCheck({ current: 'yes' })] }, { checks: [problemCheck(), problemCheck()] },
    { checks: Array.from({ length: 129 }, (_, n) => problemCheck({ check: `c${n}` })) },
    { files: [{ path: '', problems: [problem(1)] }] }, { files: [{ path: 'a'.repeat(1025), problems: [problem(1)] }] },
    { files: [{ path: 'a.py', problems: [] }] }, { files: [{ path: 'a.py', problems: [problem(1)] }, { path: 'a.py', problems: [problem(2)] }] },
    { files: [{ path: 'a.py', problems: [problem(1)] }, { path: 'b.py', problems: [problem(1)] }] },
    { files: [{ path: 'a.py', problems: [problem(1, { id: 'p1' })] }] }, { files: [{ path: 'a.py', problems: [problem(1, { severity: 'fatal' })] }] },
    { files: [{ path: 'a.py', problems: [problem(1, { line: -1 })] }] }, { files: [{ path: 'a.py', problems: [problem(1, { message: '' })] }] },
    { files: [{ path: 'a.py', problems: [problem(1, { message: 'x'.repeat(501) })] }] },
    { files: [{ path: 'a.py', problems: [problem(1, { source: 'x'.repeat(101) })] }] }, { files: [{ path: 'a.py', problems: [problem(1, { code: '' })] }] },
    { files: [{ path: 'a.py', problems: [problem(1, { pack: undefined })] }] }])
    assert.throws(() => decodeProjectProblems(problems(change), 200), JSON.stringify(change).slice(0, 200))
})

test('the analysis request decodes its activity, and the problems routes are bounded', () => {
  assert.equal(decodeProblemsAnalyze({ activity: 'queued' }), 'queued')
  assert.equal(decodeProblemsAnalyze({ activity: 'idle' }), 'idle')
  assert.throws(() => decodeProblemsAnalyze({ activity: 'done' }), /invalid/)
  assert.throws(() => decodeProblemsAnalyze(null), /invalid/)
  assert.equal(codingPaths.projectDiagnostics(id(10), { severity: 'all', limit: 200 }),
    `/api/conversations/${id(10)}/project-diagnostics?severity=all&limit=200`)
  assert.equal(codingPaths.projectDiagnostics(id(10), { severity: 'warning', limit: 50, cursor: 'a_b-c', path: 'src/a b.py' }),
    `/api/conversations/${id(10)}/project-diagnostics?severity=warning&limit=50&path=src%2Fa%20b.py&cursor=a_b-c`)
  for (const limit of [0, 501, 1.5]) assert.throws(() => codingPaths.projectDiagnostics(id(10), { severity: 'all', limit }), RangeError)
  assert.equal(codingPaths.projectDiagnosticsAnalyze(id(10)), `/api/conversations/${id(10)}/project-diagnostics/analyze`)
})

test('the user\'s sync decodes its two outcomes strictly, and its conflict refusal names the files', () => {
  assert.deepEqual(decodeSyncResult({ status: 'synced', ahead: 2, behind: 0 }), { status: 'synced', ahead: 2, behind: 0 })
  assert.deepEqual(decodeSyncResult({ status: 'up_to_date', ahead: 0, behind: 0 }), { status: 'up_to_date', ahead: 0, behind: 0 })
  for (const bad of [{ status: 'conflicts', ahead: 0, behind: 0 }, { status: 'synced', ahead: -1, behind: 0 }, { status: 'synced', ahead: 1 }, null])
    assert.throws(() => decodeSyncResult(bad), /The sync result/, JSON.stringify(bad))
  const refusal = (status: number, code: string | null, details: unknown) => new ApiError('Syncing with main conflicts in 2 files; nothing was changed.', status, code, details)
  assert.deepEqual(syncConflicts(refusal(409, 'sync_conflicts', { code: 'sync_conflicts', conflicts: ['src/a.ts', 'README.md'] })), ['src/a.ts', 'README.md'])
  // The refusal stands even when its list is unreadable: nothing was changed either way.
  assert.deepEqual(syncConflicts(refusal(409, 'sync_conflicts', { conflicts: [1] })), [])
  assert.deepEqual(syncConflicts(refusal(409, 'sync_conflicts', null)), [])
  assert.equal(syncConflicts(refusal(409, 'turn_settling', { conflicts: ['a'] })), null)
  assert.equal(syncConflicts(refusal(409, null, null)), null)
  assert.equal(syncConflicts(new Error('offline')), null)
})

test('a saved milestone is a milestone checkpoint without a run; nothing to save carries the server\'s note', () => {
  const saved = { id: id(40), sequence: 7, kind: 'milestone', runId: null, runSequence: null, label: 'Parser works', commit: sha('c'), filesChanged: 2,
    insertions: 5, deletions: 1, omittedFiles: [], available: true, branchStart: false, createdAt: '2026-11-11T10:00:00Z' }
  assert.deepEqual(decodeMilestoneSaved({ status: 'saved', checkpoint: saved, note: null }), { status: 'saved', checkpoint: saved })
  assert.deepEqual(decodeMilestoneSaved({ status: 'no_changes', checkpoint: null, note: 'Nothing changed since the last commit.' }),
    { status: 'no_changes', note: 'Nothing changed since the last commit.' })
  for (const bad of [{ status: 'saved', checkpoint: null }, { status: 'saved', checkpoint: { ...saved, kind: 'turn' } },
    { status: 'saved', checkpoint: { ...saved, runId: id(41) } }, { status: 'saved', checkpoint: { ...saved, label: null } },
    { status: 'no_changes', checkpoint: null, note: null }, { status: 'no_changes', checkpoint: saved, note: 'x' }, { status: 'kept', checkpoint: saved }])
    assert.throws(() => decodeMilestoneSaved(bad), JSON.stringify(bad))
})
