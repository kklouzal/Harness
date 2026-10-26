// Coding mode of the Chat page in isolated Chromium: the real App (vite dev server, StrictMode)
// against a stateful localhost-only HTTP/EventSource fixture of the coding API (projects,
// conversations, coding state, mode, checkpoints, diffs, rewinds, files, storage, upstream and
// pull requests). Never contacts a live service; every external request fails the run.
// Run: npm --prefix web run test:coding. HARNESS_CODING_SCREENSHOTS=<dir> also saves key states.
import assert from 'node:assert/strict'
import fs from 'node:fs/promises'
import { createRequire } from 'node:module'
import { fileURLToPath } from 'node:url'
import { WORKSPACE_NAVIGATION_KEY } from '../web/src/workspaceNavigation.ts'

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
const plain = uuid(11), c1 = uuid(31), c2 = uuid(32), c3 = uuid(33), created = uuid(34)
const p1 = uuid(21), p2 = uuid(22), p3 = uuid(23)
const runA = uuid(41), runB = uuid(42), runQ = uuid(43), job = uuid(51), questionTool = uuid(61), questionMessage = uuid(802)
const providerId = uuid(62)
const checks = [], failures = []
let server, browser

const project = (id, name, overrides = {}) => ({ id, name, defaultBranch: 'main', defaultAgentId: agentA, defaultProviderId: null,
  defaultModel: null, storageKind: 'local', state: 'ready', mainCommit: sha('a'), softQuotaBytes: 10 * 1024 ** 3,
  language: { packs: null, formatOnEdit: null }, revision: 1, createdAt: stamp(0), updatedAt: stamp(0), ...overrides })
const languagePack = (id, language, installed) => ({ id, language, version: '2026.10.26', summary: `${language} diagnostics.`,
  fileTypes: ['*.py'], features: { diagnostics: true, navigation: true, formatter: null, linters: [] }, requires: [], downloadBytes: 1_000,
  components: [{ id: `${id}-server`, name: id, version: '1', licence: 'MIT', licenceUrl: 'https://example.invalid/licence',
    sourceUrl: `https://example.invalid/${id}.tgz`, bytes: 1_000, sha256: 'a'.repeat(64) }], defaultIgnores: [], notes: '', installed,
  operation: null, lastError: null })
const branch = (conversationId, projectId, agentId, title, slug, overrides = {}) => ({ conversationId, projectId, agentId, title,
  branchName: `harness/${slug}`, baseCommit: sha('a'), forkedFromCheckpointId: null, status: 'active',
  worktree: { state: 'present', error: null }, mode: 'build', modeRevision: 1, syncOperation: null, lastActivityAt: stamp(5),
  createdAt: stamp(1), ...overrides })
const checkpoint = (sequence, kind, runId, label, minutes, files = 1, insertions = 4, deletions = 1) => ({ id: uuid(100 + sequence),
  sequence, kind, runId, runSequence: runId ? sequence : null, label, commit: sha(String(sequence % 10)), filesChanged: files, insertions,
  deletions, omittedFiles: [], available: true, createdAt: stamp(minutes) })
const conversation = (id, agentId, title) => ({ id, ownerUserId: 'fixture-user', agentId, title, providerId: 'provider-a',
  providerName: 'Fixture provider', selectedModel: 'fixture-model', reasoningEffort: null })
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
    agentConversations: { [agentA]: [conversation(plain, agentA, 'Plain chat'), conversation(c1, agentA, 'Add the coding UI'),
      conversation(c3, agentA, 'Old spike')], [agentB]: [conversation(c2, agentB, 'Explore the parser')] },
    projects: [project(p1, 'Harness web', { revision: 3 }), project(p2, 'Scratch')],
    projectConversations: {
      [p1]: [branch(c1, p1, agentA, 'Add the coding UI', 'add-the-coding-ui-1000'),
        branch(c2, p1, agentB, 'Explore the parser', 'explore-the-parser-1000', { mode: 'plan', modeRevision: 2 }),
        branch(c3, p1, agentA, 'Old spike', 'old-spike-1000', { status: 'merged' })],
      [p2]: [], [p3]: [],
    },
    upstreams: { [p1]: { configured: true, url: 'https://github.com/example/harness-web', repositoryOwner: 'example', repositoryName: 'harness-web',
      defaultBranch: 'main', branchPrefix: null, autoUpdatePullRequests: true, fetchIntervalSeconds: 900, credentialConfigured: true,
      credentialUsable: true, credentialUpdatedAt: stamp(0), credentialExpiresAt: '2027-01-31T00:00:00Z', revision: 2,
      lastFetch: { at: stamp(3), status: 'up_to_date', error: null, upstreamCommit: sha('a'), localCommit: sha('a'), nextAt: stamp(18) } } },
    pullRequests: {},
    modes: { [c1]: { mode: 'build', revision: 1 } },
    checkpoints: { [c1]: [checkpoint(6, 'turn', runB, 'Coder: Wire the inspector panes', 30, 3, 40, 6),
      checkpoint(5, 'snapshot', runB, null, 28, 2, 31, 4), checkpoint(4, 'turn', runA, 'Coder: Add the coding rail', 20, 2, 18, 2),
      checkpoint(3, 'snapshot', runA, null, 18), checkpoint(2, 'snapshot', runA, null, 15), checkpoint(1, 'base', null, null, 1, 0, 0, 0)] },
    // Branch details the list reports per row (GET /api/projects/{id}/conversations); merged branches are archived.
    counts: { [c1]: { ahead: 3, behind: 1 }, [c2]: { ahead: 0, behind: 2 } },
    rewinds: {},
    buildRequests: {},
    transcripts: {},
    pendingQuestions: [],
    terminals: {},
    bodies: [],
  }
}

const listRow = (state, item) => ({ ...item, ahead: state.counts[item.conversationId]?.ahead ?? null,
  behind: state.counts[item.conversationId]?.behind ?? null,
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
    question: { id: questionTool.replaceAll('-', ''), prompt: 'The plan is ready in .harness/plans. Switch to Build mode so I can make the change?',
      allowMultiple: false, allowCustomResponse: true, choices: [{ id: '1', label: 'Switch to Build', description: null },
        { id: '2', label: 'Keep planning', description: null }] } }
  state.transcripts[conversationId] = {
    messages: [{ id: uuid(801), conversationId, runId: runQ, runSequence: 0, role: 'user', content: 'Plan the parser change.', createdAt: stamp(10) },
      { id: questionMessage, conversationId, runId: runQ, runSequence: 2, role: 'assistant', content: tool.question.prompt, createdAt: stamp(12) }],
    runs: [run], toolExecutions: [tool] }
  state.buildRequests[conversationId] = questionTool
  state.pendingQuestions = [{ conversationId, agentId, runId: runQ, executionId: questionTool, conversationTitle: 'Explore the parser',
    agentName: 'Reviewer', createdAt: stamp(12), reminderDueAt: stamp(27) }]
}

// Project terminals of the fixture: GET/POST .../terminals views (CodingTerminalView).
const terminalView = (terminal) => ({ id: terminal.id, mode: terminal.mode, readOnly: terminal.mode === 'plan', state: 'open', createdAt: terminal.createdAt,
  cleanupError: null, session: { sessionId: terminal.sessionId, status: 'running', exitCode: null, outputBytes: 0, rows: terminal.rows,
    columns: terminal.columns, startedAt: terminal.createdAt, completedAt: null, error: null } })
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
    base: 'main', mainCommit: sha('a'), mode: mode.mode, modeRevision: mode.revision, worktreeState: 'present', syncOperation: null,
    checkpointCount: items.length, latestCheckpoint: items[0] ?? null, pendingRewind: state.rewinds[conversationId] ?? null,
    buildRequested: mode.mode === 'plan' && state.buildRequests[conversationId] ? { questionId: state.buildRequests[conversationId] } : null,
    terminals: (state.terminals[conversationId] ?? []).map(item => ({ id: item.id, mode: item.mode, createdAt: item.createdAt, cleanupError: null })),
    diagnostics: entry.projectId === p1 ? [{ id: uuid(71), projectId: p1, conversationId: null, runId: null, kind: 'storage_warning',
      code: 'project_quota', message: 'The project uses 10.4 GiB, above its soft quota of 10.0 GiB. Remove finished conversations or raise the quota.',
      occurrences: 1, createdAt: stamp(4), lastSeenAt: stamp(4) }] : [] }
}
const snapshot = (state, conversationId, agentId) => {
  const coding = codingSection(state, conversationId)
  const transcript = state.transcripts[conversationId]
  return { conversationId, agentId, messages: transcript?.messages ?? [{ id: uuid(800), conversationId, runId: null, runSequence: null, role: 'user',
    content: 'Build the Coding mode UI.', createdAt: stamp(2) }], runs: transcript?.runs ?? [], reasoningMessages: [],
  toolExecutions: transcript?.toolExecutions ?? [], execJobs: [],
  interactiveSessions: [], compactions: [], goalLedger: null, maintenanceFailures: [], ...(coding ? { coding } : {}) }
}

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
  if (p === '/api/provider/status') return json({ provider: 'Fixture', model: 'fixture-model', status: 'reachable', contextMaximum: 262144,
    contextCapabilityStatus: 'available', compatibilityStatus: 'compatible', reservedCompletionTokens: 4096, exactPromptCountingStatus: 'not_probed' })
  if (p === '/api/settings') return json({ reservedCompletionTokens: 4096, foregroundExecTimeoutSeconds: 120, backgroundExecTimeoutSeconds: 3600,
    interactiveSessionLimit: 4, archiveSummaryTargetCharacters: 4000, recentSummaryTargetCharacters: 8000, goalLedgerMaxTokens: 16384,
    goalLedgerMode: 'disabled', goalLedgerEnableThinking: false, compactionEnableThinking: false, goalLedgerPromptCaching: true,
    compactionPromptCaching: true, memoryPromptCaching: true, skillLearningPromptCaching: true, revision: 7 })
  if (p === '/api/agents') return json(state.agents)
  if (p === '/api/provider-plugins') return json([{ type: 'fixture', displayName: 'Fixture', capabilities: 0, capabilityNames: ['chat'],
    supportedPurposes: ['chat'], configurationFields: [] }])
  if (p === '/api/providers') return json([{ id: providerId, name: 'Fixture provider', type: 'fixture', baseUrl: null, model: 'fixture-model',
    requestTimeoutSeconds: 60, enabled: true, displayOrder: 0, embeddingDimensions: null, configuration: {}, isDefaultChat: true,
    isDefaultCompaction: false, isDefaultMemoryCurator: false, isDefaultEmbedding: false, isDefaultSpeechToText: false,
    isDefaultTextToSpeech: false, isDefaultImageGeneration: false, isDefaultGoalLedger: false, isDefaultSkillLearning: false }])
  if (/^\/api\/providers\/[^/]+\/models$/.test(p)) return json({ providerId: p.split('/')[3], providerType: 'fixture', availability: 'available',
    error: null, models: [{ id: 'fixture-model', name: null, displayName: 'Fixture model', description: null, contextMaximum: 262144,
      supportedReasoningEfforts: null, defaultReasoningEffort: null, inputModalities: ['text'], isDefault: true }] })
  if (p === '/api/notifications/state') return json({ pendingQuestions: state.pendingQuestions })
  if (p === '/api/push/configuration') return json({ available: false, publicKey: null, reminderSeconds: 900, secureContextRequired: true })
  if (p === '/api/goal-ledger/status') return json({ mode: 'disabled', observes: false, activeForAll: false, canaryConversationCount: 0,
    canaryOwnerCount: 0, providerConfigured: true, providerEligible: true, providerId: 'observer', providerName: 'Observer', providerModel: 'fixture-model' })
  if (p === '/api/https') return json({ supported: false, configured: false, state: 'unavailable', hostname: null })
  if (p === '/api/storage') return json({ error: 'Outside this fixture.' }, 503)
  if (p === '/api/rules') return json({ parser: { available: true, error: null }, knownTools: ['exec', 'file_edit'], rules: [
    { id: uuid(91), scope: 'global', projectId: null, agentId: null, kind: 'shell', effect: 'deny', access: null, pattern: 'git push --force *',
      note: 'No force pushes.', enabled: true, position: 1, defaultKey: 'force-push', source: 'settings', revision: 1, createdAt: stamp(0), updatedAt: stamp(0), validationError: null },
    { id: uuid(92), scope: 'project', projectId: p1, agentId: null, kind: 'path', effect: 'deny', access: 'write', pattern: 'deploy/**',
      note: 'Deployment files are reviewed by hand.', enabled: true, position: 1, defaultKey: null, source: 'settings', revision: 1, createdAt: stamp(0), updatedAt: stamp(0), validationError: null },
    { id: uuid(93), scope: 'project', projectId: p2, agentId: null, kind: 'tool', effect: 'deny', access: null, pattern: 'exec',
      note: 'Another project.', enabled: true, position: 1, defaultKey: null, source: 'settings', revision: 1, createdAt: stamp(0), updatedAt: stamp(0), validationError: null },
  ] })
  const agentList = /^\/api\/agents\/([^/]+)\/conversations$/.exec(p)
  if (agentList) return json(state.agentConversations[agentList[1]] ?? [])

  if (p === '/api/language-packs') return json({ toolsVolume: { available: true, error: null }, packs: [
    languagePack('python', 'Python', { version: '2026.10.26', installedAt: stamp(0), current: true }), languagePack('c-cpp', 'C and C++', null)] })

  // Coding projects.
  if (p === '/api/projects' && method === 'GET') return json(state.projects)
  if (p === '/api/projects' && method === 'POST') {
    const request = body()
    if (state.projects.some(item => item.name.toLowerCase() === request.name.toLowerCase()))
      return json({ error: 'A project with that name already exists.' }, 409)
    const value = project(state.projects.some(item => item.id === p3) ? uuid(24) : p3, request.name,
      { defaultBranch: request.clone ? 'trunk' : request.defaultBranch, defaultAgentId: request.defaultAgentId })
    state.projects.push(value)
    state.projectConversations[value.id] ??= []
    return json({ project: value, omittedFiles: request.import ? ['assets/video.mp4'] : [], import: request.import ? { files: 128, directories: 14,
      symbolicLinks: 1, bytes: 2_400_000, skippedSpecial: 0, skippedRuntime: 3, skippedRepositories: 0 } : null }, 201)
  }
  const projectMatch = /^\/api\/projects\/([^/]+)(?:\/(.+))?$/.exec(p)
  if (projectMatch) {
    const [, id, tail] = projectMatch
    const current = state.projects.find(item => item.id === id)
    if (!current) return json({ error: 'Not found' }, 404)
    if (!tail && method === 'PUT') {
      const request = body()
      if (request.revision !== current.revision) return json({ error: 'The project changed; reload it.' }, 409)
      Object.assign(current, { name: request.name, defaultAgentId: request.defaultAgentId, defaultProviderId: request.defaultProviderId,
        defaultModel: request.defaultModel, softQuotaBytes: request.softQuotaBytes, language: request.language ?? current.language,
        revision: current.revision + 1 })
      return json(current)
    }
    if (!tail && method === 'DELETE') return json({ error: 'The project still has 3 conversations; delete them first.' }, 409)
    if (tail === 'conversations' && method === 'GET') return json(state.projectConversations[id].map(item => listRow(state, item)))
    if (tail === 'conversations' && method === 'POST') {
      const request = body()
      const value = branch(created, id, request.agentId, request.title ?? 'New coding conversation', 'fix-the-build-1000',
        { forkedFromCheckpointId: request.forkFromCheckpointId })
      state.projectConversations[id].unshift(value)
      state.agentConversations[request.agentId].push(conversation(created, request.agentId, value.title))
      state.checkpoints[created] = [checkpoint(1, 'base', null, null, 40, 0, 0, 0)]
      return json({ conversation: value, worktreeError: null }, 201)
    }
    if (tail === 'upstream' && method === 'GET') return json(upstreamView(state, id))
    if (tail === 'upstream' && method === 'PUT') {
      const request = body()
      if (request.token && request.credentialAction !== 'replace') return json({ error: 'token only with replace' }, 400)
      state.upstreams[id] = { ...upstreamView(state, id), url: request.url, defaultBranch: request.defaultBranch ?? 'main', branchPrefix: request.branchPrefix,
        autoUpdatePullRequests: request.autoUpdatePullRequests, fetchIntervalSeconds: request.fetchIntervalSeconds,
        revision: (state.upstreams[id]?.revision ?? 0) + 1, configured: true }
      return json(upstreamView(state, id))
    }
    if (tail === 'upstream/sync') return json({ status: 'up_to_date', upstreamCommit: sha('a'), localCommit: sha('a'), message: 'main is up to date with GitHub.' })
    if (tail === 'storage') return json({ measurement: { historyBytes: 1_200_000_000, worktreeBytes: 8_900_000_000, dependencyBytes: 6_100_000_000,
      cacheBytes: 1_100_000_000, worktrees: 3, truncated: false, measuredAt: stamp(4) }, measuredAt: stamp(4),
    refreshRequested: url.searchParams.get('refresh') === 'true', snapshotCount: 42, softQuotaBytes: current.softQuotaBytes,
    disk: { totalBytes: 238_000_000_000, freeBytes: 132_000_000_000 }, warnings: [] })
    // ref=worktree&conversationId= reads the live working tree: no commit, and an uncommitted file.
    const worktree = url.searchParams.get('ref') === 'worktree'
    if (worktree && !url.searchParams.get('conversationId')) return json({ error: 'ref=worktree needs conversationId.' }, 400)
    const commit = worktree ? null : sha(url.searchParams.get('ref') === 'main' ? 'a' : 'b')
    if (tail === 'files') {
      const path = url.searchParams.get('path') ?? ''
      const entries = path === '' ? [{ name: 'README.md', type: 'file', mode: '100644', size: readme.length },
        { name: 'src', type: 'directory', mode: '040000', size: null }, { name: 'package.json', type: 'file', mode: '100644', size: 512 },
        ...(worktree ? [{ name: 'notes.txt', type: 'file', mode: '100644', size: 18 }] : [])]
        : path === 'src' ? [{ name: 'App.tsx', type: 'file', mode: '100644', size: 8400 }, { name: 'codingApi.ts', type: 'file', mode: '100644', size: 3000 }]
          : null
      return entries ? json({ commit, path, entries, truncated: false })
        : json({ error: 'The path is not a directory at this ref.' }, 404)
    }
    if (tail === 'file') {
      const path = url.searchParams.get('path')
      if (path === `.harness/plans/${c1}.md`) return json({ commit, path, size: 120, binary: false, truncated: false,
        content: '# Plan\n\n1. Add the **projects rail**.\n2. Wire the inspector panes.\n3. Verify phone layouts at 320 px.\n' })
      if (path === 'README.md') return json({ commit, path, size: readme.length, binary: false, content: readme, truncated: false })
      if (path === 'notes.txt' && worktree) return json({ commit, path, size: 18, binary: false, content: 'not committed yet\n', truncated: false })
      return json({ error: 'The path is not a file at this ref.' }, 404)
    }
  }

  // Coding conversations.
  const conversationMatch = /^\/api\/conversations\/([^/]+)\/(.+)$/.exec(p)
  if (conversationMatch) {
    const [, id, tail] = conversationMatch
    const entry = Object.values(state.projectConversations).flat().find(item => item.conversationId === id)
    if (tail === 'coding') {
      if (!entry) return json({ error: 'Not a coding conversation.' }, 404)
      const mode = state.modes[id] ?? { mode: entry.mode, revision: entry.modeRevision }
      return json({ conversation: { ...entry, mode: mode.mode, modeRevision: mode.revision }, base: 'main', planPath: `.harness/plans/${id}.md`,
        git: { head: entry.branchName, ahead: id === c1 ? 3 : 0, behind: id === c1 ? 1 : 2, changed: [], changedTruncated: false, conflicts: [],
          invariantViolations: [] }, gitError: null, latestCheckpoint: state.checkpoints[id]?.[0] ?? null,
        pendingRewind: state.rewinds[id] ?? null,
        buildRequested: mode.mode === 'plan' && state.buildRequests[id] ? { questionId: state.buildRequests[id] } : null, diagnostics: [] })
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
    if (tail === 'terminals' && method === 'GET') return json((state.terminals[id] ?? []).map(terminalView))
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
    if (tail === 'checkpoints') return json({ checkpoints: state.checkpoints[id] ?? [], more: false })
    if (/^checkpoints\/[^/]+\/diff$/.test(tail)) {
      const checkpointId = tail.split('/')[1]
      const item = state.checkpoints[id].find(value => value.id === checkpointId)
      const previous = state.checkpoints[id].find(value => value.sequence === item.sequence - 1)
      // A turn commit or milestone is diffed from its parent commit (the whole turn); a step from the previous checkpoint.
      const base = item.kind === 'turn' || item.kind === 'milestone' ? 'parent' : previous ? 'previous' : 'none'
      return json({ checkpoint: item, base, from: base === 'previous' ? previous.id : null,
        fromCommit: base === 'parent' ? sha('f') : base === 'previous' ? previous.commit : null, diff: patch, truncated: false })
    }
    if (tail === 'diff') return json(url.searchParams.get('base') === 'head'
      ? { from: sha('6'), filesChanged: 0, insertions: 0, deletions: 0, diff: '', truncated: false, omittedFiles: [] }
      : { from: sha('a'), filesChanged: 3, insertions: 4, deletions: 2, diff: patch, truncated: false, omittedFiles: [] })
    if (tail === 'rewind') {
      const request = body()
      const item = state.checkpoints[id].find(value => value.id === request.checkpointId)
      state.rewindCount = (state.rewindCount ?? 0) + 1
      state.rewinds[id] = { rewindId: uuid(950 + state.rewindCount), scope: request.scope, checkpointId: item.id, sequence: item.sequence, restoredFileCount: 2,
        createdAt: stamp(45) }
      return json({ rewindId: state.rewinds[id].rewindId, scope: request.scope, state: 'pending', checkpoint: item, restoredFiles: ['README.md', 'src/codingApi.ts'],
        branchResetTo: item.kind === 'turn' ? item.commit : null, conversationHiddenAtNextMessage: request.scope === 'files_and_conversation' })
    }
    if (tail === 'rewind/redo') {
      state.bodies.push({ method, path: p, body: null })
      const redone = state.rewinds[id].rewindId
      delete state.rewinds[id]
      return json({ rewindId: redone, state: 'redone' })
    }
    if (tail === 'pull-request' && method === 'GET') return entry ? json({ pullRequest: state.pullRequests[id] ?? null })
      : json({ error: 'Not a coding conversation.', code: 'not_coding_conversation' }, 404)
    if (tail === 'pull-request' && method === 'POST') {
      body()
      state.pullRequests[id] = { conversationId: id, projectId: entry.projectId, remoteBranch: `harness/harness-web/${entry.branchName.slice(8)}`, number: 12,
        url: 'https://github.com/example/harness-web/pull/12', state: 'open', headCommit: sha('6'), mergeCommit: null, mergedAt: null, closedAt: null,
        pushedCommit: sha('6'), pushedAt: stamp(31), forcedAt: null, pendingCommit: null, pushError: null, pollError: null, mergeSettled: false,
        checks: { state: 'failure', total: 4, failed: 1, partial: true } }
      return json({ pullRequest: state.pullRequests[id], created: true, push: 'created' })
    }
    if (tail === 'messages') return json(state.transcripts[id]?.messages ?? [{ id: uuid(800), conversationId: id, runId: null, runSequence: null,
      role: 'user', content: 'Build the Coding mode UI.', createdAt: stamp(2) }])
    if (tail === 'runs') return json(state.transcripts[id]?.runs ?? [])
    if (tail === 'tool-executions') return json(state.transcripts[id]?.toolExecutions ?? [])
    if (tail === 'turns' && method === 'POST') {
      const request = body()
      return json({ message: { id: uuid(803), conversationId: id, runId: uuid(44), runSequence: 0, role: 'user', content: request.content,
        createdAt: stamp(50) }, run: { ...state.transcripts[id].runs[0], id: uuid(44), status: 'queued', startedAt: null, completedAt: null,
        createdAt: stamp(50) } }, 202)
    }
    if (['compactions', 'exec-jobs', 'attachments'].includes(tail)) return json([])
    if (tail === 'reasoning-messages') return json([])
    if (tail === 'execution-scopes') return json({ selectionRequired: false, scopes: [] })
    if (tail === 'context-estimate') return json({ contextMaximum: 262144, promptTokens: 100, currentPromptTokens: 100,
      candidateMessageTokens: 0, availableTokens: 262044 })
    if (tail === 'goals') return json({ goals: [], nextCursor: null, scopeId: uuid(400) })
  }
  return null
}

async function check(name, action) {
  try { await action(); checks.push(name) } catch (error) { failures.push({ name, error: (error.stack ?? String(error)).split('\n').slice(0, 6).join(' | ') }) }
}

async function open({ viewport = { width: 1440, height: 900 }, navigation = null, colorScheme = 'dark', forcedColors = 'none' } = {}) {
  const state = fixture()
  const context = await browser.newContext({ viewport, locale: 'en-US', colorScheme, forcedColors, reducedMotion: 'reduce' })
  const page = await context.newPage()
  page.setDefaultTimeout(10_000)
  page.on('pageerror', (error) => state.errors.push('page error: ' + error.message))
  page.on('console', (message) => {
    if (message.type() === 'error' && !/Failed to load resource/.test(message.text())) state.errors.push('console: ' + message.text())
  })
  await page.addInitScript(pageSetup)
  if (navigation) await page.addInitScript(([key, value]) => sessionStorage.setItem(key, value), [WORKSPACE_NAVIGATION_KEY, JSON.stringify(navigation)])
  const origin = 'http://127.0.0.1:' + server.httpServer.address().port
  await page.route('**/*', async (handle) => {
    const request = handle.request(), url = new URL(request.url())
    if (url.origin !== origin) { state.errors.push('external request: ' + url.origin); return handle.abort() }
    if (!url.pathname.startsWith('/api/')) return handle.continue()
    state.requests.push({ method: request.method(), path: url.pathname, search: url.search })
    if (url.pathname.endsWith('/events')) return handle.abort()
    const response = await route(state, request)
    if (response) return handle.fulfill(response).catch(() => {})
    state.errors.push(`unexpected API request: ${request.method()} ${url.pathname}${url.search}`)
    return handle.fulfill({ status: 404, json: { error: 'Outside the fixture' } }).catch(() => {})
  })
  await page.goto(origin + '/#/chat')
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
        && !element.closest('.file-diff-rows, .file-viewer-content, .coding-inspector-tabs, .dialog-tabs, .primary-navigation')
    }).map(element => `${element.tagName.toLowerCase()}.${[...element.classList].join('.')}`)
    return { scroll: document.scrollingElement.scrollWidth - innerWidth, wide: wide.slice(0, 5) }
  })
  return { context, page, state, emitState, shot, overflow }
}

const coding = { view: 'chat', agentId: agentA, conversationId: c1, settingsSection: 'connections', settingsRegistry: 'providers', wikiPageId: null, chatMode: 'coding' }

try {
  server = await createServer({ root: root + '/web', configFile: root + '/web/vite.config.ts', server: { host: '127.0.0.1', port: 0 }, logLevel: 'error' })
  await server.listen()
  browser = await chromium.launch({ headless: true, executablePath: process.env.HARNESS_TEST_CHROMIUM_EXECUTABLE || undefined })

  // 1. Mode switch, project creation, conversation list and creation.
  {
    const { context, page, state, emitState, shot } = await open()
    const rail = page.locator('[data-view="chat"] .workspace-rail')
    await check('Conversation mode is the default and the switch shows Coding', async () => {
      await rail.getByRole('group', { name: 'Chat mode' }).waitFor()
      assert.equal(await rail.getByRole('button', { name: 'Conversation', exact: true }).getAttribute('aria-pressed'), 'true')
      await rail.getByRole('button', { name: 'Plain chat' }).waitFor()
      await shot('desktop-conversation-mode')
      await rail.getByRole('button', { name: 'Coding', exact: true }).click()
      await rail.getByRole('heading', { name: 'Projects' }).waitFor()
      assert.equal(await rail.getByRole('button', { name: 'Coding', exact: true }).getAttribute('aria-pressed'), 'true')
      await page.waitForFunction((key) => JSON.parse(sessionStorage.getItem(key) ?? '{}').chatMode === 'coding', WORKSPACE_NAVIGATION_KEY)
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
      await rail.getByText('No conversations yet.', { exact: false }).waitFor()
      await rail.getByText('1 large file left out of history').waitFor()
    })
    await check('a new coding conversation opens on its branch with the coding bar', async () => {
      const group = rail.locator('.project-group', { hasText: 'Site rebuild' })
      await group.getByRole('button', { name: 'New conversation' }).click()
      const dialog = page.getByRole('dialog', { name: 'New coding conversation' })
      await dialog.getByLabel('Title').fill('Fix the build')
      assert.equal(await dialog.getByLabel('Agent').inputValue(), agentA)
      await dialog.getByRole('button', { name: 'Create conversation' }).click()
      await dialog.waitFor({ state: 'detached' })
      assert.deepEqual(state.bodies.find(item => item.path === `/api/projects/${p3}/conversations`).body,
        { title: 'Fix the build', agentId: agentA, forkFromCheckpointId: null })
      await page.locator('#messages-title', { hasText: 'Fix the build' }).waitFor()
      await emitState(created, agentA)
      await page.locator('.coding-bar').getByText('harness/fix-the-build-1000').waitFor()
      await rail.locator('.coding-row[aria-current="true"]', { hasText: 'Fix the build' }).waitFor()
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
  }

  // 2. A restored coding conversation: Plan/Build refusal, checkpoints, rewinds, changes, files, PR, plan, settings.
  {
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
      assert.deepEqual(modes, [{ mode: 'plan', revision: 1, cancelRunning: false }, { mode: 'plan', revision: 1, cancelRunning: true }])
      assert.equal(await bar.getByRole('button', { name: 'Plan', exact: true }).getAttribute('aria-pressed'), 'true')
      assert.equal(await bar.getByRole('alert').count(), 0)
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
      await shot('desktop-changes')
      await inspector.getByRole('button', { name: 'Uncommitted' }).click()
      await inspector.getByText('Nothing changed since the latest turn commit.').waitFor()
      assert.ok(state.requests.some(r => r.path === `/api/conversations/${c1}/diff` && r.search.includes('base=head')))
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
      await dialog.getByText(/force-updated/).count().then(count => assert.equal(count, 0, 'no pull request is open yet'))
      await shot('desktop-rewind-dialog')
      await dialog.getByRole('button', { name: 'Rewind files & conversation' }).click()
      await dialog.waitFor({ state: 'detached' })
      await emitState(c1, agentA)
      await inspector.getByText(/Files and conversation rewound to checkpoint #3 \(2 files restored\)/).waitFor()
      await page.locator('.rewind-notice', { hasText: 'hidden when you send your next message' }).waitFor()
      await shot('desktop-checkpoints-rewound')
      await page.locator('.rewind-notice').getByRole('button', { name: 'Redo' }).click()
      await page.locator('.rewind-notice').waitFor({ state: 'detached' })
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
    await check('Files opens on the working tree (uncommitted files included), then browses the branch and main', async () => {
      await inspector.getByRole('tab', { name: /Files/ }).click()
      assert.equal(await inspector.getByRole('button', { name: 'Working tree' }).getAttribute('aria-pressed'), 'true')
      await inspector.getByText(/as it is on disk now, including changes not yet committed/).waitFor()
      await inspector.getByRole('button', { name: /notes\.txt/ }).click()
      await inspector.locator('.file-line', { hasText: 'not committed yet' }).waitFor()
      await inspector.getByRole('button', { name: 'All files' }).click()
      assert.ok(state.requests.some(r => r.path === `/api/projects/${p1}/file` && r.search.includes(`ref=worktree&conversationId=${c1}`)))
      await inspector.getByRole('button', { name: 'This branch' }).click()
      await inspector.getByText(/committed files only/).waitFor()
      assert.equal(await inspector.getByRole('button', { name: /notes\.txt/ }).count(), 0)
      await inspector.getByText('src', { exact: true }).click()
      await inspector.getByRole('button', { name: /codingApi\.ts/ }).waitFor()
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
      assert.equal(await page.getByRole('button', { name: /^merge/i }).count() + await page.getByRole('link', { name: /^merge/i }).count(), 0)
      await page.locator('.project-rail .coding-row[aria-current="true"]').getByText('PR #12 open').waitFor()
    })
    await check('project settings: write-only token, storage quota and the server’s delete refusal', async () => {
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
      await dialog.getByRole('button', { name: 'Save GitHub settings' }).click()
      await page.waitForFunction(() => true)
      await dialog.getByText(/Token saved/).waitFor()
      const upstream = state.bodies.find(item => item.method === 'PUT' && item.path === `/api/projects/${p1}/upstream`).body
      assert.equal('token' in upstream, false)
      assert.equal(upstream.credentialAction, 'keep')
      await shot('desktop-settings-github')
      await dialog.getByRole('tab', { name: 'Storage' }).click()
      await dialog.getByText('Snapshots kept').waitFor()
      await dialog.getByText(/Above the soft quota/).waitFor()
      await shot('desktop-settings-storage')
      await dialog.getByRole('tab', { name: 'Delete' }).click()
      await dialog.getByRole('button', { name: 'Delete project' }).click()
      await dialog.getByRole('button', { name: 'Delete permanently' }).click()
      await dialog.getByRole('alert').getByText('The project still has 3 conversations; delete them first.').waitFor()
      await dialog.getByRole('tab', { name: 'General' }).click()
      await dialog.getByRole('button', { name: 'Open in Settings → Rules' }).click()
      await page.getByText('Showing the global rules and the rules of project').waitFor()
      assert.equal(await page.getByText('deploy/**').count(), 1)
      assert.equal(await page.getByText('Another project.').count(), 0)
      await page.getByRole('heading', { name: 'Project: Harness web' }).waitFor()
      await page.getByRole('button', { name: 'Show all rules' }).click()
      await page.getByText('Another project.').waitFor()
    })
    await check('no unexpected requests or page errors (conversation)', () => assert.deepEqual(state.errors, []))
    await context.close()
  }

  // 3. After a reload: the rewind banner comes from the server, and a Plan-mode question asks to switch to Build.
  {
    const { context, page, state, emitState, shot } = await open({ navigation: { ...coding, agentId: agentB, conversationId: c2 } })
    planQuestion(state, c2, agentB)
    state.rewinds[c2] = { rewindId: uuid(96), scope: 'files', checkpointId: uuid(103), sequence: 3, restoredFileCount: 1, createdAt: stamp(9) }
    await page.reload()
    await page.locator('#messages-title', { hasText: 'Explore the parser' }).waitFor()
    await emitState(c2, agentB)
    await check('a reloaded conversation names its pending rewind’s checkpoint and scope', async () => {
      await page.locator('.rewind-notice', { hasText: /^Files rewound to checkpoint #3 \(1 file restored\)\. The transcript is kept/ }).waitFor()
    })
    await check('Switch to Build on the Plan-mode question switches the mode and answers the question', async () => {
      const card = page.getByRole('article', { name: 'Assistant question' })
      await card.getByText(/Switch to Build mode so I can make the change/).waitFor()
      await shot('desktop-switch-to-build')
      await card.getByRole('button', { name: 'Switch to Build' }).click()
      await page.waitForFunction(() => document.querySelector('.coding-bar')?.dataset.mode === 'build')
      const deadline = Date.now() + 5000
      while (!state.bodies.some(item => item.path === `/api/conversations/${c2}/turns`) && Date.now() < deadline) await page.waitForTimeout(50)
      assert.deepEqual(state.bodies.filter(item => item.path === `/api/conversations/${c2}/coding/mode`).map(item => item.body),
        [{ mode: 'build', revision: 2, cancelRunning: false }])
      const turn = state.bodies.find(item => item.path === `/api/conversations/${c2}/turns`)?.body
      assert.equal(turn?.answerToQuestionId, questionTool)
      assert.match(turn?.content ?? '', /^Switched to Build mode/)
    })
    await check('no unexpected requests or page errors (reload)', () => assert.deepEqual(state.errors, []))
    await context.close()
  }

  // 4. Project terminals: open, stream, type, resize, reconnect by offset, dropped output, exit, Plan refusal, read-only.
  {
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
      await page.evaluate((id) => window.__sources.find(source => source.readyState !== 2 && source.url.includes(`/terminals/${id}/events`)).onerror(new Event('error')), first.id)
      await inspector.getByText('Reconnecting…').waitFor()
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
      await shot('desktop-plan-refusal-terminal')
      await notice.getByRole('button', { name: 'Close 1 terminal and switch' }).click()
      await page.waitForFunction(() => document.querySelector('.coding-bar')?.dataset.mode === 'plan')
      await emitState(c1, agentA)
      await inspector.getByText('Plan mode: new terminals have a read-only worktree.').waitFor()
      await inspector.getByRole('button', { name: 'New terminal' }).click()
      await inspector.getByRole('tab', { name: /Terminal 1/ }).waitFor()
      const planTerminal = state.terminals[c1][0]
      assert.equal(planTerminal.mode, 'plan')
      await emitState(c1, agentA)
      await inspector.getByRole('tab', { name: /Terminal 1.*Read-only/ }).waitFor()
      await page.waitForFunction((id) => window.__sources.some(source => source.readyState !== 2 && source.url.includes(`/terminals/${id}/events`)), planTerminal.id)
      await emitFrame(planTerminal, 'terminal-output', frame(planTerminal, { output: '. $ ', nextOffset: 4, outputBytes: 4 }))
      await inspector.getByText('Connected · read-only worktree (started in Plan mode)').waitFor()
      await shot('desktop-terminal-plan')
      await inspector.getByRole('button', { name: 'Close', exact: true }).click()
      await inspector.getByText(/No terminal is open/).waitFor()
      assert.deepEqual(state.bodies.filter(item => item.method === 'DELETE').map(item => item.path), [`/api/conversations/${c1}/terminals/${planTerminal.id}`])
    })
    await check('terminals: no unexpected requests or page errors', () => assert.deepEqual(state.errors, []))
    await context.close()
  }

  // 5. Phone layouts and the forced-colors palette.
  for (const width of [390, 320]) {
    const { context, page, state, emitState, shot, overflow } = await open({ viewport: { width, height: 844 }, navigation: coding })
    await page.locator('#messages-title', { hasText: 'Add the coding UI' }).waitFor()
    await emitState(c1, agentA)
    await check(`phone ${width}px: one pane at a time, no horizontal overflow`, async () => {
      assert.equal(await page.evaluate(() => getComputedStyle(document.documentElement).colorScheme), 'dark')
      await page.locator('.coding-bar').getByText('harness/add-the-coding-ui-1000').waitFor()
      assert.deepEqual(await overflow(), { scroll: 0, wide: [] })
      await shot(`phone-${width}-conversation`)
      await page.getByRole('button', { name: 'Projects' }).click()
      await page.locator('.project-rail').getByRole('group', { name: 'Chat mode' }).waitFor()
      assert.deepEqual(await overflow(), { scroll: 0, wide: [] })
      await shot(`phone-${width}-rail`)
      await page.locator('.project-rail .coding-row', { hasText: 'Add the coding UI' }).click()
      await page.locator('.coding-bar').waitFor()
      await page.getByRole('button', { name: /open the coding inspector/ }).click()
      const inspector = page.locator('.coding-inspector.open')
      await inspector.getByRole('tab', { name: /Checkpoints/ }).click()
      await inspector.getByText('Coder: Wire the inspector panes').waitFor()
      assert.equal(await page.locator('[data-view="chat"] > .workspace-content').isVisible(), false, 'the inspector replaces the conversation')
      assert.deepEqual(await overflow(), { scroll: 0, wide: [] })
      await shot(`phone-${width}-checkpoints`)
      await inspector.getByRole('tab', { name: /Changes/ }).click()
      await inspector.locator('.diff-file', { hasText: 'README.md' }).locator('summary').click()
      await inspector.locator('.file-diff-row').first().waitFor()
      assert.deepEqual(await overflow(), { scroll: 0, wide: [] })
      await shot(`phone-${width}-changes`)
      await inspector.getByRole('tab', { name: /^Terminal/ }).click()
      await inspector.getByText(/No terminal is open/).waitFor()
      assert.deepEqual(await overflow(), { scroll: 0, wide: [] })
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
      await page.getByRole('button', { name: 'Projects' }).click()
      await page.locator('.project-rail .project-group', { hasText: 'Harness web' }).getByRole('button', { name: 'New conversation' }).click()
      const dialog = page.getByRole('dialog', { name: 'New coding conversation' })
      await dialog.getByLabel('Title').fill('Fix the build')
      await dialog.getByRole('button', { name: 'Create conversation' }).click()
      await dialog.waitFor({ state: 'detached' })
      await page.locator('#messages-title', { hasText: 'Fix the build' }).waitFor()
      assert.equal(await page.locator('[data-view="chat"]').getAttribute('data-pane'), 'content')
      assert.equal(await page.locator('.project-rail').isVisible(), false)
    })
    await check(`phone ${width}px: no unexpected requests or page errors`, () => assert.deepEqual(state.errors, []))
    await context.close()
  }
  {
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
  }
} catch (error) {
  failures.push({ name: 'harness', error: error.stack ?? String(error) })
} finally {
  await Promise.allSettled([browser?.close(), server?.close()])
}
console.log(JSON.stringify({ checks, failures, node: process.version, chromium: browser?.version(),
  scope: 'Real App (vite dev, StrictMode) with an isolated coding API fixture; not a test of the server or of GitHub.' }, null, 2))
if (failures.length) process.exitCode = 1
