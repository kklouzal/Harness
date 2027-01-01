// Projects and coding conversations of the Chat page in isolated Chromium: the real App (vite dev server, StrictMode)
// against a stateful localhost-only HTTP/EventSource fixture of the coding API (projects,
// conversations, coding state, mode, checkpoints, diffs, rewinds, files, storage, upstream and
// pull requests, project problems). Never contacts a live service; every external request fails the run.
// Run: npm --prefix web run test:coding. HARNESS_CODING_SCREENSHOTS=<dir> also saves key states.
import assert from 'node:assert/strict'
import fs from 'node:fs/promises'
import { createRequire } from 'node:module'
import { fileURLToPath } from 'node:url'
import { companionFixtureBody } from './companion-test-fixture.mjs'
import { attentionPage } from './attention-test-fixture.mjs'
import { conversationList } from './conversation-list-fixture.mjs'
import { authState, fixtureRoutes, clientBootstrap, fixtureStorageKey, installSessionRoutes, installFetchEventStreams } from './session-test-fixture.mjs'

const WORKSPACE_NAVIGATION_KEY = fixtureStorageKey(WORKSPACE_NAVIGATION_NAME)
import { WORKSPACE_NAVIGATION_KEY as WORKSPACE_NAVIGATION_NAME } from '../web/src/workspaceNavigation.ts'
const COMPOSER_SESSION_KEY = fixtureStorageKey(COMPOSER_SESSION_NAME)
import { COMPOSER_SESSION_KEY as COMPOSER_SESSION_NAME, encodeComposerSession } from '../web/src/composerSession.ts'
import { sectionPool } from './smoke-pool-fixture.mjs'
import { dragFiles } from './file-drag-fixture.mjs'

const root = fileURLToPath(new URL('../', import.meta.url)).replace(/\/$/, '')
const require = createRequire(root + '/web/package.json')
const { createServer } = await import(require.resolve('vite'))
const { chromium } = await import(root + '/src/Harness.BrowserRuntime/node_modules/playwright/index.mjs')
const screenshots = process.env.HARNESS_CODING_SCREENSHOTS || null
if (screenshots) await fs.mkdir(screenshots, { recursive: true })

const uuid = (n) => `10000000-0000-4000-8000-${String(n).padStart(12, '0')}`
const sha = (c) => c.repeat(40)
const stamp = (minutes) => new Date(Date.UTC(2026, 9, 26, 9, minutes)).toISOString()
const agentA = uuid(1), agentB = uuid(2)
const plain = uuid(11), notes = uuid(12), c1 = uuid(31), c2 = uuid(32), c3 = uuid(33), created = uuid(34)
const p1 = uuid(21), p2 = uuid(22), p3 = uuid(23), p4 = uuid(26), c4 = uuid(36)
const runA = uuid(41), runB = uuid(42), runQ = uuid(43), job = uuid(51), questionTool = uuid(61), questionMessage = uuid(802)
const providerId = uuid(62)
// The numbered sections run concurrently (scripts/smoke-pool-fixture.mjs), each with its own context and fixture state.
const checks = [], failures = [], sections = sectionPool()
let server, browser

const project = (id, name, overrides = {}) => ({ id, name, defaultBranch: 'main', defaultAgentId: agentA, defaultProviderId: null,
  defaultModel: null, storageKind: 'local', storage: null, state: 'ready', mainCommit: sha('a'), softQuotaBytes: 10 * 1024 ** 3,
  language: { packs: null, formatOnEdit: null }, revision: 1, createdAt: stamp(0), updatedAt: stamp(0), ...overrides })
const branch = (conversationId, projectId, agentId, title, slug, overrides = {}) => ({ conversationId, projectId, agentId, title,
  branchName: `harness/${slug}`, baseCommit: sha('a'), forkedFromCheckpointId: null, status: 'active',
  worktree: { state: 'present', error: null }, mode: 'build', modeRevision: 1, syncOperation: null, lastActivityAt: stamp(5),
  createdAt: stamp(1), ...overrides })
const checkpoint = (sequence, kind, runId, label, minutes, files = 1, insertions = 4, deletions = 1) => ({ id: uuid(100 + sequence),
  sequence, kind, runId, runSequence: runId ? sequence : null, label, commit: sha(String(sequence % 10)), filesChanged: files, insertions,
  deletions, omittedFiles: [], available: true, createdAt: stamp(minutes) })
/** A conversation as the list and its ID read answer it (GET /api/conversations); a coding conversation names its project, a
 * subagent child its parent. */
const conversation = (id, agentId, title, projectId = null, parentConversationId = null) => ({ id, ownerUserId: 'fixture-user', agentId, title,
  providerId: 'provider-a', providerName: 'Fixture provider', selectedModel: 'fixture-model', reasoningEffort: null, projectId, parentConversationId })
const patch = [
  ' README.md       | 3 ++-', ' src/codingApi.ts | 2 ++', ' old.txt         | 1 -', ' 3 files changed, 4 insertions(+), 2 deletions(-)', '',
  'diff --git a/README.md b/README.md', 'index 1111111..2222222 100644', '--- a/README.md', '+++ b/README.md', '@@ -1,3 +1,3 @@',
  ' # Harness', '-Old intro', '+A local command center for agents', ' ', '+Coding mode keeps every conversation on its own branch.',
  'diff --git a/src/codingApi.ts b/src/codingApi.ts', 'new file mode 100644', 'index 0000000..3333333', '--- /dev/null',
  '+++ b/src/codingApi.ts', '@@ -0,0 +1,2 @@', "+export const codingPaths = {}", '+export type Mode = \'plan\' | \'build\'',
  'diff --git a/old.txt b/old.txt', 'deleted file mode 100644', 'index 4444444..0000000', '--- a/old.txt', '+++ /dev/null', '@@ -1 +0,0 @@', '-gone', '',
].join('\n')
const readme = '# Harness\n\nA local command center for agents.\n\n'
  + Array.from({ length: 60 }, (_, i) => `Line ${i + 5}: coding mode keeps history in git.`).join('\n') + '\n'

function fixture() {
  return {
    requests: [], errors: [],
    agents: [{ id: agentA, ownerUserId: 'fixture-user', name: 'Coder', systemPrompt: '' },
      { id: agentB, ownerUserId: 'fixture-user', name: 'Reviewer', systemPrompt: '' }],
    agentConversations: { [agentA]: [conversation(plain, agentA, 'Plain chat'), conversation(c1, agentA, 'Add the coding UI', p1),
      conversation(c3, agentA, 'Old spike', p1)], [agentB]: [conversation(c2, agentB, 'Explore the parser', p1)] },
    projects: [project(p1, 'Harness web', { revision: 3 }), project(p2, 'Scratch')],
    projectConversations: {
      [p1]: [branch(c1, p1, agentA, 'Add the coding UI', 'add-the-coding-ui-1000'),
        branch(c2, p1, agentB, 'Explore the parser', 'explore-the-parser-1000', { mode: 'plan', modeRevision: 2, lastActivityAt: stamp(4) }),
        branch(c3, p1, agentA, 'Old spike', 'old-spike-1000', { status: 'merged', lastActivityAt: stamp(3) })],
      [p2]: [], [p3]: [],
    },
    upstreams: { [p1]: { configured: true, url: 'https://github.com/example/harness-web', repositoryOwner: 'example', repositoryName: 'harness-web',
      defaultBranch: 'main', branchPrefix: null, autoUpdatePullRequests: true, fetchIntervalSeconds: 900, credentialConfigured: true,
      credentialUsable: true, credentialUpdatedAt: stamp(0), credentialExpiresAt: '2027-01-31T00:00:00Z', revision: 2,
      lastFetch: { at: stamp(3), status: 'up_to_date', error: null, upstreamCommit: sha('a'), localCommit: sha('a'), nextAt: stamp(18) } } },
    pullRequests: {},
    modes: { [c1]: { mode: 'build', revision: 1 } },
    /** Conversation -> its own number of subagents (absent: the agent's applies). */
    subagentNumbers: {},
    checkpoints: { [c1]: [checkpoint(6, 'turn', runB, 'Coder: Wire the inspector panes', 30, 3, 40, 6),
      checkpoint(5, 'snapshot', runB, null, 28, 2, 31, 4), checkpoint(4, 'turn', runA, 'Coder: Add the coding rail', 20, 2, 18, 2),
      checkpoint(3, 'snapshot', runA, null, 18), checkpoint(2, 'snapshot', runA, null, 15), checkpoint(1, 'base', null, null, 1, 0, 0, 0)] },
    // Branch details the list reports per row (GET /api/projects/{id}/conversations); merged branches are archived.
    counts: { [c1]: { ahead: 3, behind: 1 }, [c2]: { ahead: 0, behind: 2 } },
    /** Conversation, and project -> the server's refusal (409) of its deletion. */
    deleteRefusals: {}, projectRefusals: {},
    /** Conversation -> what the list reports of its work: `running` (a queued or running turn), `needsInput` (a pending question). */
    activity: {},
    rewinds: {},
    buildRequests: {},
    /** Project list reads fail (503) while set. */
    projectsUnavailable: false,
    /** Conversation -> how many coding-state reads fail (500) before they answer again. */
    codingReadFailures: {},
    /** Resolves the pending /btw answer (null: answer at once). */
    commandGate: null,
    transcripts: {},
    pendingQuestions: [],
    terminals: {},
    bodies: [],
    // Per conversation route tail: how many more requests answer 409 turn_settling (the last run's turn commit).
    settlingRefusals: {}, settlingBodies: [],
    // Remote shares (GET .../storage `location`): state, reason and the stored SMB credential view, per project.
    shares: {},
    // The account's approved remote roots (GET /api/account/remote-roots), which the project form explains.
    remoteRoots: [{ kind: 'nfs', server: 'nas.lan', export: '/srv', share: null, subdirectory: '' },
      { kind: 'smb', server: 'files.lan', export: null, share: 'projects', subdirectory: '' }],
    /** Conversation -> its snapshot's subagent list (addSubagents); every child, and each tool row's linked children. */
    subagents: {}, allSubagents: {}, subagentLinks: {},
    /** Conversation -> its Task Ledger (the snapshot's `ledger`). */
    taskLedgers: {},
    goals: {},
    /** Conversation -> its team's messages, oldest first (addTeam; GET .../team/messages in pages of TEAM_PAGE). */
    teamMessages: {},
    /** Conversation -> its isolated subagents' parked branches (GET .../coding `parkedBranches`); merges and deletes by member. */
    parked: {}, parkedMerges: [], parkedDeletes: [],
    /** Conversation -> the paths its next sync (POST .../coding/sync) conflicts in; none: the sync is clean. */
    syncConflicts: {},
    /** While set, every sync is refused (409) with this text. */
    syncRefusal: null,
    /** While true, a milestone save (POST .../checkpoints) finds nothing uncommitted. */
    milestoneNothing: false,
    /** Conversation -> its cached project problems (GET .../project-diagnostics): applies, activity, analysis, checks and flat items. */
    problems: {},
  }
}

const nasSettings = { kind: 'nfs', server: 'nas.lan', export: '/srv/exports/code', share: null, subdirectory: 'team', options: ['vers=4.1'] }
/** A project on an NFS share with one conversation; its share starts offline. */
function addRemoteProject(state) {
  state.projects.push(project(p4, 'Shared NAS', { storageKind: 'nfs', storage: nasSettings }))
  state.projectConversations[p4] = [branch(c4, p4, agentA, 'Tune the build', 'tune-the-build-1000')]
  state.agentConversations[agentA].push(conversation(c4, agentA, 'Tune the build', p4))
  state.checkpoints[c4] = [checkpoint(2, 'turn', runA, 'Coder: Cache the toolchain', 20), checkpoint(1, 'base', null, null, 1, 0, 0, 0)]
  state.shares[p4] = { state: 'offline', reason: 'The share did not answer a probe within 5 s.', checkedAt: stamp(30), credential: null }
  state.slowFirstStorageRead = new Set([p4])
}
// Project problems of the fixture: a stale analysis (one check timed out with older results) whose 203 problems span two pages.
const problemItem = (n, path, severity, line, column, message, extra = {}) => ({ path, id: String(n), severity, line, column, message,
  source: 'ruff', code: 'F821', pack: 'python', check: 'ruff', ...extra })
const problemCheck = (check, overrides = {}) => ({ pack: 'python', check, status: 'ok', message: null, attemptedAt: stamp(29), durationMs: 640,
  analyzedAt: stamp(29), current: true, coverage: 'root', analyzedFiles: 41, truncated: false,
  totals: { error: 0, warning: 0, information: 0, hint: 0 }, ...overrides })
function addProblems(state) {
  state.problems[c1] = { applies: true, activity: 'idle',
    analysis: { state: 'stale', commit: sha('c'), uncommittedChanges: true, analyzedAt: stamp(29), filesChangedSince: false, revision: 4, files: 3,
      totals: { error: 2, warning: 200, information: 0, hint: 1 } },
    checks: [problemCheck('language-server', { coverage: 'open_files', analyzedFiles: 2, totals: { error: 0, warning: 0, information: 0, hint: 1 } }),
      problemCheck('mypy', { status: 'timeout', message: 'mypy did not finish within 120 s; its earlier results are kept.', durationMs: 120_000,
        analyzedAt: stamp(20), current: false }),
      problemCheck('ruff', { totals: { error: 2, warning: 200, information: 0, hint: 0 } })],
    items: [problemItem(1, 'src/app.py', 'error', 3, 7, 'Undefined name `parse`.'),
      problemItem(2, 'src/app.py', 'error', 9, 0, 'Missing return statement.', { source: null, code: null }),
      ...Array.from({ length: 200 }, (_, i) => problemItem(10 + i, 'src/big.py', 'warning', i + 1, 101, `Line too long (${120 + i} > 100 characters).`,
        { code: 'E501' })),
      problemItem(300, 'tests/test_app.py', 'hint', 0, 0, 'Unused import `os`.', { source: null, code: null, check: 'language-server' })] }
}
/** GET .../project-diagnostics: the server's paging (path order, severity ceiling, revision-bound cursor). */
function problemsPage(state, conversationId, url) {
  const view = state.problems[conversationId] ?? { applies: false, activity: 'idle', analysis: null, checks: [], items: [] }
  if (!view.applies || !view.analysis) return { status: 200, json: { applies: view.applies, activity: view.activity, analysis: null, checks: [], files: [], nextCursor: null } }
  const limit = Number(url.searchParams.get('limit') ?? 200), cursor = url.searchParams.get('cursor')
  const ceiling = { error: 0, warning: 1, all: 3 }[url.searchParams.get('severity') ?? 'all']
  let start = 0
  if (cursor !== null) {
    const [revision, index] = Buffer.from(cursor, 'base64url').toString('utf8').split(':').map(Number)
    if (revision !== view.analysis.revision)
      return { status: 400, json: { error: 'The cached results changed since this cursor was issued; call again without cursor.' } }
    start = index
  }
  const rank = { error: 0, warning: 1, information: 2, hint: 3 }
  const matching = view.items.filter(item => rank[item.severity] <= ceiling)
  const files = []
  for (const { path, ...problem } of matching.slice(start, start + limit)) {
    if (files.at(-1)?.path !== path) files.push({ path, problems: [] })
    files.at(-1).problems.push(problem)
  }
  return { status: 200, json: { applies: true, activity: view.activity, analysis: view.analysis, checks: view.checks, files,
    nextCursor: start + limit < matching.length ? Buffer.from(`${view.analysis.revision}:${start + limit}`).toString('base64url') : null } }
}
const shareOffline = (state, projectId) => state.shares[projectId]?.state === 'offline'
const offlineRefusal = (state, projectId) => ({ status: 503, json: { code: 'project_storage_offline',
  error: `Project storage is offline: ${state.shares[projectId].reason} Runs, rewinds and pull-request actions are refused until the share is reachable; Harness never falls back to local storage.` } })
const location = (state, value) => {
  const share = state.shares[value.id]
  if (!value.storage) return { kind: 'local', state: 'online', reason: null, differences: [] }
  return { kind: value.storageKind, state: share.state, reason: share.state === 'online' ? null : share.reason, checkedAt: share.checkedAt,
    probeMilliseconds: share.state === 'online' ? 7 : null,
    source: value.storage.kind === 'nfs' ? `${value.storage.server}:${value.storage.export}${value.storage.subdirectory ? `/${value.storage.subdirectory}` : ''}`
      : `//${value.storage.server}/${value.storage.share}`, settings: value.storage,
    credential: value.storage.kind === 'smb' ? share.credential : null,
    gitConfig: value.storage.kind === 'smb' ? { 'core.symlinks': 'true', 'core.filemode': 'false', 'core.ignorecase': 'true' }
      : { 'core.symlinks': 'true', 'core.filemode': 'true', 'core.ignorecase': 'false' },
    differences: ['Hard links cannot cross between local storage and the share; dependency caches live on the share with the project.',
      'If the share stops answering, the project goes offline: runs, rewinds, git and pull-request actions are refused until it answers again; nothing falls back to local storage.',
      ...value.storage.kind === 'smb' ? ['SMB stores symbolic links as mfsymlinks files and gives every file the same mode and owner (uid/gid 1654); chmod is ignored.',
        'Executable bits are not stored: git ignores mode changes (core.filemode=false).'] : [],
      'Language-server file watching sees only changes made through Harness, not changes made directly on the file server.'] }
}

const listRow = (state, item) => ({ ...item, ahead: state.counts[item.conversationId]?.ahead ?? null,
  behind: state.counts[item.conversationId]?.behind ?? null,
  running: state.activity[item.conversationId]?.running ?? false, needsInput: state.activity[item.conversationId]?.needsInput ?? false,
  pullRequest: state.pullRequests[item.conversationId]?.number ? { number: state.pullRequests[item.conversationId].number,
    state: state.pullRequests[item.conversationId].state, url: state.pullRequests[item.conversationId].url } : null })

// A finished Plan-mode turn whose last tool asked to switch to Build (ask_user intent request_build_mode).
function planQuestion(state, conversationId, agentId) {
  const run = { id: runQ, ownerUserId: 'fixture-user', conversationId, status: 'succeeded', createdAt: stamp(10), startedAt: stamp(10),
    completedAt: stamp(12), error: null, promptTokens: null, completionTokens: null, totalTokens: null, cachedPromptTokens: null,
    cacheWritePromptTokens: null, providerId: 'provider-a', providerName: 'Fixture provider', providerModel: 'fixture-model',
    providerReasoningEffort: null }
  const tool = { id: questionTool, ownerUserId: 'fixture-user', agentId, conversationId, runId: runQ, sequence: 1, runSequence: 1,
    providerCallId: 'call-plan-ready', providerTurnId: null, providerToolName: 'ask_user', command: null, status: 'succeeded', stdout: '',
    stderr: '', error: null, exitCode: null, requestedAt: stamp(11), startedAt: stamp(11), completedAt: stamp(11),
    questions: [{ id: questionTool.replaceAll('-', ''), prompt: 'The plan is ready in .harness/plans. Switch to Build mode so I can make the change?',
      allowMultiple: false, allowCustomResponse: true, choices: [{ id: '1', label: 'Switch to Build', description: null },
        { id: '2', label: 'Keep planning', description: null }] }] }
  state.transcripts[conversationId] = {
    messages: [{ id: uuid(801), conversationId, runId: runQ, runSequence: 0, role: 'user', content: 'Plan the parser change.', createdAt: stamp(10) },
      { id: questionMessage, conversationId, runId: runQ, runSequence: 2, role: 'assistant', content: tool.questions[0].prompt, createdAt: stamp(12) }],
    runs: [run], toolExecutions: [tool] }
  state.buildRequests[conversationId] = questionTool
  state.pendingQuestions = [{ conversationId, agentId, runId: runQ, executionId: questionTool, conversationTitle: 'Explore the parser',
    agentName: 'Reviewer', createdAt: stamp(12), reminderDueAt: stamp(27) }]
}

// Subagents of a conversation (the snapshot's `subagents`, SubagentStore.ReadListAsync): a running child with a
// transcript and live tail, a queued one and a finished one, and the parent's own running turn with its latest call's rate.
const subagentIds = { running: uuid(611), queued: uuid(612), finished: uuid(613) }
const handles = { running: 'parser-audit-1', queued: 'docs-sweep-3', finished: 'lexer-tests-2' }
const childConversations = { running: uuid(621), queued: uuid(622), finished: uuid(623) }
const runOf = (id, conversationId, status, minutes, rate = null) => ({ id, ownerUserId: 'fixture-user', conversationId, status,
  createdAt: stamp(minutes), startedAt: status === 'queued' ? null : stamp(minutes), completedAt: ['queued', 'running'].includes(status) ? null : stamp(minutes + 1),
  error: null, promptTokens: null, completionTokens: null, totalTokens: null, cachedPromptTokens: null, cacheWritePromptTokens: null,
  // The derived rate is exactly outputTokens / generation time (providerTelemetry.isProviderMetrics).
  providerMetrics: rate === null ? null : { inputTokens: null, cachedInputTokens: null, outputTokens: Math.round(rate * 10), timeToFirstTokenMilliseconds: null,
    queueTimeMilliseconds: null, inputProcessingMilliseconds: null, generationMilliseconds: 10_000, meanInterTokenLatencyMilliseconds: null,
    inputTokensPerSecond: null, outputTokensPerSecond: null, overallOutputTokensPerSecond: null, derivedOutputTokensPerSecond: Math.round(rate * 10) * 1000 / 10_000 },
  providerId: 'provider-a', providerName: 'Fixture provider', providerModel: 'fixture-model', providerReasoningEffort: null })
const listed = (key, title, status, minutes, rate) => ({ id: subagentIds[key], conversationId: childConversations[key], handle: handles[key], title,
  status, createdAt: stamp(minutes), startedAt: status === 'queued' ? null : stamp(minutes),
  completedAt: ['queued', 'running'].includes(status) ? null : stamp(minutes + 1),
  retiresAt: ['finished', 'failed', 'cancelled'].includes(status) ? stamp(minutes + 61) : null,
  promptTokens: status === 'queued' ? 0 : 12_300, completionTokens: status === 'queued' ? 0 : 950, outputTokensPerSecond: rate, error: null,
  parentHandle: null, depth: 1, waitingFor: null })
function addSubagents(state, conversationId, agentId) {
  const parentRun = uuid(631), creationTool = uuid(634)
  // The parent delegated "Lexer tests" (its subagent_create row) and received its report as a wake turn's input.
  state.transcripts[conversationId] = {
    messages: [{ id: uuid(632), conversationId, runId: parentRun, runSequence: 0, role: 'user', content: 'Audit the parser in parallel.', createdAt: stamp(20) },
      { id: uuid(635), conversationId, runId: null, runSequence: null, role: 'user',
        content: `[Harness subagent result]\nSubagent: ${handles.finished}\nStatus: finished\n\nAll lexer tests pass.`, createdAt: stamp(22) }],
    runs: [runOf(parentRun, conversationId, 'running', 20, 55.5)],
    toolExecutions: [{ id: creationTool, ownerUserId: 'fixture-user', agentId, conversationId, runId: parentRun, sequence: 1, runSequence: 1,
      providerCallId: 'call-delegate', providerTurnId: uuid(636), providerToolName: 'subagent', command: 'subagent', status: 'succeeded',
      stdout: '', stderr: '', error: null, exitCode: 0, requestedAt: stamp(21), startedAt: stamp(21), completedAt: stamp(21) }] }
  state.subagents[conversationId] = { items: [listed('queued', 'Docs sweep', 'queued', 24, null),
    listed('running', 'Parser audit', 'running', 23, 42.3), listed('finished', 'Lexer tests', 'finished', 21, 61)], truncated: false }
  // Every child, listed or not, for the transcript links (GET .../subagents); the agent list names each child's parent.
  state.allSubagents[conversationId] = [...state.subagents[conversationId].items]
  state.subagentLinks[creationTool] = [listed('finished', 'Lexer tests', 'finished', 21, 61)]
  state.agentConversations[agentId].push(conversation(childConversations.running, agentId, '[Subagent] Parser audit', null, conversationId),
    conversation(childConversations.finished, agentId, '[Subagent] Lexer tests', null, conversationId),
    conversation(childConversations.queued, agentId, '[Subagent] Docs sweep', null, conversationId))
  const child = childConversations.running, childRun = subagentIds.running
  state.transcripts[child] = {
    messages: [{ id: uuid(641), conversationId: child, runId: childRun, runSequence: 0, role: 'user',
      content: 'Inspect the parser and report evidence.', createdAt: stamp(23) }],
    runs: [runOf(childRun, child, 'running', 23, 42.3)],
    toolExecutions: [{ id: uuid(642), ownerUserId: 'fixture-user', agentId, conversationId: child, runId: childRun, sequence: 1, runSequence: 1,
      providerCallId: 'call-read-parser', providerTurnId: null, providerToolName: 'file_read', command: 'file_read src/parser.ts', status: 'succeeded',
      stdout: 'export function parse() {}', stderr: '', error: null, exitCode: 0, requestedAt: stamp(23), startedAt: stamp(23), completedAt: stamp(23) }] }
}

// A nested team on top of addSubagents: parser-audit-1 created grammar-check-4 (waiting for its own subagents), which
// created token-probe-5 (waiting for a reply); fuzz-run-6's parent old-scout-9 retired, so it is listed at the top level.
// The team's messages: two tasks, a direct message and three board posts (a reply by a retired member, and a long one).
const TEAM_PAGE = 4
const teamMessage = (n, kind, sender, recipients, body, minutes, extra = {}) => ({ id: uuid(660 + n), kind, number: null, sender,
  senderRetired: false, recipients, replyTo: null, body, createdAt: stamp(minutes), ...extra })
function addTeam(state, conversationId, agentId) {
  addSubagents(state, conversationId, agentId)
  const nested = (n, handle, title, status, minutes, extra) => ({ id: uuid(614 + n), conversationId: uuid(624 + n), handle, title, status,
    createdAt: stamp(minutes), startedAt: stamp(minutes), completedAt: null, retiresAt: null, promptTokens: 2_000, completionTokens: 100,
    outputTokensPerSecond: null, error: null, waitingFor: null, ...extra })
  state.subagents[conversationId].items.unshift(
    nested(2, 'token-probe-5', 'Token probe', 'waiting', 27, { parentHandle: 'grammar-check-4', depth: 3, waitingFor: 'reply' }),
    nested(1, 'fuzz-run-6', 'Fuzz run', 'running', 26, { parentHandle: 'old-scout-9', depth: 2 }),
    nested(0, 'grammar-check-4', 'Grammar check', 'waiting', 25, { parentHandle: handles.running, depth: 2, waitingFor: 'children' }))
  state.allSubagents[conversationId] = [...state.subagents[conversationId].items]
  state.teamMessages[conversationId] = [
    teamMessage(1, 'task', 'main', [handles.running], 'Inspect the parser and report evidence.', 23),
    teamMessage(2, 'task', handles.running, ['grammar-check-4'], 'Check the grammar rules for ambiguity.', 25),
    teamMessage(3, 'post', handles.running, [], 'The tokenizer drops trailing comments.', 26, { number: 1 }),
    teamMessage(4, 'message', 'grammar-check-4', ['main', handles.running], 'Rule 12 is ambiguous;\nsee the second alternative.', 27),
    teamMessage(5, 'post', handles.finished, [handles.running], 'Confirmed by the lexer tests.', 28, { number: 2, replyTo: 1, senderRetired: true }),
    teamMessage(6, 'post', 'main', [], `Summary so far:\n${Array.from({ length: 12 }, (_, i) => `${i + 1}. Finding ${i + 1} of the audit.`).join('\n')}`, 29,
      { number: 3 })]
}

// A lead's task ledger with a part in every state, in the server's order: what is not closed, then what is. Its subagents are addSubagents' and one that retired long ago.
const retired = 'schema-notes-1'
const ledgerPart = (id, title, state, extra = {}) => ({ id, title, doneWhen: null, after: [], note: null, state, agents: [], messages: [], ...extra })
const taskLedger = (extra = {}) => ({ revision: 7, kind: 'lead', earlier: 0, earlierDone: 0, continuations: 0, maximumContinuations: 3, updatedAt: stamp(26),
  goal: 'Move the config importer to the streaming parser. Done when the old parser is gone, all tests pass and the notes for users are written.',
  parts: [
    ledgerPart('lexer', 'Test the lexer', 'ended', { doneWhen: 'Comments and escapes are covered', agents: [handles.finished] }),
    ledgerPart('parser', 'Audit the parser for places that need the whole file in memory', 'working', { after: ['schema'], agents: [handles.finished, handles.running],
      doneWhen: 'Each place is listed with a way to stream it', note: 'The second subagent took over after the first one found the shared buffer.' }),
    ledgerPart('importer', 'Switch the importer', 'waiting', { after: ['schema', 'lexer', 'parser'], doneWhen: 'The importer tests pass without the old parser' }),
    ledgerPart('errors', 'Show the line of a broken value', 'unmerged', { agents: [handles.finished] }),
    ledgerPart('limits', 'Decide how large a config file may be', 'blocked', { note: 'Which limit do you want: 10 MB as today, or none? Large customers asked for 50 MB.' }),
    ledgerPart('notes', 'Write the notes for users', 'ready', { doneWhen: 'They say what changed and what to do' }),
    ledgerPart('schema', 'Write down the config format', 'done', { doneWhen: 'Every key has a type and a default', agents: [retired] }),
    ledgerPart('cache', 'Keep the parse cache', 'dropped', { note: 'Streaming is fast enough without it.' })],
  ...extra })
// As long as a ledger may be: 40 parts, titles of 100 characters and one word that never breaks by itself.
const longLedger = () => taskLedger({ continuations: 2, goal: 'Rewrite every module. '.repeat(27).trim(),
  parts: Array.from({ length: 40 }, (_, index) => ledgerPart(`part-${index + 1}`,
    index === 5 ? 'x'.repeat(100) : `Move module ${index + 1} to the new storage layer, with its tests, its documentation and its settings page`.slice(0, 100),
    index >= 26 ? 'done' : index === 16 ? 'blocked' : index < 6 ? 'working' : index < 10 ? 'ready' : 'waiting',
    { doneWhen: 'All tests of the module pass and the old code of the module is gone. '.repeat(3).slice(0, 200).trim(), after: index < 10 || index === 16 || index >= 26 ? [] : ['part-8', 'part-9'],
      note: index === 16 ? 'The module needs a paid licence key: buy one, or say that the module may go.' : null,
      agents: index < 6 || index >= 26 ? [handles.finished, handles.running, handles.queued] : [] })) })

// Project terminals of the fixture: GET/POST .../terminals views (CodingTerminalView).
const terminalView = (terminal) => ({ id: terminal.id, mode: terminal.mode, readOnly: terminal.mode === 'plan', state: 'open', createdAt: terminal.createdAt,
  cleanupError: null, session: { sessionId: terminal.sessionId, status: 'running', exitCode: null, outputBytes: 0, rows: terminal.rows,
    columns: terminal.columns, startedAt: terminal.createdAt, completedAt: null, error: null } })
const openPullRequest = (conversationId, { projectId, branchName }) => ({ conversationId, projectId, remoteBranch: `harness/harness-web/${branchName.slice(8)}`, number: 12,
  url: 'https://github.com/example/harness-web/pull/12', state: 'open', headCommit: sha('6'), mergeCommit: null, mergedAt: null, closedAt: null,
  pushedCommit: sha('6'), pushedAt: stamp(31), forcedAt: null, pendingCommit: null, pushError: null, pollError: null, mergeSettled: false,
  checks: { state: 'failure', total: 4, failed: 1, partial: true } })
const terminalInput = (state, terminalId) => state.bodies.filter(item => item.path.endsWith(`/terminals/${terminalId}/input`))
  .map(item => Buffer.from(item.body.data, 'base64').toString('utf8')).join('')

const upstreamView = (state, projectId) => {
  const configured = state.upstreams[projectId]
  const defaults = { projectId, defaultBranchPrefix: `harness/${projectId === p1 ? 'harness-web' : 'scratch'}/`, credentialStorageAvailable: true }
  return configured ? { ...defaults, ...configured } : { ...defaults, configured: false, url: null, repositoryOwner: null, repositoryName: null,
    defaultBranch: null, branchPrefix: null, autoUpdatePullRequests: true, fetchIntervalSeconds: 900, credentialConfigured: false,
    credentialUsable: false, credentialUpdatedAt: null, credentialExpiresAt: null, revision: null, lastFetch: null }
}

const codingSection = (state, conversationId) => {
  const entry = Object.entries(state.projectConversations).flatMap(([, items]) => items).find(item => item.conversationId === conversationId)
  if (!entry) return undefined
  const items = state.checkpoints[conversationId] ?? []
  const mode = state.modes[conversationId] ?? { mode: entry.mode, revision: entry.modeRevision }
  return { projectId: entry.projectId, projectName: state.projects.find(item => item.id === entry.projectId).name, branch: entry.branchName,
    base: 'main', mainCommit: sha('a'), mode: mode.mode, modeRevision: mode.revision, worktreeState: state.worktreeStates?.[conversationId] ?? 'present', worktreeError: state.worktreeErrors?.[conversationId] ?? null, syncOperation: null,
    checkpointCount: items.length, latestCheckpoint: items[0] ?? null, pendingRewind: state.rewinds[conversationId] ?? null,
    buildRequested: mode.mode === 'plan' && state.buildRequests[conversationId] ? { questionId: state.buildRequests[conversationId] } : null,
    terminals: (state.terminals[conversationId] ?? []).map(item => ({ id: item.id, mode: item.mode, createdAt: item.createdAt, cleanupError: null })),
    projectDiagnosticsRevision: state.problems[conversationId]?.analysis?.revision ?? null,
    parkedBranches: (state.parked[conversationId] ?? []).length,
    diagnostics: entry.projectId === p1 ? [{ id: uuid(71), projectId: p1, conversationId: null, runId: null, kind: 'storage_warning',
      code: 'project_quota', message: 'The project uses 10.4 GiB, above its soft quota of 10.0 GiB. Remove finished conversations or raise the quota.',
      occurrences: 1, createdAt: stamp(4), lastSeenAt: stamp(4) }] : [] }
}
const snapshot = (state, conversationId, agentId) => {
  const coding = codingSection(state, conversationId)
  const transcript = state.transcripts[conversationId]
  return { conversationId, agentId, messages: transcript?.messages ?? [{ id: uuid(800), conversationId, runId: null, runSequence: null, role: 'user',
    content: 'Build the Coding mode UI.', createdAt: stamp(2) }], runs: transcript?.runs ?? [], reasoningMessages: [],
  toolExecutions: transcript?.toolExecutions ?? [], execJobs: state.execJobs?.[conversationId] ?? [],
  interactiveSessions: [], compactions: [], taskLedger: null, ledger: state.taskLedgers[conversationId] ?? null,
  ...(typeof state.subagentNumbers[conversationId] === 'number' ? { subagentNumber: state.subagentNumbers[conversationId] } : {}),
  ...(state.goals[conversationId] ? { goal: state.goals[conversationId] } : {}), maintenanceFailures: [], ...(coding ? { coding } : {}),
  ...(state.subagents[conversationId] ? { subagents: { ...state.subagents[conversationId],
    teamMessagesVersion: teamMessagesVersion(state.teamMessages[conversationId] ?? []) } } : {}) }
}
// The server's marker (SubagentStore.ReadListAsync): the newest message's time and id, and the team's retired senders (the
// fixture marks retirement on the messages; the server counts retired members).
const teamMessagesVersion = (messages) => [messages.at(-1)?.createdAt ?? '', messages.at(-1)?.id ?? '',
  new Set(messages.filter(item => item.senderRetired).map(item => item.sender)).size].join(':')

function pageSetup() {
  const sources = []
  window.__sources = sources
  window.EventSource = class extends EventTarget {
    static CONNECTING = 0; static OPEN = 1; static CLOSED = 2
    constructor(url) { super(); this.url = url; this.readyState = 1; this.onopen = null; this.onerror = null; sources.push(this)
      queueMicrotask(() => this.onopen?.(new Event('open'))) }
    close() { this.readyState = 2 }
  }
  window.__emit = (match, type, data) => {
    const source = [...sources].reverse().find((item) => item.readyState !== 2 && item.url.includes(match))
    if (!source) return false
    source.dispatchEvent(new MessageEvent(type, { data: JSON.stringify(data) }))
    return true
  }
}

async function route(state, request) {
  const url = new URL(request.url()), p = url.pathname, method = request.method()
  const json = (value, status = 200) => ({ status, json: value })
  const body = () => { const value = request.postDataJSON(); state.bodies.push({ method, path: p, body: value }); return value }
  if (p === '/api/health/live') return json({ status: 'live' })
  if (p === '/api/health/ready') return json({ status: 'ready', database: 'ready' })
  if (p === '/api/me') return json({ id: 'fixture-user', displayName: 'Fixture user' })
  // Stop and Stop subagent: cancels one run. state.cancelFailure refuses it once; with state.cancelEnds the run ends, as on
  // the server, else it keeps running.
  const cancelled = /^\/api\/runs\/([0-9a-f-]{36})\/cancel$/.exec(p)
  if (cancelled && method === 'POST') {
    state.cancelledRuns = [...state.cancelledRuns ?? [], cancelled[1]]
    if (state.cancelFailure) { const failure = state.cancelFailure; state.cancelFailure = null; return json({ error: failure }, 503) }
    const ended = state.cancelEnds ? Object.values(state.transcripts).flatMap(transcript => transcript.runs).find(run => run.id === cancelled[1]) : null
    return json(Object.assign(ended ?? { id: cancelled[1] }, { status: 'cancelled', ...(ended ? { completedAt: stamp(59) } : {}) }))
  }
  if (p === '/api/provider/status') return json({ provider: 'Fixture', model: 'fixture-model', status: 'reachable', contextMaximum: 262144,
    contextCapabilityStatus: 'available', compatibilityStatus: 'compatible', reservedCompletionTokens: 4096, exactPromptCountingStatus: 'not_probed' })
  if (p === '/api/settings') return json({ reservedCompletionTokens: 4096, foregroundExecTimeoutSeconds: 120, backgroundExecTimeoutSeconds: 3600,
    interactiveSessionLimit: 4, archiveSummaryTargetCharacters: 4000, recentSummaryTargetCharacters: 8000,
    compactionEnableThinking: false, taskLedgerEnabled: true, taskLedgerMaximumContinuations: 3, goalMaximumFollowUps: 50,
    compactionPromptCaching: true, memoryPromptCaching: true, skillLearningPromptCaching: true, revision: 7 })
  if (p === '/api/agents') return json(state.agents)
  if (p === '/api/provider-plugins') return json([{ type: 'fixture', displayName: 'Fixture', capabilities: 0, capabilityNames: ['chat'],
    supportedPurposes: ['chat'], configurationFields: [] }])
  if (p === '/api/providers') return json([{ scope: 'instance', id: providerId, name: 'Fixture provider', type: 'fixture', baseUrl: null, model: 'fixture-model',
    requestTimeoutSeconds: 60, enabled: true, displayOrder: 0, embeddingDimensions: null, configuration: {}, isDefaultChat: true,
    isDefaultCompaction: false, isDefaultMemoryCurator: false, isDefaultEmbedding: false, isDefaultSpeechToText: false,
    isDefaultTextToSpeech: false, isDefaultImageGeneration: false, isDefaultSkillLearning: false }])
  if (p === '/api/admin/providers') return json({ providers: [{ id: providerId, name: 'Fixture provider', type: 'fixture', baseUrl: null, model: 'fixture-model',
    requestTimeoutSeconds: 60, enabled: true, displayOrder: 0, embeddingDimensions: null, configuration: {}, isDefaultChat: true,
    isDefaultCompaction: false, isDefaultMemoryCurator: false, isDefaultEmbedding: false, isDefaultSpeechToText: false,
    isDefaultTextToSpeech: false, isDefaultImageGeneration: false, isDefaultSkillLearning: false, credential: { configured: false, kind: 'none', username: null } }], unavailableDefaultRoles: [] })
  if (/^\/api\/providers\/[^/]+\/models$/.test(p)) return json({ providerId: p.split('/')[3], providerType: 'fixture', availability: 'available',
    error: null, models: [{ id: 'fixture-model', name: null, displayName: 'Fixture model', description: null, contextMaximum: 262144,
      supportedReasoningEfforts: null, defaultReasoningEffort: null, inputModalities: ['text'], isDefault: true }] })
  if (p === '/api/notifications/state/v2') return json(attentionPage(url, state.pendingQuestions))
  if (p === '/api/push/configuration') return json({ available: false, publicKey: null, reminderSeconds: 900, secureContextRequired: true })
  if (p === '/api/https') return json({ supported: false, configured: false, state: 'unavailable', hostname: null })
  if (p === '/api/storage') return json({ error: 'Outside this fixture.' }, 503)
  if (p === '/api/account/remote-roots') return json({ roots: state.remoteRoots })
  if (p === '/api/rules') return json({ canEditGlobal: true, parser: { available: true, error: null }, knownTools: ['exec', 'file_edit'], rules: [
    { id: uuid(91), scope: 'global', projectId: null, agentId: null, kind: 'shell', effect: 'deny', access: null, pattern: 'git push --force *',
      note: 'No force pushes.', enabled: true, position: 1, defaultKey: 'force-push', source: 'settings', revision: 1, createdAt: stamp(0), updatedAt: stamp(0), validationError: null },
    { id: uuid(92), scope: 'project', projectId: p1, agentId: null, kind: 'path', effect: 'deny', access: 'write', pattern: 'deploy/**',
      note: 'Deployment files are reviewed by hand.', enabled: true, position: 1, defaultKey: null, source: 'settings', revision: 1, createdAt: stamp(0), updatedAt: stamp(0), validationError: null },
    { id: uuid(93), scope: 'project', projectId: p2, agentId: null, kind: 'tool', effect: 'deny', access: null, pattern: 'exec',
      note: 'Another project.', enabled: true, position: 1, defaultKey: null, source: 'settings', revision: 1, createdAt: stamp(0), updatedAt: stamp(0), validationError: null },
  ] })
  const sourcesOf = /^\/api\/conversations\/([^/]+)\/project-sources$/.exec(p)
  if (sourcesOf) return json({ conversationId: sourcesOf[1], agentId: agentA, title: 'Plain chat', refusal: null, entries: [], truncated: false,
    ...state.projectSources })
  if (p === '/api/conversations') return json(conversationList(url, Object.values(state.agentConversations).flat()))
  if (p === '/api/conversations/search' || p === '/api/conversations/message-search') return json([])
  const agentList = /^\/api\/agents\/([^/]+)\/conversations$/.exec(p)
  if (agentList && method === 'POST') {
    const value = { ...conversation(notes, agentList[1], body().title), lastActivityAt: stamp(50) }
    state.agentConversations[agentList[1]].push(value)
    state.transcripts[value.id] = { messages: [], runs: [], toolExecutions: [] }
    return json(value, 201)
  }
  // An agent's scheduled jobs (CronJobsView); their conversations are never in the agent's conversation list.
  const cronList = /^\/api\/agents\/([^/]+)\/cron-jobs$/.exec(p)
  if (cronList && method === 'GET') return json(state.cronJobs?.[cronList[1]] ?? [])
  // The cron editor's "Deliver results to" channels: none here.
  if (/^\/api\/agents\/[^/]+\/cron-delivery-channels$/.test(p) && method === 'GET') return json({ items: [] })
  // Run history's list of runs with what became of each result: none recorded here.
  if (/^\/api\/cron-jobs\/[^/]+\/runs$/.test(p) && method === 'GET') return json({ items: [] })
  // A running call that can move to the background (state.movable), and the cancellation of one that did.
  const mover = /^\/api\/conversations\/[^/]+\/tool-executions\/([^/]+)\/background$/.exec(p)
  if (mover) return method === 'POST' ? json({ jobId: mover[1] }) : json({ available: state.movable?.includes(mover[1]) ?? false })
  if (/^\/api\/conversations\/[^/]+\/exec-jobs\/[^/]+\/cancel$/.test(p) && state.movable) return json({ error: 'The fixture could not cancel it.' }, 503)
  if (/^\/api\/conversations\/[^/]+\/pending-question$/.test(p)) return json({ questions: [] })
  // The timer a conversation waits on after yield_until (Chat's "Paused until …" notice): none here.
  if (/^\/api\/conversations\/[^/]+\/pending-wake$/.test(p)) return json({ wake: null })


  // Coding projects.
  if (p === '/api/account/execution' && method === 'GET') {
    const value = state.environment ?? { state: 'ready', reason: null, operator_action_required: false }
    if (state.holdEnvironment) await state.holdEnvironment
    if (state.environmentUnavailable) return json({ error: 'Unable to check this account.' }, 503)
    return json({ environment: value })
  }
  if (p === '/api/projects' && method === 'GET') {
    if (state.projectsUnavailable) return json({ error: 'Projects are unavailable while the database restarts.' }, 503)
    return json(state.projects)
  }
  if (p === '/api/projects' && method === 'POST') {
    const request = body()
    if (state.refuseNewProject) {
      state.environment = { state: 'stopped', reason: 'execution_unsupported', operator_action_required: false }
      return json({ error: 'This installation has no execution environments.', code: 'execution_unsupported' }, 503)
    }
    if (state.projects.some(item => item.name.toLowerCase() === request.name.toLowerCase()))
      return json({ error: 'A project with that name already exists.' }, 409)
    const storage = request.storage
    if (storage && state.createDelayMs) await new Promise(resolve => setTimeout(resolve, state.createDelayMs))
    // The fixture's refusals: a server field error, an incompatible share (the probe's reason) and a non-empty one.
    if (storage?.server === 'refused.lan') return json({ error: 'Server must be a DNS hostname or an IPv4/IPv6 address (no port, user, path or spaces).',
      field: 'storage.server' }, 400)
    if (storage?.share === 'fat32') return json({ error: 'The share cannot hold a git project: The share does not honour exclusive create (O_EXCL), which git\'s lock files (index.lock, ref locks) rely on; concurrent git operations could corrupt the repository.' }, 409)
    if (storage?.export === '/srv/used') return json({ error: 'The share directory is not empty (old.txt); create the project on an empty export, share or subdirectory. Harness never adopts or overwrites existing files.' }, 409)
    const id = state.projects.some(item => item.id === p3) ? uuid(24) : p3
    const settings = storage ? { kind: storage.kind, server: storage.server, export: storage.export ?? null, share: storage.share ?? null,
      subdirectory: storage.subdirectory ?? null, options: storage.options ?? [] } : null
    if (storage) state.shares[id] = { state: 'online', reason: null, checkedAt: stamp(41),
      credential: storage.credential ? { configured: true, username: storage.credential.username, domain: storage.credential.domain ?? null } : null }
    const value = project(id, request.name,
      { defaultBranch: request.clone ? 'trunk' : request.defaultBranch, defaultAgentId: request.defaultAgentId,
        storageKind: storage?.kind ?? 'local', storage: settings })
    state.projects.push(value)
    state.projectConversations[value.id] ??= []
    if (state.createReceipt === 'truncated')
      return { status: 201, contentType: 'application/json', body: '{"project":', headers: { Location: '/api/projects/' + id } }
    if (state.createReceipt === 'contradictory')
      return { ...json({ project: value, omittedFiles: [], import: null }, 201), headers: { Location: '/api/projects/' + p1 } }
    // A chat that moves in: the agent's list names its project from now on.
    const chat = request.import?.conversationId && Object.values(state.agentConversations).flat().find(item => item.id === request.import.conversationId)
    if (chat) {
      chat.projectId = value.id
      state.projectConversations[value.id].push(branch(chat.id, value.id, chat.agentId, chat.title, 'plain-chat-1000'))
      state.checkpoints[chat.id] = [checkpoint(1, 'base', null, null, 40, 0, 0, 0)]
    }
    return json({ project: value, omittedFiles: request.import ? ['assets/video.mp4'] : [], import: request.import ? { files: 128, directories: 14,
      symbolicLinks: 1, bytes: 2_400_000, skippedSpecial: 0, skippedRuntime: 3, skippedRepositories: 0 } : null,
      conversation: chat ? state.projectConversations[value.id][0] : null, worktreeError: null }, 201)
  }
  const projectMatch = /^\/api\/projects\/([^/]+)(?:\/(.+))?$/.exec(p)
  if (projectMatch) {
    const [, id, tail] = projectMatch
    const current = state.projects.find(item => item.id === id)
    if (!current) return json({ error: 'Not found' }, 404)
    if (!tail && method === 'PUT') {
      const request = body()
      if (state.holdProjectUpdate) await state.holdProjectUpdate
      if (request.revision !== current.revision) return json({ error: 'The project changed; reload it.' }, 409)
      if (request.storageCredential?.action === 'replace') {
        if (request.storageCredential.username === 'refused') return json({ error: 'SMB username must be 1-256 characters without control characters.',
          field: 'storage.credential.username' }, 400)
        const share = state.shares[id]
        share.credential = { configured: true, username: request.storageCredential.username, domain: request.storageCredential.domain ?? null }
        // An offline project is remounted with the new credential at once.
        if (share.state === 'offline') Object.assign(share, { state: 'online', reason: null, checkedAt: stamp(46) })
      }
      Object.assign(current, { name: request.name, defaultAgentId: request.defaultAgentId, defaultProviderId: request.defaultProviderId,
        defaultModel: request.defaultModel, softQuotaBytes: request.softQuotaBytes, language: request.language ?? current.language,
        revision: current.revision + 1 })
      return json(current)
    }
    // What keeps the project whatever happens to its conversations (asked before any conversation is deleted for it).
    if (tail === 'deletion') {
      if (state.holdDeletionCheck) await state.holdDeletionCheck
      return json({ blocker: state.projectRefusals[id] ?? null })
    }
    if (!tail && method === 'DELETE') {
      // A failure of the project's own deletion that no pre-check can know (a share that would not unmount).
      if (state.projectDeleteFailures?.[id]) return json({ error: state.projectDeleteFailures[id] }, 503)
      if (state.projectRefusals[id]) return json({ error: state.projectRefusals[id] }, 409)
      const left = state.projectConversations[id].length
      if (left > 0) return json({ error: `The project still has ${left} conversation(s); delete them first (their deletion settles their commands and browsers).` }, 409)
      state.projects = state.projects.filter(item => item.id !== id)
      return { status: 204 }
    }
    if (tail === 'conversations' && method === 'GET') {
      // A slow list read: what the page shows before it arrives is its own state.
      if (state.conversationListDelayMs) await new Promise(resolve => setTimeout(resolve, state.conversationListDelayMs))
      return json(state.projectConversations[id].map(item => listRow(state, item)))
    }
    if (tail === 'conversations' && method === 'POST') {
      const request = body()
      if (state.holdCreation) await state.holdCreation
      const value = branch(created, id, request.agentId, request.title ?? 'New coding conversation', 'fix-the-build-1000',
        { forkedFromCheckpointId: request.forkFromCheckpointId })
      state.projectConversations[id].unshift(value)
      state.agentConversations[request.agentId].push(conversation(created, request.agentId, value.title, id))
      state.checkpoints[created] = [checkpoint(1, 'base', null, null, 40, 0, 0, 0)]
      state.subagentNumbers[created] = request.subagentNumber
      if (state.unreadableCreation) return { status: 201, contentType: 'application/json', body: '{' }
      return json({ conversation: value, worktreeError: null }, 201)
    }
    if (tail === 'upstream' && method === 'GET') return json(upstreamView(state, id))
    if (tail === 'upstream' && method === 'PUT') {
      const request = body()
      if (request.token && request.credentialAction !== 'replace') return json({ error: 'token only with replace' }, 400)
      const [, repositoryOwner, repositoryName] = /^https:\/\/github\.com\/([^/]+)\/([^/]+?)(?:\.git)?$/.exec(request.url)
      state.upstreams[id] = { ...upstreamView(state, id), url: `https://github.com/${repositoryOwner}/${repositoryName}`, repositoryOwner, repositoryName,
        defaultBranch: request.defaultBranch ?? 'main', branchPrefix: request.branchPrefix,
        autoUpdatePullRequests: request.autoUpdatePullRequests, fetchIntervalSeconds: request.fetchIntervalSeconds,
        revision: (state.upstreams[id]?.revision ?? 0) + 1, configured: true }
      return json(upstreamView(state, id))
    }
    if (tail === 'upstream/sync') return json({ status: 'up_to_date', upstreamCommit: sha('a'), localCommit: sha('a'), message: 'main is up to date with GitHub.' })
    // The first storage read of a project on a share answers late, so tree reads issued before its state is applied show up.
    if (tail === 'storage' && state.slowFirstStorageRead?.has(id)) {
      state.slowFirstStorageRead.delete(id)
      await new Promise(resolve => setTimeout(resolve, 400))
    }
    if (tail === 'storage') return json({ location: location(state, current), measurement: { historyBytes: 1_200_000_000, worktreeBytes: 8_900_000_000, dependencyBytes: 6_100_000_000,
      cacheBytes: 1_100_000_000, worktrees: 3, truncated: false, measuredAt: stamp(4) }, measuredAt: stamp(4),
    refreshRequested: (url.searchParams.get('measure') ?? url.searchParams.get('refresh')) === 'true', snapshotCount: 42, softQuotaBytes: current.softQuotaBytes,
    disk: current.storage ? null : { totalBytes: 238_000_000_000, freeBytes: 132_000_000_000 }, warnings: [] })
    // Every route that needs the tree of an offline project is refused with the storage code.
    if (['files', 'file'].includes(tail) && shareOffline(state, id)) return offlineRefusal(state, id)
    if (tail === 'conversations' && method === 'POST' && shareOffline(state, id)) return offlineRefusal(state, id)
    // ref=worktree&conversationId= reads the live working tree: no commit, and an uncommitted file.
    const worktree = url.searchParams.get('ref') === 'worktree'
    if (worktree && !url.searchParams.get('conversationId')) return json({ error: 'ref=worktree needs conversationId.' }, 400)
    const commit = worktree ? null : sha(url.searchParams.get('ref') === 'main' ? 'a' : 'b')
    if (tail === 'files') {
      const path = url.searchParams.get('path') ?? ''
      const entries = path === '' ? [{ name: 'README.md', type: 'file', mode: '100644', size: readme.length },
        { name: 'src', type: 'directory', mode: '040000', size: null }, { name: 'package.json', type: 'file', mode: '100644', size: 512 },
        ...(worktree ? [{ name: 'notes.txt', type: 'file', mode: '100644', size: 18 }, { name: ' odd\\name.txt ', type: 'file', mode: '100644', size: 4 }] : [])]
        : path === 'src' ? [{ name: 'App.tsx', type: 'file', mode: '100644', size: 8400 }, { name: 'codingApi.ts', type: 'file', mode: '100644', size: 3000 }]
          : null
      // The working tree root also holds one name that is not UTF-8: counted, not listed.
      return entries ? json({ commit, path, entries, truncated: false, omitted: worktree && path === '' ? 1 : 0 })
        : json({ error: 'The path is not a directory at this ref.' }, 404)
    }
    if (tail === 'file') {
      const path = url.searchParams.get('path')
      if (path === `.harness/plans/${c1}.md`) return json({ commit, path, size: 120, binary: false, truncated: false,
        content: '# Plan\n\n1. Add the **projects rail**.\n2. Wire the inspector panes.\n3. Verify phone layouts at 320 px.\n' })
      if (path === 'README.md') return json({ commit, path, size: readme.length, binary: false, content: readme, truncated: false })
      if (path === 'notes.txt' && worktree) return json({ commit, path, size: 18, binary: false, content: 'not committed yet\n', truncated: false })
      if (path === ' odd\\name.txt ' && worktree) return json({ commit, path, size: 4, binary: false, content: 'odd\n', truncated: false })
      // Working-tree files that Problems and Changes open in Files.
      if (path === 'src/app.py' && worktree) return json({ commit, path, size: 400, binary: false, truncated: false,
        content: Array.from({ length: 40 }, (_, i) => i === 2 ? 'value = parse(text)' : `# app line ${i + 1}`).join('\n') + '\n' })
      if (path === 'src/codingApi.ts' && worktree) return json({ commit, path, size: 60, binary: false, truncated: false,
        content: "export const codingPaths = {}\nexport type Mode = 'plan' | 'build'\n" })
      return json({ error: 'The path is not a file at this ref.' }, 404)
    }
  }

  // Slash commands (CommandRegistry): the listing and a /btw side answer whose markdown carries raw HTML.
  if (p === '/api/commands') return json({ commands: [
    { name: 'btw', description: 'Ask a side question without adding it to the conversation.', argumentHint: '<question>', source: 'builtin',
      kind: 'control', aliases: [], path: null, mcp: null },
    { name: 'undo', description: 'Undo the last turn’s file changes.', argumentHint: null, source: 'builtin', kind: 'control', aliases: [], path: null, mcp: null },
    { name: 'think', description: 'Show or select the thinking level.', argumentHint: '[level|default]', source: 'builtin', kind: 'control', aliases: [], path: null, mcp: null },
  ], diagnostics: [] })

  // The conversation's own settled deletion (the rail's Delete, and a project deleted with its conversations).
  const deletedConversation = method === 'DELETE' ? /^\/api\/conversations\/([^/]+)$/.exec(p) : null
  if (deletedConversation) {
    const id = deletedConversation[1]
    if (state.deleteRefusals[id]) return json({ error: state.deleteRefusals[id] }, 409)
    for (const key of Object.keys(state.projectConversations))
      state.projectConversations[key] = state.projectConversations[key].filter(item => item.conversationId !== id)
    for (const key of Object.keys(state.agentConversations))
      state.agentConversations[key] = state.agentConversations[key].filter(item => item.id !== id)
    return { status: 204 }
  }

  // Coding conversations.
  const conversationMatch = /^\/api\/conversations\/([^/]+)\/(.+)$/.exec(p)
  if (conversationMatch) {
    const [, id, tail] = conversationMatch
    // The conversation's MCP selection (McpConversationControl); a subagent child shows its parent's, read-only.
    if (tail === 'mcp' && method === 'GET') {
      const child = Object.values(childConversations).includes(id)
      return json({ readOnly: child, totals: { enabledTools: 1, tokenEstimate: 900 }, servers: [{ serverId: uuid(201), name: 'github',
        status: 'connected', lastError: null, enabled: true, capabilities: { prompts: false, resources: false, completions: false }, offerPrompts: true, credentialMode: 'shared', ownCredential: null,
        tools: [{ name: 'search_issues', kind: 'tool', harnessName: 'github__search_issues', title: 'Search issues',
          description: 'Searches issues.', enabled: true, readOnly: true, tokenEstimate: 900, pending: false, unavailableReason: null }] }] })
    }
    if (tail === 'commands' && method === 'POST') {
      body()
      await state.commandGate
      if (state.commandRefusal) return json({ error: state.commandRefusal }, 409)
      if (request.postDataJSON().name === 'think') return json({ command: 'think', outcome: 'reply', disposition: 'command_thinking_selected', tone: 'success',
        message: 'Thinking set to high.', turn: null,
        conversation: { ...Object.values(state.agentConversations).flat().find(item => item.id === id), reasoningEffort: 'high' } })
      // /stop: a conversation's agent by itself; "all" also ends every subagent that works.
      if (request.postDataJSON().name === 'stop') {
        const live = item => ['running', 'waiting', 'queued'].includes(item.status), team = Object.values(state.subagents).flatMap(list => list.items)
        for (const item of request.postDataJSON().arguments === 'all' ? state.subagents[id]?.items.filter(live) ?? [] : team.filter(item => item.conversationId === id && live(item)))
          Object.assign(item, { status: 'cancelled', completedAt: stamp(58), retiresAt: stamp(118), error: 'Stopped by the user.', waitingFor: null })
        return json({ command: 'stop', outcome: 'reply', disposition: 'command_stop', tone: 'success', message: 'Stopped.', turn: null, conversation: null })
      }
      if (request.postDataJSON().name === 'goal') return json({ command: 'goal', outcome: 'reply', disposition: 'command_goal', tone: 'success',
        message: 'The goal changed.', turn: null, conversation: null })
      return json({ command: 'btw', outcome: 'reply', disposition: 'side_answer', tone: 'info', conversation: null, turn: null,
        message: 'The rail lists **projects** first.\n\n<img src="x" onerror="window.__sideAnswerInjected = true">' })
    }
    const entry = Object.values(state.projectConversations).flat().find(item => item.conversationId === id)
    const offline = entry && shareOffline(state, entry.projectId)
    if (offline && (['diff', 'rewind', 'rewind/redo', 'coding/sync'].includes(tail) || /^checkpoints\/[^/]+\/diff$/.test(tail)
      || (['pull-request', 'terminals', 'checkpoints'].includes(tail) && method === 'POST'))) {
      if (method !== 'GET') body()
      return offlineRefusal(state, entry.projectId)
    }
    if (method === 'POST' && state.settlingRefusals[tail] > 0) {
      state.settlingRefusals[tail]--
      state.settlingBodies.push({ tail, body: request.postDataJSON() })
      return json({ error: 'Cannot rewind while the conversation\u2019s last turn is still settling (its changes are being committed); retry in a moment.',
        code: 'turn_settling' }, 409)
    }
    // Branch (docs/coding.md "Branch a conversation"): the history up to the place; the worktree is made after the answer.
    if (tail === 'branch' && method === 'POST') {
      const request = body(), of = state.transcripts[id].messages, at = of.findIndex(item => item.id === request.messageId)
      if (state.branchRefusal && !request.acceptFiles) return json(state.branchRefusal, 409)
      const reply = at < 0 || of[at].role === 'assistant', branchId = uuid(700 + state.bodies.length), title = `${entry.title} (branch)`
      const value = branch(branchId, entry.projectId, entry.agentId, title, 'add-the-coding-ui-branch-2000', { worktree: { state: 'pending', error: null }, lastActivityAt: stamp(55) })
      state.projectConversations[entry.projectId].unshift(value)
      const listed = { ...conversation(branchId, entry.agentId, title, entry.projectId), branchedFrom: { id, title: entry.title } }
      state.agentConversations[entry.agentId].push(listed)
      state.worktreeStates = { ...state.worktreeStates, [branchId]: 'pending' }
      state.checkpoints[branchId] = [{ ...checkpoint(5, 'turn', runA, 'Branched here', 55, 0, 0, 0), branchStart: true }, ...state.checkpoints[id].slice(2)]
      state.transcripts[branchId] = { runs: [], toolExecutions: [], messages: of.slice(0, at < 0 ? of.length : reply ? at + 1 : at)
        .map((item, index) => ({ ...item, id: uuid(750 + index), conversationId: branchId })) }
      state.branched = branchId
      return json({ conversation: listed, draft: reply ? null : { content: of[at].content, skillIds: [] } }, 201)
    }
    if (tail === 'coding') {
      if (!entry) return json({ error: 'Not a coding conversation.' }, 404)
      if (state.codingReadFailures[id] > 0) {
        state.codingReadFailures[id] -= 1
        return json({ error: 'The git view could not be read: git exited with code 128.' }, 500)
      }
      const mode = state.modes[id] ?? { mode: entry.mode, revision: entry.modeRevision }
      // The git view of an offline project reports the refusal as gitError (CodingStateAsync).
      return json({ conversation: { ...entry, mode: mode.mode, modeRevision: mode.revision }, base: 'main', planPath: `.harness/plans/${id}.md`,
        git: offline ? null : { head: entry.branchName, ahead: state.counts[id]?.ahead ?? 0, behind: state.counts[id]?.behind ?? 0, changed: [], changedTruncated: false, conflicts: [],
          invariantViolations: [] }, gitError: offline ? offlineRefusal(state, entry.projectId).json.error : null,
        latestCheckpoint: state.checkpoints[id]?.[0] ?? null,
        pendingRewind: state.rewinds[id] ?? null,
        buildRequested: mode.mode === 'plan' && state.buildRequests[id] ? { questionId: state.buildRequests[id] } : null, diagnostics: [],
        parkedBranches: state.parked[id] ?? [] })
    }
    // Parked subagent branches (CodingEndpoints): their diff, the user's merge (one conflicting fixture) and delete.
    const parkedMatch = /^parked-branches\/([^/]+)(\/diff|\/merge)?$/.exec(tail)
    if (parkedMatch) {
      const [, member, action] = parkedMatch
      const parked = (state.parked[id] ?? []).find(item => item.conversationId === member)
      if (!parked) return json({ error: 'No parked branch of this conversation has that id.' }, 404)
      if (action === '/diff') return json({ branch: parked.branch, fromCommit: sha('d'), filesChanged: 1, insertions: 2, deletions: 0, truncated: false,
        patch: 'diff --git a/src/lexer.ts b/src/lexer.ts\nindex 1111111..2222222 100644\n--- a/src/lexer.ts\n+++ b/src/lexer.ts\n@@ -1 +1,3 @@\n export const lexer = 1\n+export const tokens = 2\n+export const done = true\n' })
      if (action === '/merge') {
        state.parkedMerges.push(member)
        if (parked.handle === 'lexer-tests-2') return json({ error: 'Merging lexer-tests-2 conflicts with this conversation\u2019s branch in 1 file; nothing was changed. Ask the agent to merge it (git_sync start source: lexer-tests-2) and resolve the conflicts.',
          code: 'merge_conflicts', conflicts: ['src/lexer.ts'] }, 409)
        state.parked[id] = state.parked[id].filter(item => item !== parked)
        return json({ status: 'merged', commit: sha('e'), filesChanged: 3, insertions: 40, deletions: 5 })
      }
      if (method === 'DELETE') {
        state.parkedDeletes.push(member)
        state.parked[id] = state.parked[id].filter(item => item !== parked)
        return { status: 204 }
      }
    }
    // The user's own sync (CodingService.SyncWithBaseAsync): conflicts change nothing; a clean one records a sync
    // checkpoint without a run and the branch is no longer behind.
    if (tail === 'coding/sync') {
      state.bodies.push({ method, path: p, body: null })
      const conflicts = state.syncConflicts[id]
      if (state.syncRefusal) return json({ error: state.syncRefusal }, 409)
      if (conflicts) return json({ error: `Syncing with main conflicts in ${conflicts.length} ${conflicts.length === 1 ? 'file' : 'files'}; nothing was changed. Ask the agent to sync: it resolves the conflicts in a turn.`,
        code: 'sync_conflicts', conflicts }, 409)
      const counts = state.counts[id] ?? { ahead: 0, behind: 0 }
      if (counts.behind === 0) return json({ status: 'up_to_date', ahead: counts.ahead, behind: 0 })
      state.counts[id] = { ahead: counts.ahead, behind: 0 }
      state.checkpoints[id].unshift(checkpoint(state.checkpoints[id][0].sequence + 1, 'sync', null, 'Synced with main', 46, 0, 0, 0))
      return json({ status: 'synced', ahead: counts.ahead, behind: 0 })
    }
    if (tail === 'subagent-number' && method === 'PUT') {
      const { number } = body()
      if (number === 32) return json({ error: 'The number was refused.' }, 400)
      state.subagentNumbers[id] = number
      return { status: 204 }
    }
    if (tail === 'coding/mode') {
      const request = body()
      const buildTerminals = (state.terminals[id] ?? []).filter(item => item.mode === 'build')
      if (request.mode === 'plan' && !request.cancelRunning && buildTerminals.length > 0)
        return json({ error: 'Terminals of this conversation are still running with write access; switching to Plan mode needs them stopped.',
          runningJobs: [], openTerminals: buildTerminals.map(item => item.id) }, 409)
      if (request.mode === 'plan' && request.cancelRunning) state.terminals[id] = (state.terminals[id] ?? []).filter(item => item.mode !== 'build')
      else if (request.mode === 'plan' && !request.cancelRunning)
        return json({ error: 'Background commands of this conversation are still running with write access; switching to Plan mode needs them cancelled.',
          runningJobs: [job], openTerminals: [] }, 409)
      const current = state.modes[id] ?? { mode: entry.mode, revision: entry.modeRevision }
      state.modes[id] = { mode: request.mode, revision: current.revision + 1 }
      return json(state.modes[id])
    }
    if (tail === 'terminals' && method === 'GET') {
      const result = json((state.terminals[id] ?? []).map(terminalView))
      if (state.holdTerminalList) await state.holdTerminalList
      return result
    }
    if (tail === 'terminals' && method === 'POST') {
      const request = body()
      const items = state.terminals[id] ??= []
      if (items.length >= 2) return json({ error: 'This conversation already has 2 open terminals; close one before opening another.' }, 409)
      const n = 600 + state.bodies.filter(item => item.method === 'POST' && item.path.endsWith('/terminals')).length
      const mode = (state.modes[id] ?? { mode: entry.mode }).mode
      const terminal = { id: uuid(n), sessionId: uuid(n + 50), mode, createdAt: stamp(40), columns: request.columns, rows: request.rows }
      items.push(terminal)
      return json(terminalView(terminal), 201)
    }
    const terminalMatch = /^terminals\/([^/]+)(?:\/(input|resize))?$/.exec(tail)
    if (terminalMatch) {
      const items = state.terminals[id] ?? []
      const terminal = items.find(item => item.id === terminalMatch[1])
      if (!terminal) return json({ error: 'Terminal was not found in this conversation.' }, 404)
      if (method === 'DELETE') { state.bodies.push({ method, path: p, body: null }); state.terminals[id] = items.filter(item => item !== terminal); return { status: 204 } }
      const request = body()
      if (terminalMatch[2] === 'resize') Object.assign(terminal, { columns: request.columns, rows: request.rows })
      return { status: 204 }
    }
    if (tail === 'project-diagnostics' && method === 'GET') return problemsPage(state, id, url)
    if (tail === 'project-diagnostics/analyze' && method === 'POST') {
      state.bodies.push({ method, path: p, body: request.postData() })
      const view = state.problems[id]
      if (!view?.applies) return json({ error: 'No installed language pack applies to this project.', code: 'no_language_pack' }, 409)
      if (view.activity === 'idle') view.activity = 'queued'
      return json({ activity: view.activity }, 202)
    }
    // The user's milestone (CodingService.SaveUserMilestoneAsync): a milestone checkpoint without a run, or nothing to save.
    if (tail === 'checkpoints' && method === 'POST') {
      const request = body()
      if (state.milestoneNothing) return json({ status: 'no_changes', checkpoint: null, note: 'Nothing changed since the last commit.' })
      const item = checkpoint(state.checkpoints[id][0].sequence + 1, 'milestone', null, request.label, 48, 2, 6, 1)
      state.checkpoints[id].unshift(item)
      return json({ status: 'saved', checkpoint: item, note: null })
    }
    if (tail === 'checkpoints' && state.pageCheckpoints) {
      if (!url.searchParams.has('before')) return json({ checkpoints: state.checkpoints[id].slice(0, 3), more: true })
      if (state.pageCheckpoints === 'fail') return json({ error: 'Earlier checkpoints unavailable.' }, 503)
      return json({ checkpoints: state.checkpoints[id].slice(3), more: false })
    }
    if (tail === 'checkpoints') return json({ checkpoints: state.checkpoints[id] ?? [], more: false })
    if (/^checkpoints\/[^/]+\/diff$/.test(tail)) {
      const checkpointId = tail.split('/')[1]
      const item = state.checkpoints[id].find(value => value.id === checkpointId)
      const previous = state.checkpoints[id].find(value => value.sequence === item.sequence - 1)
      // A turn commit or milestone is diffed from its parent commit (the whole turn); a step or a branch's start from the previous checkpoint.
      const base = (item.kind === 'turn' || item.kind === 'milestone') && !item.branchStart ? 'parent' : previous ? 'previous' : 'none'
      return json({ checkpoint: item, base, from: base === 'previous' ? previous.id : null,
        fromCommit: base === 'parent' ? sha('f') : base === 'previous' ? previous.commit : null, diff: patch, truncated: false })
    }
    if (tail === 'diff' && state.cutPatch) {
      const split = patch.indexOf('diff --git a/old.txt')
      if (url.searchParams.get('path') === 'old.txt') return json({ from: sha('a'), filesChanged: 1, insertions: 0, deletions: 1,
        diff: patch.slice(split), truncated: false, omittedFiles: [] })
      return json({ from: sha('a'), filesChanged: 3, insertions: 4, deletions: 2,
        diff: patch.slice(0, split), truncated: true, omittedFiles: [] })
    }
    if (tail === 'diff') return json(url.searchParams.get('base') === 'head'
      ? { from: sha('6'), filesChanged: 0, insertions: 0, deletions: 0, diff: '', truncated: false, omittedFiles: [] }
      : { from: sha('a'), filesChanged: 3, insertions: 4, deletions: 2, diff: patch, truncated: false, omittedFiles: [] })
    if (tail === 'rewind') {
      const request = body()
      const item = state.checkpoints[id].find(value => value.id === request.checkpointId)
      state.rewindCount = (state.rewindCount ?? 0) + 1
      state.rewinds[id] = { rewindId: uuid(950 + state.rewindCount), scope: request.scope, checkpointId: item.id, sequence: item.sequence, restoredFileCount: 2,
        createdAt: stamp(45), redoable: true }
      return json({ rewindId: state.rewinds[id].rewindId, scope: request.scope, state: 'pending', checkpoint: item, restoredFiles: 2,
        branchResetTo: item.kind === 'turn' ? item.commit : null, conversationHiddenAtNextMessage: request.scope === 'files_and_conversation' })
    }
    if (tail === 'rewind/redo') {
      state.bodies.push({ method, path: p, body: null })
      if (state.redoFails) return json({ error: 'Controlled redo failure' }, 503)
      const redone = state.rewinds[id].rewindId
      delete state.rewinds[id]
      return json({ rewindId: redone, state: 'redone' })
    }
    if (tail === 'pull-request' && method === 'GET') return entry ? json({ pullRequest: state.pullRequests[id] ?? null })
      : json({ error: 'Not a coding conversation.', code: 'not_coding_conversation' }, 404)
    if (tail === 'pull-request' && method === 'POST') {
      body()
      state.pullRequests[id] = openPullRequest(id, entry)
      return json({ pullRequest: state.pullRequests[id], created: true, push: 'created' })
    }
    // Whole histories: every window reaches the first run.
    if (tail === 'history-window') return json({ fromRunId: null })
    if (tail === 'messages' && state.failHistory?.delete(id)) return json({ error: 'Controlled history failure' }, 503)
    if (tail === 'messages') return json(state.transcripts[id]?.messages ?? [{ id: uuid(800), conversationId: id, runId: null, runSequence: null,
      role: 'user', content: 'Build the Coding mode UI.', createdAt: stamp(2) }])
    if (tail === 'runs') return json(state.transcripts[id]?.runs ?? [])
    if (tail === 'tool-executions') return json(state.transcripts[id]?.toolExecutions ?? [])
    if (tail === 'edit-turn' && method === 'POST') {
      const request = body()
      return json({ message: { id: uuid(804), conversationId: id, runId: uuid(45), runSequence: 0, role: 'user', content: request.content,
        createdAt: stamp(51) }, run: { ...state.transcripts[id].runs[0], id: uuid(45), status: 'queued', startedAt: null, completedAt: null,
        createdAt: stamp(51) }, restoredFiles: 2, checkpointSequence: 4 }, 202)
    }
    if ((tail === 'turns' || tail === 'queue') && method === 'POST') {
      const request = body()
      const turn = { message: { id: uuid(803), conversationId: id, runId: uuid(44), runSequence: 0, role: 'user', content: request.content,
        createdAt: stamp(50) }, run: { ...state.transcripts[id].runs[0], id: uuid(44), status: 'queued', startedAt: null, completedAt: null,
        createdAt: stamp(50) } }
      return json(tail === 'queue' ? { disposition: 'turn', turn } : turn, 202)
    }
    if (tail === 'exec-jobs') return json(state.execJobs?.[id] ?? [])
    const execJob = tail.startsWith('exec-jobs/') && state.execJobs?.[id]?.find(item => tail === `exec-jobs/${item.id}`)
    if (execJob) return json({ ...execJob, stdoutTail: `output of ${execJob.command}`, stderrTail: '', stdoutTruncated: false, stderrTruncated: false,
      stdoutTailAvailable: true, stderrTailAvailable: true })
    if (['compactions', 'attachments'].includes(tail)) return json([])
    if (tail === 'reasoning-messages') return json([])
    if (tail === 'subagents') {
      const tool = url.searchParams.get('toolExecutionId'), subagent = url.searchParams.get('subagent')
      if ((tool === null) === (subagent === null)) return json({ error: 'Give exactly one selector.' }, 400)
      return json({ items: tool !== null ? state.subagentLinks[tool] ?? []
        : (state.allSubagents[id] ?? []).filter(item => item.id === subagent || item.handle === subagent) })
    }
    // The newest TEAM_PAGE messages created strictly before `before`, oldest first (the server's page is 100).
    if (tail === 'team/messages') {
      // A page before a (createdAt, id) cursor, both given together (the server orders uuids as their text).
      const before = url.searchParams.get('before'), beforeId = url.searchParams.get('beforeId')
      if ((before === null) !== (beforeId === null)) return json({ error: 'before and beforeId go together' }, 400)
      const older = (state.teamMessages[id] ?? []).filter(item => before === null || Date.parse(item.createdAt) < Date.parse(before)
        || Date.parse(item.createdAt) === Date.parse(before) && item.id < beforeId)
      return json({ items: older.slice(-TEAM_PAGE), hasMore: older.length > TEAM_PAGE })
    }
    if (tail === 'execution-scopes') return json({ selectionRequired: false, scopes: [] })
    if (tail === 'context-estimate') return json({ contextMaximum: 262144, promptTokens: 100, currentPromptTokens: 100,
      candidateMessageTokens: 0, availableTokens: 262044 })
  }
  return null
}

async function check(name, action) {
  try { await action(); checks.push(name) } catch (error) { failures.push({ name, error: (error.stack ?? String(error)).split('\n').slice(0, 6).join(' | ') }) }
}

async function open({ viewport = { width: 1440, height: 900 }, navigation = null, colorScheme = 'dark', theme = null, forcedColors = 'none', setup = null, search = '', auth = undefined, composer = null } = {}) {
  const state = fixture()
  setup?.(state)
  const context = await browser.newContext({ viewport, locale: 'en-US', colorScheme, forcedColors, reducedMotion: 'reduce' })
  const page = await context.newPage()
  page.setDefaultTimeout(10_000)
  page.on('pageerror', (error) => state.errors.push('page error: ' + error.message))
  page.on('console', (message) => {
    if (message.type() === 'error' && !/Failed to load resource/.test(message.text())) state.errors.push('console: ' + message.text())
  })
  await page.addInitScript(installFetchEventStreams)
  await page.addInitScript(pageSetup)
  if (theme) await page.addInitScript(value => localStorage.setItem('harness:theme', value), theme)
  if (navigation) await page.addInitScript(([key, value]) => sessionStorage.setItem(key, value), [WORKSPACE_NAVIGATION_KEY, JSON.stringify(navigation)])
  if (composer) await page.addInitScript(([key, value]) => sessionStorage.setItem(key, value), [COMPOSER_SESSION_KEY, encodeComposerSession(composer)])
  const origin = 'http://127.0.0.1:' + server.httpServer.address().port
  await page.route(fixtureRoutes(origin), async (handle) => {
    const request = handle.request(), url = new URL(request.url())
    if (url.origin !== origin) { state.errors.push('external request: ' + url.origin); return handle.abort() }
    state.requests.push({ method: request.method(), path: url.pathname, search: url.search, at: Date.now() })
    if (url.pathname.endsWith('/events')) return handle.abort()
    const response = await route(state, request)
    if (response) return handle.fulfill(response).catch(() => {})
    // The conversation header's node control, for a Harness with no devices.
    const companion = companionFixtureBody(url.pathname, request.method())
    if (companion) return handle.fulfill({ json: companion }).catch(() => {})
    state.errors.push(`unexpected API request: ${request.method()} ${url.pathname}${url.search}`)
    return handle.fulfill({ status: 404, json: { error: 'Outside the fixture' } }).catch(() => {})
  })
  await installSessionRoutes(page, { auth, bootstrap: () => clientBootstrap({ languagePacks: [{ id: 'python', language: 'Python' }] }) })
  // The first load compiles the whole app; on a busy machine that alone can take longer than any check may.
  await page.goto(origin + '/' + search + '#/chat', { timeout: 60_000 })
  // The conversation's own stream (/api/conversations/{id}/events), not a terminal's under it.
  const emitState = async (conversationId, agentId) => {
    const match = `/conversations/${conversationId}/events`
    await page.waitForFunction((value) => window.__sources.some(source => source.readyState !== 2 && source.url.includes(value)), match)
    await page.evaluate(([value, data]) => window.__emit(value, 'conversation-state', data), [match, snapshot(state, conversationId, agentId)])
  }
  const shot = async (name) => { if (screenshots) await page.screenshot({ path: `${screenshots}/${name}.png`, fullPage: false }) }
  const overflow = () => page.evaluate(() => {
    const wide = [...document.querySelectorAll('body *')].filter(element => {
      const box = element.getBoundingClientRect()
      return box.width > 0 && box.right > innerWidth + 1 && getComputedStyle(element).position !== 'fixed'
        && !element.closest('.file-diff-rows, .file-viewer-content, .coding-inspector-tabs, .dialog-tabs, .primary-navigation, .subagent-entries')
    }).map(element => `${element.tagName.toLowerCase()}.${[...element.classList].join('.')}`)
    return { scroll: document.scrollingElement.scrollWidth - innerWidth, wide: wide.slice(0, 5) }
  })
  return { context, page, state, emitState, shot, overflow }
}

const coding = { view: 'chat', agentId: agentA, conversationId: c1, settingsSection: 'connections', settingsRegistry: 'providers' }

try {
  server = await createServer({ root: root + '/web', configFile: root + '/web/vite.config.ts', server: { host: '127.0.0.1', port: 0 }, logLevel: 'error' })
  await server.listen()
  browser = await chromium.launch({ headless: true, executablePath: process.env.HARNESS_TEST_CHROMIUM_EXECUTABLE || undefined })

  // 1. The one list, project creation, coding conversations and their creation.
  sections.add(async () => {
    const { context, page, state, emitState, shot } = await open()
    const rail = page.locator('[data-view="chat"] .workspace-rail')
    await check('one list has a Projects section and a Chats section, and opens on a chat', async () => {
      await rail.getByRole('button', { name: 'Plain chat' }).waitFor()
      assert.deepEqual(await rail.locator('.rail-section h3').allTextContents(), ['Projects', 'Chats'])
      assert.deepEqual(await rail.locator('.rail-new').evaluateAll(buttons => buttons.map(button => button.ariaLabel)), ['New project', 'New conversation'])
      assert.equal(await rail.getByRole('combobox').count(), 0, 'no agent choice in the list')
      assert.equal(await page.locator('.coding-bar').count(), 0)
      await shot('desktop-conversation-list')
    })
    await check('projects list and expand into branch rows with status, mode and ahead/behind', async () => {
      await rail.locator('.project-toggle', { hasText: 'Harness web' }).click()
      const rows = rail.locator('.coding-row')
      await rows.first().waitFor()
      assert.deepEqual(await rows.locator('strong').allTextContents(), ['Add the coding UI', 'Explore the parser', 'Old spike'])
      await rail.locator('.coding-row', { hasText: 'Explore the parser' }).getByText('Plan', { exact: true }).waitFor()
      await rail.locator('.coding-row', { hasText: 'Old spike' }).getByText('Merged').waitFor()
      await rail.locator('.coding-row', { hasText: 'Add the coding UI' }).getByText('↑3 ↓1').waitFor()
      assert.equal(await rail.locator('.coding-row', { hasText: 'Add the coding UI' }).locator('.ahead-behind .visually-hidden').textContent(), '3 commits ahead of main, 1 behind')
      await rail.locator('.coding-row', { hasText: 'Explore the parser' }).getByText('↑0 ↓2').waitFor()
      assert.equal(await rail.locator('.coding-row', { hasText: 'Old spike' }).locator('.ahead-behind').count(), 0, 'an archived branch has no counts')
      await rail.locator('.coding-row', { hasText: 'Add the coding UI' }).getByText('harness/add-the-coding-ui-1000').waitFor()
      await shot('desktop-projects-rail')
      // The list read carries every row's details: no per-row coding or pull-request reads.
      assert.deepEqual(state.requests.filter(r => /^\/api\/conversations\/[^/]+\/(coding|pull-request)$/.test(r.path)), [])
      // A list owns only its items (ARIA): status lines and the empty state sit outside it.
      assert.deepEqual(await rail.getByRole('list', { name: 'Projects' }).evaluate(list => [...list.children].map(child => child.getAttribute('role'))),
        state.projects.map(() => 'listitem'))
    })
    await check('Show finished hides merged conversations, says how many, remembers the choice and brings them back', async () => {
      const titles = () => rail.locator('.coding-row strong').allTextContents()
      const filter = rail.getByRole('checkbox', { name: 'Show finished' })
      assert.equal(await filter.isChecked(), true, 'everything is shown until the user hides finished conversations')
      await filter.uncheck()
      assert.deepEqual(await titles(), ['Add the coding UI', 'Explore the parser'])
      const hidden = rail.getByRole('button', { name: '1 finished hidden' })
      await hidden.waitFor()
      // The project's count keeps the total, and the choice is stored for this account in this browser.
      assert.equal(await rail.locator('.project-toggle', { hasText: 'Harness web' }).locator('.count-badge').textContent(), '3')
      assert.deepEqual(await page.evaluate(() => Object.keys(localStorage).filter(key => key.endsWith(':coding-rail.show-finished.v1')).map(key => localStorage.getItem(key))), ['false'])
      await hidden.click()
      assert.deepEqual(await titles(), ['Add the coding UI', 'Explore the parser', 'Old spike'])
      assert.equal(await filter.isChecked(), true)
    })
    await check('a project is created from a copy of an agent workspace', async () => {
      await rail.getByRole('button', { name: /New project/ }).click()
      const dialog = page.getByRole('dialog', { name: 'New project' })
      await dialog.waitFor()
      assert.equal(await page.evaluate(() => document.activeElement?.getAttribute('required') !== null && document.activeElement?.tagName), 'INPUT')
      await dialog.getByLabel('Name').fill('Site rebuild')
      await dialog.getByText('A copy of an agent workspace').click()
      await dialog.getByRole('textbox', { name: 'Folder' }).fill('projects/site/')
      await shot('desktop-new-project-dialog')
      await dialog.getByRole('button', { name: 'Create project' }).click()
      await dialog.waitFor({ state: 'detached' })
      const posted = state.bodies.find(item => item.path === '/api/projects')
      assert.deepEqual(posted.body, { name: 'Site rebuild', defaultBranch: 'main', defaultAgentId: agentA, import: { agentId: agentA, path: 'projects/site' } })
      await rail.getByText(/Project “Site rebuild” created: copied 128 files/).waitFor()
      await rail.getByText('No conversations yet. Each one starts its own branch from main.').waitFor()
      await rail.getByText('1 large file left out of history').waitFor()
    })
    await check('a new coding conversation opens on its branch with the coding bar', async () => {
      const group = rail.locator('.project-group', { hasText: 'Site rebuild' })
      await group.getByRole('button', { name: 'New conversation' }).click()
      const dialog = page.getByRole('dialog', { name: 'New coding conversation' })
      await dialog.getByLabel('Title').fill('Fix the build')
      assert.equal(await dialog.getByRole('combobox', { name: /^Agent/ }).inputValue(), agentA)
      const subagents = dialog.getByLabel('Subagents at work at the same time')
      assert.equal(await subagents.locator('option:checked').textContent(), 'Automatic (agent)')
      await subagents.selectOption('2')
      await shot('desktop-new-coding-conversation')
      await dialog.getByRole('button', { name: 'Create conversation' }).click()
      await dialog.waitFor({ state: 'detached' })
      assert.deepEqual(state.bodies.find(item => item.path === `/api/projects/${p3}/conversations`).body,
        { title: 'Fix the build', agentId: agentA, forkFromCheckpointId: null, subagentNumber: 2 })
      await page.locator('#messages-title', { hasText: 'Fix the build' }).waitFor()
      await emitState(created, agentA)
      await page.locator('.coding-bar').getByText('harness/fix-the-build-1000').waitFor()
      await rail.locator('.coding-row[aria-current="true"]', { hasText: 'Fix the build' }).waitFor()
    })
    await check('a coding conversation header carries the MCP control beside Provider, Model, Thinking and Subagents', async () => {
      const control = page.locator('.conversation-mcp-button')
      await control.getByText('1 of 1 on').waitFor()
      // The control follows the selection controls (which share a wrapper), Subagents last among them.
      assert.equal(await control.evaluate(element => [...element.previousElementSibling.querySelectorAll('label')].at(-1)?.getAttribute('for')), 'conversation-subagents')
    })
    await check('the header shows the number of subagents and where it comes from, and changes it', async () => {
      const field = page.locator('#conversation-subagents')
      const shown = value => page.waitForFunction(expected => document.querySelector('#conversation-subagents')?.selectedOptions[0]?.textContent === expected, value)
      await shown('2')
      // Beside the open inspector the number stays in the header; Provider, Model and Thinking are in the sheet behind one button, with all the others.
      assert.equal(await field.isVisible(), true)
      await page.getByRole('button', { name: /^Conversation settings/ }).click()
      const sheet = page.getByRole('dialog', { name: 'Conversation settings' })
      assert.equal(await field.locator('option').first().textContent(), 'Automatic (agent)')
      await field.selectOption({ label: 'None' })
      await shown('None')
      await page.waitForFunction(() => !document.querySelector('#conversation-subagents').disabled)
      assert.equal(state.subagentNumbers[created], 0)
      // A refused change leaves the number as it is and says why.
      await field.selectOption({ label: '32' })
      await sheet.getByRole('alert').filter({ hasText: 'The number was refused.' }).waitFor()
      await shown('None')
      await field.selectOption({ label: 'Automatic (agent)' })
      await shown('Automatic (agent)')
      assert.deepEqual(state.bodies.filter(item => item.path === `/api/conversations/${created}/subagent-number`).map(item => item.body),
        [{ number: 0 }, { number: 32 }, { number: null }])
      assert.equal(await page.getByText('The number was refused.').count(), 0)
      // Changed elsewhere: it arrives with the live state.
      state.subagentNumbers[created] = 5
      await emitState(created, agentA)
      await shown('5')
      await shot('desktop-subagents-field')
      await sheet.getByRole('button', { name: 'Done' }).click()
      await sheet.waitFor({ state: 'detached' })
    })
    await check('a project is cloned from GitHub with a write-only token', async () => {
      await rail.getByRole('button', { name: /New project/ }).click()
      const dialog = page.getByRole('dialog', { name: 'New project' })
      await dialog.getByLabel('Name').fill('Upstream clone')
      await dialog.getByText('A clone of a GitHub repository').click()
      assert.equal(await dialog.getByText('More options').count(), 0, 'a clone takes the repository default branch')
      await dialog.getByRole('textbox', { name: 'Repository URL' }).fill('https://github.com/example/upstream-clone')
      await dialog.getByLabel(/Access token/).fill('github_pat_fixture')
      assert.equal(await dialog.getByLabel(/Access token/).getAttribute('type'), 'password')
      await dialog.getByRole('button', { name: 'Create project' }).click()
      await dialog.waitFor({ state: 'detached' })
      assert.deepEqual(state.bodies.filter(item => item.path === '/api/projects').at(-1).body, { name: 'Upstream clone', defaultAgentId: agentA,
        clone: { url: 'https://github.com/example/upstream-clone', token: 'github_pat_fixture' } })
      await rail.locator('.project-toggle', { hasText: 'Upstream clone' }).getByText('trunk').waitFor()
    })
    await check('no unexpected requests or page errors (creation)', () => assert.deepEqual(state.errors, []))
    await context.close()
  })

  // 1b. The chosen conversation decides whether the page shows the coding controls. A coding conversation is listed under
  // its project only, a chat under Chats only, and each keeps its own draft.
  sections.add(async () => {
    const { context, page, state, emitState } = await open()
    const rail = page.locator('[data-view="chat"] .workspace-rail')
    const title = page.locator('#messages-title')
    const chats = () => rail.locator('.conversation-row strong').allTextContents()
    const reads = (from = 0) => state.requests.slice(from).filter(r => r.path === '/api/conversations').map(r => r.search)
    const liveStreams = () => page.evaluate(() => window.__sources.filter(source => source.readyState !== 2 && /\/conversations\/[^/]+\/events/.test(source.url))
      .map(source => source.url.split('/')[3]))
    const streamsOnly = id => page.waitForFunction(id => { const live = window.__sources.filter(source => source.readyState !== 2 && /\/conversations\/[^/]+\/events/.test(source.url)); return live.length === 1 && live[0].url.includes(id) }, id)
    const navigation = () => page.evaluate((key) => JSON.parse(sessionStorage.getItem(key) ?? 'null'), WORKSPACE_NAVIGATION_KEY)
    await check('a coding conversation of another agent opens with the coding controls after one read of that conversation', async () => {
      await title.filter({ hasText: 'Plain chat' }).waitFor()
      assert.deepEqual(await chats(), ['Plain chat'], 'coding conversations are listed under their project')
      await page.locator('#message').fill('A chat draft')
      await rail.locator('.project-toggle', { hasText: 'Harness web' }).click()
      const from = state.requests.length
      await rail.locator('.coding-row', { hasText: 'Explore the parser' }).click()
      await title.filter({ hasText: 'Explore the parser' }).waitFor()
      await emitState(c2, agentB)
      await page.locator('.coding-bar').getByText('harness/explore-the-parser-1000').waitFor()
      await rail.locator('.coding-row[aria-current="true"]', { hasText: 'Explore the parser' }).waitFor()
      assert.deepEqual(reads(from), [`?ids=${c2}`])
      assert.deepEqual(await chats(), ['Plain chat'])
      assert.equal(await page.locator('#message').inputValue(), '')
      await streamsOnly(c2)
      await page.locator('#message').fill('A coding draft')
    })
    await check('a chat brings the plain page back, with its own draft and no read of the list', async () => {
      const from = state.requests.length
      await rail.getByRole('button', { name: 'Plain chat' }).click()
      await title.filter({ hasText: 'Plain chat' }).waitFor()
      assert.equal(await page.locator('.coding-bar').count(), 0)
      assert.equal(await page.locator('#message').inputValue(), 'A chat draft')
      assert.equal(await rail.locator('[aria-current="true"]').count(), 1)
      await streamsOnly(plain)
      await rail.locator('.coding-row', { hasText: 'Explore the parser' }).click()
      await title.filter({ hasText: 'Explore the parser' }).waitFor()
      assert.equal(await page.locator('#message').inputValue(), 'A coding draft')
      assert.deepEqual(reads(from), [])
    })
    await check('a reload restores the coding conversation, and the chats are still listed', async () => {
      const saved = await navigation()
      assert.deepEqual([saved.agentId, saved.conversationId, 'chatMode' in saved, 'otherModeSelection' in saved], [agentB, c2, false, false])
      await page.reload()
      await title.filter({ hasText: 'Explore the parser' }).waitFor()
      await emitState(c2, agentB)
      await rail.locator('.coding-row[aria-current="true"]', { hasText: 'Explore the parser' }).waitFor()
      assert.deepEqual(await chats(), ['Plain chat'])
    })
    await check('New conversation asks for the agent, the one used last chosen, and works by keyboard alone', async () => {
      const from = state.bodies.length
      const start = rail.getByRole('region', { name: 'Chats' }).getByRole('button', { name: 'New conversation', exact: true })
      const dialog = page.getByRole('dialog', { name: 'New conversation' })
      await start.focus()
      await page.keyboard.press('Enter')
      await dialog.waitFor()
      const chosen = () => dialog.getByRole('radio', { checked: true }).evaluate(radio => [radio.closest('label').textContent, radio === document.activeElement])
      assert.deepEqual(await chosen(), ['Reviewerlast used', true])
      await page.keyboard.press('Escape')
      await dialog.waitFor({ state: 'detached' })
      assert.equal(await start.evaluate(button => button === document.activeElement), true, 'focus returns to the button')
      await page.keyboard.press('Enter')
      await page.keyboard.press('ArrowUp')
      assert.deepEqual(await chosen(), ['Coder', true])
      await page.keyboard.press('Enter')
      await dialog.waitFor({ state: 'detached' })
      await title.filter({ hasText: 'New conversation' }).waitFor()
      assert.deepEqual(state.bodies.slice(from).map(item => item.path), [`/api/agents/${agentA}/conversations`])
      assert.deepEqual(await chats(), ['New conversation', 'Plain chat'])
      assert.equal(await page.evaluate(() => document.activeElement?.id), 'message')
      assert.equal(await page.locator('.coding-bar').count(), 0)
    })
    await check('a title typed in the dialog is not lost without a question, and names the conversation', async () => {
      const dialog = page.getByRole('dialog', { name: 'New conversation' })
      await rail.getByRole('region', { name: 'Chats' }).getByRole('button', { name: 'New conversation', exact: true }).click()
      await dialog.getByLabel('Title').fill('Notes')
      await page.keyboard.press('Escape')
      await page.getByRole('dialog', { name: 'Discard unsaved changes?' }).getByRole('button', { name: 'Keep editing' }).click()
      state.agentConversations[agentA] = state.agentConversations[agentA].filter(item => item.id !== notes)
      await dialog.getByRole('button', { name: 'Start chat' }).click()
      await dialog.waitFor({ state: 'detached' })
      await title.filter({ hasText: 'Notes' }).waitFor()
      assert.equal(state.bodies.at(-1).body.title, 'Notes')
    })
    await check('one list: no unexpected requests or page errors', () => assert.deepEqual(state.errors, []))
    await context.close()
  })
  // What an earlier version saved still opens: its mode is no longer a choice, its conversation is.
  sections.add(async () => {
    for (const [saved, shown] of [
      [{ ...coding, chatMode: 'coding', otherModeSelection: { agentId: agentA, conversationId: plain } }, 'Add the coding UI'],
      [{ ...coding, conversationId: plain, chatMode: 'conversation', otherModeSelection: { agentId: agentB, conversationId: c2 } }, 'Plain chat'],
      // Coding mode without a conversation, but one in the other mode.
      [{ ...coding, conversationId: null, chatMode: 'coding', otherModeSelection: { agentId: agentA, conversationId: plain } }, 'Plain chat'],
    ]) {
      const { context, page, state } = await open({ navigation: saved })
      await check(`navigation saved by an earlier version opens ${shown} (${saved.chatMode}, ${saved.conversationId ? 'chosen' : 'none chosen'})`, async () => {
        await page.locator('#messages-title', { hasText: shown }).waitFor()
        assert.deepEqual(state.errors, [])
      })
      await context.close()
    }
  })

  // 1c. A coding conversation opened from Needs input shows the coding controls and stays under its project.
  sections.add(async () => {
    const { context, page, state, emitState } = await open({ setup: (value) => planQuestion(value, c2, agentB) })
    const rail = page.locator('[data-view="chat"] .workspace-rail')
    await check('a Needs input entry for a coding conversation opens it with the coding controls', async () => {
      await page.locator('#messages-title', { hasText: 'Plain chat' }).waitFor()
      await rail.locator('.conversation-needs-input', { hasText: 'Explore the parser' }).click()
      await page.locator('#messages-title', { hasText: 'Explore the parser' }).waitFor()
      await emitState(c2, agentB)
      await page.locator('.coding-bar').getByText('harness/explore-the-parser-1000').waitFor()
      await rail.locator('.coding-row[aria-current="true"]', { hasText: 'Explore the parser' }).waitFor()
      assert.deepEqual(await rail.locator('.conversation-row strong').allTextContents(), ['Plain chat'])
    })
    await check('needs input: no unexpected requests or page errors', () => assert.deepEqual(state.errors, []))
    await context.close()
  })

  // 1d. Rail rows say which conversations are working or wait for an answer; the selected row follows its live state.
  sections.add(async () => {
    const { context, page, state, emitState, shot } = await open({ navigation: coding, setup: (value) => {
      // The list still says c1 is working (a stale read); c2's question waits; c3 is idle.
      value.activity = { [c1]: { running: true, needsInput: false }, [c2]: { running: false, needsInput: true } }
    } })
    const rail = page.locator('[data-view="chat"] .workspace-rail')
    const row = (title) => rail.locator('.coding-row', { hasText: title })
    const listReads = () => state.requests.filter(r => r.path === `/api/projects/${p1}/conversations` && r.method === 'GET').length
    await page.locator('#messages-title', { hasText: 'Add the coding UI' }).waitFor()
    await emitState(c1, agentA)
    await check('rail rows show Needs input and Working from the list; the selected row shows its live state instead', async () => {
      await row('Explore the parser').getByText('Needs input', { exact: true }).waitFor()
      assert.equal(await row('Explore the parser').getByText('Working', { exact: true }).count(), 0)
      assert.equal(await row('Old spike').locator('.tone-badge').count(), 1, 'an idle row has only its status')
      // The selected conversation has no active run in its transcript, whatever the list read said.
      assert.equal(await row('Add the coding UI').getByText('Working', { exact: true }).count(), 0)
      await shot('desktop-rail-activity')
    })
    await check('the list and the open conversation share one read of the project’s GitHub settings', () =>
      assert.equal(state.requests.filter(r => r.path === `/api/projects/${p1}/upstream`).length, 1))
    await check('a turn starting in the selected conversation shows Working on its row and re-reads the list once', async () => {
      const bar = page.locator('.coding-bar')
      const plan = bar.getByRole('button', { name: 'Plan', exact: true })
      await plan.click()
      const stopJobs = bar.getByRole('button', { name: 'Cancel 1 job and switch' })
      await stopJobs.waitFor()
      const before = listReads()
      state.transcripts[c1] = { messages: [{ id: uuid(800), conversationId: c1, runId: null, runSequence: null, role: 'user',
        content: 'Build the Coding mode UI.', createdAt: stamp(2) }], toolExecutions: [],
      runs: [{ id: runA, ownerUserId: 'fixture-user', conversationId: c1, status: 'running', createdAt: stamp(10), startedAt: stamp(10),
        completedAt: null, error: null, promptTokens: null, completionTokens: null, totalTokens: null, cachedPromptTokens: null,
        cacheWritePromptTokens: null, providerId: 'provider-a', providerName: 'Fixture provider', providerModel: 'fixture-model',
        providerReasoningEffort: null }] }
      await emitState(c1, agentA)
      await row('Add the coding UI').getByText('Working', { exact: true }).waitFor()
      for (let attempt = 0; attempt < 50 && listReads() === before; attempt++) await page.waitForTimeout(50)
      await page.waitForTimeout(300)
      assert.equal(listReads(), before + 1, 'the run start re-reads the project rows once, with no polling')
      assert.equal(await plan.isDisabled(), true)
      assert.equal(await stopJobs.count(), 0, 'a new turn withdraws the previous cancellation offer')
      state.transcripts[c1].runs[0] = { ...state.transcripts[c1].runs[0], status: 'succeeded', completedAt: stamp(12) }
      await emitState(c1, agentA)
      await page.waitForFunction(() => !document.querySelector('.coding-bar .mode-toggle button')?.disabled)
      assert.equal(await stopJobs.count(), 0)
      assert.equal(state.bodies.some(item => item.path.endsWith('/coding/mode') && item.body.cancelRunning), false)
      // The end re-reads the rows once more; answered later, that read would take back what the next check shows.
      for (let attempt = 0; attempt < 50 && listReads() === before + 1; attempt++) await page.waitForTimeout(50)
      await page.waitForTimeout(100)
      assert.equal(listReads(), before + 2)
    })
    await check('the row of another conversation says Working when its turn starts, without a read, and follows its end with one', async () => {
      const emit = (type, data) => page.evaluate(([kind, value]) => window.__emit('/notifications/events/v2', kind, value), [type, data])
      const ended = (id, conversationId) => emit('notification', { id, kind: 'turn_completed', conversationId, agentId: agentA, runId: uuid(id), questionExecutionId: null,
        conversationTitle: 'A coding conversation', agentName: 'Alpha agent', createdAt: stamp(21) })
      const before = listReads()
      for (const id of [c2, c3]) await emit('conversations-changed', { change: 'activity', conversationId: id, at: stamp(20) })
      await row('Old spike').getByText('Working', { exact: true }).waitFor()
      await row('Explore the parser').getByText('Working', { exact: true }).waitFor()
      await row('Explore the parser').getByText('Needs input', { exact: true }).waitFor()
      assert.equal(listReads(), before)
      state.activity = { [c2]: { running: false, needsInput: true } }
      await ended(810, c3)
      await row('Old spike').getByText('Working', { exact: true }).waitFor({ state: 'detached' })
      await row('Explore the parser').getByText('Working', { exact: true }).waitFor({ state: 'detached' })
      await row('Explore the parser').getByText('Needs input', { exact: true }).waitFor()
      // The selected conversation's own end and one no project lists here read nothing.
      await ended(811, c1)
      await ended(812, plain)
      await page.waitForTimeout(300)
      assert.equal(listReads(), before + 1)
    })
    await check('rail activity: no unexpected requests or page errors', () => assert.deepEqual(state.errors, []))
    await context.close()
  })

  // 1e. A project is deleted together with its conversations: one confirmation, the conversations in order, then the
  // project; a refused conversation stops it, and the selected conversation is no longer shown once it is gone.
  sections.add(async () => {
    const { context, page, state, emitState, shot } = await open({ navigation: coding, setup: (value) => {
      value.deleteRefusals[c2] = 'The conversation has a running turn. Stop it first.'
    } })
    const rail = page.locator('[data-view="chat"] .workspace-rail')
    const deletes = () => state.requests.filter(r => r.method === 'DELETE').map(r => r.path)
    await page.locator('#messages-title', { hasText: 'Add the coding UI' }).waitFor()
    await emitState(c1, agentA)
    await rail.getByRole('button', { name: 'Settings for Harness web' }).click()
    const dialog = page.getByRole('dialog', { name: 'Project settings' })
    await dialog.getByRole('tab', { name: 'Delete' }).click()
    await check('the Delete tab names the conversations and what is lost and kept, behind one confirmation', async () => {
      const panel = dialog.locator('.danger-panel')
      await panel.getByText('This also deletes the project’s 3 conversations:').waitFor()
      await panel.getByText(/their transcripts, their branches and worktrees with any work that was not merged or pushed, and their checkpoints/).waitFor()
      await panel.getByText(/Branches and pull requests already on GitHub stay there/).waitFor()
      await panel.getByRole('button', { name: 'Delete project and its 3 conversations' }).click()
      const confirm = panel.getByRole('button', { name: 'Confirm delete' })
      assert.match(await confirm.getAttribute('title'), /^Delete “Harness web” and its 3 conversations, with their transcripts, branches, unmerged work and checkpoints/)
      assert.deepEqual(deletes(), [], 'nothing is deleted before the confirmation')
      await shot('desktop-delete-project-confirm')
    })
    await check('a channel binding that targets the project stops the deletion before any conversation is deleted', async () => {
      state.projectRefusals[p1] = 'The project is the target of 1 channel binding(s) (Cloak #dev); remove the project from those bindings or delete them first (Channel Bindings).'
      const deletion = Promise.withResolvers()
      state.holdDeletionCheck = deletion.promise
      try {
        await dialog.getByRole('button', { name: 'Confirm delete' }).click()
        await dialog.getByText('Checking that the project can be deleted…').waitFor()
        const tab = dialog.getByRole('tab', { name: 'Delete' })
        await tab.press('Home')
        assert.equal(await tab.getAttribute('aria-selected'), 'true', 'keyboard tab navigation cannot abandon an active deletion')
        await page.keyboard.press('Escape')
        assert.equal(await dialog.isVisible(), true)
      } finally { deletion.resolve(); delete state.holdDeletionCheck }
      await dialog.getByRole('alert').getByText(/The project is the target of 1 channel binding\(s\) \(Cloak #dev\).* Nothing was deleted\./).waitFor()
      assert.deepEqual(deletes(), [], 'no conversation and no project was deleted')
      assert.deepEqual(await rail.locator('.coding-row strong').allTextContents(), ['Add the coding UI', 'Explore the parser', 'Old spike'])
      delete state.projectRefusals[p1]
      await dialog.getByRole('button', { name: 'Delete project and its 3 conversations' }).click()
    })
    await check('a refused conversation stops the deletion, is named with the server’s reason, and the project is kept', async () => {
      await dialog.getByRole('button', { name: 'Confirm delete' }).click()
      const alert = dialog.getByRole('alert')
      await alert.getByText(/“Explore the parser” was not deleted: The conversation has a running turn\. Stop it first\. 1 of 3 conversations were deleted and the project was kept\./).waitFor()
      assert.deepEqual(deletes(), [`/api/conversations/${c1}`, `/api/conversations/${c2}`], 'in list order, stopping at the refusal')
      // What was deleted stays deleted: the rail reads the two that are left, and the offer follows.
      await dialog.getByRole('button', { name: 'Delete project and its 2 conversations' }).waitFor()
      assert.deepEqual(await rail.locator('.coding-row strong').allTextContents(), ['Explore the parser', 'Old spike'])
      await shot('desktop-delete-project-refused')
    })
    await check('the selected conversation is no longer shown once it was deleted', async () => {
      await page.waitForFunction(() => !document.querySelector('#messages-title')?.textContent?.includes('Add the coding UI'))
      assert.equal(await page.locator('.coding-bar').count(), 0)
      assert.equal(await rail.locator('.coding-row[aria-current="true"]').count(), 0)
    })
    await check('deleting again finishes: the remaining conversations in order, then the project', async () => {
      delete state.deleteRefusals[c2]
      // The project's own deletion fails once after its conversations are gone: the dialog says exactly what is left,
      // and the plain delete finishes it.
      state.projectDeleteFailures = { [p1]: 'The share is busy and could not be unmounted.' }
      // The list read that follows is slow: the rows leave the rail with the message, not with that read.
      state.conversationListDelayMs = 400
      await dialog.getByRole('button', { name: 'Delete project and its 2 conversations' }).click()
      await dialog.getByRole('button', { name: 'Confirm delete' }).click()
      await dialog.getByRole('alert').getByText('All 2 conversations were deleted, but the project itself was not: The share is busy and could not be unmounted. Nothing else is lost; Delete project again finishes it.').waitFor()
      assert.deepEqual(await rail.locator('.coding-row strong').allTextContents(), [])
      state.conversationListDelayMs = 0
      state.projectDeleteFailures = {}
      await dialog.getByRole('button', { name: 'Delete project', exact: true }).click()
      await dialog.getByRole('button', { name: 'Confirm delete' }).click()
      await dialog.waitFor({ state: 'detached' })
      assert.deepEqual(deletes().slice(2), [`/api/conversations/${c2}`, `/api/conversations/${c3}`, `/api/projects/${p1}`, `/api/projects/${p1}`])
      await rail.getByText('Project “Harness web” deleted.').waitFor()
      assert.equal(await rail.locator('.project-toggle', { hasText: 'Harness web' }).count(), 0)
      await rail.locator('.project-toggle', { hasText: 'Scratch' }).waitFor()
    })
    await check('a project without conversations keeps the plain delete, and the server’s refusal of the project is shown', async () => {
      state.projectRefusals[p2] = 'A channel binding targets this project (Cloak #dev); remove the project from those bindings or delete them first (Channel Bindings).'
      await rail.getByRole('button', { name: 'Settings for Scratch' }).click()
      const scratch = page.getByRole('dialog', { name: 'Project settings' })
      await scratch.getByRole('tab', { name: 'Delete' }).click()
      // The project was never expanded in the rail: the tab read its conversations itself before offering anything.
      await scratch.getByRole('button', { name: 'Delete project', exact: true }).click()
      assert.equal(state.requests.filter(r => r.path === `/api/projects/${p2}/conversations`).length, 1)
      assert.equal(await scratch.getByText(/This also deletes/).count(), 0)
      await scratch.getByRole('button', { name: 'Confirm delete' }).click()
      await scratch.getByRole('alert').getByText(state.projectRefusals[p2]).waitFor()
      assert.deepEqual(deletes().slice(6), [`/api/projects/${p2}`])
      await rail.locator('.project-toggle', { hasText: 'Scratch' }).waitFor()
    })
    await check('delete project: no unexpected requests or page errors', () => assert.deepEqual(state.errors, []))
    await context.close()
  })

  // A scheduled job asked a question: its conversation is not a Chat conversation, so the entry opens Cron's run history.
  sections.add(async () => {
    const cronConversation = uuid(950), cronJob = uuid(951)
    const { context, page, state, emitState, shot } = await open({ setup: (value) => {
      value.cronJobs = { [agentA]: [{ id: cronJob, ownerUserId: 'fixture-user', agentId: agentA, prompt: 'Check the nightly build', intervalSeconds: 86_400,
        maxRunDurationSeconds: 3_600, isolated: false, oneShot: false, nextRunAt: stamp(1_500), pending: false, revision: 1, createdAt: stamp(1), updatedAt: stamp(1),
        providerId, providerName: 'Fixture provider', selectedModel: 'fixture-model', reasoningEffort: null, conversationId: cronConversation, held: null,
        oneShotAdmitted: false, lastRun: { id: uuid(952), status: 'succeeded', createdAt: stamp(5), startedAt: stamp(5), completedAt: stamp(6), error: null,
          scheduledFor: stamp(5), cancellationRequestedAt: null, timedOutAt: null } }] }
      value.pendingQuestions = [{ conversationId: cronConversation, agentId: agentA, runId: uuid(952), executionId: uuid(953), conversationTitle: 'Scheduled job',
        agentName: 'Coder', createdAt: stamp(6), reminderDueAt: stamp(21) }]
      value.agentConversations[agentA].push({ ...conversation(cronConversation, agentA, 'Scheduled job'), cronJobId: cronJob })
    } })
    await check('a Needs input entry for a scheduled job opens Cron on that job\'s run history', async () => {
      const rail = page.locator('[data-view="chat"] .workspace-rail')
      await page.locator('#messages-title').filter({ hasText: 'Plain chat' }).waitFor()
      await rail.locator('.conversation-needs-input', { hasText: 'Scheduled job' }).click()
      const banner = page.getByRole('region', { name: 'Run history' })
      await banner.waitFor()
      assert.match(await banner.textContent(), /Run history:\s*Check the nightly build/)
      assert.equal(await page.locator('[data-view="cron"] .cron-job-row[aria-current="true"] strong').textContent(), 'Check the nightly build')
      await shot('cron-attention-history')
      // Back shows that job's schedule; the request is spent, so returning to Cron later opens as usual.
      await banner.getByRole('button', { name: 'Back to schedule', exact: true }).click()
      assert.equal(await page.locator('#cron-prompt').inputValue(), 'Check the nightly build')
      // The Chat entry's name carries the attention count, so the entries are found by their titles.
      await page.locator('.primary-navigation button[title="Chat"]').click()
      await page.locator('#messages-title').filter({ hasText: 'Plain chat' }).waitFor()
      await page.locator('.primary-navigation button[title="Cron"]').click()
      await page.getByText('No cron job selected', { exact: true }).waitFor()
      assert.equal(await page.getByRole('region', { name: 'Run history' }).count(), 0)
    })
    await check('cron attention: no unexpected requests or page errors', () => assert.deepEqual(state.errors, []))
    await context.close()
  })

  // 2s. The user's own sync (docs/coding.md): a confirmation first; a conflicting sync changes nothing, lists the files
  // and hands over to the agent; a clean one is reported and the control leaves with the branch no longer behind; while
  // a turn runs the control is disabled and says why.
  sections.add(async () => {
    const request = 'Bring the latest main into this branch with git_sync and resolve any conflicts, then tell me what changed.'
    const syncs = state => state.bodies.filter(item => item.path === `/api/conversations/${c1}/coding/sync`).length
    {
      const { context, page, state, emitState, shot } = await open({ navigation: coding, setup: (value) => {
        value.syncConflicts[c1] = ['src/codingApi.ts', 'README.md']
      } })
      const bar = page.locator('.coding-bar')
      await page.locator('#messages-title', { hasText: 'Add the coding UI' }).waitFor()
      await emitState(c1, agentA)
      const sync = bar.getByRole('button', { name: 'Sync with main' })
      const dialog = page.getByRole('dialog', { name: 'Sync with main' })
      await check('Sync with main asks first; a conflicting sync changes nothing, lists the files and hands over to the agent', async () => {
        await sync.click()
        await dialog.getByText(/rebases this conversation’s commits onto the latest/).waitFor()
        await dialog.getByText(/nothing is changed: you can then ask the agent/).waitFor()
        await dialog.getByText('3 commits ahead of main, 1 behind', { exact: false }).waitFor()
        assert.equal(await dialog.getByText(/force-updated/).count(), 0, 'no pull request is open')
        await shot('desktop-sync-confirm')
        await page.keyboard.press('Escape')
        await dialog.waitFor({ state: 'detached' })
        assert.equal(syncs(state), 0, 'closing the confirmation sends nothing')
        assert.equal(await page.evaluate(() => document.activeElement?.textContent?.trim()), 'Sync with main', 'focus returns to the opener')
        // Keyboard only: Enter opens the confirmation, whose Sync button has the focus.
        await page.keyboard.press('Enter')
        await dialog.waitFor()
        assert.equal(await page.evaluate(() => document.activeElement?.textContent?.trim()), 'Sync')
        await page.keyboard.press('Enter')
        await dialog.waitFor({ state: 'detached' })
        const notice = bar.locator('.sync-notice')
        await notice.getByText('Sync with main stopped: 2 files conflict with the latest main. Nothing was changed.').waitFor()
        assert.equal(await notice.getAttribute('role'), 'alert')
        assert.deepEqual(await notice.getByRole('list', { name: 'Conflicting files' }).locator('li').allTextContents(), ['src/codingApi.ts', 'README.md'])
        await shot('desktop-sync-conflicts')
        const box = page.locator('.message-form textarea')
        await box.fill('Also run the tests.')
        await notice.getByRole('button', { name: 'Ask the agent to sync' }).click()
        assert.equal(await box.inputValue(), `Also run the tests.\n\n${request}`)
        assert.equal(await box.evaluate(element => element === document.activeElement), true, 'the message box has focus')
        await notice.waitFor({ state: 'detached' })
        assert.equal(state.requests.some(r => r.method === 'POST' && r.path.endsWith('/turns')), false, 'nothing is sent until the user sends it')
        await box.fill('')
      })
      await check('a clean sync is reported, retried while the last turn settles, and the control leaves once the branch is not behind', async () => {
        delete state.syncConflicts[c1]
        state.settlingRefusals = { 'coding/sync': 1 }
        await sync.click()
        await dialog.getByRole('button', { name: 'Sync', exact: true }).click()
        const notice = bar.locator('.sync-notice')
        await notice.getByText('Synced: this branch now contains the latest main.').waitFor()
        assert.equal(await notice.getAttribute('role'), 'status')
        assert.deepEqual(state.settlingBodies.map(item => item.tail), ['coding/sync'])
        assert.equal(syncs(state), 2, 'one conflicting and one clean sync reached the server')
        await bar.getByText('3 commits ahead of main, 0 behind').waitFor()
        await sync.waitFor({ state: 'detached' })
        await shot('desktop-sync-synced')
        await notice.getByRole('button', { name: 'Dismiss' }).click()
        await notice.waitFor({ state: 'detached' })
        // The sync is its own entry in the timeline.
        await emitState(c1, agentA)
        const inspector = page.locator('.coding-inspector')
        await inspector.getByRole('tab', { name: /Checkpoints/ }).click()
        await inspector.getByRole('button', { name: /Synced with main #7/ }).click()
        await inspector.getByText('This sync was made outside any turn, so only its files can be restored.').waitFor()
        assert.equal(await inspector.getByRole('button', { name: 'Rewind files & conversation' }).count(), 0)
      })
      await check('a refused sync shows the server\'s reason', async () => {
        state.counts[c1] = { ahead: 3, behind: 1 }
        state.checkpoints[c1].unshift(checkpoint(8, 'turn', runB, 'Coder: Later turn', 47))
        await emitState(c1, agentA)
        await sync.waitFor()
        state.syncRefusal = 'This conversation has uncommitted changes. Send a message so the turn commits them, then sync.'
        await sync.click()
        await dialog.getByRole('button', { name: 'Sync', exact: true }).click()
        const notice = bar.locator('.sync-notice')
        await notice.getByText('This conversation has uncommitted changes. Send a message so the turn commits them, then sync.').waitFor()
        assert.equal(await notice.getByRole('button', { name: 'Ask the agent to sync' }).count(), 0)
        await notice.getByRole('button', { name: 'Dismiss' }).click()
      })
      await check('sync: no unexpected requests or page errors', () => assert.deepEqual(state.errors, []))
      await context.close()
    }
    {
      const { context, page, state, emitState } = await open({ navigation: coding, setup: (value) => {
        value.transcripts[c1] = { messages: [{ id: uuid(800), conversationId: c1, runId: null, runSequence: null, role: 'user',
          content: 'Build the Coding mode UI.', createdAt: stamp(2) }], toolExecutions: [],
        runs: [{ id: runA, ownerUserId: 'fixture-user', conversationId: c1, status: 'running', createdAt: stamp(10), startedAt: stamp(10),
          completedAt: null, error: null, promptTokens: null, completionTokens: null, totalTokens: null, cachedPromptTokens: null,
          cacheWritePromptTokens: null, providerId: 'provider-a', providerName: 'Fixture provider', providerModel: 'fixture-model',
          providerReasoningEffort: null }] }
      } })
      await page.locator('#messages-title', { hasText: 'Add the coding UI' }).waitFor()
      await emitState(c1, agentA)
      await check('while a turn runs a milestone cannot be saved, and the pane says so as text', async () => {
        const inspector = page.locator('.coding-inspector')
        await inspector.getByRole('tab', { name: /Checkpoints/ }).click()
        await inspector.getByText('A milestone can be saved once the current turn finishes.').waitFor()
        assert.equal(await inspector.getByLabel('Milestone name').isDisabled(), true)
        assert.equal(await inspector.getByRole('button', { name: 'Save milestone' }).isDisabled(), true)
      })
      await check('while a turn runs the sync is disabled and says when it is available', async () => {
        const sync = page.locator('.coding-bar').getByRole('button', { name: 'Sync with main' })
        await sync.waitFor()
        await page.locator('.coding-bar').getByText('Plan and Build switch after the current turn finishes.').waitFor()
        assert.equal(await sync.isDisabled(), true)
        assert.equal(await sync.getAttribute('title'), 'Sync with main once the current turn finishes.')
        assert.equal(syncs(state), 0)
      })
      await check('sync while running: no unexpected requests or page errors', () => assert.deepEqual(state.errors, []))
      await context.close()
    }
  })

  // 2m. The user's milestone (docs/coding.md): a name and Enter save it; nothing uncommitted is said, not an error; the
  // milestone is its own timeline entry and restores files only; Plan mode disables the control with the reason as text.
  sections.add(async () => {
    const { context, page, state, emitState, shot } = await open({ navigation: coding })
    const bar = page.locator('.coding-bar')
    const inspector = page.locator('.coding-inspector')
    await page.locator('#messages-title', { hasText: 'Add the coding UI' }).waitFor()
    await emitState(c1, agentA)
    await inspector.getByRole('tab', { name: /Checkpoints/ }).click()
    const name = inspector.getByLabel('Milestone name')
    const save = inspector.getByRole('button', { name: 'Save milestone' })
    const saves = () => state.bodies.filter(item => item.method === 'POST' && item.path === `/api/conversations/${c1}/checkpoints`).map(item => item.body)
    await check('Save milestone needs a name; with nothing uncommitted the server\'s answer is shown and the name is kept', async () => {
      await inspector.getByText('Commits the changes no turn has committed yet to this branch under that name, as a checkpoint you can return to.').waitFor()
      assert.equal(await save.isDisabled(), true, 'no name yet')
      assert.equal(await name.getAttribute('maxlength'), '200')
      state.milestoneNothing = true
      await name.fill('  Parser works  ')
      await inspector.getByRole('tab', { name: /^Terminal/ }).click()
      await inspector.getByText(/No terminal is open/).waitFor()
      await inspector.getByRole('tab', { name: /Checkpoints/ }).click()
      assert.equal(await name.inputValue(), '  Parser works  ', 'checking terminals preserves the milestone draft')
      await inspector.getByRole('button', { name: 'Collapse the coding inspector' }).click()
      await inspector.getByRole('button', { name: /open the coding inspector/ }).click()
      assert.equal(await name.inputValue(), '  Parser works  ', 'collapsing preserves the milestone draft')
      assert.deepEqual(saves(), [], 'returning to the form never submits it')
      await name.press('Enter')
      await inspector.getByRole('status').filter({ hasText: 'Nothing changed since the last commit. There is nothing to save.' }).waitFor()
      assert.equal(await name.inputValue(), '  Parser works  ')
      assert.deepEqual(saves(), [{ label: 'Parser works' }], 'the name is sent trimmed')
      await shot('desktop-milestone-nothing')
    })
    await check('a saved milestone is its own timeline entry, and only its files can be restored', async () => {
      state.milestoneNothing = false
      await name.press('Enter')
      await inspector.getByRole('status').filter({ hasText: 'Saved as checkpoint #7.' }).waitFor()
      assert.equal(await name.inputValue(), '', 'the name is cleared once saved')
      await emitState(c1, agentA)
      const entry = inspector.getByRole('button', { name: /Milestone: Parser works #7/ })
      await entry.waitFor()
      assert.equal((await inspector.locator('.checkpoint-group').first().locator('strong').first().textContent()).trim(), 'Milestone: Parser works #7')
      // A lone entry has no group header above it, so its own line carries the date (and, as everywhere, no seconds).
      const loneTime = inspector.locator('.checkpoint-group.lone').first().locator('time')
      assert.equal(await loneTime.textContent(), await loneTime.evaluate(element =>
        new Intl.DateTimeFormat(undefined, { dateStyle: 'medium', timeStyle: 'short' }).format(new Date(element.dateTime))))
      await shot('desktop-milestone-saved')
      await entry.click()
      await inspector.getByText('This milestone was saved outside any turn, so only its files can be restored.').waitFor()
      await inspector.getByText('Changes in this milestone').waitFor()
      assert.equal(await inspector.getByRole('button', { name: 'Rewind files & conversation' }).count(), 0)
      await inspector.getByRole('button', { name: 'New conversation with these files' }).waitFor()
      await inspector.getByRole('button', { name: 'Rewind files only' }).click()
      const dialog = page.getByRole('dialog', { name: 'Rewind to this checkpoint' })
      await dialog.getByText('Milestone #7', { exact: false }).waitFor()
      assert.deepEqual(await dialog.getByRole('radio').evaluateAll(radios => radios.map(radio => radio.closest('label').querySelector('strong').textContent)), ['Files only'])
      await dialog.getByText('This milestone was saved outside any turn, so only its files can be restored.').waitFor()
      await shot('desktop-milestone-rewind')
      await dialog.getByRole('button', { name: 'Rewind files' }).click()
      await dialog.waitFor({ state: 'detached' })
      assert.deepEqual(state.bodies.filter(item => item.path.endsWith('/rewind')).map(item => item.body), [{ checkpointId: uuid(107), scope: 'files' }])
    })
    await check('in Plan mode the milestone control is disabled and says what to do', async () => {
      await name.fill('Keep this name on the current branch only')
      await bar.getByRole('button', { name: 'Plan', exact: true }).click()
      await bar.getByRole('alert').getByRole('button', { name: 'Cancel 1 job and switch' }).click()
      await page.waitForFunction(() => document.querySelector('.coding-bar')?.dataset.mode === 'plan')
      await inspector.getByText('Plan mode changes no files: switch to Build to save a milestone.').waitFor()
      assert.equal(await name.isDisabled(), true)
      assert.equal(await name.getAttribute('aria-describedby'), await inspector.getByText('Plan mode changes no files: switch to Build to save a milestone.').getAttribute('id'))
      assert.equal(saves().length, 2)
    })
    await check('a different conversation never inherits the previous milestone name', async () => {
      assert.equal(await name.inputValue(), 'Keep this name on the current branch only')
      await page.locator('.conversation-rail .coding-row', { hasText: 'Explore the parser' }).click()
      await page.locator('#messages-title', { hasText: 'Explore the parser' }).waitFor()
      await emitState(c2, agentB)
      await inspector.getByRole('tab', { name: /Checkpoints/ }).click()
      assert.equal(await name.inputValue(), '')
      assert.equal(saves().length, 2)
    })
    await check('milestone: no unexpected requests or page errors', () => assert.deepEqual(state.errors, []))
    await context.close()
  })

  // 2. A restored coding conversation: Plan/Build refusal, checkpoints, rewinds, changes, files, PR, plan, settings.
  sections.add(async () => {
    const { context, page, state, emitState, shot } = await open({ navigation: coding })
    const bar = page.locator('.coding-bar')
    const inspector = page.locator('.coding-inspector')
    await page.locator('#messages-title', { hasText: 'Add the coding UI' }).waitFor()
    await emitState(c1, agentA)
    await check('the coding bar shows branch, ahead/behind, mode and issues; Plan asks to cancel running jobs', async () => {
      await bar.getByText('harness/add-the-coding-ui-1000').waitFor()
      await bar.getByText('3 commits ahead of main, 1 behind').waitFor()
      assert.equal(await bar.getByRole('button', { name: 'Build', exact: true }).getAttribute('aria-pressed'), 'true')
      await bar.getByRole('button', { name: /1 issue/ }).click()
      await bar.getByText(/above its soft quota/).waitFor()
      await bar.getByRole('button', { name: /1 issue/ }).click()
      await bar.getByRole('button', { name: 'Plan', exact: true }).click()
      const notice = bar.getByRole('alert')
      await notice.getByText(/1 background command is still running/).waitFor()
      await shot('desktop-plan-refusal')
      await notice.getByRole('button', { name: 'Cancel 1 job and switch' }).click()
      await page.waitForFunction(() => document.querySelector('.coding-bar')?.dataset.mode === 'plan')
      const modes = state.bodies.filter(item => item.path === `/api/conversations/${c1}/coding/mode`).map(item => item.body)
      assert.deepEqual(modes, [{ mode: 'plan', revision: 1, cancelRunning: false }, { mode: 'plan', revision: 1, cancelRunning: true, expectedRunningJobs: [job], expectedOpenTerminals: [] }])
      assert.equal(await bar.getByRole('button', { name: 'Plan', exact: true }).getAttribute('aria-pressed'), 'true')
      assert.equal(await bar.getByRole('alert').count(), 0)
      // Plan mode changes no files: the sync says so instead of being refused.
      const sync = bar.getByRole('button', { name: 'Sync with main' })
      assert.equal(await sync.isDisabled(), true)
      assert.equal(await sync.getAttribute('title'), 'Plan mode changes no files: switch to Build to bring in main.')
      // The reason is also a line of the bar (a disabled button's title reaches neither touch nor keyboard), named as the button's description.
      const hint = bar.locator('.coding-bar-hint', { hasText: 'Plan mode changes no files: switch to Build to bring in main.' })
      await hint.waitFor()
      assert.equal(await sync.getAttribute('aria-describedby'), await hint.getAttribute('id'))
    })
    await check('the plan file opens from the header', async () => {
      await bar.getByRole('button', { name: 'Plan file' }).click()
      const dialog = page.getByRole('dialog', { name: 'Plan' })
      await dialog.locator('h1', { hasText: 'Plan' }).waitFor()
      await dialog.getByText('projects rail').waitFor()
      await shot('desktop-plan-dialog')
      await page.keyboard.press('Escape')
      await dialog.waitFor({ state: 'detached' })
      assert.equal(await page.evaluate(() => document.activeElement?.textContent?.trim()), 'Plan file', 'focus returns to the opener')
      await bar.getByRole('button', { name: 'Build', exact: true }).click()
      await page.waitForFunction(() => document.querySelector('.coding-bar')?.dataset.mode === 'build')
    })
    await check('Changes lists files with stats and expands a unified diff; Uncommitted reads against head', async () => {
      await inspector.getByRole('tab', { name: /Changes/ }).click()
      await inspector.getByText('3 files changed').waitFor()
      const files = inspector.locator('.diff-file > summary')
      assert.equal(await files.count(), 3)
      assert.match(await files.nth(0).textContent(), /README\.md.*\+2.*−1/)
      await inspector.locator('.diff-file', { hasText: 'codingApi.ts' }).locator('summary').click()
      await inspector.locator('.file-diff-row.file-diff-add', { hasText: 'export const codingPaths' }).waitFor()
      // The six tabs never squeeze into each other: each shows its whole content, in order, on one row with the
      // collapse control, and every tab has a tooltip (the unselected ones show only their icon at this width).
      const strip = await inspector.locator('.coding-inspector-tabs [role="tab"]').evaluateAll(tabs => tabs.map(tab => {
        const box = tab.getBoundingClientRect()
        return { left: box.left, right: box.right, top: box.top, clipped: tab.scrollWidth > tab.clientWidth + 1, title: tab.title }
      }))
      assert.deepEqual(strip.map(tab => tab.title), ['Changes', 'Checkpoints', 'Files', 'Problems', 'Terminal', 'Runtime'])
      for (const [index, tab] of strip.entries()) {
        assert.equal(tab.clipped, false, `the ${tab.title} tab's content overflows it`)
        if (index > 0) assert.ok(tab.left >= strip[index - 1].right - 0.5, `the ${tab.title} tab overlaps the one before it`)
      }
      const toggleTop = await inspector.locator('.jobs-inspector-toggle').evaluate(element => element.getBoundingClientRect().top)
      assert.ok(Math.abs(toggleTop - strip[0].top) < 8, 'the collapse control wrapped below the tabs')
      await shot('desktop-changes')
      await inspector.getByRole('button', { name: 'Uncommitted' }).click()
      await inspector.getByText('Nothing changed since the latest turn commit.').waitFor()
      assert.ok(state.requests.some(r => r.path === `/api/conversations/${c1}/diff` && r.search.includes('base=head')))
    })
    await check('refreshing a truncated worktree diff invalidates separately loaded files', async () => {
      state.cutPatch = true
      try {
        await inspector.getByRole('button', { name: 'Since main', exact: true }).click()
        const load = inspector.getByRole('button', { name: 'Load diff', exact: true })
        await load.click()
        const old = inspector.locator('.diff-file > summary', { hasText: 'old.txt' })
        await old.waitFor()
        await inspector.getByRole('button', { name: 'Refresh changes' }).click()
        await load.waitFor()
        assert.equal(await old.count(), 0)
      } finally { delete state.cutPatch }
    })
    await check('retrying an earlier page keeps the checkpoint cursor', async () => {
      state.pageCheckpoints = 'fail'
      await inspector.getByRole('tab', { name: /Checkpoints/ }).click()
      await inspector.getByRole('button', { name: 'Load earlier checkpoints' }).click()
      await inspector.getByText('Earlier checkpoints unavailable.').waitFor()
      state.pageCheckpoints = 'ready'
      await inspector.getByRole('button', { name: 'Retry', exact: true }).click()
      await inspector.getByRole('button', { name: /Branch start #1/ }).waitFor()
      const reads = state.requests.filter(r => r.path === `/api/conversations/${c1}/checkpoints`).slice(-2)
      assert.deepEqual(reads.map(read => new URLSearchParams(read.search).get('before')), ['4', '4'])
      delete state.pageCheckpoints
    })
    await check('Checkpoints group turns with their steps; both rewinds confirm, then Redo', async () => {
      await inspector.getByRole('tab', { name: /Checkpoints/ }).click()
      await inspector.getByText('Coder: Wire the inspector panes').waitFor()
      assert.deepEqual(await inspector.locator('.checkpoint-group').evaluateAll(groups => groups.map(group => group.querySelector('strong').textContent)),
        ['Coder: Wire the inspector panes', 'Coder: Add the coding rail', 'Branch start #1'])
      await inspector.getByRole('button', { name: /Step 2 #3/ }).click()
      await inspector.getByText('Changes since the previous checkpoint').waitFor()
      await inspector.getByRole('button', { name: 'Rewind files & conversation' }).click()
      const dialog = page.getByRole('dialog', { name: 'Rewind to this checkpoint' })
      await dialog.getByText(/hidden from the transcript and from the model/).waitFor()
      await dialog.getByText(/Redo is available until the next turn starts or a sync or milestone moves the branch/).waitFor()
      await dialog.getByText(/force-updated/).count().then(count => assert.equal(count, 0, 'no pull request is open yet'))
      await shot('desktop-rewind-dialog')
      // Sent right after a run: refused twice as still settling, then retried by the page without an error.
      state.settlingRefusals = { rewind: 2, 'rewind/redo': 1 }
      await dialog.getByRole('button', { name: 'Rewind files & conversation' }).click()
      await dialog.waitFor({ state: 'detached' })
      assert.deepEqual(state.settlingBodies.map(item => item.tail), ['rewind', 'rewind'])
      await emitState(c1, agentA)
      await inspector.getByText(/Files and conversation rewound to checkpoint #3 \(2 files restored\)/).waitFor()
      await page.locator('.rewind-notice', { hasText: 'hidden when you send your next message' }).waitFor()
      await shot('desktop-checkpoints-rewound')
      await page.locator('.rewind-notice').getByRole('button', { name: 'Redo' }).click()
      await page.locator('.rewind-notice').waitFor({ state: 'detached' })
      assert.deepEqual(state.settlingBodies.map(item => item.tail), ['rewind', 'rewind', 'rewind/redo'])
      assert.equal(await page.getByText(/still settling/).count(), 0, 'a retried refusal is not shown')
      await emitState(c1, agentA)
      await inspector.getByRole('button', { name: /Step 2 #3/ }).waitFor()
      if (await inspector.getByRole('button', { name: 'Rewind files only' }).count() === 0) await inspector.getByRole('button', { name: /Step 2 #3/ }).click()
      await inspector.getByRole('button', { name: 'Rewind files only' }).click()
      const filesOnly = page.getByRole('dialog', { name: 'Rewind to this checkpoint' })
      assert.equal(await filesOnly.getByRole('radio', { name: /Files only/ }).isChecked(), true)
      await filesOnly.getByRole('button', { name: 'Rewind files' }).click()
      await filesOnly.waitFor({ state: 'detached' })
      await emitState(c1, agentA)
      await inspector.getByText(/^Files rewound to checkpoint #3 \(2 files restored\)\. The transcript is kept/).waitFor()
      const rewinds = state.bodies.filter(item => item.path.endsWith('/rewind')).map(item => item.body)
      assert.deepEqual(rewinds, [{ checkpointId: uuid(103), scope: 'files_and_conversation' }, { checkpointId: uuid(103), scope: 'files' }])
      assert.equal(state.bodies.filter(item => item.path.endsWith('/rewind/redo')).length, 1)
      await inspector.getByRole('button', { name: 'Redo' }).click()
      await inspector.getByText(/The transcript is kept/).waitFor({ state: 'detached' })
      // A turn commit's diff is the whole turn (from its parent commit), matching its stats.
      await inspector.getByRole('button', { name: /Turn commit #6/ }).click()
      await inspector.getByText('Changes in this turn').waitFor()
    })
    await check('closing the pull request dialog keeps a redo error it does not own', async () => {
      await inspector.getByRole('button', { name: /Step 2 #3/ }).click()
      await inspector.getByRole('button', { name: 'Rewind files only' }).click()
      const dialog = page.getByRole('dialog', { name: 'Rewind to this checkpoint' })
      await dialog.getByRole('button', { name: 'Rewind files' }).click()
      await dialog.waitFor({ state: 'detached' })
      await emitState(c1, agentA)
      state.redoFails = true
      await page.locator('.rewind-notice').getByRole('button', { name: 'Redo' }).click()
      const failure = page.locator('.rewind-notice[role="alert"]', { hasText: 'Controlled redo failure' })
      await failure.waitFor()
      await bar.getByRole('button', { name: 'Open pull request' }).click()
      const pullRequest = page.getByRole('dialog', { name: 'Open pull request' })
      await pullRequest.getByText('This publishes conversation text to GitHub.').waitFor()
      await page.keyboard.press('Escape')
      await pullRequest.waitFor({ state: 'detached' })
      assert.equal(await failure.count(), 1, 'the pull request dialog cleared the redo error')
      state.redoFails = false
      await page.locator('.rewind-notice').getByRole('button', { name: 'Redo' }).click()
      await failure.waitFor({ state: 'detached' })
      await emitState(c1, agentA)
      await page.locator('.rewind-notice').waitFor({ state: 'detached' })
    })
    await check('Files opens on the working tree (uncommitted files included), then browses the branch and main', async () => {
      await inspector.getByRole('tab', { name: /Files/ }).click()
      assert.equal(await inspector.getByRole('button', { name: 'Working tree' }).getAttribute('aria-pressed'), 'true')
      await inspector.getByText(/as it is on disk now, including changes not yet committed/).waitFor()
      // A name is used exactly as listed (spaces at both ends, a backslash); a name that is not UTF-8 is only counted.
      await inspector.getByText('1 entry is not shown: its name is not valid UTF-8.').waitFor()
      await inspector.getByRole('button', { name: /odd\\name\.txt/ }).click()
      await inspector.locator('.file-line', { hasText: 'odd' }).waitFor()
      assert.ok(state.requests.some(r => r.path === `/api/projects/${p1}/file`
        && new URLSearchParams(r.search).get('path') === ' odd\\name.txt '), 'the request names the file exactly')
      await inspector.getByRole('button', { name: 'All files' }).click()
      await inspector.getByRole('button', { name: /notes\.txt/ }).click()
      await inspector.locator('.file-line', { hasText: 'not committed yet' }).waitFor()
      await inspector.getByRole('button', { name: 'All files' }).click()
      // Leaving the viewer puts focus back on the file it showed, not on the page.
      await page.waitForFunction(() => document.activeElement?.closest('.file-tree-file')?.textContent?.includes('notes.txt'))
      assert.ok(state.requests.some(r => r.path === `/api/projects/${p1}/file` && r.search.includes(`ref=worktree&conversationId=${c1}`)))
      await inspector.getByRole('button', { name: 'This branch' }).click()
      await inspector.getByText(/committed files only/).waitFor()
      assert.equal(await inspector.getByRole('button', { name: /notes\.txt/ }).count(), 0)
      await inspector.getByText('src', { exact: true }).click()
      await inspector.getByRole('button', { name: /codingApi\.ts/ }).waitFor()
      await inspector.getByRole('button', { name: /codingApi\.ts/ }).click()
      await inspector.locator('.file-viewer').waitFor()
      await inspector.getByRole('button', { name: 'All files' }).click()
      // A nested file's folder is collapsed in the re-read tree: focus goes to that top folder.
      await page.waitForFunction(() => document.activeElement?.matches('summary[data-entry="src"]'))
      await inspector.getByRole('button', { name: /README\.md/ }).click()
      await inspector.locator('.file-line').first().waitFor()
      assert.equal(await inspector.locator('.file-line').count(), 64)
      assert.equal(await inspector.locator('.file-line').first().evaluate(element => getComputedStyle(element, '::before').content), 'counter(file-line)')
      await shot('desktop-files-viewer')
      await inspector.getByRole('button', { name: 'All files' }).click()
      await inspector.getByRole('button', { name: 'main' }).click()
      await inspector.getByText(/At aaaaaaaaaa on main: committed files only/).waitFor()
      assert.ok(state.requests.some(r => r.path === `/api/projects/${p1}/files` && r.search.includes('ref=main')))
      assert.ok(state.requests.some(r => r.path === `/api/projects/${p1}/files` && r.search.includes('ref=harness%2Fadd-the-coding-ui-1000')))
    })
    await check('opening a pull request discloses publication, then becomes a status chip; there is no merge control', async () => {
      await bar.getByRole('button', { name: 'Open pull request' }).click()
      const dialog = page.getByRole('dialog', { name: 'Open pull request' })
      await dialog.getByText('This publishes conversation text to GitHub.').waitFor()
      await dialog.getByText(/harness\/harness-web\/add-the-coding-ui-1000/).waitFor()
      assert.equal(await dialog.getByRole('button', { name: 'Cancel' }).evaluate(button => button === document.activeElement), true)
      await shot('desktop-pr-dialog')
      await dialog.getByRole('button', { name: 'Push and open pull request' }).click()
      await dialog.waitFor({ state: 'detached' })
      const posted = state.bodies.find(item => item.path === `/api/conversations/${c1}/pull-request`).body
      assert.match(posted.conversationUrl, new RegExp(`/\\?agent=${agentA}&conversation=${c1}#/chat$`))
      await bar.locator('.pr-checks', { hasText: '1 failing' }).waitFor()
      assert.match(await bar.locator('.pr-checks').getAttribute('title'), /1 of 4 checks failed\. Some results are not shown/)
      await bar.getByRole('button', { name: 'PR #12 Open' }).click()
      await bar.getByText('Updated after each turn', { exact: false }).waitFor()
      assert.equal(await bar.getByRole('link', { name: 'View on GitHub' }).getAttribute('href'), 'https://github.com/example/harness-web/pull/12')
      await shot('desktop-pr-chip')
      await bar.getByRole('button', { name: 'Close details' }).click()
      await bar.locator('.pr-popover').waitFor({ state: 'detached' })
      await bar.getByRole('button', { name: 'PR #12 Open' }).click()
      // Escape inside the details closes them and returns focus to the chip.
      await bar.getByRole('link', { name: 'View on GitHub' }).focus()
      await page.keyboard.press('Escape')
      await bar.locator('.pr-popover').waitFor({ state: 'detached' })
      assert.equal(await page.evaluate(() => document.activeElement?.classList.contains('pr-chip')), true, 'focus returns to the chip')
      assert.equal(await page.getByRole('button', { name: /^merge/i }).count() + await page.getByRole('link', { name: /^merge/i }).count(), 0)
      await page.locator('.conversation-rail .coding-row[aria-current="true"]').getByText('PR #12 open').waitFor()
    })
    await check('project dialog: a drag out of a field keeps it open; with no saved token a repository connects without one', async () => {
      await page.locator('.conversation-rail').getByRole('button', { name: 'Settings for Scratch' }).click()
      const dialog = page.getByRole('dialog', { name: 'Project settings' })
      const name = dialog.getByLabel('Name')
      await name.fill('Scratch draft')
      // A press in the field released on the backdrop (a text selection dragged out) is not a backdrop click.
      const box = await name.boundingBox()
      await page.mouse.move(box.x + 8, box.y + box.height / 2)
      await page.mouse.down()
      await page.mouse.move(4, 4, { steps: 4 })
      await page.mouse.up()
      assert.equal(await dialog.isVisible(), true, 'a drag released on the backdrop closed the dialog')
      assert.equal(await name.inputValue(), 'Scratch draft')
      await dialog.getByRole('tab', { name: 'GitHub' }).click()
      await dialog.getByText('No token', { exact: true }).waitFor()
      await dialog.getByLabel('Repository URL').fill('https://github.com/example/scratch')
      const discard = page.getByRole('dialog', { name: 'Discard unsaved changes?' })
      await dialog.getByRole('tab', { name: 'GitHub' }).press('ArrowRight')
      await discard.getByRole('button', { name: 'Keep editing' }).click()
      assert.equal(await dialog.getByLabel('Repository URL').inputValue(), 'https://github.com/example/scratch')
      await dialog.getByRole('button', { name: 'Connect repository' }).click()
      await dialog.getByRole('button', { name: 'Save GitHub settings' }).waitFor()
      const upstream = state.bodies.findLast(item => item.method === 'PUT' && item.path === `/api/projects/${p2}/upstream`).body
      assert.equal(upstream.credentialAction, 'keep')
      assert.equal('token' in upstream, false)
      assert.equal(await dialog.getByRole('alert').count(), 0)
      // Saving GitHub did not save the name. The backdrop must protect that draft, even on another tab.
      await page.mouse.click(4, 4)
      await discard.getByRole('button', { name: 'Keep editing' }).click()
      await dialog.getByRole('tab', { name: 'General' }).click()
      assert.equal(await name.inputValue(), 'Scratch draft')
      await dialog.getByRole('button', { name: 'Open in Settings → Rules' }).click()
      await discard.getByRole('button', { name: 'Keep editing' }).click()
      assert.equal(await name.inputValue(), 'Scratch draft')
      // A press that starts on the backdrop still closes a clean dialog.
      await name.fill('Scratch')
      await page.mouse.click(4, 4)
      await dialog.waitFor({ state: 'detached' })
      delete state.upstreams[p2]
    })
    await check('project settings: write-only token, storage quota and the Delete tab’s offer', async () => {
      await bar.getByRole('button', { name: 'Settings for Harness web' }).click()
      const dialog = page.getByRole('dialog', { name: 'Project settings' })
      await dialog.getByLabel('Name').waitFor()
      // Language settings: a selection of the installed packs and the format switch, saved with the general settings.
      await dialog.getByRole('radio', { name: /Only selected packs/ }).check()
      assert.equal(await dialog.getByRole('checkbox', { name: 'Python' }).isChecked(), true)
      assert.equal(await dialog.getByRole('checkbox', { name: /C and C\+\+/ }).count(), 0, 'only installed packs are offered')
      await dialog.getByLabel('Format after edits').selectOption('off')
      await dialog.getByRole('button', { name: 'Save changes' }).click()
      await dialog.getByText('Settings saved.').waitFor()
      const update = state.bodies.findLast(item => item.method === 'PUT' && item.path === `/api/projects/${p1}`).body
      assert.deepEqual(update.language, { packs: ['python'], formatOnEdit: false })
      await shot('desktop-settings-general')
      await dialog.getByRole('tab', { name: 'GitHub' }).click()
      await dialog.getByText(/Token saved/).waitFor()
      assert.equal(await dialog.getByRole('radio', { name: 'Keep the saved token' }).isChecked(), true)
      assert.equal(await dialog.locator('input[type="password"]').count(), 0, 'no token field while keeping the saved one')
      await dialog.getByRole('radio', { name: 'Replace it' }).check()
      assert.equal(await dialog.locator('input[type="password"]').inputValue(), '')
      await dialog.getByRole('radio', { name: 'Keep the saved token' }).check()
      // "Token saved" is there before the save as well: only the answer tells that it was sent.
      const saved = page.waitForResponse(response => response.request().method() === 'PUT' && response.url().endsWith(`/api/projects/${p1}/upstream`))
      await dialog.getByRole('button', { name: 'Save GitHub settings' }).click()
      await saved
      await dialog.getByText(/Token saved/).waitFor()
      const upstream = state.bodies.find(item => item.method === 'PUT' && item.path === `/api/projects/${p1}/upstream`).body
      assert.equal('token' in upstream, false)
      assert.equal(upstream.credentialAction, 'keep')
      await shot('desktop-settings-github')
      await dialog.getByRole('tab', { name: 'Storage' }).click()
      await dialog.getByText('Snapshots kept').waitFor()
      await dialog.getByText(/Above the soft quota/).waitFor()
      await shot('desktop-settings-storage')
      // The Delete tab offers the project together with its conversations (section 2d deletes them); nothing is deleted here.
      await dialog.getByRole('tab', { name: 'Delete' }).click()
      await dialog.getByRole('button', { name: 'Delete project and its 3 conversations' }).waitFor()
      assert.deepEqual(state.requests.filter(r => r.method === 'DELETE').map(r => r.path), [])
      await dialog.getByRole('tab', { name: 'General' }).click()
      await dialog.getByRole('button', { name: 'Open in Settings → Rules' }).click()
      await page.getByText('Showing the global rules and the rules of project').waitFor()
      // The filter banner shows at once; the rules list arrives with its own read, so wait for it before counting.
      await page.getByRole('heading', { name: 'Project: Harness web' }).waitFor()
      await page.getByText('deploy/**').waitFor()
      assert.equal(await page.getByText('deploy/**').count(), 1)
      assert.equal(await page.getByText('Another project.').count(), 0)
      await page.getByRole('button', { name: 'Show all rules' }).click()
      await page.getByText('Another project.').waitFor()
    })
    await check('no unexpected requests or page errors (conversation)', () => assert.deepEqual(state.errors, []))
    await context.close()
  })

  // 2e. A User-role account has no Settings: the project's deny rules are reached in Account → Rules.
  sections.add(async () => {
    const { context, page, state } = await open({ navigation: coding,
      auth: () => authState({ user: { ...authState().user, role: 'User' } }) })
    await check('for a User, project settings lead to Account → Rules, where the account’s project rules are', async () => {
      await page.locator('.conversation-rail').getByRole('button', { name: 'Settings for Harness web' }).click()
      const dialog = page.getByRole('dialog', { name: 'Project settings' })
      await dialog.getByLabel('Name').waitFor()
      assert.equal(await dialog.getByRole('button', { name: 'Open in Settings → Rules' }).count(), 0)
      await dialog.getByRole('button', { name: 'Open in Account → Rules' }).click()
      await dialog.waitFor({ state: 'detached' })
      await page.locator('#account-content-title', { hasText: 'Rules' }).waitFor()
      assert.match(await page.evaluate(() => window.location.hash), /^#\/account/)
      await page.getByRole('heading', { name: 'Project: Harness web' }).waitFor()
    })
    await check('no unexpected requests or page errors (User project rules)', () => assert.deepEqual(state.errors, []))
    await context.close()
  })

  // An early live Build update removes the special action while its PUT is still in flight.
  // The ordinary reply controls must stay blocked. A later Plan update supersedes the PUT.
  sections.add(async () => {
    const { context, page, state, emitState } = await open({ navigation: { ...coding, agentId: agentB, conversationId: c2 },
      setup: value => planQuestion(value, c2, agentB) })
    await emitState(c2, agentB)
    await check('a superseded Build receipt cannot approve the plan or re-enable the question early', async () => {
      const path = `/api/conversations/${c2}/coding/mode`
      const hold = Promise.withResolvers()
      let writes = 0
      await page.route(url => url.pathname === path, async route => {
        writes++
        await hold.promise
        await route.fulfill({ json: { mode: 'build', revision: 3 } })
      })
      const card = page.getByRole('region', { name: 'Question from Reviewer' })
      const approve = card.getByRole('button', { name: 'Switch to Build and approve' })
      const dismiss = card.getByRole('button', { name: 'Dismiss', exact: true })
      try {
        await Promise.all([page.waitForRequest(r => new URL(r.url()).pathname === path), approve.click()])
        state.modes[c2] = { mode: 'build', revision: 3 }
        await emitState(c2, agentB)
        await page.locator('.coding-bar[data-mode=build]').waitFor()
        assert.equal(await approve.count(), 0)
        assert.equal(await dismiss.isDisabled(), true)
        assert.equal(await card.getByRole('radio', { name: 'Keep planning' }).isDisabled(), true)
        state.modes[c2] = { mode: 'plan', revision: 4 }
        await emitState(c2, agentB)
        await page.locator('.coding-bar[data-mode=plan]').waitFor()
        assert.equal(await dismiss.isDisabled(), true)
      } finally { hold.resolve() }
      await page.getByRole('alert').filter({ hasText: 'The mode change could not be verified.' }).waitFor()
      assert.equal(await dismiss.isEnabled(), true)
      assert.equal(writes, 1)
      assert.equal(state.bodies.some(item => item.path.endsWith('/turns')), false)
      assert.deepEqual(state.errors, [])
    })
    await context.close()
  })

  // 3. After a reload: the rewind banner comes from the server, and a Plan-mode question asks to switch to Build.
  sections.add(async () => {
    const { context, page, state, emitState, shot } = await open({ navigation: { ...coding, agentId: agentB, conversationId: c2 } })
    planQuestion(state, c2, agentB)
    state.rewinds[c2] = { rewindId: uuid(96), scope: 'files', checkpointId: uuid(103), sequence: 3, restoredFileCount: 1, createdAt: stamp(9), redoable: true }
    await page.reload()
    await page.locator('#messages-title', { hasText: 'Explore the parser' }).waitFor()
    await emitState(c2, agentB)
    await check('a reloaded conversation names its pending rewind’s checkpoint and scope', async () => {
      await page.locator('.rewind-notice', { hasText: /^Files rewound to checkpoint #3 \(1 file restored\)\. The transcript is kept/ }).waitFor()
    })
    await check('a rewind whose redo the user’s own sync or milestone ended is still named, without a Redo that would be refused', async () => {
      const files = state.rewinds[c2]
      state.rewinds[c2] = { ...files, scope: 'files_and_conversation', redoable: false }
      await emitState(c2, agentB)
      const notice = page.locator('.rewind-notice', { hasText: /hidden when you send your next message\. Redo is no longer possible/ })
      await notice.waitFor()
      assert.equal(await notice.getByRole('button', { name: 'Redo' }).count(), 0)
      state.rewinds[c2] = files
      await emitState(c2, agentB)
      await page.locator('.rewind-notice', { hasText: /^Files rewound to checkpoint #3/ }).getByRole('button', { name: 'Redo' }).waitFor()
    })
    await check('reloading the conversation finds its pending question in the reloaded history, without reading its receipt', async () => {
      const card = page.getByRole('region', { name: 'Question from Reviewer' })
      await card.getByText(/Switch to Build mode so I can make the change/).waitFor()
      // An invalid live response offers the reload; the reload clears the rows and reads the history again.
      assert.ok(await page.evaluate((match) => window.__emit(match, 'conversation-state', null), `/conversations/${c2}/events`))
      await page.getByRole('button', { name: 'Reload conversation', exact: true }).click()
      await page.getByRole('button', { name: 'Reload conversation', exact: true }).waitFor({ state: 'detached' })
      await emitState(c2, agentB)
      await card.getByText(/Switch to Build mode so I can make the change/).waitFor()
      assert.deepEqual(state.requests.filter((request) => request.path.endsWith('/pending-question')), [])
    })
    await check('choosing an offered answer keeps the typed one until it is sent', async () => {
      const card = page.getByRole('region', { name: 'Question from Reviewer' })
      const typed = card.getByRole('textbox', { name: 'My own answer' })
      const choice = card.getByRole('radio', { name: 'Keep planning' })
      await typed.fill('Please explain the final step.')
      await choice.check()
      await card.getByText('Kept, but not sent while another answer is chosen.').waitFor()
      await card.getByText('My own answer', { exact: true }).click()
      await page.waitForFunction(() => document.activeElement?.matches('.ask-user-own textarea'))
      assert.equal(await typed.inputValue(), 'Please explain the final step.')
      assert.equal(await choice.isChecked(), false)
      await card.getByRole('button', { name: 'Switch to Build and approve', exact: true }).click()
      await card.getByRole('button', { name: 'Confirm approval', exact: true }).waitFor()
      await card.getByRole('button', { name: 'Cancel', exact: true }).click()
      assert.equal(await page.locator('.coding-bar').getAttribute('data-mode'), 'plan')
      assert.equal(await typed.inputValue(), 'Please explain the final step.')
      await card.getByRole('button', { name: 'Dismiss', exact: true }).click()
      await card.getByRole('button', { name: 'Confirm dismissal' }).waitFor()
      await card.getByRole('button', { name: 'Cancel', exact: true }).click()
      assert.equal(await typed.inputValue(), 'Please explain the final step.')
      await typed.fill('')
    })
    await check('Switch to Build on the Plan-mode question switches the mode and answers the question', async () => {
      const card = page.getByRole('region', { name: 'Question from Reviewer' })
      await card.getByText(/Switch to Build mode so I can make the change/).waitFor()
      await shot('desktop-switch-to-build')
      await card.getByRole('button', { name: 'Switch to Build' }).click()
      await page.waitForFunction(() => document.querySelector('.coding-bar')?.dataset.mode === 'build')
      const deadline = Date.now() + 5000
      while (!state.bodies.some(item => item.path === `/api/conversations/${c2}/queue`) && Date.now() < deadline) await page.waitForTimeout(50)
      assert.deepEqual(state.bodies.filter(item => item.path === `/api/conversations/${c2}/coding/mode`).map(item => item.body),
        [{ mode: 'build', revision: 2, cancelRunning: false }])
      const turn = state.bodies.find(item => item.path === `/api/conversations/${c2}/queue`)?.body
      assert.equal(turn?.answerToQuestionId, questionTool)
      assert.match(turn?.content ?? '', /^Switched to Build mode/)
    })
    await check('no unexpected requests or page errors (reload)', () => assert.deepEqual(state.errors, []))
    await context.close()
  })

  // 3b. A git view that cannot be read is an actionable issue, and a /btw side answer is announced and rendered safely.
  sections.add(async () => {
    const { context, page, state, emitState } = await open({ navigation: coding, setup: value => {
      value.codingReadFailures[c1] = 1
      // One settled turn, so its message can be edited and resent.
      value.transcripts[c1] = { toolExecutions: [], messages: [{ id: uuid(805), conversationId: c1, runId: runA, runSequence: 0, role: 'user',
        content: 'Add the coding rail.', createdAt: stamp(16) }], runs: [{ id: runA, ownerUserId: 'fixture-user', conversationId: c1,
        status: 'succeeded', createdAt: stamp(16), startedAt: stamp(16), completedAt: stamp(20), error: null, promptTokens: null,
        completionTokens: null, totalTokens: null, cachedPromptTokens: null, cacheWritePromptTokens: null, providerId: 'provider-a',
        providerName: 'Fixture provider', providerModel: 'fixture-model', providerReasoningEffort: null }] }
    } })
    const bar = page.locator('.coding-bar')
    await page.locator('#messages-title', { hasText: 'Add the coding UI' }).waitFor()
    await emitState(c1, agentA)
    await check('a failed branch-state read is shown with Retry, and the plan dialog says so instead of loading forever', async () => {
      await bar.getByRole('button', { name: /2 issues/ }).click()
      await bar.getByText('Branch state could not be read').waitFor()
      await bar.getByText(/git exited with code 128\. Branch rule checks and ahead\/behind counts are not current\./).waitFor()
      assert.equal(await bar.locator('.ahead-behind').count(), 0)
      await bar.getByRole('button', { name: 'Plan file' }).click()
      const dialog = page.getByRole('dialog', { name: 'Plan' })
      await dialog.getByRole('alert').getByText(/git exited with code 128/).waitFor()
      await page.keyboard.press('Escape')
      await dialog.waitFor({ state: 'detached' })
      await bar.locator('.coding-issue-list').getByRole('button', { name: 'Retry' }).click()
      await bar.getByText('3 commits ahead of main, 1 behind').waitFor()
      await bar.getByRole('button', { name: /^1 issue/ }).waitFor()
      assert.equal(await bar.getByText('Branch state could not be read').count(), 0)
    })
    await check('/ opens the command listbox; /btw shows its side answer in the status region that announced it, without raw HTML', async () => {
      let release
      state.commandGate = new Promise(resolve => { release = resolve })
      const composer = page.locator('#message')
      await composer.click()
      await composer.pressSequentially('/b')
      const listbox = page.getByRole('listbox', { name: 'Slash commands' })
      await listbox.getByRole('option', { name: /\/btw/ }).waitFor()
      assert.equal(await composer.and(page.getByRole('textbox', { name: /^New user message/ })).count(), 1)
      assert.equal(await composer.getAttribute('aria-haspopup'), 'listbox')
      assert.equal(await composer.getAttribute('aria-autocomplete'), 'list')
      assert.equal(await composer.getAttribute('aria-expanded'), null)
      assert.equal(await composer.getAttribute('aria-controls'), await listbox.getAttribute('id'))
      assert.equal(await listbox.getByRole('option').count(), 1, 'the prefix filters the listing')
      await page.keyboard.press('Enter')
      assert.equal(await composer.inputValue(), '/btw ')
      await composer.pressSequentially('what does the rail list first?')
      await page.keyboard.press('Enter')
      const pending = page.locator('.slash-command-notice')
      await pending.getByText('Running /btw…').waitFor()
      const region = await pending.elementHandle()
      release()
      const answer = page.getByRole('status', { name: 'Side answer' })
      await answer.getByText('what does the rail list first?').waitFor()
      assert.equal(await answer.locator('strong', { hasText: 'projects' }).count(), 1, 'markdown is rendered')
      assert.equal(await answer.locator('img').count(), 0, 'raw HTML is not rendered')
      assert.equal(await page.evaluate(() => window.__sideAnswerInjected ?? false), false)
      assert.equal(await region.evaluate(element => element.isConnected && element.getAttribute('role')), 'status',
        'the live region that announced the request stays and carries the answer')
      assert.deepEqual(state.bodies.filter(item => item.path === `/api/conversations/${c1}/commands`).map(item => [item.body.name, item.body.arguments]),
        [['btw', 'what does the rail list first?']])
      assert.equal(state.bodies.some(item => item.path === `/api/conversations/${c1}/turns`), false, 'a side question is not a turn')
      await answer.getByRole('button', { name: 'Dismiss side answer' }).click()
      await answer.waitFor({ state: 'detached' })
    })
    await check('Edit on a sent message drafts it with the file-restore notice; sending posts edit-turn and restores the draft', async () => {
      const composer = page.locator('#message')
      await composer.fill('an unsent draft')
      const codingReads = () => state.requests.filter(item => item.method === 'GET' && item.path === `/api/conversations/${c1}/coding`).length
      const readsBefore = codingReads()
      await page.locator('.messages article[data-role="user"]', { hasText: 'Add the coding rail.' }).getByRole('button', { name: 'Edit' }).click()
      assert.equal(await composer.inputValue(), 'Add the coding rail.')
      // The conversation's project says it codes: the notice is right at once and the edit reads nothing to know it.
      const banner = page.locator('.turn-edit-banner')
      assert.match(await banner.textContent(), /This project's files are restored to how they were before this message\./)
      await page.waitForTimeout(300)
      assert.equal(codingReads(), readsBefore, 'starting an edit reads no coding state')
      await composer.fill('Add the coding rail with counts.')
      state.settlingRefusals = { 'edit-turn': 1 }
      state.settlingBodies = []
      await page.keyboard.press('Enter')
      await banner.waitFor({ state: 'detached' })
      const edits = state.bodies.filter(item => item.path === `/api/conversations/${c1}/edit-turn`).map(item => item.body)
      assert.equal(edits.length, 1)
      assert.deepEqual(state.settlingBodies, [{ tail: 'edit-turn', body: edits[0] }], 'the retried edit repeats its request id')
      assert.equal(edits[0].runId, runA)
      assert.equal(edits[0].content, 'Add the coding rail with counts.')
      assert.match(edits[0].requestId, /^[0-9a-f-]{36}$/)
      assert.equal(await composer.inputValue(), 'an unsent draft', 'the draft the edit replaced comes back')
      assert.equal(state.bodies.some(item => item.path === `/api/conversations/${c1}/turns`), false, 'an edit is not a plain turn')
    })
    await check('a command that fails after a switch to another conversation says so when its conversation is shown again', async () => {
      const gate = Promise.withResolvers()
      state.commandGate = gate.promise
      state.commandRefusal = 'The side question could not be asked.'
      const composer = page.locator('#message')
      const row = title => page.locator('.conversation-rail .coding-row', { hasText: title })
      await composer.fill('/btw is this lost?')
      await page.keyboard.press('Enter')
      await page.locator('.slash-command-notice').getByText('Running /btw…').waitFor()
      await row('Explore the parser').click()
      await page.locator('#messages-title', { hasText: 'Explore the parser' }).waitFor()
      const answered = page.waitForResponse(response => response.url().endsWith(`/api/conversations/${c1}/commands`))
      gate.resolve()
      await answered
      await row('Add the coding UI').click()
      await page.locator('.slash-command-notice.error').getByText('The side question could not be asked.').waitFor()
      assert.equal(await composer.inputValue(), '/btw is this lost?', 'the refused command stays in the box')
    })
    await check('a selection command that ends after a switch leaves the shown conversation its context measurement', async () => {
      const gate = Promise.withResolvers()
      state.commandGate = gate.promise
      state.commandRefusal = null
      const composer = page.locator('#message')
      const row = title => page.locator('.conversation-rail .coding-row', { hasText: title })
      const status = page.locator('#message-queue-status .composer-status-text')
      await composer.fill('/think high')
      await page.keyboard.press('Enter')
      await page.locator('.slash-command-notice').getByText('Running /think…').waitFor()
      await row('Explore the parser').click()
      await page.locator('#messages-title', { hasText: 'Explore the parser' }).waitFor()
      await status.getByText('100 / 262,144').waitFor()
      const answered = page.waitForResponse(response => response.url().endsWith(`/api/conversations/${c1}/commands`))
      gate.resolve()
      await (await answered).finished()
      await page.waitForTimeout(300)
      assert.match(await status.textContent(), /100 \/ 262,144/)
      await row('Add the coding UI').click()
      await page.locator('.slash-command-notice').getByText('Thinking set to high.').waitFor()
      assert.equal(await composer.inputValue(), '', 'the accepted command left the box')
    })
    await check('no unexpected requests or page errors (issues and side answers)', () => assert.deepEqual(state.errors, []))
    await context.close()
  })

  // 3c. A failed project list read: the alert and Retry sit beside the Projects list, which owns only its items.
  sections.add(async () => {
    const { context, page, state } = await open({ navigation: coding, setup: value => { value.projectsUnavailable = true } })
    const rail = page.locator('[data-view="chat"] .workspace-rail')
    const roles = () => rail.getByRole('list', { name: 'Projects' }).evaluate(list => [...list.children].map(child => child.getAttribute('role')))
    await check('a failed project read alerts outside the Projects list, and Retry lists the projects', async () => {
      await rail.getByRole('alert').getByText('Projects are unavailable while the database restarts.').waitFor()
      assert.deepEqual(await roles(), [])
      state.projectsUnavailable = false
      await rail.getByRole('alert').getByRole('button', { name: 'Retry' }).click()
      await rail.locator('.project-toggle', { hasText: 'Harness web' }).waitFor()
      assert.deepEqual(await roles(), state.projects.map(() => 'listitem'))
      // The banner went with its Retry button: focus stays in the rail, a frame after the rows.
      await page.waitForFunction(() => document.activeElement?.id === 'projects-title')
    })
    await check('a project created while the list could not be read does not stand for the whole list', async () => {
      state.projectsUnavailable = true
      await page.reload()
      await rail.getByRole('alert').getByText('Projects are unavailable while the database restarts.').waitFor()
      await rail.getByRole('button', { name: /New project/ }).click()
      const dialog = page.getByRole('dialog', { name: 'New project' })
      await dialog.getByLabel('Name').fill('Made meanwhile')
      state.projectsUnavailable = false
      await dialog.getByRole('button', { name: 'Create project' }).click()
      await dialog.waitFor({ state: 'detached' })
      await rail.locator('.project-toggle', { hasText: 'Made meanwhile' }).waitFor()
      await rail.locator('.project-toggle', { hasText: 'Harness web' }).waitFor()
      assert.deepEqual(await roles(), state.projects.map(() => 'listitem'))
    })
    await check('no unexpected requests or page errors (project read failure)', () => assert.deepEqual(state.errors, []))
    await context.close()
  })

  // 3d. While the project list cannot be read, the selected conversation's project is shown expanded but
  // its kind is unknown: the rail must not read its storage on every update (a local project never gets
  // a storage entry, so each re-run of the rail's effect would read it again).
  sections.add(async () => {
    const { context, page, state, emitState } = await open({ navigation: coding, setup: value => { value.projectsUnavailable = true } })
    const rail = page.locator('[data-view="chat"] .workspace-rail')
    await check('an unlisted project is not read for storage on every rail update', async () => {
      await rail.getByRole('alert').getByText('Projects are unavailable while the database restarts.').waitFor()
      await emitState(c1, agentA)
      const conversationReads = () => state.requests.filter(r => r.path === `/api/projects/${p1}/conversations`).length
      await page.waitForFunction(() => document.querySelector('.coding-bar') !== null)
      // Each new mode revision is a change of the selected row, which re-reads the project's conversations.
      for (let revision = 2; revision <= 4; revision++) {
        const before = conversationReads()
        state.modes[c1] = { mode: 'build', revision }
        await emitState(c1, agentA)
        const deadline = Date.now() + 5_000
        while (conversationReads() <= before && Date.now() < deadline) await page.waitForTimeout(50)
        assert.ok(conversationReads() > before, 'the rail did not re-read the conversations')
      }
      await page.waitForTimeout(200)
      assert.equal(state.requests.filter(r => r.path === `/api/projects/${p1}/storage`).length, 0)
    })
    await check('no unexpected requests or page errors (unlisted project)', () => assert.deepEqual(state.errors, []))
    await context.close()
  })

  // 3d2. Branch in a project: the button of chats, the question when files cannot be restored, and the files that follow the answer.
  for (const [size, viewport, theme] of [['desktop', { width: 1440, height: 900 }, 'dark'], ['phone', { width: 390, height: 844 }, 'light']]) sections.add(async () => {
    const { context, page, state, emitState, shot, overflow } = await open({ navigation: coding, viewport, theme, setup: value => {
      const of = (n, role, content) => ({ id: uuid(840 + n), conversationId: c1, runId: n < 3 ? runA : runB, runSequence: role === 'user' ? 0 : 2, role, content, createdAt: stamp(15 + n) })
      value.transcripts[c1] = { toolExecutions: [], runs: [runOf(runA, c1, 'succeeded', 15), runOf(runB, c1, 'succeeded', 25)], messages: [of(1, 'user', 'Add the coding rail.'),
        of(2, 'assistant', 'The rail is there.'), of(3, 'user', 'Wire the inspector panes.'), of(4, 'assistant', 'The panes are wired.')] }
    } })
    const bar = page.locator('.coding-bar'), inspector = page.locator('.coding-inspector')
    const posted = () => state.bodies.filter(item => item.path.endsWith('/branch')).map(item => item.body)
    const title = name => page.locator('#messages-title', { hasText: name }).waitFor()
    const composer = page.getByLabel('New user message')
    await title('Add the coding UI')
    await emitState(c1, agentA)
    await check(`${size}: Branch at a reply asks before files are left out; Cancel creates nothing and returns to the button`, async () => {
      state.branchRefusal = { code: 'files_differ', error: 'A large file changed since this message and no checkpoint holds it, so the branch would start without it: model.bin.' }
      const button = page.getByRole('button', { name: 'Branch from this reply', exact: true }).first()
      await button.focus()
      await page.keyboard.press('Enter')
      const dialog = page.getByRole('dialog', { name: 'Branch without all the files?' })
      await dialog.getByText('the branch would start without it: model.bin.', { exact: false }).waitFor()
      assert.equal(await dialog.getByRole('button', { name: 'Cancel' }).evaluate(element => element === document.activeElement), true)
      assert.equal((await overflow()).scroll, 0)
      await shot(`${size}-branch-question`)
      await page.keyboard.press('Escape')
      await dialog.waitFor({ state: 'detached' })
      assert.equal(await button.evaluate(element => element === document.activeElement), true)
      assert.equal(state.branched, undefined)
    })
    await check(`${size}: Branch anyway opens the branch in the project, which can be read while its files are prepared`, async () => {
      await page.getByRole('button', { name: 'Branch from this message', exact: true }).nth(1).click()
      await page.getByRole('dialog', { name: 'Branch without all the files?' }).getByRole('button', { name: 'Branch anyway' }).click()
      await title('Add the coding UI (branch)')
      assert.deepEqual(posted().map(({ messageId, acceptFiles }) => [messageId, acceptFiles]), [[uuid(842), false], [uuid(843), false], [uuid(843), true]])
      assert.equal(posted()[1].requestId, posted()[2].requestId)
      assert.equal(await composer.inputValue(), 'Wire the inspector panes.')
      await page.getByText('Branched from').getByRole('button', { name: 'Add the coding UI', exact: true }).waitFor()
      await emitState(state.branched, agentA)
      await bar.getByRole('status').filter({ hasText: 'Preparing the files… You can write your message already.' }).waitFor()
      await page.getByText('The rail is there.').waitFor()
      assert.equal(await page.getByText('The panes are wired.').count(), 0)
      assert.equal((await overflow()).scroll, 0)
      await shot(`${size}-branch-preparing`)
    })
    await check(`${size}: a failed preparation says why; then the files are there and Checkpoints shows where the branch started`, async () => {
      state.worktreeErrors = { [state.branched]: 'The execution environment could not start.' }
      await emitState(state.branched, agentA)
      await bar.getByText('The files are not ready: The execution environment could not start. Harness tries again before the next turn.').waitFor()
      if (size === 'desktop') {
        const row = page.locator('.coding-row').filter({ hasText: 'Add the coding UI (branch)' })
        assert.deepEqual([await row.getByText('Files not ready').count(), await row.getByText('Preparing the files…').count()], [1, 0])
      }
      await shot(`${size}-branch-failed`)
      state.worktreeErrors = {}
      state.worktreeStates[state.branched] = 'present'
      state.projectConversations[p1][0].worktree.state = 'present'
      await emitState(state.branched, agentA)
      await bar.getByText(/files are not ready|Preparing the files/).waitFor({ state: 'detached' })
      if (size === 'phone') await inspector.getByRole('button', { name: /open the coding inspector/ }).click()
      await inspector.getByRole('tab', { name: /Checkpoints/ }).click()
      const start = inspector.getByRole('button', { name: /^Branched here #5/ })
      await start.click()
      assert.equal(await inspector.locator('.checkpoint-group').first().locator('.checkpoint-items > li').count(), 1)
      await inspector.getByText('Changes since the previous checkpoint').waitFor()
      assert.equal((await overflow()).scroll, 0)
      await shot(`${size}-branch-checkpoints`)
    })
    await check(`${size}: Branch at a checkpoint takes the messages along; its refusal is shown there`, async () => {
      state.branchRefusal = { code: 'conversation_busy', error: 'That turn is still running. Branch at an earlier message, or when it has ended.' }
      const row = inspector.locator('.checkpoint-item[data-open]')
      await row.getByRole('button', { name: 'Branch', exact: true }).click()
      await row.getByRole('alert').filter({ hasText: 'That turn is still running.' }).waitFor()
      state.branchRefusal = null
      const from = state.branched
      await row.getByRole('button', { name: 'Branch', exact: true }).click()
      await title('Add the coding UI (branch) (branch)')
      assert.notEqual(state.branched, from)
      assert.deepEqual([posted().at(-1).checkpointId, posted().at(-1).messageId], [uuid(105), undefined])
      assert.equal(await composer.inputValue(), '')
    })
    await check(`${size}: no unexpected requests or page errors (branch)`, () => assert.deepEqual(state.errors, []))
    await context.close()
  })

  // 3e. An archived conversation (maintenance removed its worktree and moved its branch to the archive ref):
  // the coding views say so instead of reading the live tree or the branch, and the checkpoint history stays.
  sections.add(async () => {
    const { context, page, state, emitState } = await open({ navigation: coding, setup: value => { value.worktreeStates = { [c1]: 'removed' } } })
    const bar = page.locator('.coding-bar')
    const inspector = page.locator('.coding-inspector')
    await check('an archived worktree shows its state in the branch, Changes, Files and Plan views', async () => {
      await page.locator('#messages-title', { hasText: 'Add the coding UI' }).waitFor()
      await emitState(c1, agentA)
      await bar.locator('.branch-chip').getByText('Archived').waitFor()
      await inspector.getByRole('tab', { name: /^Changes/ }).click()
      await inspector.getByRole('heading', { name: 'This conversation’s worktree was archived' }).waitFor()
      await inspector.getByRole('tab', { name: /^Files/ }).click()
      assert.equal(await inspector.getByRole('button', { name: 'Working tree' }).isDisabled(), true)
      assert.equal(await inspector.getByRole('button', { name: 'This branch' }).isDisabled(), true)
      assert.equal(await inspector.getByRole('button', { name: 'main' }).getAttribute('aria-pressed'), 'true')
      await inspector.getByText(/Its working tree and branch can no longer be read here/).waitFor()
      await inspector.locator('.file-tree').first().waitFor()
      await inspector.getByRole('tab', { name: /^Checkpoints/ }).click()
      await inspector.getByRole('button', { name: /Turn commit #6/ }).waitFor()
      await bar.getByRole('button', { name: 'Plan file' }).click()
      const plan = page.getByRole('dialog', { name: 'Plan' })
      await plan.getByRole('heading', { name: 'This conversation’s worktree was archived' }).waitFor()
      assert.equal(await plan.getByText('No plan yet').count(), 0)
      await page.keyboard.press('Escape')
      await plan.waitFor({ state: 'detached' })
      assert.equal(state.requests.some(r => r.path === `/api/conversations/${c1}/diff`), false, 'the archived worktree was diffed')
      assert.equal(state.requests.some(r => r.search.includes('worktree') || r.search.includes('ref=harness')), false,
        'the archived worktree or branch was read')
    })
    await check('no unexpected requests or page errors (archived worktree)', () => assert.deepEqual(state.errors, []))
    await context.close()
  })

  // 4. Project terminals: open, stream, type, resize, reconnect by offset, dropped output, exit, Plan refusal, read-only.
  sections.add(async () => {
    const { context, page, state, emitState, shot } = await open({ navigation: coding })
    const bar = page.locator('.coding-bar')
    const inspector = page.locator('.coding-inspector')
    await page.locator('#messages-title', { hasText: 'Add the coding UI' }).waitFor()
    await emitState(c1, agentA)
    const frame = (terminal, overrides) => ({ sessionId: terminal.sessionId, status: 'running', exitCode: null, output: '', startOffset: 0,
      nextOffset: 0, outputBytes: 0, hasMore: false, rows: 30, columns: 120, startedAt: stamp(40), completedAt: null, error: null, ...overrides })
    const emitFrame = (terminal, type, data) => page.evaluate(([match, kind, value]) => window.__emit(match, kind, value),
      [`/terminals/${terminal.id}/events`, type, data])
    const screen = () => inspector.locator('.coding-terminal-view:not([hidden]) .xterm-rows').textContent()
    let first
    await check('Terminal pane: a new Build terminal connects, shows its output and fits its container', async () => {
      await inspector.getByRole('tab', { name: /^Terminal/ }).click()
      await inspector.getByText(/No terminal is open/).waitFor()
      await inspector.getByRole('button', { name: 'New terminal' }).click()
      await inspector.getByRole('tab', { name: /Terminal 1/ }).waitFor()
      first = state.terminals[c1][0]
      await emitState(c1, agentA)
      assert.deepEqual(state.bodies.find(item => item.path === `/api/conversations/${c1}/terminals`).body, { columns: 120, rows: 30 })
      await page.waitForFunction((id) => window.__sources.some(source => source.readyState !== 2 && source.url.endsWith(`/terminals/${id}/events?offset=0`)), first.id)
      const prompt = '\x1b[1;32m. $\x1b[0m '
      assert.equal(await emitFrame(first, 'terminal-output', frame(first, { output: prompt, nextOffset: 18, outputBytes: 18 })), true)
      await inspector.getByText('Connected · worktree writable').waitFor()
      await page.waitForFunction(() => document.querySelector('.coding-terminal-view .xterm-rows')?.textContent?.includes('. $'))
      await page.waitForFunction((id) => true, first.id)
      await inspector.getByRole('tab', { name: /Terminal 1/ }).waitFor()
      const resizes = () => state.bodies.filter(item => item.path.endsWith(`/terminals/${first.id}/resize`)).map(item => item.body)
      await page.waitForFunction(() => true)
      for (let attempt = 0; attempt < 50 && resizes().length === 0; attempt++) await page.waitForTimeout(100)
      const size = resizes().at(-1)
      assert.ok(size && Number.isInteger(size.columns) && Number.isInteger(size.rows) && size.columns >= 20 && size.rows >= 5
        && (size.columns !== 120 || size.rows !== 30), `the PTY follows the pane (${JSON.stringify(resizes())})`)
      await shot('desktop-terminal')
    })
    await check('typing sends ordered input; Esc then Tab moves focus out of the terminal', async () => {
      await inspector.locator('.interactive-terminal-scroll.interactive').click()
      await page.keyboard.type('ls -la')
      await page.keyboard.press('Enter')
      const paste = (text) => page.evaluate((value) => {
        const data = new DataTransfer()
        data.setData('text/plain', value)
        document.querySelector('.coding-terminal-view:not([hidden]) .xterm-helper-textarea')
          .dispatchEvent(new ClipboardEvent('paste', { clipboardData: data, bubbles: true, cancelable: true }))
      }, text)
      await paste('é€')
      for (let attempt = 0; attempt < 50 && terminalInput(state, first.id) !== 'ls -la\ré€'; attempt++) await page.waitForTimeout(100)
      assert.equal(terminalInput(state, first.id), 'ls -la\ré€', 'keys and a UTF-8 paste arrive in order')
      await paste('x'.repeat(70_000))
      await inspector.getByText(/That paste is larger than the 64 KiB the terminal accepts at once; nothing was sent/).waitFor()
      assert.equal(terminalInput(state, first.id), 'ls -la\ré€')
      await page.keyboard.press('Escape')
      await page.keyboard.press('Tab')
      assert.equal(await page.evaluate(() => !!document.activeElement?.closest('.xterm')), false, 'Tab after Escape leaves the terminal')
      for (let attempt = 0; attempt < 30 && !terminalInput(state, first.id).endsWith('\x1b'); attempt++) await page.waitForTimeout(100)
      assert.equal(terminalInput(state, first.id), 'ls -la\ré€\x1b', 'Escape still reaches the shell, the Tab does not')
    })
    await check('a dropped connection reattaches from its output offset; skipped output is marked', async () => {
      // The reconnect waits a random 0-1 s, so its stream is held open until "Reconnecting…" has been seen.
      await page.evaluate(() => { window.__holdEventStreams = new Promise(resolve => { window.__releaseEventStreams = resolve }) })
      await page.evaluate((id) => window.__sources.find(source => source.readyState !== 2 && source.url.includes(`/terminals/${id}/events`)).onerror(new Event('error')), first.id)
      await inspector.getByText('Reconnecting…').waitFor()
      await page.evaluate(() => { window.__holdEventStreams = null; window.__releaseEventStreams() })
      await page.waitForFunction((id) => window.__sources.some(source => source.readyState !== 2 && source.url.endsWith(`/terminals/${id}/events?offset=18`)), first.id, { timeout: 5000 })
      await emitFrame(first, 'terminal-output', frame(first, { output: 'total 48\r\n', startOffset: 2_000_000, nextOffset: 2_000_010, outputBytes: 2_000_010 }))
      await page.waitForFunction(() => document.querySelector('.coding-terminal-view .xterm-rows')?.textContent?.includes('earlier output is no longer retained'))
      await inspector.getByText('Connected · worktree writable').waitFor()
    })
    await check('the shell exiting is shown; after the server closes it the screen stays until dismissed', async () => {
      await emitFrame(first, 'terminal-state', frame(first, { status: 'failed', exitCode: 3, startOffset: 2_000_010, nextOffset: 2_000_010,
        outputBytes: 2_000_010, completedAt: stamp(41) }))
      await inspector.getByText('Shell exited with code 3').waitFor()
      state.terminals[c1] = []
      await emitState(c1, agentA)
      await inspector.getByRole('tab', { name: /Terminal 1.*Ended/ }).waitFor()
      assert.ok((await screen()).includes('total 48'))
      await inspector.getByRole('button', { name: 'Dismiss' }).click()
      await inspector.getByText(/No terminal is open/).waitFor()
      assert.equal(state.bodies.filter(item => item.method === 'DELETE').length, 0, 'an already closed terminal is dismissed locally')
    })
    await check('Plan refuses while a Build terminal is open, closes it on request, and new terminals are read-only', async () => {
      await inspector.getByRole('button', { name: 'New terminal' }).click()
      await inspector.getByRole('tab', { name: /Terminal 1/ }).waitFor()
      await emitState(c1, agentA)
      await bar.getByRole('button', { name: 'Plan', exact: true }).click()
      const notice = bar.getByRole('alert')
      await notice.getByText('1 terminal is open with write access.', { exact: false }).waitFor()
      const confirmedTerminal = state.terminals[c1][0].id
      await shot('desktop-plan-refusal-terminal')
      await notice.getByRole('button', { name: 'Close 1 terminal and switch' }).click()
      await page.waitForFunction(() => document.querySelector('.coding-bar')?.dataset.mode === 'plan')
      await emitState(c1, agentA)
      await inspector.getByText('Plan mode: new terminals have a read-only worktree.').waitFor()
      const confirmation = state.bodies.filter(item => item.path.endsWith('/coding/mode')).at(-1).body
      assert.deepEqual(confirmation.expectedRunningJobs, [])
      assert.deepEqual(confirmation.expectedOpenTerminals, [confirmedTerminal])
      await inspector.getByRole('button', { name: 'New terminal' }).click()
      await inspector.getByRole('tab', { name: /Terminal 1/ }).waitFor()
      const planTerminal = state.terminals[c1][0]
      assert.equal(planTerminal.mode, 'plan')
      // A list started with the current terminal must not restore it after a later close.
      const list = Promise.withResolvers()
      state.holdTerminalList = list.promise
      const pending = page.waitForRequest(request => request.method() === 'GET' && request.url().endsWith(`/conversations/${c1}/terminals`))
      await emitState(c1, agentA)
      const request = await pending
      await inspector.getByRole('tab', { name: /Terminal 1.*Read-only/ }).waitFor()
      await page.waitForFunction((id) => window.__sources.some(source => source.readyState !== 2 && source.url.includes(`/terminals/${id}/events`)), planTerminal.id)
      await emitFrame(planTerminal, 'terminal-output', frame(planTerminal, { output: '. $ ', nextOffset: 4, outputBytes: 4 }))
      await inspector.getByText('Connected · read-only worktree (started in Plan mode)').waitFor()
      await shot('desktop-terminal-plan')
      try {
        await inspector.getByRole('button', { name: 'Close', exact: true }).click()
        await inspector.getByText(/No terminal is open/).waitFor()
      } finally { list.resolve(); delete state.holdTerminalList }
      assert.equal(await request.response(), null, 'the outdated list request was cancelled')
      assert.equal(await inspector.getByRole('tab', { name: /Terminal 1/ }).count(), 0)
      assert.deepEqual(state.bodies.filter(item => item.method === 'DELETE').map(item => item.path), [`/api/conversations/${c1}/terminals/${planTerminal.id}`])
    })
    await check('terminal tabs: one Tab stop on the shown terminal; arrows, Home and End move between terminals and show each one', async () => {
      for (const n of [1, 2]) {
        await inspector.getByRole('button', { name: 'New terminal' }).click()
        await inspector.getByRole('tab', { name: new RegExp(`Terminal ${n}`) }).waitFor()
      }
      await emitState(c1, agentA)
      const newTerminal = inspector.getByRole('button', { name: 'New terminal' })
      assert.equal(await newTerminal.isDisabled(), true)
      await inspector.getByText('Limit of 2 open terminals reached. Close one to start another.').waitFor()
      const tabs = inspector.getByRole('tablist', { name: 'Terminals' }).getByRole('tab')
      const states = () => tabs.evaluateAll(items => items.map(item => [item.textContent.slice(0, 10), item.tabIndex, item.getAttribute('aria-selected')]))
      assert.deepEqual(await states(), [['Terminal 1', -1, 'false'], ['Terminal 2', 0, 'true']])
      const shownPanel = async () => (await inspector.locator('.coding-terminal-pane').getByRole('tabpanel').evaluateAll(items => items.map(item => item.getAttribute('aria-labelledby'))
        .map(id => document.getElementById(id)?.textContent?.slice(0, 10))))
      assert.deepEqual(await shownPanel(), ['Terminal 2'], 'only the shown terminal’s panel is exposed, named by its tab')
      await inspector.getByRole('tab', { name: /Terminal 2/ }).focus()
      for (const [key, expected] of [['ArrowLeft', 'Terminal 1'], ['ArrowLeft', 'Terminal 2'], ['Home', 'Terminal 1'], ['End', 'Terminal 2'], ['ArrowRight', 'Terminal 1']]) {
        await page.keyboard.press(key)
        assert.equal(await page.evaluate(() => document.activeElement?.textContent?.slice(0, 10)), expected, `${key} focuses ${expected}`)
        assert.deepEqual((await states()).map(([name, , selected]) => [name, selected]),
          [['Terminal 1', String(expected === 'Terminal 1')], ['Terminal 2', String(expected === 'Terminal 2')]])
        assert.deepEqual(await shownPanel(), [expected])
      }
    })
    await check('the Runtime tab shows a job’s output, of the first job at once and of a chosen one', async () => {
      const finished = (n, command) => ({ id: uuid(n), command, status: 'succeeded', createdAt: stamp(n - 880), startedAt: stamp(n - 880),
        completedAt: stamp(n - 879), exitCode: 0, error: null, stdoutBytes: 20, stderrBytes: 0, stdoutPath: null, stderrPath: null })
      state.execJobs = { [c1]: [finished(901, 'npm run build'), finished(902, 'npm test')] }
      await emitState(c1, agentA)
      const outputReads = () => state.requests.filter(item => item.path.includes('/exec-jobs/')).length
      assert.equal(outputReads(), 0, 'no output is read while another tab is shown')
      await inspector.getByRole('tab', { name: /^Runtime/ }).click()
      await inspector.getByText('output of npm test', { exact: true }).waitFor()
      await inspector.getByRole('list', { name: 'Background jobs' }).getByRole('button', { name: /npm run build/ }).click()
      await inspector.getByText('output of npm run build', { exact: true }).waitFor()
      await inspector.getByRole('tab', { name: /Terminal/ }).click()
    })
    await check('a quarantined environment is explained in the Runtime and Terminal panes, with what an Administrator must do', async () => {
      assert.equal(await inspector.getByText(/execution environment is quarantined/).count(), 0, 'nothing is said while the environment is fine')
      state.environment = { state: 'quarantined', reason: null, operator_action_required: true }
      await inspector.getByRole('tab', { name: /Runtime/ }).click()
      const notice = inspector.getByRole('alert').filter({ hasText: 'Your execution environment is quarantined' })
      await notice.waitFor()
      assert.match(await notice.textContent(), /Commands, terminals and git wait until it is\. An Administrator must make sure that Pod has really ended \(bring its node back, or remove the stuck Pod from the execution namespace\)/)
      await inspector.getByRole('tab', { name: /Terminal/ }).click()
      await inspector.getByRole('alert').filter({ hasText: 'Your execution environment is quarantined' }).waitFor()
      state.environment = null
    })
    await check('terminals: no unexpected requests or page errors', () => assert.deepEqual(state.errors, []))
    await context.close()
  })

  // 4b. Problems: cached project-wide diagnostics, freshness, checks, grouping, filter, paging, re-run polling and empty states.
  sections.add(async () => {
    const { context, page, state, emitState, shot } = await open({ navigation: coding, setup: addProblems })
    const inspector = page.locator('.coding-inspector')
    const pane = inspector.locator('.problems-pane')
    await page.locator('#messages-title', { hasText: 'Add the coding UI' }).waitFor()
    await emitState(c1, agentA)
    const reads = () => state.requests.filter(r => r.method === 'GET' && r.path === `/api/conversations/${c1}/project-diagnostics`)
    const groups = () => pane.locator('.problem-file-path').evaluateAll(items => items.map(item =>
      [item.getAttribute('title'), Number(item.querySelector('.coding-tab-count').textContent)]))
    const waitFor = async (predicate, message, timeout = 10_000) => {
      for (const until = Date.now() + timeout; Date.now() < until; await page.waitForTimeout(50)) if (predicate()) return
      assert.fail(message)
    }
    await check('Problems is read only when shown', async () => {
      await inspector.getByRole('tab', { name: /^Changes/ }).waitFor()
      await inspector.getByText('3 files changed').waitFor()
      assert.equal(reads().length, 0, 'no read before the pane is shown')
    })
    await check('Problems: freshness, totals, checks and problems grouped by file', async () => {
      await inspector.getByRole('tab', { name: /^Problems/ }).click()
      const freshness = pane.locator('.problems-freshness')
      await freshness.getByText('Stale — 1 check is not current').waitFor()
      assert.match(await freshness.textContent(), /^Analysed cccccccccc with uncommitted changes .+ ago \(Oct 26, 2026, .+\)Stale — 1 check is not current$/)
      assert.equal(await freshness.locator('time').getAttribute('datetime'), stamp(29))
      assert.equal(await pane.locator('.diff-summary').textContent(), '2 errors · 200 warnings · 1 hintin 3 files')
      assert.equal(reads()[0].search, '?severity=all&limit=200')
      // A check needing attention opens the list: status, message for non-OK and what the results cover.
      const checksList = pane.locator('.problems-checks')
      assert.equal(await checksList.getAttribute('open'), '')
      assert.equal(await checksList.locator('summary').textContent(), '3 checks · 1 needs attention')
      assert.deepEqual(await checksList.getByRole('listitem').evaluateAll(items => items.map(item => item.textContent)), [
        'python · language serversOKopen files only · 2 files',
        'python · mypyTimed out41 files · older resultsmypy did not finish within 120 s; its earlier results are kept.',
        'python · ruffOK41 files'])
      // The first page: both errors of src/app.py and the first 198 warnings of src/big.py.
      assert.deepEqual(await groups(), [['src/app.py', 2], ['src/big.py', 198]])
      const app = pane.getByRole('list', { name: 'Problems in src/app.py' }).getByRole('listitem')
      assert.deepEqual(await app.evaluateAll(items => items.map(item => [...item.children].map(child => child.textContent))), [
        ['Error', '3:7', 'Undefined name `parse`.', 'ruff F821 · python · ruff'], ['Error', '9', 'Missing return statement.', 'python · ruff']])
      await shot('desktop-problems')
    })
    await check('Load more continues the file split across pages and stops at the last page', async () => {
      await pane.getByRole('button', { name: 'Load more problems' }).click()
      await pane.getByRole('list', { name: 'Problems in tests/test_app.py' }).waitFor()
      assert.deepEqual(await groups(), [['src/app.py', 2], ['src/big.py', 200], ['tests/test_app.py', 1]])
      const cursor = new URLSearchParams(reads().at(-1).search).get('cursor')
      assert.equal(Buffer.from(cursor, 'base64url').toString('utf8'), '4:200')
      assert.equal(await pane.getByRole('button', { name: 'Load more problems' }).count(), 0)
      const hint = pane.getByRole('list', { name: 'Problems in tests/test_app.py' }).getByRole('listitem')
      assert.equal(await hint.locator('.problem-position').textContent(), '—No position')
      assert.equal(await hint.locator('.problem-meta').textContent(), 'python · language servers')
    })
    await check('the severity filter reads errors only, then everything again', async () => {
      await pane.getByRole('group', { name: 'Show' }).getByRole('button', { name: 'Errors', exact: true }).click()
      await waitFor(() => reads().at(-1).search === '?severity=error&limit=200', 'an errors-only read')
      await pane.getByRole('list', { name: 'Problems by file' }).waitFor()
      await page.waitForFunction(() => document.querySelectorAll('.problems-pane .problem-file-path').length === 1)
      assert.deepEqual(await groups(), [['src/app.py', 2]])
      assert.equal(await pane.getByRole('button', { name: 'Load more problems' }).count(), 0)
      await pane.getByRole('group', { name: 'Show' }).getByRole('button', { name: 'All', exact: true }).click()
      await waitFor(() => reads().at(-1).search === '?severity=all&limit=200', 'a read of every severity')
      await pane.getByRole('button', { name: 'Load more problems' }).waitFor()
      assert.deepEqual(await groups(), [['src/app.py', 2], ['src/big.py', 198]])
    })
    await check('a further page refused because the results changed restarts from the first page', async () => {
      // Another analysis was recorded, but its snapshot has not arrived yet: the old cursor is refused (400).
      state.problems[c1].analysis = { ...state.problems[c1].analysis, revision: 5 }
      const before = reads().length
      await pane.getByRole('button', { name: 'Load more problems' }).click()
      await pane.getByText('The results changed while more were loading; the list starts again from the first page.').waitFor()
      await waitFor(() => reads().length === before + 2 && !reads().at(-1).search.includes('cursor'), 'the first page read again')
      await pane.getByRole('button', { name: 'Load more problems' }).waitFor()
      assert.deepEqual(await groups(), [['src/app.py', 2], ['src/big.py', 198]])
      assert.equal(await pane.locator('.pane-error').count(), 0)
    })
    await check('Re-run queues an analysis; the pane polls at most every 3 s while queued or running, then stops', async () => {
      const rerun = pane.getByRole('button', { name: 'Re-run' })
      const before = reads().length
      await rerun.click()
      await pane.getByRole('status').filter({ hasText: 'Analysis queued…' }).waitFor()
      assert.deepEqual(state.bodies.filter(item => item.path.endsWith('/project-diagnostics/analyze')).map(item => [item.method, item.body]), [['POST', null]])
      assert.equal(await rerun.isDisabled(), true, 'no second request while one is queued')
      state.problems[c1].activity = 'running'
      await pane.getByRole('status').filter({ hasText: 'Analysis running…' }).waitFor({ timeout: 8_000 })
      // The analysis finishes: one error left, every check current.
      Object.assign(state.problems[c1], { activity: 'idle',
        analysis: { ...state.problems[c1].analysis, state: 'current', uncommittedChanges: false, analyzedAt: new Date().toISOString(), revision: 6,
          files: 1, totals: { error: 1, warning: 0, information: 0, hint: 0 } },
        checks: state.problems[c1].checks.map(item => ({ ...item, status: 'ok', message: null, current: true, analyzedAt: stamp(40) })),
        items: [problemItem(400, 'src/app.py', 'error', 3, 7, 'Undefined name `parse`.')] })
      await pane.locator('.problems-freshness').getByText('Current', { exact: true }).waitFor({ timeout: 8_000 })
      await pane.getByText('just now').waitFor()
      assert.equal(await pane.locator('.diff-summary').textContent(), '1 errorin 1 file')
      assert.equal(await pane.locator('.problems-checks summary').textContent(), '3 checks · all OK')
      assert.equal(await rerun.isDisabled(), false)
      const polls = reads().slice(before).map(r => r.at)
      assert.ok(polls.length >= 2, `polled while active (${polls.length})`)
      const gaps = polls.slice(1).map((at, index) => at - polls[index])
      assert.ok(gaps.every(gap => gap >= 2_900), `poll gaps ${JSON.stringify(gaps)}`)
      const settled = reads().length
      await page.waitForTimeout(3_500)
      assert.equal(reads().length, settled, 'no polling once the analysis is idle')
    })
    await check('a newly recorded analysis in the snapshot reads the pane again', async () => {
      Object.assign(state.problems[c1], { analysis: { ...state.problems[c1].analysis, revision: 7, files: 1, totals: { error: 0, warning: 1, information: 0, hint: 0 } },
        items: [problemItem(500, 'src/util/io.py', 'warning', 12, 1, 'Unused variable `buffer`.', { code: 'F841' })] })
      const before = reads().length
      await emitState(c1, agentA)
      await pane.getByRole('list', { name: 'Problems in src/util/io.py' }).waitFor()
      assert.equal(reads().length, before + 1)
      assert.deepEqual(await groups(), [['src/util/io.py', 1]])
    })
    await check('unsupported, not analysed and clean projects explain themselves', async () => {
      const refresh = () => pane.getByRole('button', { name: 'Refresh problems' }).click()
      state.problems[c1] = { applies: false, activity: 'idle', analysis: null, checks: [], items: [] }
      await refresh()
      await pane.getByText('No installed language pack applies to this project, so it is not analysed.', { exact: false }).waitFor()
      await pane.getByText('Settings → Language packs', { exact: false }).waitFor()
      assert.equal(await pane.getByRole('button', { name: 'Re-run' }).count(), 0)
      assert.equal(await pane.getByRole('group', { name: 'Show' }).count(), 0)
      state.problems[c1] = { applies: true, activity: 'idle', analysis: null, checks: [], items: [] }
      await refresh()
      await pane.getByText('Not analysed yet — analysis runs after a turn changes files; Re-run starts one now.').waitFor()
      assert.equal(await pane.getByRole('button', { name: 'Re-run' }).isDisabled(), false)
      state.problems[c1] = { applies: true, activity: 'idle', checks: [problemCheck('ruff')], items: [],
        analysis: { state: 'current', commit: sha('d'), uncommittedChanges: false, analyzedAt: stamp(45), filesChangedSince: false, revision: 8, files: 0,
          totals: { error: 0, warning: 0, information: 0, hint: 0 } } }
      await refresh()
      await pane.getByText('No problems found.').waitFor()
      assert.equal(await pane.locator('.diff-summary').textContent(), 'No problems')
      assert.match(await pane.locator('.problems-freshness').textContent(), /^Analysed dddddddddd .+Current$/)
      assert.equal(await pane.locator('.problems-checks').getAttribute('open'), null, 'all checks OK: the list starts closed')
      await shot('desktop-problems-clean')
    })
    await check('problems: no unexpected requests or page errors', () => assert.deepEqual(state.errors, []))
    await context.close()
  })

  // 4c. From a problem (or a changed file) to the file itself: Files opens the working-tree file at the problem's line.
  sections.add(async () => {
    const { context, page, state, emitState, shot } = await open({ navigation: coding, setup: addProblems })
    const inspector = page.locator('.coding-inspector')
    await page.locator('#messages-title', { hasText: 'Add the coding UI' }).waitFor()
    await emitState(c1, agentA)
    const fileReads = () => state.requests.filter(r => r.path === `/api/projects/${p1}/file`).map(r => r.search)
    await check('a problem\'s position opens its file in Files at that line; All files and the tabs then behave as usual', async () => {
      await inspector.getByRole('tab', { name: /^Problems/ }).click()
      await inspector.getByRole('button', { name: '3:7, open src/app.py at line 3' }).click()
      assert.equal(await inspector.getByRole('tab', { name: /^Files/ }).getAttribute('aria-selected'), 'true')
      const target = inspector.locator('.file-line.target')
      await target.waitFor()
      assert.equal(await target.textContent(), 'value = parse(text)\n')
      assert.equal(await target.getAttribute('aria-current'), 'location')
      assert.equal(await inspector.locator('.file-line.target').count(), 1)
      assert.match(await inspector.locator('.file-viewer-header small').textContent(), /40 lines\s+· at line 3$/)
      assert.ok(fileReads().at(-1).includes(`ref=worktree&conversationId=${c1}`) && fileReads().at(-1).includes('path=src%2Fapp.py'), fileReads().at(-1))
      assert.equal(await inspector.getByRole('group', { name: 'Files at' }).getByRole('button', { pressed: true }).textContent(), 'Working tree')
      await shot('desktop-problem-file')
      // The file's name alone opens it without a marked line; choosing Files by hand shows the tree, not the last request.
      await inspector.getByRole('tab', { name: /^Problems/ }).click()
      await inspector.getByRole('button', { name: 'Open src/app.py in Files' }).click()
      await inspector.locator('.file-line', { hasText: 'value = parse(text)' }).waitFor()
      assert.equal(await inspector.locator('.file-line.target').count(), 0)
      await inspector.getByRole('tab', { name: /^Problems/ }).click()
      await inspector.getByRole('tab', { name: /^Files/ }).click()
      await inspector.locator('.file-tree-file', { hasText: 'README.md' }).waitFor()
      assert.equal(await inspector.locator('.file-viewer').count(), 0)
    })
    await check('a changed file opens in Files from its diff; a deleted one offers nothing to open', async () => {
      await inspector.getByRole('tab', { name: /^Changes/ }).click()
      await inspector.locator('.diff-file', { hasText: 'codingApi.ts' }).locator('summary').click()
      await inspector.locator('.diff-file', { hasText: 'old.txt' }).locator('summary').click()
      assert.equal(await inspector.getByRole('button', { name: /in Files$/ }).count(), 1)
      await inspector.getByRole('button', { name: 'Open codingApi.ts in Files' }).click()
      await inspector.locator('.file-line', { hasText: 'export const codingPaths' }).waitFor()
      assert.equal(await inspector.locator('.file-viewer-path').getAttribute('title'), 'src/codingApi.ts')
    })
    await check('problem files: no unexpected requests or page errors', () => assert.deepEqual(state.errors, []))
    await context.close()
  })

  // 5. Remote project storage: NFS and SMB creation, settings, credential replacement, offline state and recovery.
  sections.add(async () => {
    const { context, page, state, shot } = await open()
    const rail = page.locator('[data-view="chat"] .workspace-rail')
    await rail.getByRole('heading', { name: 'Projects' }).waitFor()
    const creations = () => state.bodies.filter(item => item.method === 'POST' && item.path === '/api/projects')
    await check('a share choice without an approved root says an Administrator must assign one', async () => {
      const approved = state.remoteRoots
      state.remoteRoots = approved.filter(root => root.kind === 'smb')
      await rail.getByRole('button', { name: /New project/ }).click()
      const dialog = page.getByRole('dialog', { name: 'New project' })
      await dialog.getByRole('group', { name: 'Storage' }).getByRole('button', { name: 'NFS share' }).click()
      await dialog.getByText('No NFS location is approved for your account. An Administrator must assign you one', { exact: false }).waitFor()
      await dialog.getByRole('group', { name: 'Storage' }).getByRole('button', { name: 'SMB share' }).click()
      await dialog.getByText('//files.lan/projects', { exact: true }).waitFor()
      await dialog.getByRole('button', { name: 'Cancel' }).click()
      await dialog.waitFor({ state: 'detached' })
      state.remoteRoots = approved
    })
    await check('NFS creation: inline grammar errors, typed options, forced options, a server field error and a non-empty export', async () => {
      await rail.getByRole('button', { name: /New project/ }).click()
      const dialog = page.getByRole('dialog', { name: 'New project' })
      await dialog.getByLabel('Name').fill('NAS project')
      const kind = dialog.getByRole('group', { name: 'Storage' })
      assert.equal(await kind.getByRole('button', { name: 'This server' }).getAttribute('aria-pressed'), 'true', 'this server is the default')
      await kind.getByRole('button', { name: 'NFS share' }).click()
      await dialog.getByText('must be empty', { exact: false }).waitFor()
      await dialog.getByText('Harness mounts the share on the workspace node', { exact: false }).waitFor()
      await dialog.getByText('Approved for your account (the project must be within one):', { exact: false }).waitFor()
      await dialog.getByText('nas.lan:/srv', { exact: true }).waitFor()
      await dialog.getByRole('textbox', { name: 'Server' }).fill('nas.lan')
      const exportField = dialog.getByRole('textbox', { name: 'Export' })
      await exportField.fill('srv/code')
      await exportField.blur()
      await dialog.getByText('NFS export must be an absolute path such as /srv/exports/code.').waitFor()
      assert.equal(await exportField.getAttribute('aria-invalid'), 'true')
      assert.match(await exportField.evaluate(element => document.getElementById(element.getAttribute('aria-describedby').split(' ').at(-1))?.textContent),
        /absolute path/, 'the error describes the input')
      await dialog.getByText('Mount options').click()
      await dialog.getByRole('textbox', { name: 'Retransmit timeout (timeo)' }).fill('5')
      for (const option of ['hard', 'proto=tcp', 'retry=0', 'nosuid', 'nodev'])
        await dialog.getByRole('list', { name: 'Options Harness always sets' }).getByText(option, { exact: true }).waitFor()
      await dialog.getByLabel('NFS version').selectOption('3')
      await dialog.getByRole('list', { name: 'Options Harness always sets' }).getByText('nolock', { exact: true }).waitFor()
      await dialog.getByLabel('NFS version').selectOption('')
      await dialog.getByRole('button', { name: 'Create project' }).click()
      await dialog.getByText('Mount option “timeo” must be an integer from 10 to 600.').waitFor()
      assert.equal(creations().length, 0, 'an invalid draft is not sent')
      assert.equal(await page.evaluate(() => document.activeElement?.getAttribute('data-storage-field')), 'export', 'focus moves to the first invalid field')
      await shot('desktop-new-project-nfs-errors')
      await exportField.fill('/srv/code')
      await dialog.getByRole('textbox', { name: 'Retransmit timeout (timeo)' }).fill('50')
      await dialog.getByRole('textbox', { name: 'Server' }).fill('refused.lan')
      await dialog.getByRole('button', { name: 'Create project' }).click()
      const server = dialog.getByRole('textbox', { name: 'Server' })
      await dialog.getByText(/Server must be a DNS hostname/).waitFor()
      assert.equal(await server.getAttribute('aria-invalid'), 'true', 'the server field error is on its input')
      assert.equal(await page.evaluate(() => document.activeElement?.getAttribute('data-storage-field')), 'server')
      await server.fill('nas.lan')
      assert.equal(await server.getAttribute('aria-invalid'), null, 'editing the field clears its server error')
      await exportField.fill('/srv/used')
      await dialog.getByRole('button', { name: 'Create project' }).click()
      await dialog.getByRole('alert').getByText(/The share directory is not empty \(old\.txt\)/).waitFor()
      await exportField.fill('/srv/code')
      await dialog.getByRole('button', { name: 'Create project' }).click()
      const done = page.getByRole('dialog', { name: 'Project created' })
      await done.getByText('Executable bits are kept.').waitFor()
      await done.getByText(/Language-server file watching sees only changes made through Harness/).waitFor()
      assert.deepEqual(creations().at(-1).body, { name: 'NAS project', defaultBranch: 'main', defaultAgentId: agentA,
        storage: { kind: 'nfs', server: 'nas.lan', export: '/srv/code', options: ['timeo=50'] } })
      await shot('desktop-new-project-nfs-created')
      await done.getByRole('button', { name: 'Done' }).click()
      await rail.locator('.project-toggle', { hasText: 'NAS project' }).locator('abbr[title="NFS share"]', { hasText: 'NFS' }).waitFor()
    })
    const password = 'S3cret, = ;$()'
    await check('SMB creation: the incompatible share’s reason, honest progress, and the password is never echoed', async () => {
      await rail.getByRole('button', { name: /New project/ }).click()
      const dialog = page.getByRole('dialog', { name: 'New project' })
      await dialog.getByLabel('Name').fill('Windows share')
      await dialog.getByRole('group', { name: 'Storage' }).getByRole('button', { name: 'SMB share' }).click()
      await dialog.getByRole('textbox', { name: 'Server' }).fill('files.lan')
      await dialog.getByRole('textbox', { name: 'Share' }).fill('fat32')
      await dialog.getByRole('textbox', { name: 'Username' }).fill('coder')
      await dialog.getByRole('textbox', { name: 'Domain (optional)' }).fill('LAN')
      const secret = dialog.getByLabel('Password')
      await secret.fill(password)
      assert.equal(await secret.getAttribute('type'), 'password')
      assert.equal(await secret.getAttribute('autocomplete'), 'new-password')
      await dialog.getByRole('button', { name: 'Create project' }).click()
      await dialog.getByRole('alert').getByText(/The share cannot hold a git project: The share does not honour exclusive create/).waitFor()
      await shot('desktop-new-project-smb-incompatible')
      await dialog.getByRole('textbox', { name: 'Share' }).fill('projects')
      state.createDelayMs = 1500
      await dialog.getByRole('button', { name: 'Create project' }).click()
      await dialog.getByRole('status').getByText('Setting up the SMB share').waitFor()
      await dialog.getByText('Check that git works on it', { exact: false }).waitFor()
      assert.equal(await dialog.getByRole('button', { name: 'Setting up the share…' }).isDisabled(), true)
      await shot('desktop-new-project-smb-progress')
      const done = page.getByRole('dialog', { name: 'Project created' })
      await done.getByText('Executable bits are not stored; git ignores mode changes.').waitFor()
      state.createDelayMs = 0
      assert.deepEqual(creations().at(-1).body.storage, { kind: 'smb', server: 'files.lan', share: 'projects',
        credential: { username: 'coder', password, domain: 'LAN' } })
      await done.getByRole('button', { name: 'Done' }).click()
      await done.waitFor({ state: 'detached' })
      assert.equal(await page.evaluate((value) => document.body.innerText.includes(value)
        || [...document.querySelectorAll('input')].some(input => input.value === value), password), false, 'the password is not shown or kept in a field')
    })
    await check('settings → Storage: kind, location, state, git settings, credential view and an explained fixed location', async () => {
      const group = rail.locator('.project-group', { hasText: 'Windows share' })
      await group.getByRole('button', { name: 'Settings for Windows share' }).click()
      const dialog = page.getByRole('dialog', { name: 'Project settings' })
      await dialog.getByRole('tab', { name: 'Storage' }).click()
      const share = dialog.locator('.share-location')
      await share.getByRole('heading', { name: 'SMB share' }).waitFor()
      await share.getByText('Online', { exact: true }).waitFor()
      await share.getByText('//files.lan/projects', { exact: true }).waitFor()
      await share.getByText('The share answers (probe 7 ms).', { exact: false }).waitFor()
      await share.getByText('core.symlinks=true · core.filemode=false · core.ignorecase=true').waitFor()
      await share.getByText(/Mounts as/).getByText('LAN\\coder').waitFor()
      await share.getByText(/Storage is fixed at creation and cannot be changed here/).waitFor()
      assert.equal(await dialog.getByRole('textbox', { name: 'Server' }).count() + await dialog.getByRole('textbox', { name: 'Share' }).count(), 0,
        'no edit form for the location')
      assert.equal(await dialog.getByText('Workspace disk free').count(), 0, 'a share has no workspace disk figure')
      await share.getByRole('button', { name: 'Check now' }).click()
      for (let attempt = 0; attempt < 50 && !state.requests.some(r => r.path === `/api/projects/${uuid(24)}/storage` && r.search === '?refresh=true&measure=false'); attempt++)
        await page.waitForTimeout(50)
      assert.ok(state.requests.some(r => r.path === `/api/projects/${uuid(24)}/storage` && r.search === '?refresh=true&measure=false'), 'Check now re-probes and schedules no measurement')
      assert.equal(await dialog.getByText(/A new measurement is scheduled/).count(), 0, 'a share check does not announce a measurement')
      await dialog.getByRole('button', { name: 'Measure now' }).click()
      await dialog.getByText(/A new measurement is scheduled/).waitFor()
      assert.equal(state.requests.at(-1).search, '?refresh=true', 'Measure now asks for the measurement')
      await shot('desktop-settings-storage-smb')
    })
    await check('settings → Storage: Replace credential is write-only and maps a refused field to its input', async () => {
      const dialog = page.getByRole('dialog', { name: 'Project settings' })
      await dialog.getByRole('button', { name: 'Replace credential' }).click()
      const username = dialog.getByRole('textbox', { name: 'Username' })
      assert.equal(await username.inputValue(), 'coder')
      assert.equal(await dialog.getByLabel('New password').inputValue(), '', 'the password is never prefilled')
      await username.fill('refused')
      await dialog.getByLabel('New password').fill('N3w-pass')
      await dialog.getByRole('tab', { name: 'General' }).click()
      const discard = page.getByRole('dialog', { name: 'Discard unsaved changes?' })
      await discard.waitFor()
      assert.equal(await discard.locator('input').count(), 0)
      await page.keyboard.press('Escape')
      assert.equal(await username.inputValue(), 'refused')
      // The separate credential form also issues a full project PUT at the current revision.
      const update = Promise.withResolvers()
      state.holdProjectUpdate = update.promise
      try {
        await dialog.getByLabel('Soft quota (GiB)').fill('12')
        await dialog.getByRole('button', { name: 'Save changes' }).click()
        await dialog.getByRole('button', { name: 'Saving…' }).waitFor()
        assert.equal(await dialog.getByRole('button', { name: 'Save credential' }).isDisabled(), true)
      } finally { update.resolve(); delete state.holdProjectUpdate }
      await dialog.getByText('Settings saved.').waitFor()
      assert.equal(await username.inputValue(), 'refused')
      await dialog.getByRole('button', { name: 'Save credential' }).click()
      await dialog.getByText('SMB username must be 1-256 characters without control characters.').waitFor()
      assert.equal(await username.getAttribute('aria-invalid'), 'true')
      await username.fill('builder')
      await dialog.getByRole('button', { name: 'Save credential' }).click()
      await dialog.getByRole('status').getByText('Credential replaced.').waitFor()
      await dialog.getByText(/Mounts as/).getByText('LAN\\builder').waitFor()
      const put = state.bodies.findLast(item => item.method === 'PUT' && item.path === `/api/projects/${uuid(24)}`).body
      assert.deepEqual(put.storageCredential, { action: 'replace', username: 'builder', password: 'N3w-pass', domain: 'LAN' })
      assert.equal('storage' in put, false, 'the location is never sent')
      assert.equal(await dialog.getByLabel('New password').count(), 0)
      assert.equal(await page.evaluate(() => document.body.innerText.includes('N3w-pass')), false)
      await shot('desktop-settings-credential-replaced')
      await page.keyboard.press('Escape')
    })
    await check('storage: no unexpected requests or page errors (creation and settings)', () => assert.deepEqual(state.errors, []))
    await context.close()
  })
  sections.add(async () => {
    const { context, page, state, emitState, shot } = await open({ navigation: { ...coding, conversationId: c4 }, setup: addRemoteProject })
    const bar = page.locator('.coding-bar')
    const inspector = page.locator('.coding-inspector')
    const rail = page.locator('.conversation-rail')
    await page.locator('#messages-title', { hasText: 'Tune the build' }).waitFor()
    await emitState(c4, agentA)
    const plainReads = () => state.requests.filter(r => r.path === `/api/projects/${p4}/storage` && r.search === '')
    await check('offline: a clear, non-destructive state in the coding bar, rail and inspector, with disabled actions', async () => {
      const notice = bar.locator('.storage-offline')
      await notice.getByText('Project storage is offline.').waitFor()
      await notice.getByText('The share did not answer a probe within 5 s.').waitFor()
      await notice.getByText(/checks every 10 seconds, last at/).waitFor()
      assert.equal(await bar.getByRole('button', { name: 'Plan file' }).isDisabled(), true)
      await page.waitForFunction(() => [...document.querySelectorAll('.coding-bar [role="status"]')].some(item => item.textContent.startsWith('Project storage is offline')))
      await rail.locator('.project-group', { hasText: 'Shared NAS' }).locator('.project-storage-badge', { hasText: 'Offline' }).waitFor()
      assert.equal(await rail.locator('.project-group', { hasText: 'Shared NAS' }).getByRole('button', { name: 'New conversation' }).isDisabled(), true)
      await inspector.getByRole('tab', { name: /Changes/ }).click()
      await inspector.getByText('Changes are read from the worktree on the share.', { exact: false }).waitFor()
      assert.equal(await inspector.locator('.pane-error').count(), 0, 'no generic error')
      await inspector.getByRole('tab', { name: /Files/ }).click()
      await inspector.getByText('Files are read from the share.', { exact: false }).waitFor()
      await inspector.getByRole('tab', { name: /^Problems/ }).click()
      await inspector.getByText('Problems are read with the project’s language settings on the share.', { exact: false }).waitFor()
      assert.equal(state.requests.filter(r => r.path.includes('/project-diagnostics')).length, 0, 'Problems waits for the share too')
      await inspector.getByRole('tab', { name: /Checkpoints/ }).click()
      await inspector.getByRole('button', { name: /Turn commit #2/ }).click()
      assert.equal(await inspector.getByRole('button', { name: 'Rewind files only' }).isDisabled(), true)
      assert.equal(await inspector.getByRole('button', { name: 'Branch', exact: true }).isDisabled(), true)
      assert.equal(await inspector.getByRole('button', { name: 'New conversation with these files' }).isDisabled(), true)
      await inspector.getByText('Rewinds, branches and checkpoint diffs are available again when the share answers.').waitFor()
      await inspector.getByRole('tab', { name: /^Terminal/ }).click()
      assert.equal(await inspector.getByRole('button', { name: 'New terminal' }).isDisabled(), true)
      const treeReads = state.requests.filter(r => r.path.endsWith('/diff') || r.path.endsWith('/files') || r.path.endsWith('/file'))
      assert.deepEqual(treeReads.map(r => `${r.method} ${r.path}${r.search}`), [], 'panes that read the share wait instead of failing: '
        + JSON.stringify(state.requests.map(r => [r.method, r.path, r.at])))
      await inspector.getByRole('tab', { name: /Changes/ }).click()
      await shot('desktop-storage-offline')
      await bar.getByRole('button', { name: 'Check now' }).click()
      for (let attempt = 0; attempt < 50 && !state.requests.some(r => r.path === `/api/projects/${p4}/storage` && r.search === '?refresh=true&measure=false'); attempt++)
        await page.waitForTimeout(50)
      assert.ok(state.requests.some(r => r.path === `/api/projects/${p4}/storage` && r.search === '?refresh=true&measure=false'), 'Check now re-probes and schedules no measurement')
    })
    await check('recovery: the bounded poll sees the share answer, the views read again, and polling stops', async () => {
      const before = plainReads().length
      const flipped = Date.now()
      state.shares[p4] = { ...state.shares[p4], state: 'online', reason: null, checkedAt: stamp(50) }
      state.counts[c4] = { ahead: 1, behind: 0 }
      await bar.locator('.storage-offline').waitFor({ state: 'detached', timeout: 15_000 })
      const recoveredAfter = Date.now() - flipped
      assert.ok(recoveredAfter <= 11_500, `recovered within one poll interval (${recoveredAfter} ms)`)
      await page.waitForFunction(() => [...document.querySelectorAll('.coding-bar [role="status"]')].some(item => item.textContent === 'Project storage is online again.'))
      await rail.locator('.project-storage-badge').waitFor({ state: 'detached' })
      await inspector.getByText('3 files changed').waitFor()
      await rail.locator('.coding-row', { hasText: 'Tune the build' }).getByText('↑1 ↓0').waitFor()
      assert.equal(await bar.getByRole('button', { name: 'Plan file' }).isDisabled(), false)
      // While offline the share was read every 10 s (after the first read and the poll's immediate one), never faster.
      const reads = plainReads().map(r => r.at)
      const gaps = reads.slice(2).map((at, index) => at - reads[index + 1])
      assert.ok(reads.length >= before && gaps.every(gap => gap >= 9_500), `poll gaps ${JSON.stringify(gaps)}`)
      const settled = plainReads().length
      await page.waitForTimeout(10_500)
      assert.equal(plainReads().length, settled, 'no storage polling once the share is online')
      await shot('desktop-storage-recovered')
    })
    await check('a 503 project_storage_offline from any coding route marks the project offline at once, without a generic error', async () => {
      // The share stops answering between polls: the client still believes it online until a route is refused.
      state.shares[p4] = { ...state.shares[p4], state: 'offline', reason: 'The share was force-detached after 30 s of silence.', checkedAt: stamp(55) }
      await inspector.getByRole('button', { name: 'Refresh changes' }).click()
      const notice = bar.locator('.storage-offline')
      await notice.waitFor()
      await notice.getByText('The share was force-detached after 30 s of silence.').waitFor()
      assert.equal(await inspector.locator('.pane-error').count(), 0, 'the refused diff is shown as the offline state')
      await inspector.getByText('Changes are read from the worktree on the share.', { exact: false }).waitFor()
    })
    await check('storage: no unexpected requests or page errors (offline and recovery)', () => assert.deepEqual(state.errors, []))
    await context.close()
  })

  // A POST is not canceled by leaving the view. It still updates its project, never a later selection or dialog.
  for (const leave of [false, true]) sections.add(async () => {
    const { context, page, state, emitState } = await open({ navigation: coding })
    await check(leave ? 'late creation respects leaving Chat and a newer dialog' : 'an unreadable creation receipt refreshes the project without reoffering a duplicate', async () => {
      const group = page.locator('.conversation-rail .project-group', { hasText: 'Harness web' })
      const create = group.getByRole('button', { name: 'New conversation' })
      const dialog = page.getByRole('dialog', { name: 'New coding conversation' })
      const url = `/api/projects/${p1}/conversations`
      await page.locator('#messages-title', { hasText: 'Add the coding UI' }).waitFor()
      await emitState(c1, agentA)
      await group.locator('.coding-row[aria-current="true"]', { hasText: 'Add the coding UI' }).waitFor()
      const response = Promise.withResolvers()
      state.holdCreation = response.promise
      state.unreadableCreation = !leave
      try {
        await create.click()
        await dialog.getByLabel('Title').fill('First branch')
        const posted = page.waitForRequest(request => request.url().endsWith(url) && request.method() === 'POST')
        await dialog.getByRole('button', { name: 'Create conversation' }).click()
        await posted
        if (leave) {
          await page.evaluate(() => { location.hash = '#/help' })
          await page.getByRole('dialog', { name: 'Discard unsaved changes?' }).getByRole('button', { name: 'Discard', exact: true }).click()
          await page.locator('#help-content-title').waitFor()
          await page.getByRole('banner').getByRole('button', { name: 'Chat', exact: true }).click()
          await create.click()
          await dialog.getByLabel('Title').fill('Another branch')
        }
      } finally { response.resolve() }
      await group.locator('.coding-row', { hasText: 'First branch' }).waitFor()
      if (leave) assert.equal(await dialog.getByLabel('Title').inputValue(), 'Another branch')
      else {
        await dialog.waitFor({ state: 'detached' })
        await page.getByRole('alert').filter({ hasText: 'The conversation was created, but its details could not be confirmed.' }).waitFor()
      }
      assert.match(await page.locator('#messages-title').innerText(), /Add the coding UI/)
      assert.equal(state.requests.filter(r => r.method === 'POST' && r.path === url).length, 1)
      assert.deepEqual(state.errors, [])
    })
    await context.close()
  })

  // 6. Phone layouts and the forced-colors palette.
  sections.add(async () => {
    const { context, page, state, overflow } = await open({ viewport: { width: 390, height: 844 } })
    await check('phone: a row of either section opens its conversation as the content pane', async () => {
      const frame = page.locator('[data-view="chat"]'), title = page.locator('#messages-title')
      await title.filter({ hasText: 'Plain chat' }).waitFor()
      const list = page.getByRole('button', { name: 'Conversations', exact: true })
      await list.click()
      await frame.locator('.project-toggle', { hasText: 'Harness web' }).click()
      assert.equal(await frame.getAttribute('data-pane'), 'rail')
      assert.deepEqual(await overflow(), { scroll: 0, wide: [] })
      for (const [row, name] of [['.coding-row', 'Add the coding UI'], ['.conversation-row', 'Plain chat'], ['.coding-row', 'Add the coding UI']]) {
        if (await frame.getAttribute('data-pane') !== 'rail') await list.click()
        await frame.locator(row, { hasText: name }).click()
        await title.filter({ hasText: name }).waitFor()
        assert.equal(await frame.getAttribute('data-pane'), 'content')
        assert.deepEqual(await overflow(), { scroll: 0, wide: [] })
      }
      assert.equal(state.bodies.some(item => item.method === 'POST' && item.path.endsWith('/conversations')), false)
    })
    await check('phone list: no unexpected requests or page errors', () => assert.deepEqual(state.errors, []))
    await context.close()
  })
  // The list, both dialogs and the phone layout with a realistic number of rows, in both themes.
  for (const theme of ['dark', 'light']) for (const [size, viewport] of [['desktop', { width: 1440, height: 900 }], ['tablet', { width: 820, height: 1100 }],
    ['phone', { width: 390, height: 844 }], ['narrow', { width: 320, height: 640 }]]) sections.add(async () => {
    const { context, page, state, emitState, shot, overflow } = await open({ viewport, theme, setup: s => {
      s.agents[1].name = 'A patient reviewer of parsers and very old configuration files'
      s.projects = s.projects.map((item, index) => ({ ...item, conversationCount: index === 0 ? 3 : 0, lastActivityAt: stamp(40 - index) }))
      for (const [index, name] of ['Home automation', 'Recipe site', 'Budget sheets', 'Photo archive', 'Old experiments'].entries())
        s.projects.push(project(uuid(1500 + index), name, { conversationCount: index + 1, lastActivityAt: stamp(30 - index) }))
      const titles = ['Compare the two backup plans', 'Summary of the parser review', 'Dinner ideas for the week', 'A very long title about moving the photo archive to the new drive',
        'Travel checklist', 'Letter to the landlord', 'Which standing desk?', 'Notes from the call', 'Translate the manual', 'Birthday present', 'Garden plan', 'Router settings']
      for (const [index, name] of titles.entries())
        s.agentConversations[index % 3 ? agentA : agentB].push({ ...conversation(uuid(1600 + index), index % 3 ? agentA : agentB, name), lastActivityAt: stamp(50 - index) })
      s.pendingQuestions = [{ conversationId: uuid(1601), agentId: agentA, runId: runQ, executionId: questionTool, conversationTitle: titles[1],
        agentName: 'Coder', createdAt: stamp(12), reminderDueAt: stamp(27) }]
    } })
    const rail = page.locator('[data-view="chat"] .workspace-rail'), narrow = viewport.width < 721
    const showList = async () => { if (narrow && !await rail.isVisible()) await page.getByRole('button', { name: 'Conversations', exact: true }).click() }
    await check(`one list ${size} ${theme}: rows, sections and buttons fit`, async () => {
      await page.locator('#messages-title', { hasText: 'Compare the two backup plans' }).waitFor()
      await showList()
      await rail.getByRole('button', { name: 'All projects (' + state.projects.length + ')' }).waitFor()
      assert.equal(await rail.locator('.project-toggle').count(), 5)
      assert.equal(await rail.locator('.rail-new').count(), 2, 'a way to start in each section')
      assert.deepEqual(await overflow(), { scroll: 0, wide: [] })
      await shot(`list-${size}-${theme}`)
      await rail.locator('.project-toggle', { hasText: 'Harness web' }).click()
      await rail.locator('.coding-row').first().waitFor()
      assert.deepEqual(await overflow(), { scroll: 0, wide: [] })
      await shot(`list-project-${size}-${theme}`)
      const row = await rail.locator('.coding-row', { hasText: 'Explore the parser' }).locator('.coding-row-branch').evaluate(line => [...line.children].map(part =>
        ({ width: part.getBoundingClientRect().width, end: part.getBoundingClientRect().right <= line.getBoundingClientRect().right + 1, cut: getComputedStyle(part).textOverflow })))
      assert.ok(row.length === 2 && row.every(part => part.width > 40 && part.end && part.cut === 'ellipsis'), `branch and agent both show: ${JSON.stringify(row)}`)
    })
    await check(`one list ${size} ${theme}: a coding conversation shows its controls`, async () => {
      await rail.locator('.coding-row', { hasText: 'Add the coding UI' }).click()
      await page.locator('#messages-title', { hasText: 'Add the coding UI' }).waitFor()
      await emitState(c1, agentA)
      await page.locator('.coding-bar').getByText('harness/add-the-coding-ui-1000').waitFor()
      assert.deepEqual(await overflow(), { scroll: 0, wide: [] })
      await shot(`list-coding-${size}-${theme}`)
      await showList()
      if (narrow) await shot(`list-coding-rail-${size}-${theme}`)
    })
    await check(`both dialogs ${size} ${theme}: fit and name what they create`, async () => {
      await rail.getByRole('region', { name: 'Chats' }).locator('.rail-new').click()
      const chat = page.getByRole('dialog', { name: 'New conversation' })
      await chat.getByRole('radio', { checked: true }).waitFor()
      assert.deepEqual(await overflow(), { scroll: 0, wide: [] })
      await shot(`new-conversation-${size}-${theme}`)
      await page.keyboard.press('Escape')
      await chat.waitFor({ state: 'detached' })
      await showList()
      await rail.getByRole('region', { name: 'Projects' }).locator('.rail-new').click()
      const create = page.getByRole('dialog', { name: 'New project' })
      await create.getByLabel('Name').waitFor()
      assert.deepEqual(await overflow(), { scroll: 0, wide: [] })
      await shot(`new-project-${size}-${theme}`)
    })
    await check(`one list ${size} ${theme}: no unexpected requests or page errors`, () => assert.deepEqual(state.errors, []))
    await context.close()
  })
  // Typing without the focus in a field starts the message (web/src/typeToMessage.ts), also its first character; whatever
  // else has a use for the key, or is open, keeps it.
  sections.add(async () => {
    const { context, page, state, emitState } = await open({ navigation: coding, setup: s => {
      addSubagents(s, c1, agentA)
      s.pullRequests[c1] = openPullRequest(c1, { projectId: p1, branchName: 'harness/add-the-coding-ui-1000' })
    } })
    const rail = page.locator('[data-view="chat"] .workspace-rail'), message = page.locator('#message')
    const inspector = page.locator('.coding-inspector'), bar = page.locator('.coding-bar')
    await page.locator('#messages-title', { hasText: 'Add the coding UI' }).waitFor()
    await emitState(c1, agentA)
    await message.waitFor()
    const onPage = () => page.evaluate(() => document.activeElement?.blur())
    const inMessage = () => page.evaluate(() => document.activeElement?.id === 'message')
    const clear = async () => { await message.fill(''); await onPage() }
    /** Pastes as a person does who copied `text` (and perhaps a file) before, wherever the focus is. */
    const paste = (text, fileName) => page.evaluate(([text, fileName]) => {
      const clipboardData = new DataTransfer()
      if (text) clipboardData.setData('text/plain', text)
      if (fileName) clipboardData.items.add(new File(['x'], fileName, { type: 'image/png' }))
      const target = document.activeElement ?? document.body
      return target.dispatchEvent(new ClipboardEvent('paste', { bubbles: true, cancelable: true, clipboardData }))
    }, [text, fileName])
    await check('typing on the page lands in the message box, its first character included', async () => {
      await onPage()
      await page.keyboard.type('Hello there')
      assert.equal(await message.inputValue(), 'Hello there')
      assert.equal(await inMessage(), true)
      // From a button, and after the text that is already there.
      await bar.getByRole('button', { name: 'Plan file' }).focus()
      await page.keyboard.type('!')
      assert.equal(await message.inputValue(), 'Hello there!')
      await clear()
      await page.keyboard.type('/')
      await page.getByRole('listbox', { name: 'Slash commands' }).waitFor()
      await clear()
    })
    await check('a composition begins in the message box', async () => {
      const cdp = await context.newCDPSession(page)
      await onPage()
      await cdp.send('Input.dispatchKeyEvent', { type: 'rawKeyDown', key: 'Process', code: 'KeyN', windowsVirtualKeyCode: 229 })
      assert.equal(await inMessage(), true)
      await cdp.send('Input.imeSetComposition', { text: 'に', selectionStart: 1, selectionEnd: 1 })
      await cdp.send('Input.insertText', { text: '日本' })
      assert.equal(await message.inputValue(), '日本')
      await cdp.detach()
      await clear()
    })
    await check('a paste on the page goes to the message box: text into the draft, a picture to its files', async () => {
      await paste('from the clipboard')
      assert.equal(await message.inputValue(), 'from the clipboard')
      assert.equal(await inMessage(), true)
      await page.keyboard.press('Control+Z')
      assert.equal(await message.inputValue(), '', 'Undo takes the paste back')
      await onPage()
      const uploads = state.requests.filter(request => request.path.endsWith('/attachments')).length
      await paste('', 'picture.png')
      for (const until = Date.now() + 10_000; Date.now() < until;) {
        if (state.requests.filter(request => request.path.endsWith('/attachments')).length > uploads) break
        await page.waitForTimeout(50)
      }
      assert.ok(state.requests.filter(request => request.path.endsWith('/attachments')).length > uploads, 'the picture is uploaded')
      assert.equal(await message.inputValue(), '')
      await clear()
    })
    await check('keys that scroll or press, and shortcuts, move nothing', async () => {
      for (const key of ['Space', 'ArrowDown', 'PageDown', 'End', 'Enter', 'Escape', 'Control+B', 'Alt+x']) {
        await onPage()
        await page.keyboard.press(key)
        assert.equal(await inMessage(), false, key)
      }
      // Space presses the button that has the focus.
      await bar.getByRole('button', { name: 'Plan file' }).focus()
      await page.keyboard.press('Space')
      await page.getByRole('dialog', { name: 'Plan' }).waitFor()
      await page.keyboard.press('Escape')
      await page.getByRole('dialog', { name: 'Plan' }).waitFor({ state: 'detached' })
      assert.equal(await message.inputValue(), '')
    })
    await check('another field, a list and a terminal keep what is typed', async () => {
      const search = rail.getByRole('searchbox')
      await search.focus()
      await page.keyboard.type('par')
      assert.equal(await search.inputValue(), 'par')
      await search.fill('')
      await page.locator('#conversation-subagents').focus()
      await page.keyboard.type('f')
      assert.equal(await page.evaluate(() => document.activeElement?.id), 'conversation-subagents')
      await onPage()
      // By mouse the list keeps the focus after it closed; what is typed then is a message, not another choice.
      const list = page.locator('#conversation-subagents'), chosen = await list.inputValue()
      const saves = () => state.requests.filter(request => request.method === 'PUT' && request.path.endsWith('/subagent-number')).length
      const saved = saves()
      await list.click()
      await list.click()
      assert.equal(await list.evaluate(element => element === document.activeElement && !element.matches(':open')), true)
      await page.keyboard.type('Now add tests')
      assert.equal(await message.inputValue(), 'Now add tests')
      assert.deepEqual([await list.inputValue(), saves()], [chosen, saved], 'the choice stays')
      await clear()
      await inspector.getByRole('tab', { name: /^Terminal/ }).click()
      await inspector.getByRole('button', { name: 'New terminal' }).click()
      await inspector.getByRole('tab', { name: /Terminal 1/ }).waitFor()
      await inspector.locator('.xterm-helper-textarea').focus()
      await page.keyboard.type('ls')
      assert.equal(await inMessage(), false)
      assert.equal(await message.inputValue(), '')
      await onPage()
    })
    await check('while a dialog or a panel is open the page behind it takes no typing', async () => {
      for (const [name, show, shown] of [
        ['a dialog', () => bar.getByRole('button', { name: 'Plan file' }).click(), page.getByRole('dialog', { name: 'Plan' })],
        ['the system status', () => page.locator('.system-status summary').click(), page.locator('.system-status[open]')],
        ['the pull request details', () => bar.getByRole('button', { name: 'PR #12 Open' }).click(), bar.locator('.pr-popover')],
        ['the display options', () => page.getByRole('button', { name: 'Conversation display options' }).click(), page.getByRole('dialog', { name: 'Conversation display options' })],
      ]) {
        await show()
        await shown.waitFor()
        await onPage()
        await page.keyboard.type('x')
        await paste('y')
        assert.equal(await message.inputValue(), '', name)
        if (await shown.isVisible()) await page.keyboard.press('Escape')
        if (await shown.isVisible()) await show()
        await shown.waitFor({ state: 'detached' })
      }
    })
    await check('beside the read-only transcript of a subagent there is no message box to type into', async () => {
      await page.locator('.subagent-entries').getByRole('button', { name: /Lexer tests/ }).click()
      await page.getByRole('region', { name: 'Subagent view' }).waitFor()
      await onPage()
      await page.keyboard.type('hello')
      await page.getByRole('button', { name: 'Back to Main' }).click()
      await message.waitFor()
      assert.equal(await message.inputValue(), '')
    })
    await check('typing into the page: no unexpected requests or page errors', () => assert.deepEqual(state.errors, []))
    await context.close()
  })
  // Escape stops the shown response, and only when nothing else can have been meant (web/src/escapeStop.ts has the rules
  // and their unit tests; here each open thing of the real page is tried while the main agent runs).
  sections.add(async () => {
    const gone = uuid(990), mainRun = uuid(631)
    const { context, page, state, emitState } = await open({ navigation: coding,
      composer: { drafts: { [gone]: 'A draft whose conversation is gone' }, queues: {}, conversations: { [gone]: { agentId: agentA, title: 'Gone chat' } } },
      setup: s => {
        addSubagents(s, c1, agentA)
        s.cancelEnds = true
        s.pullRequests[c1] = openPullRequest(c1, { projectId: p1, branchName: 'harness/add-the-coding-ui-1000' })
      } })
    const rail = page.locator('[data-view="chat"] .workspace-rail'), message = page.locator('#message')
    const inspector = page.locator('.coding-inspector'), bar = page.locator('.coding-bar')
    await page.locator('#messages-title', { hasText: 'Add the coding UI' }).waitFor()
    await emitState(c1, agentA)
    const stop = page.locator('.run-button')
    const stopped = () => state.cancelledRuns ?? []
    // Longer than the waiting rules: 600 ms after something closed, 1 s after a Stop, and 1 s for the response that follows one.
    const wait = () => page.waitForTimeout(1_150)
    const press = async () => { await page.keyboard.press('Escape'); await page.waitForTimeout(200) }
    const heading = page.locator('#messages-title')
    const onPage = () => page.evaluate(() => document.activeElement?.blur())
    const running = async (n) => {
      state.transcripts[c1].runs.push(runOf(uuid(n), c1, 'running', 30 + n % 10))
      await emitState(c1, agentA)
      await stop.waitFor()
      return uuid(n)
    }
    const opened = {
      'the New conversation dialog': { open: () => rail.getByRole('region', { name: 'Chats' }).locator('.rail-new').click(),
        shown: () => page.getByRole('dialog', { name: 'New conversation' }) },
      'the New project dialog': { open: () => rail.getByRole('button', { name: 'New project', exact: true }).click(),
        shown: () => page.getByRole('dialog', { name: 'New project' }) },
      'Go to': { open: () => page.keyboard.press('Control+K'), shown: () => page.getByRole('listbox', { name: 'Destinations' }) },
      // Focused anew: a message box that got its focus back from a closed dialog does not open the list (React hears no such focus).
      'the command list': { open: async () => { await message.blur(); await message.fill('/') }, shown: () => page.getByRole('listbox', { name: 'Slash commands' }) },
      'search results': { open: () => rail.getByRole('searchbox').fill('parser'), shown: () => rail.getByRole('group', { name: 'Search results' }) },
      'an armed Confirm': { open: () => page.getByRole('button', { name: 'Remove orphaned unsent work for Gone chat' }).click(),
        shown: () => page.getByRole('button', { name: 'Confirm remove', exact: true }) },
      'the system status': { open: () => page.locator('.system-status summary').click(), shown: () => page.locator('.system-status[open]') },
      'the pull request details': { open: () => bar.getByRole('button', { name: 'PR #12 Open' }).click(), shown: () => bar.locator('.pr-popover') },
    }
    for (const [name, item] of Object.entries(opened)) await check(`Escape with ${name} open stops nothing, nor does a second press right after`, async () => {
      await stop.waitFor()
      await item.open()
      await item.shown().waitFor()
      await page.keyboard.press('Escape')
      await page.keyboard.press('Escape')
      await page.waitForTimeout(200)
      assert.deepEqual(stopped(), [])
      // Whatever a press left open (it closes what has the focus) is put away before the next one.
      if (await item.shown().isVisible()) assert.fail(`${name} stayed open`)
      await message.fill('')
      await wait()
    })
    await check('Escape leaves the agent alone while something is open without the focus', async () => {
      // The system status closes itself when the focus leaves it; these two stay.
      for (const name of ['the pull request details', 'search results']) {
        await opened[name].open()
        await opened[name].shown().waitFor()
        await message.focus()
        await wait()
        await press()
        assert.deepEqual(stopped(), [], name)
        if (name === 'search results') await rail.getByRole('searchbox').fill('')
        else await opened[name].open()
        await opened[name].shown().waitFor({ state: 'detached' })
      }
      await wait()
    })
    await check('Escape in any field but the message box stops nothing', async () => {
      await rail.getByRole('searchbox').focus()
      await press()
      await rail.getByText('Manage selected').click()
      await rail.getByRole('textbox', { name: 'Title' }).focus()
      await press()
      assert.deepEqual(stopped(), [])
      await rail.getByText('Manage selected').click()
      await wait()
    })
    await check('Escape in a terminal goes to its program', async () => {
      await inspector.getByRole('tab', { name: /^Terminal/ }).click()
      await inspector.getByRole('button', { name: 'New terminal' }).click()
      await inspector.getByRole('tab', { name: /Terminal 1/ }).waitFor()
      const terminal = state.terminals[c1][0]
      await emitState(c1, agentA)
      await page.waitForFunction((id) => window.__sources.some(source => source.readyState !== 2 && source.url.endsWith(`/terminals/${id}/events?offset=0`)), terminal.id)
      await page.evaluate(([match, data]) => window.__emit(match, 'terminal-output', data), [`/terminals/${terminal.id}/events`,
        { sessionId: terminal.sessionId, status: 'running', exitCode: null, output: '. $ ', startOffset: 0, nextOffset: 4, outputBytes: 4, hasMore: false,
          rows: 30, columns: 120, startedAt: stamp(40), completedAt: null, error: null }])
      await inspector.locator('.interactive-terminal-scroll.interactive').click()
      await press()
      await wait()
      await press()
      for (let attempt = 0; attempt < 50 && terminalInput(state, terminal.id) !== '\x1b\x1b'; attempt++) await page.waitForTimeout(100)
      assert.equal(terminalInput(state, terminal.id), '\x1b\x1b')
      assert.deepEqual(stopped(), [])
      await onPage()
      await wait()
    })
    await check('Escape in a subagent view stops only that subagent, and never the main agent behind it', async () => {
      const banner = page.getByRole('region', { name: 'Subagent view' })
      const member = (name) => page.locator('.subagent-entries').getByRole('button', { name: new RegExp(`^(?:[a-z0-9-]+)?${name}`) })
      await member('Lexer tests').click()
      await banner.getByText('Lexer tests').waitFor()
      await emitState(childConversations.finished, agentA)
      await press()
      assert.deepEqual(stopped(), [], 'a finished subagent has nothing to stop')
      await member('Parser audit').click()
      await banner.getByText('Parser audit').waitFor()
      await emitState(childConversations.running, agentA)
      await banner.getByRole('button', { name: 'Stop subagent', exact: true }).waitFor()
      await press()
      assert.deepEqual(stopped(), [subagentIds.running])
      await member('Main').click()
      await message.waitFor()
      await wait()
    })
    await check('Escape from the message box stops the response once, however long it is held, and keeps the text', async () => {
      assert.equal(await stop.getAttribute('aria-keyshortcuts'), 'Escape')
      await message.fill('Half a sentence')
      for (let repeat = 0; repeat < 5; repeat++) await page.keyboard.down('Escape')
      await page.keyboard.up('Escape')
      await stop.waitFor({ state: 'detached' })
      assert.deepEqual(stopped().slice(1), [mainRun])
      assert.equal(await message.inputValue(), 'Half a sentence')
      assert.equal(await page.evaluate(() => document.activeElement?.id), 'message')
    })
    await check('a double press does not stop the queued message that follows; a later press does, from the page too', async () => {
      await wait()
      const second = await running(641)
      await wait()
      await press()
      const third = await running(642)
      await page.keyboard.press('Escape')
      await page.keyboard.press('Escape')
      await page.waitForTimeout(200)
      assert.deepEqual(stopped().slice(2), [second])
      await wait()
      await heading.click()
      await onPage()
      await press()
      assert.deepEqual(stopped().slice(2), [second, third])
      await stop.waitFor({ state: 'detached' })
      await wait()
      await press()
      assert.equal(stopped().length, 4, 'nothing runs: Escape does nothing')
    })
    await check('nor does a double press whose second half a busy page reads late, or one for a response that took long to end', async () => {
      await wait()
      const slow = await running(645)
      await wait()
      await press()
      const next = await running(646)
      // The key goes down right after the first press; the page comes to it long after.
      const busy = page.evaluate(() => { const end = performance.now() + 1_500; while (performance.now() < end); })
      await page.waitForTimeout(50)
      await page.keyboard.press('Escape')
      await busy
      await page.waitForTimeout(200)
      assert.equal(stopped().at(-1), slow)
      await press()
      assert.equal(stopped().at(-1), next, 'it was shown for a while by then')
      await wait()
      const last = await running(647)
      await press()
      assert.equal(stopped().at(-1), next, 'it has only just begun')
      await wait()
      await press()
      assert.equal(stopped().at(-1), last)
      await stop.waitFor({ state: 'detached' })
      await wait()
      // Someone who wrote since the Stop means what they sent.
      await message.fill('')
      await message.press('x')
      const own = await running(648)
      await press()
      assert.equal(stopped().at(-1), own)
      await message.fill('')
      await stop.waitFor({ state: 'detached' })
      await wait()
    })
    await check('Escape stops the response also after a click on a checkbox, which keeps the focus', async () => {
      const run = await running(644)
      await wait()
      for (let click = 0; click < 2; click++) await rail.getByRole('checkbox', { name: 'Show finished' }).click()
      assert.equal(await page.evaluate(() => document.activeElement?.type), 'checkbox')
      await press()
      assert.equal(stopped().at(-1), run)
      await stop.waitFor({ state: 'detached' })
      await wait()
    })
    await check('Escape closes an open list, and stops the response once the list that keeps the focus is closed', async () => {
      const list = page.locator('#conversation-subagents'), before = stopped().length
      const run = await running(649)
      await wait()
      await list.click()
      assert.equal(await list.evaluate(element => element.matches(':open')), true)
      await press()
      assert.equal(await list.evaluate(element => element.matches(':open')), false)
      assert.equal(stopped().length, before, 'the key only closed the list')
      assert.equal(await page.evaluate(() => document.activeElement?.id), 'conversation-subagents')
      await wait()
      await press()
      assert.equal(stopped().at(-1), run)
      await stop.waitFor({ state: 'detached' })
      await wait()
    })
    await check('Escape in a subagent view stops the subagent also while a message edit waits behind it', async () => {
      const child = childConversations.running, banner = page.getByRole('region', { name: 'Subagent view' })
      await page.locator('.messages article[data-role="user"]', { hasText: 'Audit the parser in parallel.' }).getByRole('button', { name: 'Edit' }).click()
      await page.locator('.turn-edit-banner').waitFor()
      await page.locator('.subagent-entries').getByRole('button', { name: /^(?:[a-z0-9-]+)?Parser audit/ }).click()
      await banner.getByText('Parser audit').waitFor()
      state.transcripts[child].runs.push(runOf(uuid(643), child, 'running', 33))
      await emitState(child, agentA)
      await banner.getByRole('button', { name: 'Stop subagent', exact: true }).waitFor()
      await wait()
      await press()
      assert.equal(stopped().at(-1), uuid(643))
      await page.getByRole('button', { name: 'Back to Main' }).click()
      await page.locator('.turn-edit-banner').waitFor()
    })
    await check('Escape: no unexpected requests or page errors', () => assert.deepEqual(state.errors, []))
    await context.close()
  })
  // Subagents under the composer: Main first, live rates, drill-down into a child's live transcript, Back to Main,
  // finished children cleared at the parent's next turn, the coding variant, phones and forced colors.
  const chat = { view: 'chat', agentId: agentA, conversationId: plain, settingsSection: 'connections', settingsRegistry: 'providers' }
  const subagentEvents = (page, conversationId) => page.waitForFunction((match) => window.__sources.some(source => source.readyState !== 2 && source.url.includes(match)),
    `/conversations/${conversationId}/events`)
  const streamOpen = (page, conversationId) => page.evaluate((match) => window.__sources.some(source => source.readyState !== 2 && source.url.includes(match)),
    `/conversations/${conversationId}/events`)
  // An entry's name is its handle and title, then status, usage and rate; Main has no handle.
  const entry = (page, name) => page.locator('.subagent-entries').getByRole('button', { name: new RegExp(`^(?:[a-z0-9-]+)?${name}`) })
  sections.add(async () => {
    const { context, page, state, emitState, shot } = await open({ navigation: chat, setup: s => addSubagents(s, plain, agentA) })
    await page.locator('#messages-title', { hasText: 'Plain chat' }).waitFor()
    await emitState(plain, agentA)
    const list = page.locator('.subagent-list')
    await check('subagents: child conversations are not rows of the list', async () => {
      const rail = page.locator('[data-view="chat"] .workspace-rail')
      await rail.getByRole('button', { name: /Plain chat/ }).waitFor()
      assert.equal(await rail.getByText(/\[Subagent\]|Parser audit|Lexer tests|Docs sweep/).count(), 0)
    })
    await check('subagents: listed under the composer, Main first, with status and the latest call’s rate', async () => {
      await list.waitFor()
      assert.equal(await page.evaluate(() => {
        const form = document.querySelector('.message-form'), section = document.querySelector('.subagent-list')
        return Boolean(form && section && form.compareDocumentPosition(section) & Node.DOCUMENT_POSITION_FOLLOWING)
      }), true, 'the list follows the composer')
      const rows = await list.locator('.subagent-entry').evaluateAll(items => items.map(item => [item.querySelector('.subagent-entry-title').textContent,
        item.querySelector('.subagent-status').textContent.replace(/ · retires \d{1,2}:\d\d.*$/, ' · retires'),
        item.querySelector('.subagent-usage').textContent, item.querySelector('.subagent-rate').textContent, item.classList.contains('finished'),
        item.getAttribute('aria-current')]))
      // The team list: handle, state, retirement time of an ended member, and its provider tokens.
      assert.deepEqual(rows, [['Main', 'Running', '', '55.5 tok/s', false, 'true'],
        ['docs-sweep-3Docs sweep', 'Queued', '0 / 0 tok', '—output rate unknown', false, null],
        ['parser-audit-1Parser audit', 'Running', '12.3k / 950 tok', '42.3 tok/s', false, null],
        ['lexer-tests-2Lexer tests', 'Finished · retires', '12.3k / 950 tok', '61 tok/s', true, null]])
      // The listed members' tokens together.
      assert.equal(await list.getByRole('heading', { name: /Subagents/ }).textContent(), 'Subagents 2 active · 24.6k / 1.9k tok')
      assert.equal(await list.getByRole('toolbar', { name: 'Main and subagents' }).count(), 1)
      // Finished entries are dimmed with a muted (AA) text colour, never lowered opacity.
      const [finished, activeColor] = await Promise.all([entry(page, 'Lexer tests'), entry(page, 'Parser audit')].map(item =>
        item.evaluate(element => [getComputedStyle(element).color, getComputedStyle(element).opacity].join(' '))))
      assert.notEqual(finished, activeColor)
      assert.match(finished, / 1$/)
      await shot('subagents-desktop-list')
    })
    await check('subagents: one Tab stop; arrows, Home and End move between entries; Enter opens one', async () => {
      await entry(page, 'Main').focus()
      assert.deepEqual(await list.locator('.subagent-entry').evaluateAll(items => items.map(item => item.tabIndex)), [0, -1, -1, -1])
      await page.keyboard.press('ArrowDown')
      assert.equal(await page.evaluate(() => document.activeElement?.querySelector('.subagent-entry-title')?.textContent), 'docs-sweep-3Docs sweep')
      await page.keyboard.press('End')
      assert.equal(await page.evaluate(() => document.activeElement?.querySelector('.subagent-entry-title')?.textContent), 'lexer-tests-2Lexer tests')
      await page.keyboard.press('Home')
      assert.equal(await page.evaluate(() => document.activeElement?.querySelector('.subagent-entry-title')?.textContent), 'Main')
      await page.keyboard.press('ArrowDown'); await page.keyboard.press('ArrowRight')
      assert.deepEqual(await list.locator('.subagent-entry').evaluateAll(items => items.map(item => item.tabIndex)), [-1, -1, 0, -1])
      await page.keyboard.press('Enter')
      await page.getByRole('region', { name: 'Subagent view' }).waitFor()
    })
    await check('subagents: a running child’s transcript and live tail replace the conversation, read-only, beside the parent stream', async () => {
      const banner = page.getByRole('region', { name: 'Subagent view' })
      assert.match(await banner.textContent(), /Viewing subagent:\s*Parser auditRunning/)
      assert.equal(await entry(page, 'Parser audit').getAttribute('aria-current'), 'true')
      assert.equal(await entry(page, 'Main').getAttribute('aria-current'), null)
      assert.equal(await page.locator('.message-form').count(), 0, 'the composer is replaced')
      await page.getByRole('note').filter({ hasText: 'Subagents take no messages from you.' }).waitFor()
      await subagentEvents(page, childConversations.running)
      assert.equal(await streamOpen(page, plain), true, 'the parent stream stays open for the list')
      await emitState(childConversations.running, agentA)
      const transcript = page.getByRole('region', { name: 'Subagent transcript' })
      await transcript.getByText('Inspect the parser and report evidence.').waitFor()
      await transcript.locator('.tool-group').first().waitFor()
      assert.equal(await transcript.getByText('Audit the parser in parallel.').count(), 0, 'not the parent transcript')
      await page.evaluate(([match, data]) => window.__emit(match, 'assistant-delta', data), [`/conversations/${childConversations.running}/events`,
        { conversationId: childConversations.running, runId: subagentIds.running, sequence: 0, text: 'Tracing the tokenizer…', reset: true, complete: false }])
      await transcript.locator('.partial-assistant', { hasText: 'Tracing the tokenizer…' }).waitFor()
      await shot('subagents-desktop-drilldown')
    })
    await check('subagents: a command of the shown child moves to the background and can be cancelled there', async () => {
      const child = childConversations.running, before = state.transcripts[child].toolExecutions
      const building = { ...before[0], id: uuid(644), sequence: 2, runSequence: 2, providerCallId: 'call-build', providerToolName: 'exec', command: 'make child',
        status: 'running', stdout: '', exitCode: null, completedAt: null }
      state.movable = [building.id]
      state.transcripts[child].toolExecutions = [...before, building]
      await emitState(child, agentA)
      const command = page.getByRole('region', { name: 'Subagent transcript' }).getByRole('group', { name: 'Command make child' })
      await command.getByRole('button', { name: 'Run in background', exact: true }).click()
      const path = `/api/conversations/${child}/tool-executions/${building.id}/background`
      for (const until = Date.now() + 10_000; !state.requests.some(item => item.method === 'POST' && item.path === path) && Date.now() < until;) await page.waitForTimeout(50)
      assert.equal(state.requests.filter(item => item.method === 'POST' && item.path === path).length, 1)
      const moved = { ...building, status: 'succeeded', exitCode: 0, completedAt: stamp(24), background: { status: 'running', exitCode: null, completedAt: null } }
      state.transcripts[child].toolExecutions = [...before, moved]
      await emitState(child, agentA)
      await command.getByText('Running in the background', { exact: true }).waitFor()
      await command.getByRole('button', { name: 'Cancel', exact: true }).click()
      await command.getByRole('alert').filter({ hasText: 'The fixture could not cancel it.' }).waitFor()
      assert.ok(state.requests.some(item => item.method === 'POST' && item.path === `/api/conversations/${child}/exec-jobs/${building.id}/cancel`))
      await shot('subagents-moved-command')
      state.transcripts[child].toolExecutions = [...before, { ...moved, background: { status: 'cancelled', exitCode: null, completedAt: stamp(25) } }]
      await emitState(child, agentA)
      await command.waitFor({ state: 'detached' })
      state.transcripts[child].toolExecutions = before
      state.movable = undefined
      await emitState(child, agentA)
    })
    await check('subagents: Stop subagent cancels only the shown child’s run, reports a failure, and goes when the run ends', async () => {
      const banner = page.getByRole('region', { name: 'Subagent view' })
      const stop = banner.getByRole('button', { name: 'Stop subagent', exact: true })
      assert.match(await stop.getAttribute('title'), /Stops only this subagent\./)
      state.cancelFailure = 'The run could not be cancelled right now.'
      await stop.click()
      await banner.getByRole('alert').filter({ hasText: 'The run could not be cancelled right now.' }).waitFor()
      assert.equal(await stop.isEnabled(), true)
      await stop.click()
      await banner.getByRole('button', { name: 'Stopping…', exact: true }).waitFor()
      assert.equal(await banner.getByRole('alert').count(), 0)
      // "Stopping…" shows on click, before the request reaches the fixture: wait for it to be recorded (a loaded gate
      // asserted first once, 2026-11-16).
      for (const until = Date.now() + 10_000; (state.cancelledRuns?.length ?? 0) < 2 && Date.now() < until;) await page.waitForTimeout(50)
      // Both requests named the child's run, never the parent's.
      assert.deepEqual(state.cancelledRuns, [subagentIds.running, subagentIds.running])
      await shot('subagents-desktop-stopping')
      // The fixture's child keeps running (later checks follow its live transcript); a child with no active run offers no Stop.
      await entry(page, 'Lexer tests').click()
      await page.getByRole('region', { name: 'Subagent view' }).getByText('Lexer tests').waitFor()
      await subagentEvents(page, childConversations.finished)
      await emitState(childConversations.finished, agentA)
      assert.equal(await page.getByRole('region', { name: 'Subagent view' }).getByRole('button', { name: /Stop/ }).count(), 0)
      await entry(page, 'Parser audit').click()
      await subagentEvents(page, childConversations.running)
      await emitState(childConversations.running, agentA)
      await page.getByRole('region', { name: 'Subagent transcript' }).getByText('Inspect the parser and report evidence.').waitFor()
    })
    await check('subagents: an ended member says in the list why it stopped', async () => {
      const original = state.subagents[plain].items[2]
      for (const [error, status, words] of [['Stopped by the user.', 'cancelled', 'stopped by you'],
        ["Stopped: the team's token budget for this turn is used up.", 'cancelled', 'token budget used up'],
        ['Subagent activation exceeded its time limit.', 'cancelled', 'time limit'], ['Provider returned HTTP 500.', 'failed', null]]) {
        state.subagents[plain].items[2] = { ...original, status, error }
        await emitState(plain, agentA)
        const ended = entry(page, 'Lexer tests').locator('.subagent-status')
        await page.waitForFunction(([title]) => document.querySelector('.subagent-entry.finished .subagent-status')?.getAttribute('title') === title, [error])
        assert.match(await ended.textContent(), words ? new RegExp(`^${status === 'failed' ? 'Failed' : 'Cancelled'} · ${words} · retires`) : /^Failed · retires/)
      }
      state.subagents[plain].items[2] = original
      await emitState(plain, agentA)
      await page.waitForFunction(() => document.querySelector('.subagent-entry.finished .subagent-status')?.getAttribute('title') === null)
    })
    await check('subagents: a failed full-history read is shown, and the next complete read clears it', async () => {
      const match = `/conversations/${childConversations.running}/events`
      const problem = page.locator('.subagent-view-problem')
      state.failHistory = new Set([childConversations.running])
      await page.evaluate(([value, data]) => window.__emit(value, 'conversation-history-invalidated', data), [match, { conversationId: childConversations.running }])
      await problem.getByText(/The subagent’s full history could not be loaded/).waitFor()
      await problem.getByRole('button', { name: 'Retry' }).waitFor()
      await page.evaluate(([value, data]) => window.__emit(value, 'conversation-history-invalidated', data), [match, { conversationId: childConversations.running }])
      await problem.waitFor({ state: 'detached' })
      await page.getByRole('region', { name: 'Subagent transcript' }).getByText('Inspect the parser and report evidence.').waitFor()
    })
    await check('subagents: a deleted child’s stream is not reconnected, and the view says why', async () => {
      const problem = page.locator('.subagent-view-problem')
      await page.evaluate((match) => {
        const fetch = window.fetch
        window.__restoreFetch = () => { window.fetch = fetch }
        window.fetch = (input, init) => String(input).includes(match) ? Promise.resolve(new Response(null, { status: 404 })) : fetch(input, init)
        for (const source of window.__sources) if (source.readyState !== 2 && source.url.includes(match)) source.onerror(new Event('error'))
      }, `/conversations/${childConversations.running}/events`)
      await problem.getByText('This subagent’s conversation no longer exists: it was deleted.').waitFor()
      await page.evaluate(() => window.__restoreFetch())
      await problem.getByRole('button', { name: 'Retry' }).click()
      await subagentEvents(page, childConversations.running)
      await emitState(childConversations.running, agentA)
      await problem.waitFor({ state: 'detached' })
      await page.getByRole('region', { name: 'Subagent transcript' }).getByText('Inspect the parser and report evidence.').waitFor()
    })
    await check('subagents: the parent snapshot updates the shown child’s status and rate without extra reads', async () => {
      const requestsBefore = state.requests.length
      state.subagents[plain].items[1] = { ...state.subagents[plain].items[1], status: 'finished', completedAt: stamp(26), retiresAt: stamp(86),
        outputTokensPerSecond: 70 }
      await emitState(plain, agentA)
      await page.getByRole('region', { name: 'Subagent view' }).getByText('Finished').waitFor()
      assert.equal(await entry(page, 'Parser audit').locator('.subagent-rate').textContent(), '70 tok/s')
      assert.equal(await entry(page, 'Parser audit').evaluate(element => element.classList.contains('finished')), true)
      await page.waitForTimeout(300)
      assert.deepEqual(state.requests.slice(requestsBefore).map(item => item.path)
        .filter(path => Object.values(childConversations).some(id => path.includes(id))), [], 'no child reads for a list update')
    })
    await check('subagents: the shown child’s MCP panel is its parent’s selection, read-only', async () => {
      await page.locator('.conversation-mcp-button').click()
      const popup = page.getByRole('dialog', { name: 'MCP servers in this conversation' })
      assert.equal(await popup.getByRole('switch', { name: 'github' }).isDisabled(), true)
      await popup.getByRole('button', { name: 'Show the tools' }).click()
      const dialog = page.getByRole('dialog', { name: 'MCP tools' })
      await dialog.getByText('Subagents inherit the parent conversation’s MCP selection; change it from the parent conversation.').waitFor()
      assert.ok(state.requests.some(item => item.path === `/api/conversations/${childConversations.running}/mcp`), 'the child conversation is read')
      assert.equal(await dialog.getByRole('switch', { name: 'github' }).isDisabled(), true)
      assert.equal(await dialog.getByRole('button', { name: 'Save' }).count(), 0)
      await dialog.getByRole('button', { name: 'Close', exact: true }).click()
      await dialog.waitFor({ state: 'detached' })
    })
    await check('subagents: Back to Main restores the conversation and composer and closes the child stream', async () => {
      await page.getByRole('button', { name: 'Back to Main' }).click()
      await page.locator('.message-form').waitFor()
      assert.equal(await page.getByRole('region', { name: 'Subagent view' }).count(), 0)
      await page.locator('.messages').getByText('Audit the parser in parallel.').waitFor()
      assert.equal(await entry(page, 'Main').getAttribute('aria-current'), 'true')
      assert.equal(await streamOpen(page, childConversations.running), false)
      // Main via its own entry returns too.
      await entry(page, 'Lexer tests').click()
      await page.getByRole('region', { name: 'Subagent view' }).waitFor()
      await entry(page, 'Main').click()
      await page.locator('.message-form').waitFor()
    })
    await check('subagents: finished members stay listed, dimmed, until they retire; retired ones leave the list', async () => {
      state.transcripts[plain].runs = [{ ...state.transcripts[plain].runs[0], status: 'succeeded', completedAt: stamp(27) }]
      state.subagents[plain] = { items: state.subagents[plain].items.map(item => ({ ...item, status: 'finished', completedAt: stamp(27),
        retiresAt: stamp(87) })), truncated: false }
      await emitState(plain, agentA)
      await page.locator('.subagent-entry.finished', { hasText: 'Docs sweep' }).waitFor()
      assert.equal(await entry(page, 'Main').locator('.subagent-status').textContent(), 'Finished')
      // The server lists no retired member (docs/execution.md#subagents); its transcript stays reachable from links.
      delete state.subagents[plain]
      state.allSubagents[plain] = state.allSubagents[plain].map(item => item.handle === handles.finished
        ? { ...item, status: 'retired', retiresAt: null } : item)
      await emitState(plain, agentA)
      await list.waitFor({ state: 'detached' })
    })
    await check('subagents: Open subagent on its report and on its delegation row opens a retired member read-only', async () => {
      const report = page.locator('.messages article[data-role="user"]', { hasText: '[Harness subagent result]' })
      await report.getByRole('button', { name: 'Open subagent' }).click()
      const banner = page.getByRole('region', { name: 'Subagent view' })
      await banner.waitFor()
      assert.match(await banner.textContent(), /Viewing subagent:\s*Lexer testsRetired/)
      assert.equal(await page.locator('.message-form').count(), 0)
      await subagentEvents(page, childConversations.finished)
      // The list returns with Main only; no entry is current for a child it no longer lists.
      assert.deepEqual(await page.locator('.subagent-entry').evaluateAll(items => items.map(item => [item.textContent.slice(0, 4), item.getAttribute('aria-current')])), [['Main', null]])
      await banner.getByRole('button', { name: 'Back to Main' }).click()
      await page.locator('.message-form').waitFor()
      // From the keyboard, on the delegation's tool row (outside its collapsed details).
      const link = page.locator('.messages .tool-group .subagent-links').getByRole('button', { name: 'Open subagent' })
      await link.focus()
      await page.keyboard.press('Enter')
      await page.getByRole('region', { name: 'Subagent view' }).getByText('Lexer tests').waitFor()
      assert.ok(state.requests.some(item => item.path === `/api/conversations/${plain}/subagents` && item.search.includes('toolExecutionId=')))
      await page.getByRole('button', { name: 'Back to Main' }).click()
      await page.locator('.message-form').waitFor()
      await shot('subagents-desktop-transcript-links')
    })
    await check('subagents: no unexpected requests or page errors', () => assert.deepEqual(state.errors, []))
    await context.close()
  })
  // A Stop reaches the agent on the screen: Main's leaves the subagents at work, which the page says, and Stop all ends them.
  sections.add(async () => {
    const { context, page, state, emitState, shot, overflow } = await open({ navigation: chat, setup: s => { addSubagents(s, plain, agentA); s.cancelEnds = true } })
    await page.locator('#messages-title', { hasText: 'Plain chat' }).waitFor()
    await emitState(plain, agentA)
    const list = page.locator('.subagent-list'), stopAll = list.getByRole('button', { name: 'Stop all', exact: true })
    const commands = () => state.bodies.filter(item => item.path.endsWith('/commands')).map(item => [item.path.split('/')[3], item.body.name, item.body.arguments])
    await check('stop: Stop main names what it stops, cancels only that run, and the page says who still works', async () => {
      // The run is in the history already, which has no subagents: until the snapshot with them is shown, the button says Stop.
      const stop = page.locator('.run-button')
      await stop.and(page.getByText('Stop mainEsc', { exact: true })).waitFor()
      assert.match(await stop.getAttribute('title'), /only the main agent.*Its subagents go on working/)
      await shot('stop-main-offered')
      await stop.click()
      await page.waitForFunction(() => !document.querySelector('.run-button'))
      assert.deepEqual(state.cancelledRuns, [uuid(631)])
      state.subagents[plain].mainStopped = true
      await emitState(plain, agentA)
      await page.getByText('Stopped. 2 subagents are still working; Stop all, below, stops them too.').waitFor()
      assert.equal(await entry(page, 'Main').locator('.subagent-status').textContent(), 'Cancelled')
      assert.equal(await entry(page, 'Parser audit').locator('.subagent-status').textContent(), 'Running')
      assert.deepEqual(commands(), [])
      await shot('stop-main-stopped')
    })
    await check('stop: a subagent that has no place yet is stopped as well, by itself', async () => {
      await entry(page, 'Docs sweep').click()
      const banner = page.getByRole('region', { name: 'Subagent view' })
      await subagentEvents(page, childConversations.queued)
      await emitState(childConversations.queued, agentA)
      await banner.getByRole('button', { name: 'Stop subagent', exact: true }).click()
      for (const until = Date.now() + 10_000; commands().length < 1 && Date.now() < until;) await page.waitForTimeout(50)
      assert.deepEqual(commands(), [[childConversations.queued, 'stop', null]])
      await emitState(plain, agentA)
      await banner.getByRole('button', { name: 'Stop subagent', exact: true }).waitFor({ state: 'detached' })
      await page.getByRole('button', { name: 'Back to Main' }).click()
      await page.getByText('Stopped. 1 subagent is still working; Stop all, below, stops it too.').waitFor()
    })
    await check('stop: Stop all stays in the closed list, on a phone too, and stops everybody who works', async () => {
      await list.getByRole('button', { name: /^Subagents/ }).click()
      await stopAll.waitFor()
      await shot('stop-all-closed-list')
      await page.setViewportSize({ width: 390, height: 844 })
      await stopAll.waitFor()
      assert.deepEqual(await overflow(), { scroll: 0, wide: [] })
      await shot('stop-all-phone-closed')
      await list.getByRole('button', { name: /^Subagents/ }).click()
      await stopAll.waitFor()
      assert.deepEqual(await overflow(), { scroll: 0, wide: [] })
      await shot('stop-all-phone')
      await stopAll.click()
      for (const until = Date.now() + 10_000; commands().length < 2 && Date.now() < until;) await page.waitForTimeout(50)
      assert.deepEqual(commands().at(-1), [plain, 'stop', 'all'])
      await emitState(plain, agentA)
      await stopAll.waitFor({ state: 'detached' })
      assert.equal(await page.getByText(/still working; Stop all/).count(), 0)
      await page.setViewportSize({ width: 1440, height: 900 })
      await shot('stop-all-done')
    })
    await check('stop: no unexpected requests or page errors', () => assert.deepEqual(state.errors, []))
    await context.close()
  })
  // Closed, the subagent list is one line that still says how the team stands; the choice is kept in this browser.
  sections.add(async () => {
    const { context, page, state, emitState } = await open({ navigation: chat, setup: s => {
      addSubagents(s, plain, agentA)
      s.subagents[plain].items.push({ ...listed('finished', 'Schema notes', 'failed', 20, 12), id: uuid(618), conversationId: uuid(628), handle: 'schema-notes-7', error: 'provider_error' })
    } })
    await page.locator('#messages-title', { hasText: 'Plain chat' }).waitFor()
    await emitState(plain, agentA)
    const list = page.locator('.subagent-list'), toggle = list.getByRole('button', { name: /^Subagents/ })
    const height = selector => page.locator(selector).evaluate(element => element.getBoundingClientRect().height)
    await check('subagents: the list closes to one line that counts who works, waits and is done, and gives its height to the messages', async () => {
      await list.locator('.subagent-entry').nth(4).waitFor()
      const [messagesBefore, listBefore] = [await height('.messages'), await height('.subagent-list')]
      assert.equal(await toggle.getAttribute('aria-expanded'), 'true')
      await toggle.click()
      await list.locator('.subagent-entries').waitFor({ state: 'detached' })
      assert.equal(await toggle.getAttribute('aria-expanded'), 'false')
      assert.match(await toggle.textContent(), /^Subagents 1 working, 1 waiting, 1 done · /)
      const listAfter = await height('.subagent-list')
      assert.ok(listAfter <= 36, `one line: ${listAfter}`)
      const won = await height('.messages') - messagesBefore
      assert.ok(won >= listBefore - listAfter - 1, `the messages get what the list gives back: ${won} of ${listBefore - listAfter}`)
    })
    await check('subagents: a failure stays in sight in the closed list and opens that subagent', async () => {
      const failed = list.getByRole('button', { name: /^1 failed ?: schema-notes-7$/ })
      assert.match(await failed.getAttribute('title'), /schema-notes-7: provider_error/)
      await failed.click()
      await page.getByRole('region', { name: 'Subagent view' }).filter({ hasText: 'Schema notes' }).waitFor()
      assert.equal(await toggle.getAttribute('aria-expanded'), 'false')
      await page.getByRole('button', { name: 'Back to Main' }).click()
      await page.locator('#message').waitFor()
    })
    await check('subagents: the closed list stays closed after a reload, until it is opened again', async () => {
      await page.reload()
      await page.locator('#messages-title', { hasText: 'Plain chat' }).waitFor()
      await emitState(plain, agentA)
      await toggle.waitFor()
      assert.equal(await toggle.getAttribute('aria-expanded'), 'false')
      assert.equal(await list.locator('.subagent-entries').count(), 0)
      await toggle.focus()
      await page.keyboard.press('Enter')
      await list.locator('.subagent-entry').nth(4).waitFor()
      assert.equal(await toggle.evaluate(element => element === document.activeElement), true)
    })
    await context.close()
  })
  // The whole team as a tree (nested members under their parents, an orphan at the top) and its read-only Team messages view.
  sections.add(async () => {
    const { context, page, state, emitState, shot } = await open({ navigation: chat, setup: s => addTeam(s, plain, agentA) })
    await page.locator('#messages-title', { hasText: 'Plain chat' }).waitFor()
    await emitState(plain, agentA)
    const list = page.locator('.subagent-list')
    const teamReads = () => state.requests.filter(item => item.path === `/api/conversations/${plain}/team/messages`)
    await check('team: nested members are indented under their parent, an orphan names its retired parent, waiting says what for', async () => {
      await list.locator('.subagent-entry').nth(6).waitFor()
      const rows = await list.locator('.subagent-entry').evaluateAll(items => items.map(item => [
        item.querySelector('.subagent-handle')?.textContent ?? 'Main', item.dataset.level ?? null,
        item.querySelector('.subagent-status').textContent.replace(/ · retires \d{1,2}:\d\d.*$/, ''),
        Math.round(parseFloat(getComputedStyle(item).paddingInlineStart))]))
      assert.deepEqual(rows.map(row => row.slice(0, 3)), [['Main', null, 'Running'], ['fuzz-run-6', '1', 'Running'], ['docs-sweep-3', '1', 'Queued'],
        ['parser-audit-1', '1', 'Running'], ['grammar-check-4', '2', 'Waiting · its subagents'], ['token-probe-5', '3', 'Waiting · reply'],
        ['lexer-tests-2', '1', 'Finished']])
      const indent = Object.fromEntries(rows.map(row => [row[0], row[3]]))
      assert.ok(indent['parser-audit-1'] === indent['docs-sweep-3'] && indent['grammar-check-4'] > indent['parser-audit-1']
        && indent['token-probe-5'] > indent['grammar-check-4'], JSON.stringify(indent))
      // A listed parent is named for screen readers only; an orphan's is visible.
      const parentNote = (handle) => list.locator('.subagent-entry', { has: page.locator('.subagent-handle', { hasText: handle }) }).locator('.subagent-parent')
      assert.equal(await parentNote('fuzz-run-6').textContent(), ' · under old-scout-9')
      assert.ok((await parentNote('fuzz-run-6').boundingBox()).width > 20)
      assert.equal(await parentNote('grammar-check-4').textContent(), ' · under parser-audit-1')
      assert.ok((await parentNote('grammar-check-4').boundingBox()).width <= 1)
      assert.equal(await parentNote('docs-sweep-3').count(), 0)
      const status = (handle) => list.locator('.subagent-entry', { has: page.locator('.subagent-handle', { hasText: handle }) }).locator('.subagent-status')
      assert.equal(await status('token-probe-5').getAttribute('title'), 'Asked grammar-check-4 a question and waits for its reply.')
      assert.equal(await status('grammar-check-4').getAttribute('title'), 'Waits for the reports of its own subagents.')
      // With a team token budget set, the heading adds the turn's use against it, and says when it is used up.
      state.subagents[plain].teamTokens = { used: 30_600, budget: 500_000 }
      await emitState(plain, agentA)
      await list.locator('.subagent-list-budget', { hasText: 'turn budget 30.6k / 500k tok' }).waitFor()
      assert.equal(await list.locator('.subagent-list-budget.exhausted').count(), 0)
      state.subagents[plain].teamTokens = { used: 512_000, budget: 500_000 }
      await emitState(plain, agentA)
      await list.locator('.subagent-list-budget.exhausted', { hasText: 'turn budget 512k / 500k tok (used up)' }).waitFor()
      delete state.subagents[plain].teamTokens
      await emitState(plain, agentA)
      await list.locator('.subagent-list-budget').waitFor({ state: 'detached' })
      // Waiting members are active (the server's states): they are counted and not dimmed as ended ones are.
      assert.match(await list.getByRole('heading', { name: /Subagents/ }).textContent(), /^Subagents 5 active · \S+ \/ \S+ tok$/)
      assert.deepEqual(await list.locator('.subagent-entry.finished .subagent-handle').allTextContents(), ['lexer-tests-2'])
      // Keyboard order is the tree's flat order.
      await entry(page, 'Main').focus()
      for (const expected of ['fuzz-run-6', 'docs-sweep-3', 'parser-audit-1', 'grammar-check-4']) {
        await page.keyboard.press('ArrowDown')
        assert.equal(await page.evaluate(() => document.activeElement?.querySelector('.subagent-handle')?.textContent), expected)
      }
      await page.keyboard.press('End')
      assert.equal(await page.evaluate(() => document.activeElement?.querySelector('.subagent-handle')?.textContent), 'lexer-tests-2')
      assert.equal(teamReads().length, 0, 'no team messages read before the view opens')
      await shot('team-desktop-tree')
    })
    await check('team: the Team messages tab shows the board and messages read-only, newest page first, older on request', async () => {
      const tabs = list.getByRole('tablist', { name: 'Team views' })
      assert.equal(await tabs.getByRole('tab', { name: 'Members' }).getAttribute('aria-selected'), 'true')
      await tabs.getByRole('tab', { name: 'Team messages' }).click()
      assert.equal(await tabs.getByRole('tab', { name: 'Team messages' }).getAttribute('aria-selected'), 'true')
      const panel = list.getByRole('tabpanel')
      await panel.getByRole('note').filter({ hasText: 'The board and messages are read-only. The main agent talks with its team; ask it to relay.' }).waitFor()
      assert.equal(await list.getByRole('toolbar').count(), 0, 'the members are replaced')
      const board = panel.getByRole('region', { name: /^Board/ }), direct = panel.getByRole('region', { name: /^Messages/ })
      await board.locator('.team-message').nth(2).waitFor()
      const metas = (region) => region.locator('.team-message-meta').evaluateAll(items => items.map(item => [...item.childNodes].filter(node => node.nodeName !== 'TIME').map(node => node.textContent).join('').trim()))
      assert.deepEqual(await metas(board), ['#1parser-audit-1', '#2lexer-tests-2 (retired)reply to #1', '#3Main'])
      assert.deepEqual(await metas(direct), ['grammar-check-4→ to Main, parser-audit-1'])
      assert.equal(await direct.locator('.team-message-body').textContent(), 'Rule 12 is ambiguous;\nsee the second alternative.')
      assert.equal(await direct.locator('.team-message-body').evaluate(item => getComputedStyle(item).whiteSpace), 'pre-wrap')
      // A long body is collapsed behind Show more.
      const more = board.getByRole('button', { name: 'Show more' })
      const collapsed = await board.locator('.team-message-body').nth(2).evaluate(item => item.clientHeight)
      await more.click()
      assert.equal(await board.getByRole('button', { name: 'Show less' }).getAttribute('aria-expanded'), 'true')
      assert.ok(await board.locator('.team-message-body').nth(2).evaluate(item => item.clientHeight) > collapsed)
      // Nothing to type into: the user cannot post.
      assert.equal(await panel.locator('input, textarea, [contenteditable="true"]').count(), 0)
      await panel.getByRole('button', { name: 'Load older messages' }).click()
      await direct.getByText('Inspect the parser and report evidence.').waitFor()
      assert.deepEqual(await metas(direct), ['TaskMain→ to parser-audit-1', 'Taskparser-audit-1→ to grammar-check-4',
        'grammar-check-4→ to Main, parser-audit-1'])
      assert.equal(await panel.getByRole('button', { name: /Load older/ }).count(), 0, 'no older ones remain')
      assert.deepEqual(teamReads().map(item => item.search), ['', `?before=${encodeURIComponent(stamp(26))}&beforeId=${uuid(663)}`])
      await shot('team-desktop-messages')
    })
    await check('team: snapshots that leave the team messages unchanged reread nothing', async () => {
      // Twenty parent snapshots 50 ms apart, as a running parent's tool calls produce them (the client does not compare
      // snapshots, so sending the same one stands for any change outside the team's messages).
      const before = teamReads().length
      for (let index = 0; index < 20; index += 1) {
        await emitState(plain, agentA)
        await page.waitForTimeout(50)
      }
      await page.waitForTimeout(200)
      console.log(`team: ${teamReads().length - before} team message reads for 20 snapshots without a team change`)
      assert.equal(teamReads().length - before, 0)
    })
    await check('team: a parent snapshot rereads the newest page and keeps the older ones; Members returns the tree', async () => {
      const panel = list.getByRole('tabpanel')
      state.teamMessages[plain].push(teamMessage(7, 'message', 'main', ['grammar-check-4'], 'Keep going with rule 13.', 30))
      await emitState(plain, agentA)
      await panel.getByText('Keep going with rule 13.').waitFor()
      assert.equal(await panel.getByText('Check the grammar rules for ambiguity.').count(), 1, 'older pages stay')
      assert.deepEqual(teamReads().map(item => item.search), ['', `?before=${encodeURIComponent(stamp(26))}&beforeId=${uuid(663)}`, ''])
      // A sender retiring changes what the newest page shows: one more read, and its posts say so.
      state.teamMessages[plain] = state.teamMessages[plain].map(item => item.sender === 'grammar-check-4' ? { ...item, senderRetired: true } : item)
      await emitState(plain, agentA)
      await panel.locator('.team-message-meta', { hasText: 'grammar-check-4 (retired)' }).waitFor()
      assert.equal(teamReads().length, 4)
      await list.getByRole('tab', { name: 'Members' }).click()
      await list.getByRole('toolbar', { name: 'Main and subagents' }).waitFor()
      state.teamMessages[plain].push(teamMessage(8, 'post', 'main', [], 'Rule 13 is clear.', 31, { number: 4 }))
      await emitState(plain, agentA)
      await page.waitForTimeout(200)
      assert.equal(teamReads().length, 4, 'no reads while the view is closed')
    })
    await check('team: once every member has retired the list is gone, and a transcript link still opens the team messages', async () => {
      // While the list (with its Team messages tab) is shown, the links do not repeat it.
      assert.equal(await page.locator('.subagent-link').getByRole('button', { name: 'Team messages', exact: true }).count(), 0)
      delete state.subagents[plain]
      await emitState(plain, agentA)
      await list.waitFor({ state: 'detached' })
      const link = page.locator('.subagent-link').getByRole('button', { name: 'Team messages', exact: true }).first()
      await link.click()
      const panel = page.getByRole('tabpanel')
      await panel.locator('.team-message', { hasText: 'Rule 13 is clear.' }).waitFor()
      assert.equal(await list.getByRole('heading', { name: /Subagents/ }).textContent(), 'Subagents none active')
      await page.waitForFunction(() => document.activeElement?.getAttribute('role') === 'tab' && document.activeElement.textContent === 'Team messages')
      assert.equal(await page.locator('.subagent-link').getByRole('button', { name: 'Team messages', exact: true }).count(), 0)
      // Members shows Main alone; closing the view (Members) removes the list again and the links offer it once more.
      await list.getByRole('tab', { name: 'Members' }).click()
      await list.waitFor({ state: 'detached' })
      assert.ok(await page.locator('.subagent-link').getByRole('button', { name: 'Team messages', exact: true }).count() > 0)
      await shot('team-desktop-retired-links')
    })
    await check('team: no unexpected requests or page errors', () => assert.deepEqual(state.errors, []))
    await context.close()
  })
  sections.add(async () => {
    const { context, page, state, emitState, shot } = await open({ navigation: coding, setup: s => addSubagents(s, c1, agentA) })
    await page.locator('#messages-title', { hasText: 'Add the coding UI' }).waitFor()
    await emitState(c1, agentA)
    await check('subagents (coding): an isolated member shows its branch state, and its view names its own worktree', async () => {
      const branch = 'harness/sub/add-the-coding-ui-1000/lexer-tests-2'
      state.subagents[c1].items[2] = { ...state.subagents[c1].items[2], branch, branchStatus: 'active',
        unmerged: { commits: 2, files: 3, insertions: 40, deletions: 5 } }
      await emitState(c1, agentA)
      const isolated = entry(page, 'Lexer tests')
      await isolated.getByText('3 files unmerged').waitFor()
      assert.match(await isolated.locator('.subagent-branch').getAttribute('title') ?? '', /Own worktree on branch harness\/sub\//)
      await isolated.click()
      await page.getByRole('region', { name: 'Subagent view' }).getByText(/works in its own worktree on/).waitFor()
      await page.getByRole('region', { name: 'Subagent view' }).locator('code', { hasText: branch }).waitFor()
      await shot('subagents-desktop-isolated')
      // Beside the open inspector the column is narrow: the view options stay a row of their own above the team list.
      const toggles = await page.locator('.subagent-transcript-footer .composer-view-toggles').boundingBox()
      const teamList = await page.locator('.subagent-list').boundingBox()
      assert.ok(toggles.y + toggles.height <= teamList.y + 1, `view options end at ${toggles.y + toggles.height}, the team list starts at ${teamList.y}`)
      await page.getByRole('region', { name: 'Subagent view' }).getByRole('button', { name: 'Back to Main' }).click()
      await page.locator('.message-form').waitFor()
      state.subagents[c1].items[2] = { ...state.subagents[c1].items[2], unmerged: null }
      await emitState(c1, agentA)
      await isolated.getByText('nothing to merge').waitFor()
    })
    await check('a coding conversation takes dropped files; its subagents’ transcripts say to use Main', async () => {
      const uploads = []
      await page.route(url => url.pathname === `/api/conversations/${c1}/attachments`, route => {
        if (route.request().method() !== 'POST') return route.fallback()
        uploads.push(/filename="([^"]+)"/.exec(route.request().postData() ?? '')?.[1])
        return route.fulfill({ status: 413, json: { error: 'Controlled upload refusal', code: 'file_too_large' } })
      })
      const drag = await dragFiles(page, { 'trace.log': 'hello' }), hint = page.locator('.file-drop')
      await entry(page, 'Lexer tests').click()
      const subagentView = page.getByRole('region', { name: 'Subagent view' })
      await drag.over(subagentView)
      await hint.getByText('Files go to the main agent. Select Main to attach them.').waitFor()
      await drag.cancel(); await hint.waitFor({ state: 'hidden' })
      await subagentView.getByRole('button', { name: 'Back to Main' }).click()
      await page.locator('#message').waitFor()
      await drag.over(page.locator('.messages'))
      await hint.getByText('Drop files to attach them to your message').waitFor()
      await shot('drop-files-desktop')
      // This pane scrolls. Were it positioned, the hidden labels inside its own scrolling lists would lengthen it.
      assert.equal(await page.locator('.workspace-content').evaluate(pane => getComputedStyle(pane).position), 'static')
      await drag.drop(page.locator('.messages'))
      await page.getByText(/Controlled upload refusal/).first().waitFor()
      await drag.end()
      assert.deepEqual(uploads, ['trace.log'])
    })
    await check('parked branches: the inspector lists them; inspect, a refused conflicting merge, merge and delete', async () => {
      const parked = (member, handle, title) => ({ conversationId: member, handle, title, branch: `harness/sub/add-the-coding-ui-1000/${handle}`,
        parkedAt: stamp(30), unmerged: { commits: 1, files: 1, insertions: 2, deletions: 0 } })
      state.parked[c1] = [parked(uuid(651), 'parser-fix-4', 'Parser fix'), parked(uuid(652), 'lexer-tests-2', 'Lexer tests'),
        parked(uuid(653), 'docs-pass-5', 'Docs pass')]
      await emitState(c1, agentA)
      const inspector = page.locator('.coding-inspector')
      if (await inspector.getByRole('tab', { name: /Changes/ }).count() === 0)
        await inspector.getByRole('button', { name: /open the coding inspector/ }).click()
      await inspector.getByRole('tab', { name: /Changes/ }).click()
      const section = inspector.getByRole('region', { name: 'Parked subagent branches' })
      await section.getByText('harness/sub/add-the-coding-ui-1000/parser-fix-4').waitFor()
      const row = section.locator('.parked-branch', { hasText: 'parser-fix-4' })
      await row.getByText('1 commit, 1 file +2 −0', { exact: false }).waitFor()
      await row.getByRole('button', { name: 'Inspect' }).click()
      await row.getByText('src/lexer.ts').waitFor()
      await shot('desktop-inspector-parked')
      // A conflicting merge changes nothing and says how the agent resolves it.
      await section.locator('.parked-branch', { hasText: 'lexer-tests-2' }).getByRole('button', { name: 'Merge…' }).click()
      await page.getByRole('dialog', { name: 'Merge lexer-tests-2 into this conversation' }).getByRole('button', { name: 'Merge', exact: true }).click()
      await section.getByRole('alert').getByText(/Conflicting files: src\/lexer\.ts/).waitFor()
      await section.getByRole('alert').getByText(/git_sync start source: lexer-tests-2/).waitFor()
      await row.getByRole('button', { name: 'Merge…' }).click()
      await page.getByRole('dialog', { name: 'Merge parser-fix-4 into this conversation' }).getByRole('button', { name: 'Merge', exact: true }).click()
      await section.getByRole('status').getByText('Merged parser-fix-4: 3 files +40 −5, one commit on this branch.').waitFor()
      await section.locator('.parked-branch', { hasText: 'docs-pass-5' }).getByRole('button', { name: 'Delete…' }).click()
      const deletion = page.getByRole('dialog', { name: "Delete docs-pass-5's branch" })
      assert.equal(await deletion.getByRole('button', { name: 'Cancel' }).evaluate(button => button === document.activeElement), true,
        'confirming branch deletion must require moving focus')
      await deletion.getByRole('button', { name: 'Delete branch' }).click()
      await section.getByRole('status').getByText('Deleted docs-pass-5\'s branch.').waitFor()
      assert.deepEqual(state.parkedMerges, [uuid(652), uuid(651)])
      assert.deepEqual(state.parkedDeletes, [uuid(653)])
      await emitState(c1, agentA)
      await section.locator('.parked-branch').filter({ hasText: 'parser-fix-4' }).waitFor({ state: 'detached' })
    })
    await check('subagents (coding): the child shares the worktree; the coding bar and inspector stay the parent’s', async () => {
      await page.locator('.coding-bar').getByText('harness/add-the-coding-ui-1000').waitFor()
      await entry(page, 'Parser audit').click()
      const banner = page.getByRole('region', { name: 'Subagent view' })
      await banner.getByText(/works in this conversation’s worktree/).waitFor()
      await subagentEvents(page, childConversations.running)
      await emitState(childConversations.running, agentA)
      await page.getByRole('region', { name: 'Subagent transcript' }).getByText('Inspect the parser and report evidence.').waitFor()
      await page.locator('.coding-bar').getByText('harness/add-the-coding-ui-1000').waitFor()
      assert.equal(await page.locator('.coding-inspector').count(), 1)
      assert.equal(await page.locator('.message-form').count(), 0)
      await shot('subagents-desktop-coding')
      await banner.getByRole('button', { name: 'Back to Main' }).click()
      await page.locator('.message-form').waitFor()
    })
    await check('subagents (coding): no unexpected requests or page errors', () => assert.deepEqual(state.errors, []))
    await context.close()
  })
  // The bottom lock in a coding conversation and in a subagent's transcript (test-scroll-lock.mjs covers chats): each opens at
  // its bottom, follows growth there, and switching conversations, or coming Back to Main, keeps it.
  sections.add(async () => {
    const paragraph = 'The step records what changed, why, and the checks that verified it before the next one started.'
    const filler = (conversationId, title, base) => Array.from({ length: 36 }, (_, i) => ({ id: uuid(base + i), conversationId, runId: null,
      runSequence: null, role: i % 2 ? 'assistant' : 'user', content: `${title} ${i + 1}. ${paragraph}`,
      createdAt: new Date(Date.UTC(2026, 9, 26, 9, 0, i)).toISOString() }))
    const { context, page, state, emitState } = await open({ navigation: coding, setup: (value) => {
      addSubagents(value, c1, agentA)
      value.transcripts[c1].messages.unshift(...filler(c1, 'Coding step', 7000))
      value.transcripts[c2] = { messages: filler(c2, 'Parser note', 7100), runs: [], toolExecutions: [] }
      value.transcripts[childConversations.running].messages.unshift(...filler(childConversations.running, 'Child step', 7200))
    } })
    // Something lays the page out after each commit and before the next frame, as the reader's pointer hit tests do.
    await page.evaluate(() => new MutationObserver(() => document.body.getBoundingClientRect())
      .observe(document.body, { subtree: true, childList: true, characterData: true, attributes: true }))
    const rail = page.locator('[data-view="chat"] .workspace-rail')
    const title = page.locator('#messages-title')
    const transcript = page.locator('.messages')
    // As painted: measured right after a frame. On a busy machine something may arrive just before a measurement, and the
    // transcript follows it with the next frame.
    const gap = () => transcript.evaluate(element => new Promise(resolve => requestAnimationFrame(() => setTimeout(() =>
      resolve(element.scrollHeight - element.clientHeight - element.scrollTop)))))
    const settle = async () => {
      await page.getByText('Loading conversation contexts…').waitFor({ state: 'detached' })
      await page.evaluate(() => new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve))))
      await page.waitForTimeout(150)
    }
    const atBottom = async (label) => { const value = await gap(); assert.ok(Math.abs(value) <= 1, `${label}: ${value} px from the bottom`) }
    // One more message in a conversation, delivered by its stream.
    const grow = async (conversationId, agentId, text) => {
      state.transcripts[conversationId].messages.push({ id: uuid(7300 + state.transcripts[conversationId].messages.length), conversationId,
        runId: null, runSequence: null, role: 'assistant', content: `${text}. ${paragraph} ${paragraph}`, createdAt: stamp(40) })
      await emitState(conversationId, agentId)
      await transcript.getByText(text).waitFor()
      await settle()
    }
    const row = async (name) => {
      const harness = rail.locator('.project-group', { hasText: 'Harness web' })
      if (await harness.locator('.coding-row').count() === 0) await rail.locator('.project-toggle', { hasText: 'Harness web' }).click()
      await harness.locator('.coding-row', { hasText: name }).click()
    }
    await title.filter({ hasText: 'Add the coding UI' }).waitFor()
    await emitState(c1, agentA)
    await transcript.getByText('Coding step 36.').waitFor()
    await settle()
    await check('scroll lock (coding): a coding conversation opens at its bottom and follows growth', async () => {
      await atBottom('opened')
      await grow(c1, agentA, 'Coding reply 1')
      await atBottom('grew')
    })
    await check('scroll lock (coding): switching to another coding conversation opens it at its bottom and follows growth', async () => {
      await row('Explore the parser')
      await title.filter({ hasText: 'Explore the parser' }).waitFor()
      await emitState(c2, agentB)
      await transcript.getByText('Parser note 36.').waitFor()
      await settle()
      await atBottom('switched')
      await grow(c2, agentB, 'Parser reply 1')
      await atBottom('grew after the switch')
    })
    await check('scroll lock (coding): switching back, and to a chat and back, opens at the bottom', async () => {
      await row('Add the coding UI')
      await title.filter({ hasText: 'Add the coding UI' }).waitFor()
      await emitState(c1, agentA)
      await transcript.getByText('Coding reply 1').waitFor()
      await settle()
      await atBottom('switched back')
      await rail.locator('.conversation-row', { hasText: 'Plain chat' }).click()
      await title.filter({ hasText: 'Plain chat' }).waitFor()
      await row('Add the coding UI')
      await title.filter({ hasText: 'Add the coding UI' }).waitFor()
      await emitState(c1, agentA)
      await transcript.getByText('Coding reply 1').waitFor()
      await settle()
      await atBottom('back from the chat')
    })
    await check('scroll lock (coding): a subagent transcript opens at its bottom and follows growth; Back to Main returns to the bottom', async () => {
      await entry(page, 'Parser audit').click()
      await subagentEvents(page, childConversations.running)
      await emitState(childConversations.running, agentA)
      await transcript.getByText('Inspect the parser and report evidence.').waitFor()
      await settle()
      await atBottom('subagent opened')
      await grow(childConversations.running, agentA, 'Child reply 1')
      await atBottom('subagent grew')
      await page.getByRole('region', { name: 'Subagent view' }).getByRole('button', { name: 'Back to Main' }).click()
      await page.locator('.message-form').waitFor()
      await transcript.getByText('Coding reply 1').waitFor()
      await settle()
      await atBottom('back to Main')
    })
    await check('scroll lock (coding): no unexpected requests or page errors', () => assert.deepEqual(state.errors, []))
    await context.close()
  })
  sections.add(async () => {
    const { context, page, state, emitState } = await open({ search: `?agent=${agentA}&conversation=${childConversations.running}`,
      setup: s => addSubagents(s, plain, agentA) })
    await check('subagents: a link to a child opens its parent with the child shown', async () => {
      await page.locator('#messages-title', { hasText: 'Plain chat' }).waitFor()
      const banner = page.getByRole('region', { name: 'Subagent view' })
      await banner.getByText('Parser audit').waitFor()
      await page.locator('.conversation-row[aria-current="true"]', { hasText: 'Plain chat' }).waitFor()
      await subagentEvents(page, childConversations.running)
      await emitState(childConversations.running, agentA)
      await banner.getByText('Running').waitFor()
      assert.equal(await page.locator('.message-form').count(), 0)
      await emitState(plain, agentA)
      assert.equal(await entry(page, 'Parser audit').getAttribute('aria-current'), 'true')
      assert.equal(await page.locator('[data-view="chat"] .workspace-rail').getByText(/\[Subagent\]/).count(), 0)
      await banner.getByRole('button', { name: 'Back to Main' }).click()
      await page.locator('.message-form').waitFor()
    })
    await check('subagents (link): no unexpected requests or page errors', () => assert.deepEqual(state.errors, []))
    await context.close()
  })
  sections.add(async () => {
    const { context, page, state, emitState } = await open({ navigation: { ...coding, conversationId: childConversations.finished },
      setup: s => addSubagents(s, c1, agentA) })
    await check('subagents (coding): a restored child opens inside its coding parent; the list has no children', async () => {
      await page.locator('#messages-title', { hasText: 'Add the coding UI' }).waitFor()
      await page.getByRole('region', { name: 'Subagent view' }).getByText('Lexer tests').waitFor()
      await emitState(c1, agentA)
      await page.locator('.coding-bar').getByText('harness/add-the-coding-ui-1000').waitFor()
      const rail = page.locator('[data-view="chat"] .workspace-rail')
      await rail.getByRole('button', { name: /Plain chat/ }).waitFor()
      assert.equal(await rail.getByText(/\[Subagent\]|Parser audit|Lexer tests|Docs sweep/).count(), 0)
    })
    await check('subagents (restored): no unexpected requests or page errors', () => assert.deepEqual(state.errors, []))
    await context.close()
  })
  for (const width of [390, 320]) sections.add(async () => {
    const { context, page, state, emitState, shot, overflow } = await open({ viewport: { width, height: 844 }, navigation: chat,
      setup: s => addSubagents(s, plain, agentA) })
    await page.locator('#messages-title', { hasText: 'Plain chat' }).waitFor()
    await emitState(plain, agentA)
    await check(`subagents phone ${width}px: one horizontally scrolling strip, no page overflow, drill-down fits`, async () => {
      const strip = page.locator('.subagent-entries')
      await strip.waitFor()
      const box = await strip.evaluate(element => ({ right: element.getBoundingClientRect().right, scroll: element.scrollWidth > element.clientWidth,
        display: getComputedStyle(element).display, width: innerWidth }))
      assert.ok(box.right <= box.width + 0.5 && box.display === 'flex' && box.scroll, JSON.stringify(box))
      assert.deepEqual(await overflow(), { scroll: 0, wide: [] })
      // Inside a chip nothing overlaps: the status with its retirement time has its own row above the usage.
      const chips = await strip.locator('.subagent-entry').evaluateAll(items => items.map(element => {
        const box = (selector) => element.querySelector(selector).getBoundingClientRect()
        const status = box('.subagent-status'), usage = box('.subagent-usage'), rate = box('.subagent-rate'), own = element.getBoundingClientRect()
        return [status.bottom <= usage.top + 0.5, status.right <= own.right + 0.5, usage.right <= rate.left + 0.5, rate.right <= own.right + 0.5]
      }))
      assert.deepEqual(chips, chips.map(() => [true, true, true, true]), 'status above usage, usage left of the rate, all inside the chip')
      await shot(`subagents-phone-${width}-list`)
      await entry(page, 'Lexer tests').scrollIntoViewIfNeeded()
      await entry(page, 'Lexer tests').click()
      await page.getByRole('region', { name: 'Subagent view' }).waitFor()
      await subagentEvents(page, childConversations.finished)
      assert.deepEqual(await overflow(), { scroll: 0, wide: [] })
      await shot(`subagents-phone-${width}-drilldown`)
      await page.getByRole('button', { name: 'Back to Main' }).click()
      await page.locator('.message-form').waitFor()
    })
    await check(`subagents phone ${width}px: no unexpected requests or page errors`, () => assert.deepEqual(state.errors, []))
    await context.close()
  })
  sections.add(async () => {
    const { context, page, state, emitState, shot } = await open({ navigation: chat, setup: s => addSubagents(s, plain, agentA), forcedColors: 'active' })
    await page.locator('#messages-title', { hasText: 'Plain chat' }).waitFor()
    await emitState(plain, agentA)
    await check('subagents forced colors: the shown entry uses the system Highlight and the list keeps a system outline', async () => {
      await entry(page, 'Parser audit').click()
      await page.getByRole('region', { name: 'Subagent view' }).waitFor()
      const highlight = await page.evaluate(() => { const probe = document.createElement('span'); probe.style.background = 'Highlight'; probe.style.forcedColorAdjust = 'none'; document.body.append(probe); const value = getComputedStyle(probe).backgroundColor; probe.remove(); return value })
      const canvasText = await page.evaluate(() => { const probe = document.createElement('span'); probe.style.color = 'CanvasText'; document.body.append(probe); const value = getComputedStyle(probe).color; probe.remove(); return value })
      assert.equal(await entry(page, 'Parser audit').evaluate(element => getComputedStyle(element).backgroundColor), highlight)
      assert.notEqual(await entry(page, 'Main').evaluate(element => getComputedStyle(element).backgroundColor), highlight)
      for (const selector of ['.subagent-entries', '.subagent-banner'])
        assert.equal(await page.locator(selector).evaluate(item => `${getComputedStyle(item).borderTopStyle} ${getComputedStyle(item).borderTopColor}`), `solid ${canvasText}`)
      await shot('subagents-desktop-forced-colors')
    })
    await check('subagents forced colors: no unexpected requests or page errors', () => assert.deepEqual(state.errors, []))
    await context.close()
  })
  const historyHasRoom = async page => {
    const space = await page.locator('[data-view="chat"] .messages').evaluate(el => {
      const style = getComputedStyle(el)
      return el.clientHeight - parseFloat(style.paddingTop) - parseFloat(style.paddingBottom)
    })
    assert.ok(space > 0, 'coding notices must leave space inside the transcript padding')
  }
  for (const width of [390, 320]) sections.add(async () => {
    const { context, page, state, emitState, shot, overflow } = await open({ viewport: { width, height: 844 }, navigation: coding, setup: addProblems })
    await page.locator('#messages-title', { hasText: 'Add the coding UI' }).waitFor()
    await emitState(c1, agentA)
    await check(`phone ${width}px: the sync confirmation and its conflict notice fit`, async () => {
      state.syncConflicts[c1] = ['src/codingApi.ts', 'web/src/a/rather/long/path/to/a/conflicting/file/CodingInspector.tsx']
      const bar = page.locator('.coding-bar')
      await bar.getByRole('button', { name: 'Sync with main' }).click()
      const dialog = page.getByRole('dialog', { name: 'Sync with main' })
      await dialog.getByText(/nothing is changed/).waitFor()
      assert.deepEqual(await overflow(), { scroll: 0, wide: [] })
      await shot(`phone-${width}-sync-confirm`)
      await dialog.getByRole('button', { name: 'Sync', exact: true }).click()
      await bar.locator('.sync-notice').getByText(/2 files conflict with the latest main\. Nothing was changed\./).waitFor()
      assert.deepEqual(await overflow(), { scroll: 0, wide: [] })
      await historyHasRoom(page)
      const files = bar.getByRole('list', { name: 'Conflicting files' })
      const summary = bar.locator('.sync-notice summary')
      assert.equal(await files.count(), 0)
      await shot(`phone-${width}-sync-conflicts`)
      await summary.click()
      assert.deepEqual(await files.locator('li').allTextContents(), state.syncConflicts[c1])
      await summary.click()
      await bar.locator('.sync-notice').getByRole('button', { name: 'Dismiss' }).click()
      await bar.locator('.sync-notice').waitFor({ state: 'detached' })
    })
    await check(`phone ${width}px: one pane at a time, no horizontal overflow`, async () => {
      assert.equal(await page.evaluate(() => getComputedStyle(document.documentElement).colorScheme), 'dark')
      await page.locator('.coding-bar').getByText('harness/add-the-coding-ui-1000').waitFor()
      assert.deepEqual(await overflow(), { scroll: 0, wide: [] })
      await shot(`phone-${width}-conversation`)
      await page.getByRole('button', { name: 'Conversations', exact: true }).click()
      await page.locator('.conversation-rail .conversation-row', { hasText: 'Plain chat' }).waitFor()
      assert.deepEqual(await overflow(), { scroll: 0, wide: [] })
      await shot(`phone-${width}-rail`)
      await page.locator('.conversation-rail .coding-row', { hasText: 'Add the coding UI' }).click()
      await page.locator('.coding-bar').waitFor()
      await page.getByRole('button', { name: /open the coding inspector/ }).click()
      const inspector = page.locator('.coding-inspector.open')
      await inspector.getByRole('tab', { name: /Checkpoints/ }).click()
      await inspector.getByText('Coder: Wire the inspector panes').waitFor()
      const names = await inspector.locator('.coding-inspector-tabs .coding-tab-label').evaluateAll(labels => labels.map(label => {
        const rect = label.getBoundingClientRect()
        const tab = label.closest('[role="tab"]').getBoundingClientRect()
        return rect.width >= label.scrollWidth - 1 && rect.left >= tab.left && rect.right <= tab.right
          && rect.left >= 0 && rect.right <= innerWidth && rect.height > 1 ? label.textContent : null
      }))
      assert.deepEqual(names, ['Changes', 'Checkpoints', 'Files', 'Problems', 'Terminal', 'Runtime'], 'every pane is named on touch screens')
      assert.equal(await page.locator('[data-view="chat"] > .workspace-content').isVisible(), false, 'the inspector replaces the conversation')
      assert.deepEqual(await overflow(), { scroll: 0, wide: [] })
      await inspector.getByLabel('Milestone name').fill('Snapshot before parser changes')
      await shot(`phone-${width}-checkpoints`)
      await inspector.getByRole('tab', { name: /Changes/ }).click()
      await inspector.locator('.diff-file', { hasText: 'README.md' }).locator('summary').click()
      await inspector.locator('.file-diff-row').first().waitFor()
      assert.deepEqual(await overflow(), { scroll: 0, wide: [] })
      await shot(`phone-${width}-changes`)
      await inspector.getByRole('tab', { name: /^Terminal/ }).click()
      await inspector.getByText(/No terminal is open/).waitFor()
      assert.deepEqual(await overflow(), { scroll: 0, wide: [] })
      await inspector.getByRole('tab', { name: /^Problems/ }).click()
      await inspector.getByRole('list', { name: 'Problems in src/big.py' }).waitFor()
      assert.deepEqual(await overflow(), { scroll: 0, wide: [] })
      const filters = inspector.getByRole('group', { name: 'Show', exact: true }).getByRole('button')
      assert.deepEqual(await filters.allTextContents(), ['All', 'Errors & warnings', 'Errors'])
      assert.deepEqual(await filters.evaluateAll(buttons => buttons.filter(button => {
        const text = document.createRange()
        text.selectNodeContents(button)
        const label = text.getBoundingClientRect(), box = button.getBoundingClientRect()
        return label.left < box.left || label.right > box.right || label.top < box.top || label.bottom > box.bottom
      }).map(button => button.textContent)), [], 'the text of every severity choice is readable')
      await shot(`phone-${width}-problems`)
      await inspector.getByRole('tab', { name: /Checkpoints/ }).click()
      assert.equal(await inspector.getByLabel('Milestone name').inputValue(), 'Snapshot before parser changes')
      await inspector.getByRole('button', { name: 'Back to the conversation' }).click()
      await page.locator('[data-view="chat"] > .workspace-content').waitFor()
      await page.locator('.coding-bar').getByRole('button', { name: 'Settings for Harness web' }).click()
      const dialog = page.getByRole('dialog', { name: 'Project settings' })
      await dialog.getByLabel('Name').waitFor()
      const box = await dialog.boundingBox()
      assert.ok(box && box.width === width && box.height >= 800, `the dialog is a full sheet (${JSON.stringify(box)})`)
      await shot(`phone-${width}-settings`)
      await page.keyboard.press('Escape')
    })
    if (width === 390) await check('phone: a conversation created from the rail opens as the content pane', async () => {
      await page.getByRole('button', { name: 'Conversations', exact: true }).click()
      await page.locator('.conversation-rail .project-group', { hasText: 'Harness web' }).getByRole('button', { name: 'New conversation' }).click()
      const dialog = page.getByRole('dialog', { name: 'New coding conversation' })
      await dialog.getByLabel('Title').fill('Fix the build')
      await page.keyboard.press('Escape')
      const discard = page.getByRole('dialog', { name: 'Discard unsaved changes?' })
      await discard.getByRole('button', { name: 'Keep editing' }).click()
      assert.equal(await dialog.getByLabel('Title').inputValue(), 'Fix the build')
      await dialog.getByRole('button', { name: 'Create conversation' }).click()
      await dialog.waitFor({ state: 'detached' })
      await page.locator('#messages-title', { hasText: 'Fix the build' }).waitFor()
      assert.equal(await page.locator('[data-view="chat"]').getAttribute('data-pane'), 'content')
      assert.equal(await page.locator('.conversation-rail').isVisible(), false)
    })
    await check(`phone ${width}px: no unexpected requests or page errors`, () => assert.deepEqual(state.errors, []))
    await context.close()
    {
      const { context, page, state, emitState, shot, overflow } = await open({ viewport: { width, height: 844 },
        navigation: { ...coding, conversationId: c4 }, setup: addRemoteProject })
      await page.locator('#messages-title', { hasText: 'Tune the build' }).waitFor()
      await emitState(c4, agentA)
      await check(`phone ${width}px: the offline notice, the rail badge and the share form fit one pane`, async () => {
        await page.locator('.coding-bar .storage-offline').getByText('The share did not answer a probe within 5 s.').waitFor()
        assert.deepEqual(await overflow(), { scroll: 0, wide: [] })
        await historyHasRoom(page)
        const notice = page.locator('.coding-bar .storage-offline')
        await notice.getByRole('button', { name: 'Check now' }).waitFor()
        const details = notice.getByText(/checks every 10 seconds/)
        assert.equal(await details.isVisible(), false)
        await shot(`phone-${width}-storage-offline`)
        await notice.locator('summary').click()
        await details.waitFor()
        await notice.locator('summary').click()
        await page.getByRole('button', { name: /open the coding inspector/ }).click()
        await page.locator('.coding-inspector.open .storage-offline').waitFor()
        assert.deepEqual(await overflow(), { scroll: 0, wide: [] })
        await page.getByRole('button', { name: 'Back to the conversation' }).click()
        await page.getByRole('button', { name: 'Conversations', exact: true }).click()
        await page.locator('.conversation-rail .project-storage-badge', { hasText: 'Offline' }).waitFor()
        assert.deepEqual(await overflow(), { scroll: 0, wide: [] })
        await shot(`phone-${width}-storage-rail`)
        await page.locator('.conversation-rail').getByRole('button', { name: /New project/ }).click()
        const dialog = page.getByRole('dialog', { name: 'New project' })
        await dialog.getByRole('group', { name: 'Storage' }).getByRole('button', { name: 'SMB share' }).click()
        await dialog.getByText('Mount options').click()
        await dialog.getByRole('textbox', { name: 'File mode' }).fill('0570')
        await dialog.getByRole('textbox', { name: 'File mode' }).blur()
        await dialog.getByText('Mount option “file_mode” must give the workspace user read and write access.').waitFor()
        assert.deepEqual(await overflow(), { scroll: 0, wide: [] })
        await dialog.getByRole('textbox', { name: 'Server' }).scrollIntoViewIfNeeded()
        await shot(`phone-${width}-new-project-smb`)
        await page.keyboard.press('Escape')
      })
      await check(`phone ${width}px storage: no unexpected requests or page errors`, () => assert.deepEqual(state.errors, []))
      await context.close()
    }
  })
  sections.add(async () => {
    const { context, page, state, emitState, shot } = await open({ navigation: coding, forcedColors: 'active' })
    await page.locator('#messages-title', { hasText: 'Add the coding UI' }).waitFor()
    await emitState(c1, agentA)
    await check('dark theme and forced colors keep the pressed mode and selected tab distinguishable', async () => {
      await page.locator('.coding-bar').getByText('harness/add-the-coding-ui-1000').waitFor()
      const [pressed, unpressed] = await Promise.all(['Build', 'Plan'].map(name => page.locator('.coding-bar').getByRole('button', { name, exact: true })
        .evaluate(element => getComputedStyle(element).backgroundColor)))
      assert.notEqual(pressed, unpressed)
      assert.equal(pressed, await page.evaluate(() => { const probe = document.createElement('span'); probe.style.background = 'Highlight'; probe.style.forcedColorAdjust = 'none'; document.body.append(probe); const value = getComputedStyle(probe).backgroundColor; probe.remove(); return value }), 'the pressed mode uses the system Highlight')
      await shot('desktop-forced-colors')
    })
    await check('forced colors: no unexpected requests or page errors', () => assert.deepEqual(state.errors, []))
    await context.close()
  })
  sections.add(async () => {
    const { context, page, state, emitState, shot } = await open({ navigation: { ...coding, conversationId: c4 }, setup: addRemoteProject, forcedColors: 'active' })
    await page.locator('#messages-title', { hasText: 'Tune the build' }).waitFor()
    await emitState(c4, agentA)
    await check('forced colors: the offline notice and rail badge keep a system-colour outline', async () => {
      const notice = page.locator('.coding-bar .storage-offline')
      await notice.getByText('The share did not answer a probe within 5 s.').waitFor()
      const canvasText = await page.evaluate(() => { const probe = document.createElement('span'); probe.style.color = 'CanvasText'; document.body.append(probe); const value = getComputedStyle(probe).color; probe.remove(); return value })
      for (const element of [notice, page.locator('.project-storage-badge')])
        assert.equal(await element.evaluate(item => `${getComputedStyle(item).borderTopStyle} ${getComputedStyle(item).borderTopColor}`), `solid ${canvasText}`)
      await shot('desktop-forced-colors-storage-offline')
    })
    await check('forced colors storage: no unexpected requests or page errors', () => assert.deepEqual(state.errors, []))
    await context.close()
  })
  // A stopped Kubernetes owner can create a project. A deployment without owner
  // runtimes can show the existing conversations but cannot run Git.
  sections.add(async () => {
    const hold = Promise.withResolvers()
    const { context, page, state, shot, overflow } = await open({
      auth: () => authState({ user: { ...authState().user, role: 'User' } }),
      setup: value => {
        value.environment = { state: 'stopped', reason: 'execution_unsupported', operator_action_required: false }
        value.holdEnvironment = hold.promise
      },
    })
    const rail = page.locator('[data-view="chat"] .workspace-rail')
    const checksOfOwner = () => state.requests.filter(r => r.path === '/api/account/execution')
    const create = page.locator('.project-new-conversation')
    await check('a regular account sees the execution requirement before any new project form or credential field', async () => {
      await rail.getByRole('button', { name: 'Plain chat' }).waitFor()
      const project = rail.locator('.project-toggle', { hasText: 'Harness web' })
      await project.click()
      await rail.locator('.coding-row', { hasText: 'Add the coding UI' }).waitFor()
      assert.equal(await create.count(), 0, 'nothing to create while the check runs')
      await rail.getByRole('button', { name: 'New project', exact: true }).click()
      const checking = page.getByRole('dialog', { name: 'New project' }), refused = page.getByRole('dialog', { name: 'Project creation is unavailable here' })
      try {
        await checking.getByText('Checking project availability…', { exact: true }).waitFor()
        assert.equal(await checking.locator('input').count(), 0)
      } finally { hold.resolve() }
      await refused.getByText(/The one-machine installer \(k3s\) and Kubernetes clusters support coding/).waitFor()
      assert.equal(await page.getByRole('dialog').locator('input').count(), 0)
      assert.ok(checksOfOwner().length > 0 && checksOfOwner().every(r => r.method === 'GET'))
      await shot('desktop-no-execution')
      await refused.getByRole('button', { name: 'Close', exact: true }).last().click()
      await refused.waitFor({ state: 'detached' })
      await rail.getByText(/clusters support coding\. Open a project below to read its conversations\./).waitFor()
      assert.equal(await create.count(), 0)
      assert.deepEqual(await overflow(), { scroll: 0, wide: [] })
      assert.equal(state.bodies.filter(r => r.path === '/api/projects').length, 0)
      assert.deepEqual(state.errors, [])
    })
    hold.resolve()
    await context.close()
  })

  sections.add(async () => {
    const { context, page, state, shot, overflow } = await open({
      viewport: { width: 320, height: 568 },
      navigation: { ...coding, conversationId: null },
      setup: value => {
        value.projects = []
        value.environment = { state: 'stopped', reason: 'execution_unsupported', operator_action_required: false }
      },
    })
    await check('without projects nothing is checked until New project, which explains why creation is unavailable', async () => {
      const rail = page.locator('.conversation-rail')
      await page.locator('#messages-title', { hasText: 'Plain chat' }).waitFor()
      await page.getByRole('button', { name: 'Conversations', exact: true }).click()
      await rail.getByRole('button', { name: 'Plain chat' }).waitFor()
      assert.deepEqual(await rail.locator('.rail-section h3').allTextContents(), ['Projects', 'Chats'])
      await rail.getByText('No projects yet.').waitFor()
      assert.equal(state.requests.filter(r => r.path === '/api/account/execution').length, 0, 'a chat does no extra work')
      assert.deepEqual(await overflow(), { scroll: 0, wide: [] })
      await rail.getByRole('button', { name: 'New project', exact: true }).click()
      await page.getByRole('dialog', { name: 'Project creation is unavailable here' }).getByText(/The one-machine installer \(k3s\) and Kubernetes clusters support coding/).waitFor()
      assert.deepEqual(await overflow(), { scroll: 0, wide: [] })
      await shot('phone-320-no-execution')
      await page.keyboard.press('Escape')
      await rail.getByRole('button', { name: 'New conversation', exact: true }).waitFor()
      assert.deepEqual(state.errors, [])
    })
    await context.close()
  })

  sections.add(async () => {
    const { context, page, state } = await open({
      navigation: coding,
      setup: value => { value.environmentUnavailable = true },
    })
    await check('a failed check can be retried, idle supports creation, and a later refusal keeps the project draft', async () => {
      const retry = page.getByRole('button', { name: 'Retry execution check' })
      await retry.waitFor()
      assert.equal(await page.getByText(/Project creation is unavailable here/).count(), 0)
      state.environmentUnavailable = false
      state.environment = { state: 'stopped', reason: null, operator_action_required: false }
      await retry.click()
      await retry.waitFor({ state: 'detached' })
      await page.locator('.conversation-rail').getByRole('button', { name: /New project/ }).click()
      const dialog = page.getByRole('dialog', { name: 'New project' })
      const create = dialog.getByRole('button', { name: 'Create project' })
      const name = dialog.getByLabel('Name')
      await name.fill('Keep these settings')
      state.refuseNewProject = true
      await create.click()
      await dialog.getByText(/Project creation is paused/).waitFor()
      assert.equal(await create.isDisabled(), true)
      assert.equal(await name.inputValue(), 'Keep these settings')
      await dialog.locator('form').evaluate(form => form.requestSubmit())
      await dialog.getByRole('button', { name: 'Cancel', exact: true }).click()
      await page.getByRole('button', { name: 'Keep editing', exact: true }).click()
      state.environmentUnavailable = true
      await dialog.getByRole('button', { name: 'Retry execution check' }).click()
      await dialog.getByText(/The last check failed/).waitFor()
      assert.equal(await create.isDisabled(), true)
      state.environmentUnavailable = false
      state.environment = { state: 'ready', reason: null, operator_action_required: false }
      await dialog.getByRole('button', { name: 'Retry execution check' }).click()
      await dialog.locator('button[type="submit"]:enabled').waitFor()
      assert.equal(await name.inputValue(), 'Keep these settings')
      assert.equal(state.bodies.filter(r => r.path === '/api/projects').length, 1, 'refresh must not replay creation')
      assert.deepEqual(state.errors, [])
    })
    await context.close()
  })
  sections.add(async () => {
    const { context, page, state, emitState } = await open({
      navigation: coding,
      auth: () => authState({ user: { ...authState().user, role: 'User' } }),
    })
    await check('Terminal and Runtime explain this user’s environment without requesting administrator diagnostics', async () => {
      await page.locator('#messages-title', { hasText: 'Add the coding UI' }).waitFor()
      await emitState(c1, agentA)
      await page.locator('.conversation-rail .project-new-conversation').waitFor()
      const inspector = page.locator('.coding-inspector')
      const terminal = inspector.getByRole('tab', { name: /^Terminal/ })
      const runtime = inspector.getByRole('tab', { name: /^Runtime/ })
      state.environment = { state: 'quarantined', reason: 'unclaimed_pod', operator_action_required: true }
      await terminal.click()
      await inspector.getByRole('alert').filter({ hasText: /Your execution environment is quarantined.*earlier server start/ }).waitFor()
      state.environment = { state: 'stopped', reason: 'execution_unsupported', operator_action_required: false }
      await runtime.click()
      await inspector.getByText(/This installation cannot run commands or open terminals/).waitFor()
      await terminal.click()
      const openTerminal = inspector.getByRole('button', { name: 'New terminal', exact: true })
      assert.equal(await openTerminal.isDisabled(), true)
      assert.equal(await page.locator('.project-new-conversation').count(), 0)
      assert.ok(state.requests.some(r => r.path === '/api/account/execution'))
      assert.ok(!state.requests.some(r => r.path === '/api/runtime' || r.method === 'POST' && r.path.endsWith('/terminals')))
      assert.deepEqual(state.errors, [])
    })
    await context.close()
  })

  sections.add(async () => {
    const hold = Promise.withResolvers()
    const { context, page, state } = await open({
      setup: value => {
        value.environment = { state: 'stopped', reason: 'execution_unsupported', operator_action_required: false }
        value.holdEnvironment = hold.promise
      },
    })
    await check('returning to Chat ignores the previous visit’s late status', async () => {
      const rail = page.locator('[data-view="chat"] .workspace-rail')
      const view = name => page.getByRole('banner').getByRole('button', { name, exact: true }).click()
      const read = page.waitForRequest('**/api/account/execution')
      await read
      await rail.locator('.project-toggle', { hasText: 'Harness web' }).click()
      await view('Help')
      await page.locator('#help-content-title').waitFor()
      state.environment = { state: 'stopped', reason: null, operator_action_required: false }
      delete state.holdEnvironment
      try {
        await view('Chat')
        await rail.locator('.project-new-conversation').waitFor()
      } finally { hold.resolve() }
      await rail.getByRole('button', { name: 'New project', exact: true }).click()
      await page.getByRole('dialog', { name: 'New project' }).waitFor()
      assert.equal(await page.getByRole('button', { name: 'Create project' }).isEnabled(), true)
      assert.deepEqual(state.errors, [])
    })
    hold.resolve()
    await context.close()
  })
  for (const receipt of ['truncated', 'contradictory']) sections.add(async () => {
    const { context, page, state } = await open({ navigation: coding, setup: value => { value.createReceipt = receipt } })
    const rail = page.locator('.conversation-rail')
    await check(`a ${receipt} 201 after a clone retires submitted credentials and refreshes Projects without replay`, async () => {
      await rail.getByRole('button', { name: /New project/ }).click()
      const create = page.getByRole('dialog', { name: 'New project' })
      await create.getByLabel('Name').fill('Review project')
      await create.getByText('A clone of a GitHub repository').click()
      await create.getByRole('textbox', { name: 'Repository URL' }).fill('https://github.com/example/test-project')
      await create.getByLabel(/Access token/).fill('fixture-only')
      const lists = () => state.requests.filter(r => r.method === 'GET' && r.path === '/api/projects').length
      const before = lists()
      await create.getByRole('button', { name: 'Create project' }).click()
      const result = page.getByRole('dialog', { name: 'Project created' })
      await result.getByText(/could not read the project details/).waitFor()
      assert.equal(await page.locator('input[type=password]').count(), 0)
      assert.equal(await result.getByRole('button', { name: 'Create project' }).count(), 0)
      await result.getByRole('button', { name: 'Done' }).click()
      await rail.locator('.project-toggle', { hasText: 'Review project' }).waitFor()
      assert.equal(lists(), before + 1)
      assert.equal(state.bodies.filter(item => item.path === '/api/projects').length, 1)
      assert.deepEqual(state.errors, [])
    })
    await context.close()
  })
  // The Task Ledger above the transcript: one line until opened, then the main goal and the parts by section; its choice is kept.
  const partsOf = (page) => page.locator('.task-ledger-body ol > li')
  const sectionsOf = (page) => page.locator('.task-ledger-body h3').allTextContents()
  const inList = (note) => note.evaluate(element => { const own = element.getBoundingClientRect(), list = element.closest('.task-ledger-body').getBoundingClientRect()
    return own.top >= list.top - 0.5 && own.bottom <= list.bottom + 0.5 })
  const visibleLine = (page) => page.locator('.task-ledger-line').evaluate(line => {
    const box = line.getBoundingClientRect()
    return [...line.children].filter(item => { const own = item.getBoundingClientRect(); return own.top < box.bottom - 1 && own.right <= box.right + 0.5 })
      .map(item => item.textContent.replace(/^, /, ''))
  })
  sections.add(async () => {
    const { context, page, state, emitState, shot } = await open({ navigation: coding, setup: s => {
      addSubagents(s, c1, agentA)
      s.allSubagents[c1].push({ ...listed('finished', 'Config format', 'finished', 20, null), id: uuid(618), conversationId: uuid(628), handle: retired })
      s.taskLedgers[c1] = taskLedger()
    } })
    await emitState(c1, agentA)
    const ledger = page.locator('.task-ledger'), summary = ledger.locator('.task-ledger-toggle'), isOpen = async () => await summary.getAttribute('aria-expanded') === 'true'
    await check('task ledger: one line above the transcript says how much is done and what matters, most urgent first', async () => {
      await summary.waitFor()
      assert.equal(await isOpen(), false)
      assert.match(await summary.textContent(), /^Task Ledger/)
      assert.deepEqual(await visibleLine(page), ['1 of 7 done', '1 needs you', '1 working', '1 not merged', '1 to check', '1 ready'])
      assert.ok((await ledger.boundingBox()).height < 45)
      assert.equal(await ledger.locator('.task-ledger-start').evaluate(element => element.firstElementChild.getBoundingClientRect().top >= element.getBoundingClientRect().bottom - 1), true,
        'without room for its first words the goal does not start at all')
      assert.ok(await page.evaluate(() => document.querySelector('.task-ledger').getBoundingClientRect().bottom <= document.querySelector('.messages').getBoundingClientRect().top))
      await shot('task-ledger-desktop-closed')
    })
    await check('task ledger: opened with the keyboard it shows the goal and each part with its number and its state in words, by section', async () => {
      await summary.focus()
      await page.keyboard.press('Enter')
      const body = page.getByRole('region', { name: 'Task Ledger' })
      await body.getByText(/^Move the config importer to the streaming parser/).waitFor()
      assert.deepEqual(await sectionsOf(page), ['Goal', 'To do 5', 'Needs you 1', 'Done 1', 'Dropped 1'])
      assert.deepEqual(await partsOf(page).evaluateAll(items => items.map(item => [item.value, item.querySelector('.task-ledger-title').textContent.slice(0, 20),
        item.querySelector('.task-ledger-state')?.textContent ?? null])), [[1, 'Test the lexer', 'Needs checking'], [2, 'Audit the parser for', 'Working'],
        [3, 'Switch the importer', 'Waiting for parts 1 and 2'], [4, 'Show the line of a b', 'Not merged'], [6, 'Write the notes for ', 'Ready'],
        [5, 'Decide how large a c', null], [7, 'Write down the confi', null], [8, 'Keep the parse cache', null]])
      assert.equal(await partsOf(page).nth(4).getByText('Done when: They say what changed and what to do').count(), 1)
      assert.equal(await body.getByText(/Harness sent the agent/).count(), 0)
      assert.equal(await inList(body.getByText(/Which limit do you want/)), true, 'opening shows what the user must decide')
      await page.keyboard.press('Tab')
      assert.equal(await page.evaluate(() => document.activeElement.className), 'task-ledger-body', 'the list scrolls with the keyboard')
      await shot('task-ledger-desktop-open')
    })
    await check('task ledger: a follow-up of Harness is said in the ledger and named in the transcript', async () => {
      state.taskLedgers[c1] = taskLedger({ continuations: 2 })
      const run = { ...runOf(uuid(681), c1, 'succeeded', 27), wake: true }
      state.transcripts[c1].runs.push(run)
      state.transcripts[c1].messages.push({ id: uuid(682), conversationId: c1, runId: run.id, runSequence: 0, role: 'user', createdAt: stamp(27),
        content: '[Harness events: 1 ready; oldest ready 2026-12-01T09:00:00Z; assembled 2026-12-01T09:00:01Z]\nEvents can arrive late while the conversation is busy; none is dropped.\n\n'
          + '[Harness task ledger]\nYour turn ended, but these parts can go on and nobody is working on them: notes (ready to start).\n\nHandle relevant events together; do not merely acknowledge them.' })
      await emitState(c1, agentA)
      await ledger.getByText('Harness sent the agent back to work 2 times in a row, of at most 3.', { exact: true }).waitFor()
      const notice = page.locator('article[data-origin="harness"]', { hasText: 'Your turn ended' })
      await notice.waitFor()
      assert.match(await notice.locator('.message-header').textContent(), /Harness\s*·\s*Task Ledger/)
      assert.equal(await notice.getByRole('button', { name: /Edit/ }).count(), 0)
      await page.locator('.task-ledger-body').evaluate(element => { element.scrollTop = 0 })
      await shot('task-ledger-desktop-follow-up')
    })
    await check('task ledger: a handle opens its subagent, whose view has no ledger, and a retired one is found too', async () => {
      await partsOf(page).filter({ hasText: 'Audit the parser' }).getByRole('button', { name: handles.running, exact: true }).click()
      await page.getByRole('region', { name: 'Subagent view' }).waitFor()
      assert.match(await page.getByRole('region', { name: 'Subagent view' }).textContent(), /Parser audit/)
      assert.equal(await ledger.count(), 0)
      await page.getByRole('button', { name: 'Back to Main' }).click()
      await ledger.waitFor()
      assert.equal(await isOpen(), true, 'it is as it was left')
      assert.equal(await ledger.getByRole('button', { name: 'Team messages' }).count(), 0)
      await partsOf(page).filter({ hasText: 'Write down the config' }).getByRole('button', { name: retired, exact: true }).click()
      await page.waitForFunction(() => /Config format/.test(document.querySelector('[aria-label="Subagent view"]')?.textContent ?? ''))
      assert.equal(state.requests.some(item => item.path === `/api/conversations/${c1}/subagents` && item.search === `?subagent=${retired}`), true)
      await page.getByRole('button', { name: 'Back to Main' }).click()
    })
    await check('task ledger: a reload keeps it open; it goes with the ledger, and other conversations have none', async () => {
      await page.reload()
      await emitState(c1, agentA)
      await partsOf(page).first().waitFor()
      await summary.click()
      await page.waitForFunction(() => document.querySelector('.task-ledger-toggle')?.getAttribute('aria-expanded') === 'false')
      await page.reload()
      await emitState(c1, agentA)
      await summary.waitFor()
      assert.equal(await isOpen(), false)
      delete state.taskLedgers[c1]
      await emitState(c1, agentA)
      await ledger.waitFor({ state: 'detached' })
    })
    await check('task ledger: no unexpected requests or page errors', () => assert.deepEqual(state.errors.filter(error => !error.includes(uuid(628))), []))
    await context.close()
  })
  // The main goal is the top of the Task Ledger: its buttons send what /goal does.
  const goalOf = (extra = {}) => ({ text: 'All tests pass and the README explains the new option.\nKeep the old flag working.', status: 'active', reason: null,
    followUps: 3, maximumFollowUps: 50, waiting: false, setAt: stamp(26), ...extra })
  for (const [size, viewport] of [['desktop', { width: 1440, height: 900 }], ['narrow', { width: 320, height: 640 }]]) sections.add(async () => {
    const { context, page, state, emitState, shot, overflow } = await open({ viewport, navigation: coding, setup: s => { s.goals[c1] = goalOf() } })
    await emitState(c1, agentA)
    const ledger = page.locator('.task-ledger'), toggle = ledger.locator('.task-ledger-toggle')
    const main = page.getByRole('region', { name: 'Main goal', exact: true }), sent = () => state.bodies.filter(item => item.path === `/api/conversations/${c1}/commands`)
      .map(item => [item.body.name, item.body.arguments])
    const press = async name => {
      const before = sent().length
      await main.getByRole('button', { name, exact: true }).click()
      await page.waitForFunction(() => !document.querySelector('.ledger-goal-actions button:last-child')?.disabled)
      assert.equal(sent().length, before + 1)
      return sent().at(-1)
    }
    const focused = locator => locator.and(page.locator(':focus')).waitFor()
    await check(`main goal, ${size}: a goal alone is one line that says where it stands; opened, pausing, resuming and stopping are /goal`, async () => {
      await toggle.waitFor()
      assert.match(await toggle.textContent(), /^Task Ledger, Goal active: All tests pass and the README/)
      assert.ok((await ledger.boundingBox()).height < 45)
      await shot(`goal-${size}-closed`)
      await toggle.click()
      await main.getByText('sent on 3 of 50 times').waitFor()
      assert.equal(await main.locator('p').first().innerText(), goalOf().text, 'the whole text with its lines')
      assert.deepEqual(await sectionsOf(page), ['Main goal'])
      assert.deepEqual(await overflow(), { scroll: 0, wide: [] })
      assert.deepEqual(await main.evaluate(element => [...element.querySelectorAll('small, button')].filter(child =>
        child.getBoundingClientRect().left < element.getBoundingClientRect().left || child.getBoundingClientRect().right > element.getBoundingClientRect().right)
        .map(child => child.textContent)), [], 'nothing leaves the panel')
      await shot(`goal-${size}`)
      assert.deepEqual(await press('Pause'), ['goal', 'pause'])
      await focused(main.getByRole('button', { name: 'Edit', exact: true }))
      state.goals[c1] = goalOf({ status: 'blocked', reason: 'Which of the two flags should stay?' })
      await emitState(c1, agentA)
      await main.getByText('Which of the two flags should stay?').waitFor()
      assert.match(await toggle.textContent(), /Goal needs you/)
      assert.deepEqual(await press('Resume'), ['goal', 'resume'])
      await focused(main.getByRole('button', { name: 'Edit', exact: true }))
      await toggle.click()
      assert.match(await toggle.textContent(), /Goal needs you: Which of the two flags should stay\?/, 'closed, it says what the agent needs')
      assert.ok((await ledger.boundingBox()).height < 45)
      await shot(`goal-${size}-blocked-closed`)
      state.goals[c1] = goalOf({ status: 'met', reason: 'The 41 tests pass.' })
      await emitState(c1, agentA)
      await toggle.click()
      await main.getByText('The 41 tests pass.').waitFor()
      assert.equal(await main.getByRole('button', { name: 'Resume' }).count(), 0)
      assert.deepEqual(await overflow(), { scroll: 0, wide: [] })
      assert.deepEqual(await press('Dismiss'), ['goal', 'stop'])
      // The panel goes with a goal that stood alone.
      await focused(page.locator('#message'))
    })
    await check(`main goal, ${size}: it is edited in place, keeps the text while the panel is closed, and Escape leaves the edit and the message draft alone`, async () => {
      state.goals[c1] = goalOf()
      await emitState(c1, agentA)
      await page.locator('#message').fill('a draft')
      const edit = main.getByRole('button', { name: 'Edit', exact: true }), box = main.getByRole('textbox', { name: 'Main goal', exact: true })
      await edit.click()
      assert.equal(await box.inputValue(), goalOf().text)
      await page.keyboard.press('Escape')
      await box.waitFor({ state: 'detached' })
      assert.equal(await edit.evaluate(element => element === document.activeElement), true)
      await edit.click()
      await box.fill('stop')
      assert.equal(await main.getByRole('button', { name: 'Set goal', exact: true }).isDisabled(), true, 'a word of /goal is no goal')
      await box.fill('  All tests pass.  ')
      await toggle.click()
      await box.waitFor({ state: 'detached' })
      await toggle.click()
      assert.equal(await box.inputValue(), '  All tests pass.  ')
      await shot(`goal-${size}-edit`)
      state.commandRefusal = 'The goal could not be set.'
      await main.getByRole('button', { name: 'Set goal', exact: true }).click()
      await page.getByText('The goal could not be set.').waitFor()
      assert.equal(await box.inputValue(), '  All tests pass.  ', 'a refused goal stays in the form')
      state.commandRefusal = null
      await main.getByRole('button', { name: 'Set goal', exact: true }).click()
      await box.waitFor({ state: 'detached' })
      await page.waitForFunction(() => !document.querySelector('.ledger-goal-actions button:last-child')?.disabled)
      assert.deepEqual(sent().at(-1), ['goal', 'All tests pass.'])
      assert.equal(await page.locator('#message').inputValue(), 'a draft')
      delete state.goals[c1]
      await emitState(c1, agentA)
      await ledger.waitFor({ state: 'detached' })
      assert.deepEqual(state.errors, [])
    })
    await context.close()
  })
  // The ledger of an ordinary chat: what the user asked for and has not got yet, and the rules they set.
  const chatLedger = (parts, extra = {}) => ({ revision: 3, kind: 'chat', goal: null, updatedAt: stamp(26), continuations: 0, maximumContinuations: 3, earlier: 0, earlierDone: 0, parts, ...extra })
  const requests = ['Book the hotel in Porto, two nights from Friday', 'Compare three train passes for the coast', 'Write the packing list once the weather is known']
  const asked = Array.from({ length: 12 }, (_, index) => ({ id: uuid(700 + index), conversationId: plain, runId: null, runSequence: null, role: index % 2 ? 'assistant' : 'user', createdAt: stamp(index),
    content: index === 0 ? 'Book the hotel in Porto, two nights from Friday, near the river and with breakfast.' : `Message ${index + 1} of the chat. ${'More about the trip. '.repeat(30)}` }))
  const tripLedger = (extra = {}) => chatLedger([
    ledgerPart('no-nuts', 'No nuts in any recipe', 'rule', { messages: [asked[2].id] }),
    ...requests.map((title, index) => ledgerPart(`trip-${index}`, title, 'open', { messages: index === 0 ? [asked[0].id] : index === 1 ? [asked[2].id, asked[4].id] : [] })),
    ledgerPart('refund', 'Ask for the refund once the order number is there', 'blocked', { messages: [asked[6].id] }),
    ledgerPart('euros', 'Give every price in euros', 'rule'), ledgerPart('visa', 'Check whether a visa is needed', 'done'),
    ledgerPart('museum', 'Buy museum tickets', 'dropped')], extra)
  // 60 open requests; titles of up to 300 characters, one a single word that never breaks by itself.
  const longChat = () => chatLedger([
    ...Array.from({ length: 60 }, (_, index) => ledgerPart(`request-${index + 1}`, index === 5 ? 'x'.repeat(300)
      : index % 9 === 4 ? `Request ${index + 1}: ${'compare the offers, note what each one leaves out, and '.repeat(6)}`.slice(0, 299).trim() : `Request ${index + 1}: plan day ${index + 1} of the tour`, 'open', { messages: [asked[2].id] })),
    ...Array.from({ length: 5 }, (_, index) => ledgerPart(`rule-${index + 1}`, `Rule ${index + 1}: no more than ${index + 2} changes of train a day`, 'rule')),
    ...Array.from({ length: 12 }, (_, index) => ledgerPart(`closed-${index + 1}`, `Finished ${index + 1}`, 'done'))], { earlier: 7, earlierDone: 5 })
  const trip = { view: 'chat', agentId: agentA, conversationId: plain, settingsSection: 'connections', settingsRegistry: 'providers' }
  const withTrip = s => { s.transcripts[plain] = { messages: asked, runs: [], toolExecutions: [] } }
  sections.add(async () => {
    const { context, page, state, emitState, shot } = await open({ navigation: trip, setup: withTrip })
    const ledger = page.locator('.task-ledger'), toggle = ledger.locator('.task-ledger-toggle'), section = name => page.getByRole('region', { name: new RegExp(`^${name} \\d+$`) })
    const titles = name => section(name).locator('.task-ledger-title').allTextContents()
    await page.locator('#messages-title', { hasText: 'Plain chat' }).waitFor()
    await emitState(plain, agentA)
    await check('chat ledger: nothing on it, no panel, and its code is not loaded', async () => {
      await page.locator('.messages').getByText('Message 12 of the chat.').waitFor()
      assert.equal(await ledger.count(), 0)
      state.taskLedgers[plain] = chatLedger([])
      await emitState(plain, agentA)
      assert.equal(await ledger.count(), 0)
      assert.equal(await page.evaluate(() => performance.getEntriesByType('resource').some(entry => entry.name.includes('TaskLedgerBody'))), false)
      await shot('chat-ledger-none')
    })
    await check('chat ledger: closed it counts what is to do, what waits and the rules; opened it lists them by section', async () => {
      state.taskLedgers[plain] = tripLedger()
      await emitState(plain, agentA)
      await toggle.waitFor()
      assert.deepEqual(await visibleLine(page), ['3 to do', '1 waiting', '2 rules'])
      assert.ok((await ledger.boundingBox()).height < 45)
      await shot('chat-ledger-closed')
      await toggle.focus()
      await page.keyboard.press('Enter')
      await section('To do').waitFor()
      assert.deepEqual(await sectionsOf(page), ['To do 3', 'Waiting 1', 'Rules 2', 'Done 1', 'Dropped 1'])
      assert.deepEqual(await titles('To do'), requests)
      assert.deepEqual(await titles('Rules'), ['No nuts in any recipe', 'Give every price in euros'])
      await ledger.getByText(/^Last changed by the agent: /).waitFor()
      assert.equal(await toggle.evaluate(element => document.getElementById(element.getAttribute('aria-controls'))?.getAttribute('role')), 'region')
      await shot('chat-ledger-open')
    })
    await check('chat ledger: Show message goes to the message an entry comes from, and the panel stays', async () => {
      assert.equal(await section('To do').getByRole('button', { name: /^Show message.*packing list/ }).count(), 0, 'an entry without a message offers none')
      await section('To do').getByRole('button', { name: `Show message: ${requests[0]}`, exact: true }).click()
      const row = page.locator('[data-found]', { hasText: 'near the river and with breakfast' })
      await row.waitFor()
      assert.equal(await row.evaluate(element => element === document.activeElement), true)
      assert.equal(await toggle.getAttribute('aria-expanded'), 'true')
      await shot('chat-ledger-show-message')
      await section('To do').getByRole('button', { name: `Show message 2 of 2: ${requests[1]}`, exact: true }).click()
      await page.locator('[data-found]', { hasText: 'Message 5 of the chat.' }).waitFor()
    })
    await check('chat ledger: Correct starts a message about the entry after what is already written, and sends nothing', async () => {
      const box = page.locator('#message')
      await box.fill('Thank you.')
      await section('Waiting').getByRole('button', { name: /^Correct: Ask for the refund/ }).click()
      const text = 'Thank you.\n\nAbout the task ledger, "Ask for the refund once the order number is there": '
      await page.waitForFunction(value => document.querySelector('#message').value === value, text)
      assert.deepEqual(await box.evaluate(element => [element === document.activeElement, element.selectionStart]), [true, text.length], 'the cursor is at its end')
      await page.keyboard.type('the number is in my mail.')
      assert.equal(await box.inputValue(), `${text}the number is in my mail.`)
      assert.equal(state.bodies.some(item => /turns|queue/.test(item.path)), false)
      await box.fill('')
    })
    await check('chat ledger: with a main goal it is one panel, the goal first', async () => {
      state.goals[plain] = goalOf({ text: 'Plan the trip to Porto and the coast, with every booking done.', followUps: 0 })
      await emitState(plain, agentA)
      await page.getByRole('region', { name: 'Main goal', exact: true }).waitFor()
      assert.deepEqual(await sectionsOf(page), ['Main goal', 'To do 3', 'Waiting 1', 'Rules 2', 'Done 1', 'Dropped 1'])
      await shot('chat-ledger-goal-open')
      await page.getByRole('button', { name: 'Stop goal', exact: true }).click()
      await toggle.and(page.locator(':focus')).waitFor()
      await toggle.click()
      assert.match(await toggle.textContent(), /^Task Ledger, Goal active: Plan the trip to Porto.*, 3 to do, 1 waiting, 2 rules$/)
      assert.deepEqual(await visibleLine(page), ['3 to do', '1 waiting', '2 rules'])
      await shot('chat-ledger-goal-closed')
      assert.equal(await ledger.count(), 1)
      delete state.goals[plain]
    })
    await check('chat ledger: Clear context says that it empties the ledger', async () => {
      await page.getByRole('button', { name: 'Clear context', exact: true }).click()
      await page.getByRole('status').filter({ hasText: 'The Task Ledger is emptied.' }).waitFor()
      await page.getByRole('button', { name: 'Cancel', exact: true }).click()
    })
    await check('chat ledger: everything closed still says so and shows it; a ledger of rules only names them', async () => {
      state.taskLedgers[plain] = chatLedger([ledgerPart('visa', 'Check whether a visa is needed', 'done')])
      await emitState(plain, agentA)
      await page.waitForFunction(() => document.querySelector('.task-ledger-line')?.textContent === ', nothing to do')
      assert.doesNotMatch(await page.getByRole('button', { name: 'Clear context', exact: true }).getAttribute('title'), /Task Ledger/, 'nothing that matters is lost')
      state.taskLedgers[plain] = chatLedger([ledgerPart('euros', 'Give every price in euros', 'rule')])
      await emitState(plain, agentA)
      await page.waitForFunction(() => document.querySelector('.task-ledger-line')?.textContent === ', 1 rule')
      await shot('chat-ledger-rules-closed')
      await toggle.click()
      assert.deepEqual(await sectionsOf(page), ['Rules 1'])
      await shot('chat-ledger-rules-open')
    })
    await check('chat ledger: no unexpected requests or page errors', () => assert.deepEqual(state.errors, []))
    await context.close()
  })
  for (const theme of ['dark', 'light']) for (const [size, viewport] of [['phone', { width: 390, height: 844 }], ['narrow', { width: 320, height: 640 }],
    ['desktop', { width: 1440, height: 900 }]]) sections.add(async () => {
    const { context, page, state, emitState, shot, overflow } = await open({ viewport, theme, navigation: trip, setup: s => { withTrip(s); s.taskLedgers[plain] = tripLedger(); s.goals[plain] = goalOf() } })
    const toggle = page.locator('.task-ledger-toggle'), body = page.getByRole('region', { name: 'Task Ledger' })
    await page.locator('#messages-title', { hasText: 'Plain chat' }).waitFor()
    await emitState(plain, agentA)
    await check(`chat ledger ${size} ${theme}: 3 and 60 open requests, rules, a goal and long words fit, and all 60 are there`, async () => {
      await toggle.waitFor()
      assert.equal((await visibleLine(page)).includes('1 waiting'), true, 'what waits is never cut off')
      assert.ok((await page.locator('.task-ledger').boundingBox()).height < 45)
      await shot(`chat-ledger-${size}-${theme}-closed`)
      await toggle.click()
      await body.getByText(requests[0]).waitFor()
      assert.deepEqual(await overflow(), { scroll: 0, wide: [] })
      await shot(`chat-ledger-${size}-${theme}-open`)
      await toggle.click()
      delete state.goals[plain]
      state.taskLedgers[plain] = longChat()
      await emitState(plain, agentA)
      await page.waitForFunction(() => document.querySelector('.task-ledger-line')?.textContent === ', 60 to do, 5 rules')
      await toggle.click()
      await body.getByText('Request 1: plan day 1 of the tour').waitFor()
      assert.equal(await body.locator('li[data-state="open"]').count(), 60)
      assert.equal(await body.evaluate(element => element.scrollTop), 0)
      assert.deepEqual(await overflow(), { scroll: 0, wide: [] })
      assert.ok(await body.evaluate(element => element.scrollWidth - element.clientWidth) <= 0, 'the list does not scroll sideways')
      const height = await page.locator('.task-ledger').evaluate(element => element.getBoundingClientRect().height)
      assert.ok(height >= 190 && height <= viewport.height / 2 + 40, `the open ledger is ${height}px high`)
      assert.ok((await page.locator('.messages').boundingBox()).height >= 79, 'the messages keep a strip')
      await shot(`chat-ledger-${size}-${theme}-long`)
      assert.equal(await body.locator('li[data-state="done"]').count(), 10)
      await body.getByRole('button', { name: 'Show all 12' }).click()
      assert.equal(await body.locator('li[data-state="done"]').count(), 12)
      await body.getByText(/7 more were done or dropped earlier\./).scrollIntoViewIfNeeded()
      await shot(`chat-ledger-${size}-${theme}-long-end`)
    })
    if (size !== 'desktop') await check(`chat ledger ${size} ${theme}: what Show message and Correct lead to is not covered by the panel`, async () => {
      await body.getByRole('button', { name: 'Correct: Request 1: plan day 1 of the tour' }).click()
      await body.waitFor({ state: 'detached' })
      assert.equal(await page.evaluate(() => document.activeElement.id), 'message')
      await toggle.click()
      await body.getByRole('button', { name: 'Show message: Request 1: plan day 1 of the tour' }).click()
      await page.locator('[data-found]', { hasText: 'Message 3 of the chat.' }).waitFor()
      assert.equal(await body.count(), 0)
      await shot(`chat-ledger-${size}-${theme}-show-message`)
    })
    await check(`chat ledger ${size} ${theme}: no unexpected requests or page errors`, () => assert.deepEqual(state.errors, []))
    await context.close()
  })
  for (const theme of ['dark', 'light']) for (const [size, viewport] of [['phone', { width: 390, height: 844 }], ['narrow', { width: 320, height: 640 }],
    ['desktop', { width: 1440, height: 900 }]]) sections.add(async () => {
    const { context, page, state, emitState, shot, overflow } = await open({ viewport, theme, navigation: coding, setup: s => {
      addSubagents(s, c1, agentA)
      s.taskLedgers[c1] = taskLedger()
    } })
    await emitState(c1, agentA)
    const summary = page.locator('.task-ledger-toggle')
    await check(`task ledger ${size} ${theme}: fits its width with every state, and with 40 parts and long titles`, async () => {
      await summary.waitFor()
      const line = await visibleLine(page)
      assert.deepEqual(line.slice(0, 2), ['1 of 7 done', '1 needs you'], 'what the user must decide is never cut off')
      assert.deepEqual(await overflow(), { scroll: 0, wide: [] })
      await shot(`task-ledger-${size}-${theme}-closed`)
      const column = await page.locator('.workspace-content').evaluate(element => {
        element.scrollTop = element.scrollHeight
        const cut = element.querySelector('.subagent-list').getBoundingClientRect().bottom - element.getBoundingClientRect().bottom
        element.scrollTop = 0
        return { cut, scrolls: getComputedStyle(element).overflowY, transcript: element.querySelector('.messages').getBoundingClientRect().height }
      })
      assert.ok(column.transcript >= 80 && column.scrolls === 'auto' && column.cut <= 0, `the transcript keeps a strip and the subagents can be reached: ${JSON.stringify(column)}`)
      await summary.click()
      await partsOf(page).first().waitFor()
      assert.deepEqual(await overflow(), { scroll: 0, wide: [] })
      assert.equal(await page.evaluate(() => document.documentElement.dataset.theme), theme)
      const height = await page.locator('.task-ledger').evaluate(element => element.getBoundingClientRect().height)
      assert.ok(height >= 190 && height <= viewport.height / 2 + 40, `the open ledger is ${height}px high`)
      await shot(`task-ledger-${size}-${theme}-open`)
      await page.locator('.task-ledger-body').evaluate(element => { element.scrollTop = 0 })
      await shot(`task-ledger-${size}-${theme}-open-top`)
      await summary.click()
      state.taskLedgers[c1] = longLedger()
      await emitState(c1, agentA)
      await page.waitForFunction(() => /14 of 40 done/.test(document.querySelector('.task-ledger-line')?.textContent))
      await shot(`task-ledger-${size}-${theme}-long-closed`)
      await summary.click()
      await page.getByRole('button', { name: 'Show all 14' }).waitFor()
      assert.equal(await partsOf(page).count(), 36, 'the last ten of 14 finished parts')
      const note = page.getByText(/needs a paid licence key/)
      await page.waitForFunction(() => document.querySelector('.task-ledger-body').scrollTop > 0)
      assert.equal(await inList(note), true)
      assert.deepEqual(await overflow(), { scroll: 0, wide: [] })
      const sideways = await page.locator('.task-ledger-body').evaluate(element => element.scrollWidth - element.clientWidth)
      assert.ok(sideways <= 0, `the list scrolls sideways by ${sideways}px`)
      await shot(`task-ledger-${size}-${theme}-long-open`)
    })
    await check(`task ledger ${size} ${theme}: no unexpected requests or page errors`, () => assert.deepEqual(state.errors, []))
    await context.close()
  })
  // A chat that turned into a project of its own: it moves with the files that belong to it.
  for (const width of [null, 390]) sections.add(async () => {
    const name = width ? `phone ${width}px` : 'desktop'
    const { context, page, state, emitState, shot } = await open({ navigation: coding, ...(width ? { viewport: { width, height: 844 } } : {}), setup: state => {
      state.agentConversations[agentB].push(conversation(uuid(77), agentB, 'Review notes'))
      state.projectSources = { refusal: 'This conversation is still working: it has an active or queued turn.', truncated: false, entries: [
        { path: 'projects/site', kind: 'directory', changedFiles: 12, mentioned: true, otherConversations: 0, suggested: true },
        { path: 'deploy.py', kind: 'file', changedFiles: 0, mentioned: true, otherConversations: 0, suggested: true },
        { path: 'projects', kind: 'directory', changedFiles: 0, mentioned: false, otherConversations: 3, suggested: false },
        { path: 'notes.md', kind: 'file', changedFiles: 0, mentioned: false, otherConversations: 1, suggested: false }] }
    } })
    if (width) await page.getByRole('button', { name: 'Conversations', exact: true }).click()
    const rail = page.locator('.conversation-rail'), dialog = page.getByRole('dialog', { name: 'New project' })
    const file = path => dialog.locator('.workspace-files li').getByRole('checkbox', { name: path })
    const root = dialog.getByRole('checkbox', { name: /the project’s root folder/ })
    const create = dialog.getByRole('button', { name: 'Create project and move conversation' })
    await check(`${name}: a chat's files are proposed once it can move, and the project takes its name`, async () => {
      await rail.getByRole('button', { name: /New project/ }).click()
      await dialog.getByText('One conversation of a chat agent').click()
      const choice = dialog.getByRole('combobox', { name: 'Conversation', exact: true })
      // Coding conversations already have a project.
      await choice.locator('option', { hasText: 'Plain chat' }).waitFor({ state: 'attached' })
      assert.deepEqual(await choice.locator('option').allTextContents(), ['Choose a conversation', 'Plain chat'])
      await choice.selectOption(plain)
      await dialog.getByText('This conversation is still working').waitFor()
      const projectName = dialog.getByLabel('Name')
      assert.equal(await projectName.inputValue(), 'Plain chat')
      // Another agent's conversation renames it; the name must not stay that of one that does not move.
      const agent = dialog.getByRole('combobox', { name: 'Agent', exact: true })
      await agent.selectOption(agentB)
      assert.equal(await projectName.inputValue(), '')
      await choice.locator('option', { hasText: 'Review notes' }).waitFor({ state: 'attached' })
      await choice.selectOption(uuid(77))
      assert.equal(await projectName.inputValue(), 'Review notes')
      await agent.selectOption(agentA)
      await choice.locator('option', { hasText: 'Plain chat' }).waitFor({ state: 'attached' })
      await choice.selectOption(plain)
      await dialog.getByText('This conversation is still working').waitFor()
      assert.equal(await projectName.inputValue(), 'Plain chat')
      await create.click()
      await dialog.locator('.app-dialog-footer, .app-dialog-body').getByText('This conversation is still working').first().waitFor()
      assert.equal(state.bodies.some(item => item.path === '/api/projects'), false, 'nothing is created while it works')
      state.projectSources.refusal = null
      const lists = () => state.requests.filter(item => item.path === '/api/conversations').length, listed = lists()
      // The refused press gives its focus back a frame later (focusRestore.ts); the next one starts after that.
      await page.evaluate(() => new Promise(resolve => requestAnimationFrame(() => setTimeout(resolve, 0))))
      await dialog.getByRole('button', { name: 'Check again' }).press('Enter')
      await file('projects/site/').waitFor()
      // The pressed button is gone: focus stays beside it.
      await choice.and(page.locator(':focus')).waitFor()
      assert.equal(lists(), listed, 'the list of conversations is not read again')
      assert.deepEqual([await file('projects/site/').isChecked(), await file('deploy.py').isChecked()], [true, true])
      await dialog.getByText('12 files changed here').waitFor()
      assert.equal(await root.count(), 0, 'two entries have no common root')
      await dialog.getByText('Other files in the workspace (2)').click()
      assert.equal(await file('notes.md').isChecked(), false)
      await dialog.getByText('Changed by 3 other conversations').waitFor()
      await dialog.locator('.workspace-files').scrollIntoViewIfNeeded()
      await shot(`${name.replace(' ', '-')}-new-project-from-chat`)
      assert.deepEqual(await page.evaluate(() => { const body = document.querySelector('dialog .app-dialog-body'); return [body.scrollWidth - body.clientWidth, document.documentElement.scrollWidth - innerWidth] }), [0, 0])
    })
    await check(`${name}: other paths can be added, and one folder alone can become the project's root`, async () => {
      const typed = dialog.getByRole('textbox', { name: 'Another file or folder' })
      await typed.fill('../outside')
      await typed.press('Enter')
      await dialog.getByText('without “..”').waitFor()
      await typed.fill('docs/plan.md')
      await typed.press('Enter')
      await dialog.getByText('Added by you').waitFor()
      assert.equal(await file('docs/plan.md').isChecked(), true)
      // One of the other files moves up to the chosen ones, out of a list that may be closed.
      await typed.fill('notes.md')
      await typed.press('Enter')
      await dialog.locator('.workspace-files > ul').getByText('notes.md').waitFor()
      assert.deepEqual([await file('notes.md').count(), await file('notes.md').isChecked()], [1, true])
      await file('notes.md').uncheck()
      assert.equal(state.bodies.some(item => item.path === '/api/projects'), false, 'Enter adds the path and does not submit')
      await file('deploy.py').uncheck()
      await file('projects/site/').uncheck()
      // A typed path may be a file, so it becomes the root only by choice.
      await dialog.getByText('Make docs/plan.md/ the project’s root folder').waitFor()
      assert.equal(await root.isChecked(), false)
      await file('docs/plan.md').uncheck()
      assert.equal(await root.count(), 0)
      await file('projects/site/').check()
      await root.waitFor()
      assert.equal(await root.isChecked(), true)
      if (!width) { await root.uncheck(); await file('deploy.py').check() }
    })
    await check(`${name}: the conversation opens in its project`, async () => {
      await create.click()
      await dialog.waitFor({ state: 'detached' })
      assert.deepEqual(state.bodies.find(item => item.path === '/api/projects').body, { name: 'Plain chat', defaultBranch: 'main', defaultAgentId: agentA,
        import: width ? { conversationId: plain, path: 'projects/site' } : { conversationId: plain, paths: ['projects/site', 'deploy.py'] } })
      await page.locator('#messages-title', { hasText: 'Plain chat' }).waitFor()
      await emitState(plain, agentA)
      await page.locator('.coding-bar').getByText('harness/plain-chat-1000').waitFor()
      if (width) await page.getByRole('button', { name: 'Conversations', exact: true }).click()
      await rail.getByText(/Project “Plain chat” created: moved “Plain chat”, copied 128 files/).waitFor()
      await rail.locator('.coding-row[aria-current="true"]', { hasText: 'Plain chat' }).waitFor()
    })
    await check(`${name}: no unexpected requests or page errors`, () => assert.deepEqual(state.errors, []))
    await context.close()
  })
  // The header is one row in every pane, so that the messages get the height, and keeps the number of subagents, which can
  // change while the agent works, and room for the title.
  for (const [kind, id] of [['coding', c1], ['chat', plain]]) sections.add(async () => {
    const { context, page, state, emitState } = await open({ viewport: { width: 1920, height: 1000 }, navigation: { ...coding, conversationId: id } })
    const device = { id: uuid(960), kind: 'device', label: 'Workshop laptop', state: 'active', online: true, agentStopped: false, updating: false, removed: false,
      lastSeenAt: null, platform: 'windows', capabilities: ['exec'], desktop: null }
    const harness = { ...device, id: null, kind: 'harness', label: 'Harness', platform: null, capabilities: [] }
    await page.route(`**/api/conversations/${id}/node-selection`, route => route.fulfill({ json: { conversationId: id, source: kind === 'chat' ? 'web' : 'coding',
      editable: true, reason: null, hidden: false, scope: kind === 'chat' ? 'any_device' : 'project', nodeId: device.id, node: device, options: [harness, device] } }))
    await page.reload()
    const inspector = page.locator('.jobs-inspector').first(), subagents = page.locator('#conversation-subagents'), stop = page.locator('.run-button')
    for (const work of [false, true]) await check(`the header of a ${kind} conversation is one row at every width, ${work ? 'at work' : 'idle'}, with its title and the number of subagents`, async () => {
      if (work) (state.transcripts[id] ??= { messages: [], runs: [], tools: [] }).runs.push({ ...runOf(uuid(650), id, 'running', 30), createdAt: new Date(Date.now() - 754_000).toISOString() })
      await emitState(id, agentA)
      if (work) await stop.waitFor()
      await page.locator('#conversation-node').waitFor({ state: 'attached' })
      for (const beside of [false, true]) {
        await page.setViewportSize({ width: 1920, height: 1000 })
        if (await inspector.evaluate(element => element.classList.contains('open')) !== beside) await inspector.locator('.jobs-inspector-toggle').click()
        for (const width of [1280, 1366, 1440, 1600, 1920, 2560]) {
          await page.setViewportSize({ width, height: 1000 })
          const size = `${width} px${beside ? ' beside the inspector' : ''}`
          const header = await page.locator('[data-view="chat"] .workspace-content > .workspace-header').evaluate(element => {
            const boxes = [...element.querySelectorAll('.conversation-title-with-timer > span:first-child, button, select')].map(item => item.getBoundingClientRect()).filter(box => box.width > 1)
            const outer = element.getBoundingClientRect(), title = element.querySelector('.conversation-title-with-timer > span:first-child')
            return { height: outer.height, title: Math.min(1, title.clientWidth / title.scrollWidth), titleWidth: title.clientWidth,
              overlaps: boxes.some((a, index) => a.right > outer.right + 1 || boxes.slice(index + 1).some(b => a.left < b.right - 1 && b.left < a.right - 1 && a.top < b.bottom - 1 && b.top < a.bottom - 1)) }
          })
          assert.ok(header.height <= 49 && !header.overlaps && (header.title === 1 || header.titleWidth >= 64), `${size}: ${JSON.stringify(header)}`)
          assert.deepEqual([await subagents.isVisible(), await subagents.isEnabled()], [true, true], size)
        }
      }
    })
    await check(`no unexpected requests or page errors (header of a ${kind} conversation)`, () => assert.deepEqual(state.errors, []))
    await context.close()
  })
  // The user's goal and a lead's parts are one line above the messages, also on a phone.
  sections.add(async () => {
    for (const viewport of [{ width: 1366, height: 768 }, { width: 390, height: 844 }]) {
      const { context, page, emitState, shot } = await open({ viewport, navigation: coding, setup: s => { s.goals[c1] = goalOf(); s.taskLedgers[c1] = taskLedger({ goal: null,
        parts: [ledgerPart('no-force', 'Never force a push', 'rule'), ...taskLedger().parts] }) } })
      await page.locator('#messages-title', { hasText: 'Add the coding UI' }).waitFor()
      await emitState(c1, agentA)
      await check(`the main goal and a lead's parts share one line above the messages at ${viewport.width} px`, async () => {
        const ledger = page.locator('.task-ledger')
        await ledger.waitFor(); await page.locator('.branch-chip').waitFor()
        assert.ok((await ledger.boundingBox()).height <= 44)
        assert.match(await ledger.textContent(), /Goal active/)
        assert.equal((await visibleLine(page)).includes('1 needs you'), true)
        await shot(`lead-goal-${viewport.width}-closed`)
        await ledger.getByRole('button', { name: /^Task Ledger/ }).click()
        await partsOf(page).first().waitFor()
        assert.deepEqual(await sectionsOf(page), ['Main goal', 'To do 5', 'Needs you 1', 'Rules 1', 'Done 1', 'Dropped 1'])
        await page.locator('.task-ledger-body').evaluate(element => { element.scrollTop = 0 })
        await shot(`lead-goal-${viewport.width}-open`)
      })
      await context.close()
    }
  })
  sections.add(async () => {
    const { context, page, state } = await open({ navigation: coding, setup: state => { state.projectSources = { entries: [] } } })
    await check('a chat that became a project after the user went elsewhere does not take the page back', async () => {
      const rail = page.locator('.conversation-rail'), dialog = page.getByRole('dialog', { name: 'New project' }), response = Promise.withResolvers()
      await page.route('**/api/projects', async route => { if (route.request().method() === 'POST') await response.promise; return route.fallback() })
      await page.locator('#messages-title', { hasText: 'Add the coding UI' }).waitFor()
      await rail.getByRole('button', { name: /New project/ }).click()
      await dialog.getByText('One conversation of a chat agent').click()
      const choice = dialog.getByRole('combobox', { name: 'Conversation', exact: true })
      await choice.locator('option', { hasText: 'Plain chat' }).waitFor({ state: 'attached' })
      await choice.selectOption(plain)
      await dialog.getByText('The agent’s workspace has no project files.').waitFor()
      try {
        const posted = page.waitForRequest(request => request.url().endsWith('/api/projects') && request.method() === 'POST')
        await dialog.getByRole('button', { name: 'Create project and move conversation' }).click()
        await posted
        await page.evaluate(() => { location.hash = '#/help' })
        await page.getByRole('dialog', { name: 'Discard unsaved changes?' }).getByRole('button', { name: 'Discard', exact: true }).click()
        await page.locator('#help-content-title').waitFor()
        await page.getByRole('banner').getByRole('button', { name: 'Chat', exact: true }).click()
        await rail.getByRole('button', { name: /New project/ }).waitFor()
      } finally { response.resolve() }
      // Its project and notice still arrive.
      await rail.getByText(/Project “Plain chat” created: moved “Plain chat”/).waitFor()
      await rail.locator('.project-toggle', { hasText: 'Plain chat' }).waitFor()
      await page.waitForTimeout(300)
      assert.match(await page.locator('#messages-title').innerText(), /Add the coding UI/)
      assert.deepEqual(state.errors, [])
    })
    await context.close()
  })
  await sections.settle()
} catch (error) {
  failures.push({ name: 'harness', error: error.stack ?? String(error) })
} finally {
  await sections.settle().catch(() => {})
  await Promise.allSettled([browser?.close(), server?.close()])
}
console.log(JSON.stringify({ checks, failures, node: process.version, chromium: browser?.version(),
  scope: 'Real App (vite dev, StrictMode) with an isolated coding API fixture; not a test of the server or of GitHub.' }, null, 2))
if (failures.length) process.exitCode = 1
