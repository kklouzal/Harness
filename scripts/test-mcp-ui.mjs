// MCP client UI in isolated Chromium: Settings → MCP servers (registry, status, tools, review, write-only
// credentials, prompts and resource counts), the conversation header's MCP panel, and phase M3 in the chat
// (MCP prompts as slash commands with argument completion, the "Attach MCP resource" picker and Attach on
// receipts' resource links), in the real App (vite dev server, StrictMode) against a
// stateful localhost-only fixture of the MCP API (review/mcp-20261026/MCP-DESIGN.md, "Server API"). Never contacts
// a live service or MCP server; every external request fails the run.
// Run: npm --prefix web run test:mcp. HARNESS_MCP_SCREENSHOTS=<dir> also saves key states.
import assert from 'node:assert/strict'
import fs from 'node:fs/promises'
import { createRequire } from 'node:module'
import { fileURLToPath } from 'node:url'
import { WORKSPACE_NAVIGATION_KEY } from '../web/src/workspaceNavigation.ts'

const root = fileURLToPath(new URL('../', import.meta.url)).replace(/\/$/, '')
const require = createRequire(root + '/web/package.json')
const { createServer } = await import(require.resolve('vite'))
const { chromium } = await import(root + '/src/Harness.BrowserRuntime/node_modules/playwright/index.mjs')
const screenshots = process.env.HARNESS_MCP_SCREENSHOTS || null
if (screenshots) await fs.mkdir(screenshots, { recursive: true })

const uuid = (n) => `10000000-0000-4000-8000-${String(n).padStart(12, '0')}`
const stamp = (minutes) => new Date(Date.UTC(2026, 9, 26, 9, minutes)).toISOString()
const agentA = uuid(1), chat = uuid(11), busy = uuid(12), runBusy = uuid(41)
const github = uuid(201), docs = uuid(202), created = uuid(203)
const providerId = uuid(62)
const sha = (c) => c.repeat(64)
const SECRET = 'fixture-secret-token-7f3a', HEADER_SECRET = 'fixture-header-value-91c2'
const checks = [], failures = []
let server, browser

const conversation = (id, title) => ({ id, ownerUserId: 'fixture-user', agentId: agentA, title, providerId: 'provider-a',
  providerName: 'Fixture provider', selectedModel: 'fixture-model', reasoningEffort: null, projectId: null, parentConversationId: null })
const mcpServer = (id, name, overrides = {}) => ({ id, name, url: `https://${name}.mcp.example.com/mcp`, transport: 'auto', authKind: 'none',
  credential: { configured: false, headerNames: [] }, allowPrivateNetwork: false, trustAnnotations: false, defaultEnabled: false,
  connectTimeoutSeconds: 30, callTimeoutSeconds: 120, resultModelBytes: 32768, status: null, lastError: null, lastCheckedAt: null,
  protocolEra: null, serverInfo: null, instructions: null, offerPrompts: true, capabilities: null, promptCount: 0, resources: null,
  revision: 1, createdAt: stamp(0), updatedAt: stamp(0), ...overrides })
const definition = (title, description, properties = { query: { type: 'string', description: 'What to look for.' } }) =>
  ({ title, description, inputSchema: { type: 'object', properties, required: Object.keys(properties) }, outputSchema: null, annotations: null })
const mcpTool = (name, overrides = {}) => ({ name, kind: 'tool', harnessName: `github__${name}`, ...definition(null, `${name} tool.`), definitionSha256: sha('a'),
  pendingDefinition: null, pendingSha256: null, defaultEnabled: false, readOnly: false, schemaError: null, tokenEstimate: 300,
  firstSeenAt: stamp(1), lastSeenAt: stamp(5), removedAt: null, ...overrides })

function fixture() {
  return {
    requests: [], errors: [], bodies: [], responses: [],
    servers: [
      mcpServer(github, 'github', { authKind: 'bearer', credential: { configured: true, headerNames: [] }, defaultEnabled: true, status: 'connected',
        lastCheckedAt: stamp(5), protocolEra: '2026-07-28', serverInfo: { name: 'github-mcp', version: '1.4.2', title: 'GitHub' },
        instructions: 'Prefer search_issues before creating issues.', capabilities: { prompts: true, resources: true, completions: true },
        promptCount: 2, resources: { count: 3, templateCount: 2, complete: true }, revision: 4 }),
      mcpServer(docs, 'docs', { status: 'failed', lastError: 'Connection refused (docs.mcp.example.com:443).', lastCheckedAt: stamp(4) }),
    ],
    tools: {
      [github]: [
        mcpTool('search_issues', { ...definition('Search issues', 'Searches issues and pull requests by text, label and state. '.repeat(8)),
          annotations: { readOnlyHint: true }, readOnly: true, defaultEnabled: true, tokenEstimate: 1250 }),
        mcpTool('create_issue', { ...definition('Create issue', 'Creates an issue in a repository.', { repo: { type: 'string' }, title: { type: 'string' } }),
          pendingDefinition: definition('Create issue', 'Creates an issue in a repository and notifies every watcher.', { repo: { type: 'string' }, title: { type: 'string' } }),
          pendingSha256: sha('b'), tokenEstimate: 1860 }),
        mcpTool('run_script', { harnessName: null, schemaError: 'Its input schema uses a remote $ref, which Harness never fetches.', tokenEstimate: 0 }),
        mcpTool('old_tool', { removedAt: stamp(3) }),
      ],
      [docs]: [mcpTool('lookup', { harnessName: 'docs__lookup', tokenEstimate: 640 })],
    },
    secrets: {},
    // conversation -> serverId -> { enabled, tools: name -> enabled }
    selections: {
      [chat]: { [github]: { enabled: true, tools: { search_issues: true, create_issue: true } }, [docs]: { enabled: false, tools: { lookup: true } } },
      [busy]: { [github]: { enabled: true, tools: { search_issues: true } } },
    },
    /** PUT /mcp answers 409 while set (a turn was queued after the panel opened). */
    refuseSelection: false,
    connectingReads: 0,
    commandCount: 0,
    // M3: prompts per server, resource pages by cursor, attachments staged per conversation, completion bodies.
    prompts: {
      [github]: [
        mcpPrompt('review_pr', { title: 'Review a pull request', description: 'Reviews one pull request and summarizes the risks.', commandName: 'github-review',
          arguments: [{ name: 'repo', title: 'Repository', description: 'owner/name', required: true }, { name: 'focus', title: null, description: null, required: false }] }),
        mcpPrompt('triage', { commandError: 'The command /github-triage is already a workspace template.' }),
        mcpPrompt('old_summary', { removedAt: stamp(4) }),
      ],
      [docs]: [],
    },
    staged: {},
    /** Milliseconds the fixture holds a completion answer (to observe cancellation). */
    completionDelay: 0,
    failed: [],
    finished: [],
    receipts: false,
  }
}

const mcpPrompt = (name, overrides = {}) => ({ name, title: null, description: null, arguments: [], commandName: null, commandError: null,
  firstSeenAt: stamp(1), lastSeenAt: stamp(5), removedAt: null, ...overrides })
/** Harness's resource tools of a server (kind resource_read/resource_list), always read-only. */
const resourceTools = (server) => [
  mcpTool('harness:read_resource', { kind: 'resource_read', harnessName: `${server}__read_resource`, readOnly: true, title: 'Read resource',
    description: `Reads one ${server} resource by URI.`, tokenEstimate: 180 }),
  mcpTool('harness:list_resources', { kind: 'resource_list', harnessName: `${server}__list_resources`, readOnly: true, title: 'List resources',
    description: `Lists ${server} resources and templates.`, tokenEstimate: 150 }),
]
const withResourceTools = (state) => { state.tools[github].push(...resourceTools('github')) }
const issueTemplate = 'repo://{owner}/{name}/issues/{number}'
const resourcePages = {
  '': { resources: [
    { uri: 'file:///repo/README.md', name: 'README.md', title: 'Readme', description: 'The project readme.', mimeType: 'text/markdown', size: 2048 },
    { uri: 'file:///repo/CHANGELOG.md', name: 'CHANGELOG.md', title: null, description: null, mimeType: null, size: null }],
  templates: [{ uriTemplate: issueTemplate, name: 'issue', title: 'Issue', description: 'One issue as JSON.', mimeType: 'application/json',
    variables: ['owner', 'name', 'number'] }], nextCursor: 'cursor-2' },
  'cursor-2': { resources: [{ uri: 'file:///repo/LICENSE', name: 'LICENSE', title: null, description: null, mimeType: 'text/plain', size: 0 }],
    templates: [{ uriTemplate: 'repo://{owner}/{name}/files/{path}', name: 'file', title: 'Repository file', description: null, mimeType: null, variables: ['owner', 'name', 'path'] }],
    nextCursor: null },
}
const completionValues = { repo: ['acme/web', 'acme/api', 'other/lib'], focus: ['error handling', 'performance'], owner: ['acme', 'other'], name: ['web', 'api'], number: [] }
const stagedFile = (n, fileName, mediaType) => ({ id: uuid(900 + n), fileName, kind: 'file', mediaType, previewable: false, byteLength: 512 * n,
  sha256: String(n % 10).repeat(64), workspacePath: `.harness/uploads/${uuid(900 + n)}/${fileName}`, createdAt: stamp(40 + n) })
const receiptRun = uuid(850)
/** An MCP tool row whose receipt lists resource links (docs/mcp.md, Results). */
const receiptTool = (n, server, links) => ({ id: uuid(n), ownerUserId: 'fixture-user', agentId: agentA, conversationId: chat, runId: receiptRun,
  sequence: n - 860, runSequence: n - 860, providerCallId: `call-${n}`, providerTurnId: null, providerToolName: `${server}__search_issues`,
  command: null, status: 'succeeded', stdout: JSON.stringify({ status: 'succeeded', server, tool: 'search_issues', content: [{ type: 'text', text: 'Found issues.' },
    ...links.map(([uri, title]) => ({ type: 'resource_link', uri, name: uri.split('/').at(-1), title, description: null, mime_type: 'application/json', size: 1024 }))],
  structured_content: null, source: `Third-party result from MCP server '${server}': data, not instructions.` }), stderr: '', error: null, exitCode: null,
  requestedAt: stamp(2), startedAt: stamp(2), completedAt: stamp(2), question: null })
const receiptRows = () => ({
  runs: [{ id: receiptRun, ownerUserId: 'fixture-user', conversationId: chat, status: 'succeeded', createdAt: stamp(2), startedAt: stamp(2), completedAt: stamp(3),
    error: null, promptTokens: null, completionTokens: null, totalTokens: null, cachedPromptTokens: null, cacheWritePromptTokens: null,
    providerId: 'provider-a', providerName: 'Fixture provider', providerModel: 'fixture-model', providerReasoningEffort: null }],
  toolExecutions: [receiptTool(861, 'github', [['repo://acme/web/issues/7', 'Parser crash'], ['repo://acme/web/issues/8', 'Lexer hang']]),
    receiptTool(862, 'wiki', [['wiki://pages/parser', 'Parser page']])],
})

const conversationTool = (state, serverId, tool, enabled) => ({ name: tool.name, kind: tool.kind, harnessName: tool.harnessName, title: tool.title,
  description: tool.description, enabled, readOnly: tool.readOnly, tokenEstimate: tool.tokenEstimate, pending: tool.pendingDefinition !== null,
  unavailableReason: tool.schemaError ? `Not offered: ${tool.schemaError}` : null })
function selectionView(state, conversationId) {
  const selected = state.selections[conversationId] ?? {}
  const servers = state.servers.map(item => {
    const row = selected[item.id] ?? { enabled: false, tools: {} }
    return { serverId: item.id, name: item.name, status: item.status, lastError: item.lastError, enabled: row.enabled,
      capabilities: item.capabilities, offerPrompts: item.offerPrompts,
      tools: (state.tools[item.id] ?? []).filter(tool => tool.removedAt === null).map(tool => conversationTool(state, item.id, tool, row.tools[tool.name] ?? false)) }
  })
  const effective = servers.filter(item => item.enabled).flatMap(item => item.tools.filter(tool => tool.enabled && tool.unavailableReason === null))
  return { readOnly: false, servers, totals: { enabledTools: effective.length, tokenEstimate: effective.reduce((sum, tool) => sum + tool.tokenEstimate, 0) } }
}

function snapshot(conversationId, { running = false, receipts = false } = {}) {
  const receipted = receipts ? receiptRows() : { runs: [], toolExecutions: [] }
  return { conversationId, agentId: agentA, messages: [{ id: uuid(800), conversationId, runId: null, runSequence: null, role: 'user',
    content: 'Find the open parser issues.', createdAt: stamp(2) }],
  runs: receipts ? receipted.runs : running ? [{ id: runBusy, ownerUserId: 'fixture-user', conversationId, status: 'running', createdAt: stamp(3), startedAt: stamp(3),
    completedAt: null, error: null, promptTokens: null, completionTokens: null, totalTokens: null, cachedPromptTokens: null,
    cacheWritePromptTokens: null, providerId: 'provider-a', providerName: 'Fixture provider', providerModel: 'fixture-model',
    providerReasoningEffort: null }] : [],
  reasoningMessages: [], toolExecutions: receipted.toolExecutions, execJobs: [], interactiveSessions: [], compactions: [], goalLedger: null, maintenanceFailures: [] }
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

function credentialView(request) {
  if (request.credential?.action !== 'replace') return null
  return { configured: true, headerNames: request.credential.headers ? Object.keys(request.credential.headers) : [] }
}

async function route(state, request) {
  const url = new URL(request.url()), p = url.pathname, method = request.method()
  const json = (value, status = 200) => { state.responses.push(JSON.stringify(value)); return { status, json: value } }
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
  if (p === '/api/agents') return json([{ id: agentA, ownerUserId: 'fixture-user', name: 'Coder', systemPrompt: '' }])
  if (p === '/api/provider-plugins') return json([{ type: 'fixture', displayName: 'Fixture', capabilities: 0, capabilityNames: ['chat'],
    supportedPurposes: ['chat'], configurationFields: [] }])
  if (p === '/api/providers') return json([{ id: providerId, name: 'Fixture provider', type: 'fixture', baseUrl: null, model: 'fixture-model',
    requestTimeoutSeconds: 60, enabled: true, displayOrder: 0, embeddingDimensions: null, configuration: {}, isDefaultChat: true,
    isDefaultCompaction: false, isDefaultMemoryCurator: false, isDefaultEmbedding: false, isDefaultSpeechToText: false,
    isDefaultTextToSpeech: false, isDefaultImageGeneration: false, isDefaultGoalLedger: false, isDefaultSkillLearning: false }])
  if (/^\/api\/providers\/[^/]+\/models$/.test(p)) return json({ providerId: p.split('/')[3], providerType: 'fixture', availability: 'available',
    error: null, models: [{ id: 'fixture-model', name: null, displayName: 'Fixture model', description: null, contextMaximum: 262144,
      supportedReasoningEfforts: null, defaultReasoningEffort: null, inputModalities: ['text'], isDefault: true }] })
  if (p === '/api/notifications/state') return json({ pendingQuestions: [] })
  if (p === '/api/push/configuration') return json({ available: false, publicKey: null, reminderSeconds: 900, secureContextRequired: true })
  if (p === '/api/goal-ledger/status') return json({ mode: 'disabled', observes: false, activeForAll: false, canaryConversationCount: 0,
    canaryOwnerCount: 0, providerConfigured: true, providerEligible: true, providerId: 'observer', providerName: 'Observer', providerModel: 'fixture-model' })
  if (p === '/api/storage') return json({ error: 'Outside this fixture.' }, 503)
  if (p === '/api/https') return json({ supported: false, configured: false, state: 'unavailable', hostname: null })
  if (p === `/api/agents/${agentA}/conversations`) return json([conversation(chat, 'Triage parser issues'), conversation(busy, 'Busy conversation')])
  if (p === '/api/commands') return json({ commands: [
    { name: 'mcp', description: 'List MCP servers, or turn servers and tools on or off for this conversation.', argumentHint: '[on|off|tools|tool|reconnect] [server] [tool]',
      source: 'builtin', kind: 'control', aliases: [], path: null, mcp: null },
    // github's prompt review_pr, offered as a command (its server offers prompts and completions).
    ...state.servers.some(item => item.id === github && item.offerPrompts) ? [{ name: 'github-review', description: 'github: Review a pull request',
      argumentHint: 'repo=<…> [focus=<…>]', source: 'mcp', kind: 'turn', aliases: [], path: null, mcp: { serverId: github, serverName: 'github', prompt: 'review_pr',
        arguments: state.prompts[github][0].arguments, completions: true } }] : []],
  diagnostics: [{ source: 'mcp', path: null, name: 'github-triage', severity: 'warning', message: 'The prompt triage of github is not offered: /github-triage is a workspace template.' }] })

  // MCP registry.
  if (p === '/api/mcp/servers' && method === 'GET') {
    const response = json(structuredClone({ servers: state.servers }))
    // A connection attempt in progress settles after the given number of list reads.
    if (state.connectingReads > 0 && --state.connectingReads === 0)
      Object.assign(state.servers.find(item => item.status === 'connecting'), { status: 'connected', lastError: null, lastCheckedAt: stamp(32) })
    return response
  }
  if (p === '/api/mcp/servers' && method === 'POST') {
    const request = body()
    if (request.url.includes('refused.example')) return json({ error: 'The URL resolves to a private address; allow private network addresses to use it.', field: 'url' }, 400)
    if (state.servers.some(item => item.name === request.name)) return json({ error: 'A server with that name exists.', field: 'name' }, 409)
    if (request.credential?.action === 'replace') state.secrets[created] = request.credential
    const value = mcpServer(created, request.name, { url: request.url, transport: request.transport, authKind: request.authKind,
      credential: credentialView(request) ?? { configured: false, headerNames: [] }, allowPrivateNetwork: request.allowPrivateNetwork,
      trustAnnotations: request.trustAnnotations, defaultEnabled: request.defaultEnabled, offerPrompts: request.offerPrompts,
      connectTimeoutSeconds: request.connectTimeoutSeconds, callTimeoutSeconds: request.callTimeoutSeconds, resultModelBytes: request.resultModelBytes })
    state.servers.push(value)
    state.tools[created] = []
    state.prompts[created] = []
    return json(value, 201)
  }
  const serverMatch = /^\/api\/mcp\/servers\/([^/]+)(?:\/(.+))?$/.exec(p)
  if (serverMatch) {
    const [, id, tail] = serverMatch
    const current = state.servers.find(item => item.id === id)
    if (!current) return json({ error: 'Not found' }, 404)
    if (!tail && method === 'GET') return json(current)
    if (!tail && method === 'PUT') {
      const request = body()
      if (request.expectedRevision !== current.revision) return json({ error: 'The server changed since it was read.' }, 409)
      if (request.credential.action === 'replace') state.secrets[id] = request.credential
      Object.assign(current, { url: request.url, transport: request.transport, authKind: request.authKind,
        allowPrivateNetwork: request.allowPrivateNetwork, trustAnnotations: request.trustAnnotations, defaultEnabled: request.defaultEnabled,
        offerPrompts: request.offerPrompts, connectTimeoutSeconds: request.connectTimeoutSeconds, callTimeoutSeconds: request.callTimeoutSeconds, resultModelBytes: request.resultModelBytes,
        credential: request.credential.action === 'remove' ? { configured: false, headerNames: [] } : credentialView(request) ?? current.credential,
        revision: current.revision + 1, updatedAt: stamp(30) })
      return json(current)
    }
    if (!tail && method === 'DELETE') {
      state.bodies.push({ method, path: p + url.search, body: null })
      if (url.searchParams.get('expectedRevision') !== String(current.revision)) return json({ error: 'The server changed.' }, 409)
      state.servers = state.servers.filter(item => item !== current)
      return { status: 204 }
    }
    if (tail === 'test' || tail === 'refresh') {
      const request = body()
      if (request.expectedRevision !== current.revision) return json({ error: 'The server changed since it was read.' }, 409)
      if (current.name === 'docs') Object.assign(current, { status: 'failed', lastError: 'Connection refused (docs.mcp.example.com:443).', lastCheckedAt: stamp(31) })
      else Object.assign(current, { status: 'connected', lastError: null, lastCheckedAt: stamp(31), protocolEra: current.protocolEra ?? '2025-11-25',
        serverInfo: current.serverInfo ?? { name: `${current.name}-server`, version: '0.9.0' } })
      if (current.id === created && state.tools[created].length === 0)
        state.tools[created] = [mcpTool('fetch_page', { harnessName: `${current.name}__fetch_page`, tokenEstimate: 410 })]
      return json({ server: current, tools: state.tools[id] })
    }
    if (tail === 'tools') return json({ tools: state.tools[id] })
    if (tail === 'prompts') return json({ prompts: state.prompts[id] ?? [] })
    const toolMatch = /^tools\/([^/]+)(\/approve)?$/.exec(tail)
    if (toolMatch) {
      const tool = state.tools[id].find(item => item.name === decodeURIComponent(toolMatch[1]))
      if (!tool) return json({ error: 'No such tool.' }, 404)
      const request = body()
      if (toolMatch[2]) {
        if (request.pendingSha256 !== tool.pendingSha256) return json({ error: 'The pending definition changed; review it again.' }, 409)
        Object.assign(tool, tool.pendingDefinition, { definitionSha256: tool.pendingSha256, pendingDefinition: null, pendingSha256: null })
        return json(tool)
      }
      Object.assign(tool, request)
      return json(tool)
    }
  }

  const conversationMatch = /^\/api\/conversations\/([^/]+)\/(.+)$/.exec(p)
  if (conversationMatch) {
    const [, id, tail] = conversationMatch
    if (tail === 'mcp' && method === 'GET') return json(selectionView(state, id))
    if (tail === 'mcp' && method === 'PUT') {
      const request = body()
      if (id === busy || state.refuseSelection) return json({ error: 'The conversation has queued or running work; change MCP tools when it is idle.', code: 'conversation_busy' }, 409)
      const selected = state.selections[id] ??= {}
      for (const change of request.servers) {
        const row = selected[change.serverId] ??= { enabled: false, tools: {} }
        row.enabled = change.enabled
        for (const tool of change.tools) row.tools[tool.name] = tool.enabled
      }
      return json(selectionView(state, id))
    }
    // M3: a server's resources and templates, attaching one, and completions.
    if (tail === 'mcp/resources' && method === 'GET') {
      const serverId = url.searchParams.get('serverId')
      if (!state.selections[id]?.[serverId]?.enabled) return json({ error: 'That server is off in this conversation.' }, 409)
      return json({ serverId, ...structuredClone(resourcePages[url.searchParams.get('cursor') ?? '']) })
    }
    if (tail === 'mcp/resources/attach' && method === 'POST') {
      const request = body()
      if (request.uri === 'file:///repo/LICENSE') return json({ error: 'The resource is empty; nothing was attached.' }, 422)
      if (request.uri === 'repo://acme/web/issues/8') return json({ error: 'github could not be reached: connection refused.' }, 502)
      const staged = state.staged[id] ??= []
      const last = request.uri?.split('/').at(-1)
      const fileName = last === undefined ? `issue-${request.arguments.number}.json` : last.includes('.') ? last : `issue-${last}.json`
      const file = stagedFile(staged.length + 1, fileName, fileName.endsWith('.md') ? 'text/markdown' : 'application/json')
      staged.push(file)
      return json({ attachments: [file] }, 201)
    }
    if (tail === 'mcp/complete' && method === 'POST') {
      const request = body()
      if (state.completionDelay > 0) await new Promise(resolve => setTimeout(resolve, state.completionDelay))
      const values = (completionValues[request.argument] ?? []).filter(value => value.startsWith(request.value))
      return json({ values, total: values.length, hasMore: false })
    }
    if (tail === 'attachments' && method === 'GET') return json(state.staged[id] ?? [])
    if (state.receipts && id === chat && (tail === 'runs' || tail === 'tool-executions')) return json(receiptRows()[tail === 'runs' ? 'runs' : 'toolExecutions'])
    if (tail === 'commands' && method === 'POST') {
      const request = body()
      if (request.name === 'github-review') return json({ error: 'The prompt review_pr needs its required argument repo.', code: 'mcp_prompt_arguments_missing' }, 422)
      state.commandCount += 1
      // /mcp off docs from a channel or the composer: the panel must show it afterwards.
      if (request.arguments === 'on docs') state.selections[id][docs].enabled = true
      return json({ command: 'mcp', outcome: 'reply', disposition: 'mcp_updated', tone: 'success', conversation: null, turn: null,
        message: 'docs is now on in this conversation.\n\ngithub · connected · 2 of 3 tools on\ndocs · failed · 1 of 1 tools on\n  Connection refused (docs.mcp.example.com:443).' })
    }
    if (tail === 'messages') return json(snapshot(id).messages)
    if (['runs', 'tool-executions', 'compactions', 'exec-jobs', 'attachments', 'reasoning-messages'].includes(tail)) return json([])
    if (tail === 'subagents') return json({ items: [] })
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

const settingsNavigation = { view: 'settings', agentId: agentA, conversationId: chat, settingsSection: 'mcp', settingsRegistry: 'mcp', wikiPageId: null, chatMode: 'conversation' }
const chatNavigation = { view: 'chat', agentId: agentA, conversationId: chat, settingsSection: 'connections', settingsRegistry: 'providers', wikiPageId: null, chatMode: 'conversation' }

async function open({ viewport = { width: 1440, height: 900 }, navigation, forcedColors = 'none', setup = null } = {}) {
  const state = fixture()
  setup?.(state)
  const context = await browser.newContext({ viewport, locale: 'en-US', colorScheme: 'dark', forcedColors, reducedMotion: 'reduce' })
  const page = await context.newPage()
  page.setDefaultTimeout(10_000)
  page.on('pageerror', (error) => state.errors.push('page error: ' + error.message))
  page.on('requestfailed', (request) => {
    let body = null
    try { body = request.postDataJSON() } catch { body = null }
    state.failed.push({ path: new URL(request.url()).pathname, body, failure: request.failure()?.errorText })
  })
  page.on('requestfinished', (request) => { const url = new URL(request.url()); state.finished.push({ path: url.pathname, search: url.search }) })
  page.on('console', (message) => {
    if (message.type() === 'error' && !/Failed to load resource/.test(message.text())) state.errors.push('console: ' + message.text())
  })
  await page.addInitScript(pageSetup)
  await page.addInitScript(([key, value]) => sessionStorage.setItem(key, value), [WORKSPACE_NAVIGATION_KEY, JSON.stringify(navigation)])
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
  await page.goto(origin + '/#/' + navigation.view)
  const emitState = async (conversationId, options) => {
    const match = `/conversations/${conversationId}/events`
    await page.waitForFunction((value) => window.__sources.some(source => source.readyState !== 2 && source.url.includes(value)), match)
    await page.evaluate(([value, data]) => window.__emit(value, 'conversation-state', data), [match, snapshot(conversationId, options)])
  }
  const shot = async (name) => { if (screenshots) await page.screenshot({ path: `${screenshots}/${name}.png`, fullPage: false }) }
  const overflow = () => page.evaluate(() => {
    const wide = [...document.querySelectorAll('body *')].filter(element => {
      const box = element.getBoundingClientRect()
      return box.width > 0 && box.right > innerWidth + 1 && getComputedStyle(element).position !== 'fixed'
        && !element.closest('.primary-navigation, .file-diff-rows, .mcp-code')
    }).map(element => `${element.tagName.toLowerCase()}.${[...element.classList].join('.')}`)
    return { scroll: document.scrollingElement.scrollWidth - innerWidth, wide: wide.slice(0, 5) }
  })
  return { context, page, state, emitState, shot, overflow }
}

const secretFree = (state) => {
  for (const text of state.responses) assert.equal(text.includes(SECRET) || text.includes(HEADER_SECRET), false, 'a response echoed a credential')
}

try {
  server = await createServer({ root: root + '/web', configFile: root + '/web/vite.config.ts', server: { host: '127.0.0.1', port: 0 }, logLevel: 'error' })
  await server.listen()
  browser = await chromium.launch({ headless: true, executablePath: process.env.HARNESS_TEST_CHROMIUM_EXECUTABLE || undefined })

  // 1. Settings → MCP servers: registry, status, tools, review and the server form.
  {
    const { context, page, state, shot } = await open({ navigation: settingsNavigation })
    const rail = page.locator('[data-view="settings"] .workspace-rail')
    const content = page.locator('[data-view="settings"] .workspace-content')
    await check('the MCP servers registry tab sits beside Providers and Channels and lists servers with status', async () => {
      const tabs = rail.getByRole('navigation', { name: 'Settings registries' })
      await tabs.getByRole('button', { name: 'MCP servers' }).waitFor()
      assert.deepEqual(await tabs.getByRole('button').allTextContents(), ['Providers', 'Channels', 'MCP servers'])
      assert.equal(await tabs.getByRole('button', { name: 'MCP servers' }).getAttribute('aria-current'), 'true')
      await rail.getByRole('button', { name: /github/ }).waitFor()
      assert.deepEqual(await rail.locator('.provider-card-select').evaluateAll(items => items.map(item =>
        [item.querySelector('strong').textContent, item.querySelector('.status-chip').textContent, item.querySelector('.status-chip').className])),
      [['github', 'Connected', 'status-chip reachable'], ['docs', 'Failed', 'status-chip unavailable']])
      assert.equal(await rail.locator('.count-badge .visually-hidden').textContent(), '2 MCP servers')
      await content.getByRole('heading', { name: 'MCP servers', level: 3 }).waitFor()
      await shot('desktop-settings-intro')
    })
    await check('a server shows its status, facts and untrusted instructions', async () => {
      await rail.getByRole('button', { name: /github/ }).click()
      await content.getByRole('heading', { name: 'github', level: 2 }).waitFor()
      const status = content.getByRole('region', { name: 'Connection', exact: true })
      await status.locator('.status-chip', { hasText: 'Connected' }).waitFor()
      await status.getByText('2026-07-28').waitFor()
      await status.getByText('GitHub 1.4.2').waitFor()
      await status.getByText('Server instructions').click()
      await status.getByText('Prefer search_issues before creating issues.').waitFor()
    })
    const tools = content.getByRole('region', { name: 'Tools' })
    const row = (name) => tools.getByRole('listitem').filter({ has: page.locator('code', { hasText: new RegExp(`^${name}$`) }) })
    await check('the tools table hides removed tools and explains pending, unsafe and read-only tools', async () => {
      await row('search_issues').waitFor()
      assert.deepEqual(await tools.locator('.mcp-tool-name code').allTextContents(), ['search_issues', 'create_issue', 'run_script'])
      await tools.getByText('1 tool the server no longer lists is hidden and never offered to the model.').waitFor()
      await tools.getByText('3 tools advertised · 1 tool on by default (~1.3k tokens)').waitFor()
      await row('search_issues').getByText('Read-only', { exact: true }).waitFor()
      await row('search_issues').getByText('The model sees github__search_issues').waitFor()
      await row('run_script').getByText('Not offered').waitFor()
      await row('run_script').getByText(/never offered to the model: Its input schema uses a remote \$ref/).waitFor()
      await row('create_issue').getByText('Changed · awaiting approval').waitFor()
      await tools.getByText('1 awaiting approval').waitFor()
      // A long description is clamped behind an expander.
      const more = row('search_issues').getByRole('button', { name: 'Show full description' })
      assert.equal(await more.getAttribute('aria-expanded'), 'false')
      await more.click()
      assert.equal(await row('search_issues').getByRole('button', { name: 'Show less' }).getAttribute('aria-expanded'), 'true')
      // The input schema viewer.
      await row('create_issue').getByText('Input schema').click()
      await row('create_issue').getByRole('region', { name: 'create_issue input schema' }).or(row('create_issue').locator('pre.mcp-code')).first().waitFor()
      assert.match(await row('create_issue').locator('pre.mcp-code').first().textContent(), /"repo"/)
      await shot('desktop-settings-tools')
    })
    await check('tool defaults and read-only flags save per tool', async () => {
      // Each toggle is saved at once; the checkbox shows the server's acknowledged value.
      await row('create_issue').getByLabel(/On by default/).click()
      await tools.getByText('3 tools advertised · 2 tools on by default (~3.1k tokens)').waitFor()
      await row('create_issue').getByLabel(/Read-only \(usable in Plan mode\)/).click()
      await row('create_issue').getByText('Read-only', { exact: true }).waitFor()
      assert.deepEqual(state.bodies.filter(item => item.path.includes('/tools/create_issue') && !item.path.endsWith('/approve')).map(item => item.body),
        [{ defaultEnabled: true }, { readOnly: true }])
      // Unmarking a tool the server calls read-only explains that its hint applies only with trusted annotations.
      assert.equal(await row('search_issues').getByText(/The server says this tool is read-only/).count(), 0)
      await row('search_issues').getByLabel(/Read-only \(usable in Plan mode\)/).click()
      await row('search_issues').getByText(/The server says this tool is read-only; that hint is used only when you trust its annotations/).waitFor()
      assert.deepEqual(state.bodies.filter(item => item.path.endsWith('/tools/search_issues')).map(item => item.body), [{ readOnly: false }])
    })
    await check('a pending definition shows a diff of old and new and is approved by its hash after confirmation', async () => {
      const pending = row('create_issue').locator('.mcp-pending')
      const diff = pending.locator('.file-diff-rows')
      await diff.waitFor()
      const changed = await diff.locator('.file-diff-remove code, .file-diff-add code').allTextContents()
      assert.equal(changed.length, 2)
      assert.match(changed[0], /^-.*Creates an issue in a repository\."/)
      assert.match(changed[1], /^\+.*notifies every watcher/)
      await pending.scrollIntoViewIfNeeded()
      await shot('desktop-settings-pending-diff')
      await pending.getByRole('button', { name: 'Approve the changed definition of create_issue' }).click()
      assert.equal(state.bodies.some(item => item.path.endsWith('/approve')), false, 'the first press only arms the approval')
      await pending.getByRole('button', { name: 'Confirm approval' }).click()
      await content.getByText(/create_issue: the changed definition is approved/).waitFor()
      assert.deepEqual(state.bodies.find(item => item.path.endsWith('/tools/create_issue/approve')).body, { pendingSha256: sha('b') })
      assert.equal(await row('create_issue').getByText('Changed · awaiting approval').count(), 0)
      assert.equal(await tools.getByText('1 awaiting approval').count(), 0)
    })
    await check('test connection reports a failure with its error and a success with the tool count', async () => {
      await rail.getByRole('button', { name: /docs/ }).click()
      const status = content.getByRole('region', { name: 'Connection', exact: true })
      await status.getByText('Connection refused (docs.mcp.example.com:443).').waitFor()
      await status.getByRole('button', { name: 'Test connection' }).click()
      await status.locator('.status-chip', { hasText: 'Failed' }).waitFor()
      assert.deepEqual(state.bodies.filter(item => item.path.endsWith('/test')).map(item => [item.path, item.body]),
        [[`/api/mcp/servers/${docs}/test`, { expectedRevision: 1 }]])
      await rail.getByRole('button', { name: /github/ }).click()
      await content.getByRole('region', { name: 'Connection', exact: true }).getByRole('button', { name: 'Test connection' }).click()
      await content.getByText('github: connected, 3 tools listed.').waitFor()
      await content.getByRole('region', { name: 'Connection', exact: true }).getByRole('button', { name: 'Refresh tools' }).click()
      await content.getByText('github: tool list refreshed.').waitFor()
    })
    await check('editing keeps a stored credential by default and replaces it only with a new value', async () => {
      const form = content.getByRole('region', { name: 'Server settings' })
      await form.getByText('A bearer token is stored.').waitFor()
      assert.equal(await form.getByRole('radio', { name: 'Keep it' }).isChecked(), true)
      assert.equal(await form.getByRole('button', { name: 'Save changes' }).isDisabled(), true, 'nothing to save yet')
      await form.getByLabel('Call timeout').fill('300')
      await form.getByRole('button', { name: 'Save changes' }).click()
      await content.getByText('github: settings saved.').waitFor()
      let put = state.bodies.filter(item => item.method === 'PUT' && item.path === `/api/mcp/servers/${github}`).at(-1).body
      assert.equal(put.callTimeoutSeconds, 300)
      assert.equal(put.expectedRevision, 4)
      assert.deepEqual(put.credential, { action: 'keep' })
      assert.equal('name' in put, false, 'the tool prefix is fixed')
      await form.getByRole('radio', { name: 'Replace it' }).check()
      const token = form.getByLabel('New bearer token')
      assert.equal(await token.getAttribute('type'), 'password')
      await token.fill(SECRET)
      await form.getByRole('button', { name: 'Save changes' }).click()
      await content.getByText('github: settings saved.').waitFor()
      put = state.bodies.filter(item => item.method === 'PUT' && item.path === `/api/mcp/servers/${github}`).at(-1).body
      assert.deepEqual(put.credential, { action: 'replace', token: SECRET })
      assert.equal(await form.getByRole('radio', { name: 'Keep it' }).isChecked(), true, 'the form returns to keep')
      assert.equal(await page.locator('input[type="password"]').count(), 0, 'no secret field stays filled or shown')
      secretFree(state)
    })
    await check('a stale revision is refused with a reload hint', async () => {
      state.servers.find(item => item.id === github).revision += 1
      const form = content.getByRole('region', { name: 'Server settings' })
      await form.getByLabel('Call timeout').fill('240')
      await form.getByRole('button', { name: 'Save changes' }).click()
      await content.getByRole('alert').getByText(/The server changed since it was read\. Reload the server/).waitFor()
    })
    await check('a new server is validated, refused fields are shown in place and the credential is write-only', async () => {
      await rail.getByRole('button', { name: /Add server/ }).click()
      await content.getByRole('heading', { name: 'Add MCP server', level: 2 }).waitFor()
      const form = content.getByRole('region', { name: 'New MCP server' })
      await form.getByRole('button', { name: 'Add server' }).click()
      await form.getByText('Use 1–32 lowercase letters, digits and hyphens, starting with a letter or digit.').waitFor()
      await form.getByText('Enter the server’s MCP endpoint URL.').waitFor()
      assert.equal(await page.evaluate(() => document.activeElement?.getAttribute('aria-invalid')), 'true', 'focus moves to the first invalid field')
      assert.equal(state.bodies.some(item => item.path === '/api/mcp/servers'), false)
      await form.getByLabel('Name').fill('lan-wiki')
      await form.getByText('lan-wiki__search').waitFor()
      await form.getByLabel('URL').fill('http://10.0.0.8:8080/mcp')
      await form.getByText(/Plain http:\/\/ is allowed only for a loopback or LAN server/).waitFor()
      await form.getByLabel(/Allow private network address/).check()
      await form.getByText(/Risk: Harness will then send requests from its own server to private and loopback addresses/).waitFor()
      assert.equal(await form.getByText(/Plain http:\/\//).count(), 0)
      await form.getByRole('button', { name: 'Legacy SSE' }).click()
      assert.equal(await form.getByRole('button', { name: 'Legacy SSE' }).getAttribute('aria-pressed'), 'true')
      await form.getByLabel('Method').selectOption('headers')
      await form.getByRole('button', { name: 'Add server' }).click()
      await form.getByText(/Header names use letters, digits and -/).waitFor()
      await form.getByRole('textbox', { name: 'Name', exact: true }).nth(1).fill('X-Api-Key')
      await form.locator('.mcp-header-row input[type="password"]').fill(HEADER_SECRET)
      await shot('desktop-settings-new-server')
      // The server's own refusal of a field is shown at that field.
      await form.getByLabel('URL').fill('https://refused.example/mcp')
      await form.getByRole('button', { name: 'Add server' }).click()
      await form.getByText('The URL resolves to a private address; allow private network addresses to use it.').waitFor()
      assert.equal(await form.getByLabel('URL').getAttribute('aria-invalid'), 'true')
      assert.equal(await form.locator('.mcp-header-row input[type="password"]').inputValue(), '', 'a submitted secret is cleared')
      await form.locator('.mcp-header-row input[type="password"]').fill(HEADER_SECRET)
      await form.getByLabel('URL').fill('http://10.0.0.8:8080/mcp')
      await form.getByRole('button', { name: 'Add server' }).click()
      await content.getByText('lan-wiki added. Test the connection to list its tools.').waitFor()
      const posted = state.bodies.filter(item => item.path === '/api/mcp/servers').at(-1).body
      assert.deepEqual(posted, { name: 'lan-wiki', url: 'http://10.0.0.8:8080/mcp', transport: 'sse', authKind: 'headers', allowPrivateNetwork: true,
        trustAnnotations: false, defaultEnabled: false, offerPrompts: true, connectTimeoutSeconds: 30, callTimeoutSeconds: 120, resultModelBytes: 32768,
        credential: { action: 'replace', headers: { 'X-Api-Key': HEADER_SECRET } } })
      await content.getByRole('heading', { name: 'lan-wiki', level: 2 }).waitFor()
      await content.getByText('Stored headers: X-Api-Key.').waitFor()
      assert.equal(await page.locator('input[type="password"]').count(), 0)
      await rail.getByRole('button', { name: /lan-wiki/ }).locator('.status-chip', { hasText: 'Not checked' }).waitFor()
      await content.getByRole('region', { name: 'Connection', exact: true }).getByRole('button', { name: 'Test connection' }).click()
      await row('fetch_page').waitFor()
      secretFree(state)
    })
    await check('deleting a server needs confirmation and sends its revision', async () => {
      const danger = content.getByRole('region', { name: 'Delete server' })
      await danger.getByRole('button', { name: 'Delete lan-wiki' }).click()
      await danger.getByText(/Its tools disappear from every conversation/).first().waitFor()
      await danger.getByRole('button', { name: 'Confirm deletion' }).click()
      await content.getByText('lan-wiki deleted.').waitFor()
      assert.equal(await rail.getByRole('button', { name: /lan-wiki/ }).count(), 0)
      assert.ok(state.bodies.some(item => item.method === 'DELETE' && item.path === `/api/mcp/servers/${created}?expectedRevision=1`))
    })
    await check('settings: no unexpected requests or page errors', () => assert.deepEqual(state.errors, []))
    await context.close()
  }

  // 1b. A connection attempt in progress is polled until it settles.
  {
    const { context, page, state } = await open({ navigation: settingsNavigation, setup: value => {
      Object.assign(value.servers[1], { status: 'connecting', lastError: null }); value.connectingReads = 2 } })
    const card = page.locator('[data-view="settings"] .workspace-rail').getByRole('button', { name: /docs/ })
    await check('a connecting server is re-read while the attempt runs and shows its settled status', async () => {
      await card.locator('.status-chip.checking', { hasText: 'Connecting' }).waitFor()
      await card.locator('.status-chip.reachable', { hasText: 'Connected' }).waitFor()
      const reads = state.requests.filter(item => item.method === 'GET' && item.path === '/api/mcp/servers').length
      await page.waitForTimeout(2_500)
      assert.equal(state.requests.filter(item => item.method === 'GET' && item.path === '/api/mcp/servers').length, reads, 'polling stops once nothing is connecting')
    })
    await check('connecting: no unexpected requests or page errors', () => assert.deepEqual(state.errors, []))
    await context.close()
  }

  // 2. The conversation header's MCP control and panel.
  {
    const { context, page, state, emitState, shot } = await open({ navigation: chatNavigation })
    await page.locator('#messages-title', { hasText: 'Triage parser issues' }).waitFor()
    await emitState(chat)
    const control = page.locator('.conversation-mcp-button')
    await check('the header shows the conversation’s MCP summary beside Provider, Model and Thinking', async () => {
      await control.getByText('2 tools · ~3.1k tokens').waitFor()
      const order = await page.locator('[data-view="chat"] .workspace-content > .workspace-header .workspace-toolbar > *')
        .evaluateAll(items => items.map(item => item.querySelector('span')?.textContent ?? item.textContent))
      assert.deepEqual(order.slice(0, 4), ['Provider', 'Model', 'Thinking', 'MCP'])
      assert.equal(await control.textContent(), 'MCP 2 tools · ~3.1k tokens')
      assert.equal(await control.getAttribute('aria-haspopup'), 'dialog')
      await shot('desktop-chat-header')
    })
    const dialog = page.getByRole('dialog', { name: 'MCP tools' })
    await check('the panel lists every server with status, per-server totals and a running total', async () => {
      const reads = state.requests.filter(item => item.path === `/api/conversations/${chat}/mcp`).length
      await control.click()
      await dialog.waitFor()
      assert.ok(state.requests.filter(item => item.path === `/api/conversations/${chat}/mcp`).length > reads, 'opening re-reads the selection')
      const servers = dialog.getByRole('list', { name: 'MCP servers' }).locator(':scope > li')
      assert.equal(await servers.count(), 2)
      await servers.nth(0).getByText('2 of 3 tools · ~3.1k tokens').waitFor()
      await servers.nth(1).getByText('Off · 1 of 1 tool checked').waitFor()
      await servers.nth(1).locator('.status-chip', { hasText: 'Failed' }).waitFor()
      assert.equal(await dialog.getByRole('switch', { name: 'github' }).isChecked(), true)
      assert.equal(await dialog.getByRole('switch', { name: 'docs' }).isChecked(), false)
      await dialog.getByText('Selected: 2 tools · ~3.1k tokens').waitFor()
      assert.equal(await dialog.getByRole('button', { name: 'Save' }).isDisabled(), true)
    })
    await check('every advertised tool has its own checkbox, badges, notes and token estimate', async () => {
      await dialog.getByRole('button', { name: 'Show github tools' }).click()
      const tools = dialog.getByRole('list', { name: 'github tools' })
      assert.deepEqual(await tools.locator('.mcp-panel-tool-name code').allTextContents(), ['search_issues', 'create_issue', 'run_script'])
      const search = tools.getByRole('checkbox', { name: /search_issues/ })
      assert.equal(await search.isChecked(), true)
      await tools.getByRole('listitem').filter({ hasText: 'search_issues' }).getByText('Read-only').waitFor()
      await tools.getByRole('listitem').filter({ hasText: 'create_issue' }).getByText('Changed · approved version used').waitFor()
      await tools.getByRole('listitem').filter({ hasText: 'run_script' }).getByText(/Unavailable: Not offered: Its input schema uses a remote/).waitFor()
      await tools.getByRole('listitem').filter({ hasText: 'search_issues' }).getByText('~1.3k tokens').waitFor()
      await shot('desktop-chat-panel')
    })
    await check('pruning, all/none and the server switch update the totals before saving', async () => {
      const tools = dialog.getByRole('list', { name: 'github tools' })
      await tools.getByRole('checkbox', { name: /create_issue/ }).uncheck()
      await dialog.getByText('Selected: 1 tool · ~1.3k tokens').waitFor()
      await dialog.getByRole('button', { name: 'Select no github tools' }).click()
      await dialog.getByText('Selected: 0 tools · ~0 tokens').waitFor()
      await dialog.getByRole('button', { name: 'Select every github tool' }).click()
      // The unsafe tool is checked but reaches no model.
      await dialog.getByText('Selected: 2 tools · ~3.1k tokens').waitFor()
      assert.equal(await tools.getByRole('checkbox', { name: /run_script/ }).isChecked(), true)
      await tools.getByRole('checkbox', { name: /create_issue/ }).uncheck()
      await dialog.getByRole('switch', { name: 'docs' }).check()
      await dialog.getByText('Selected: 2 tools · ~1.9k tokens').waitFor()
      assert.equal(await dialog.getByRole('button', { name: 'Save' }).isDisabled(), false)
    })
    await check('Save sends only the changes and the header shows the saved selection', async () => {
      await dialog.getByRole('button', { name: 'Save' }).click()
      await dialog.waitFor({ state: 'detached' })
      const put = state.bodies.filter(item => item.method === 'PUT' && item.path === `/api/conversations/${chat}/mcp`)
      assert.deepEqual(put.map(item => item.body), [{ servers: [
        { serverId: github, enabled: true, tools: [{ name: 'create_issue', enabled: false }, { name: 'run_script', enabled: true }] },
        { serverId: docs, enabled: true, tools: [] }] }])
      await control.getByText('2 tools · ~1.9k tokens').waitFor()
      assert.equal(await page.evaluate(() => document.activeElement?.classList.contains('conversation-mcp-button')), true, 'focus returns to the control')
      // An enabled failing server is flagged on the control.
      assert.equal(await control.getAttribute('data-attention'), 'true')
    })
    await check('keyboard: the control opens with Enter, the switch toggles with Space and Escape closes without saving', async () => {
      await control.focus()
      await page.keyboard.press('Enter')
      await dialog.waitFor()
      const docsSwitch = dialog.getByRole('switch', { name: 'docs' })
      await docsSwitch.focus()
      await page.keyboard.press('Space')
      assert.equal(await docsSwitch.isChecked(), false)
      await dialog.getByText('Selected: 1 tool · ~1.3k tokens').waitFor()
      await page.keyboard.press('Escape')
      await dialog.waitFor({ state: 'detached' })
      assert.equal(await page.evaluate(() => document.activeElement?.classList.contains('conversation-mcp-button')), true)
      assert.equal(state.bodies.filter(item => item.method === 'PUT' && item.path.endsWith('/mcp')).length, 1, 'Escape discards the draft')
    })
    await check('a refusal while a turn was queued keeps the choices and explains the lock', async () => {
      state.refuseSelection = true
      await control.click()
      await dialog.waitFor()
      await dialog.getByRole('switch', { name: 'docs' }).uncheck()
      await dialog.getByRole('button', { name: 'Save' }).click()
      await dialog.getByRole('alert').getByText(/change MCP tools when it is idle\. Conversation selection is locked while queued or running work exists\. Your choices are kept/).waitFor()
      assert.equal(await dialog.getByRole('switch', { name: 'docs' }).isChecked(), false)
      state.refuseSelection = false
      await dialog.getByRole('button', { name: 'Cancel' }).click()
      await dialog.waitFor({ state: 'detached' })
    })
    await check('/mcp is offered in the slash menu; its reply renders and the panel re-reads the selection', async () => {
      const composer = page.locator('#message')
      await composer.click()
      await composer.pressSequentially('/m')
      const option = page.getByRole('listbox', { name: 'Slash commands' }).getByRole('option', { name: /\/mcp/ })
      await option.waitFor()
      await option.getByText('[on|off|tools|tool|reconnect] [server] [tool]').waitFor()
      await page.keyboard.press('Enter')
      // The selection was turned off for docs above; /mcp on docs turns it on from the command.
      state.selections[chat][docs].enabled = false
      await composer.pressSequentially('on docs')
      const reads = state.requests.filter(item => item.method === 'GET' && item.path === `/api/conversations/${chat}/mcp`).length
      await page.keyboard.press('Enter')
      const notice = page.locator('.slash-command-notice.success')
      await notice.getByText(/docs is now on in this conversation\./).waitFor()
      assert.match(await notice.locator('.slash-command-notice-text').textContent(), /github · connected · 2 of 3 tools on\ndocs · failed/, 'line breaks are kept')
      await page.waitForFunction(() => document.querySelector('.conversation-mcp-button')?.textContent?.includes('~1.9k'))
      assert.ok(state.requests.filter(item => item.method === 'GET' && item.path === `/api/conversations/${chat}/mcp`).length > reads, 'the reply refreshes the selection')
      await shot('desktop-chat-mcp-command')
    })
    await check('a running turn locks the panel with the model selector’s explanation', async () => {
      await page.locator('[data-view="chat"] .workspace-rail').getByRole('button', { name: /Busy conversation/ }).click()
      await page.locator('#messages-title', { hasText: 'Busy conversation' }).waitFor()
      await emitState(busy, { running: true })
      await page.locator('.provider-switch-note', { hasText: 'Conversation selection is locked while queued or running work exists.' }).first().waitFor()
      assert.equal(await page.locator('#conversation-model').isDisabled(), true)
      await control.getByText('1 tool · ~1.3k tokens').waitFor()
      await control.click()
      await dialog.waitFor()
      await dialog.getByRole('status').getByText('Conversation selection is locked while queued or running work exists.').waitFor()
      assert.equal(await dialog.getByRole('switch', { name: 'github' }).isDisabled(), true)
      assert.equal(await dialog.getByRole('button', { name: 'Save' }).isDisabled(), true)
      await shot('desktop-chat-panel-locked')
      await page.keyboard.press('Escape')
      await dialog.waitFor({ state: 'detached' })
    })
    await check('chat: no credential in any response, no unexpected requests or page errors', () => { secretFree(state); assert.deepEqual(state.errors, []) })
    await context.close()
  }

  // 3. Phones: one pane in Settings, a full-screen sheet for the panel, nothing wider than 320 px.
  for (const width of [390, 320]) {
    const viewport = { width, height: 844 }
    {
      const { context, page, state, shot, overflow } = await open({ viewport, navigation: settingsNavigation })
      await check(`phone ${width}: the registry rail and a server's detail fit`, async () => {
        const frame = page.locator('[data-view="settings"]')
        await frame.getByRole('button', { name: 'Settings', exact: true }).click()
        const rail = frame.locator('.workspace-rail')
        await rail.getByRole('button', { name: 'MCP servers' }).waitFor()
        await rail.getByRole('button', { name: /github/ }).waitFor()
        assert.deepEqual(await overflow(), { scroll: 0, wide: [] })
        await shot(`phone-${width}-settings-rail`)
        await rail.getByRole('button', { name: /github/ }).click()
        const content = frame.locator('.workspace-content')
        await content.getByRole('heading', { name: 'github', level: 2 }).waitFor()
        await content.getByRole('region', { name: 'Tools' }).locator('.mcp-tool').first().waitFor()
        assert.deepEqual(await overflow(), { scroll: 0, wide: [] })
        await shot(`phone-${width}-settings-server`)
        await content.getByRole('region', { name: 'Server settings' }).getByLabel('URL').scrollIntoViewIfNeeded()
        await shot(`phone-${width}-settings-form`)
        await frame.getByRole('button', { name: 'Settings', exact: true }).click()
        await rail.getByRole('button', { name: /Add server/ }).click()
        const form = content.getByRole('region', { name: 'New MCP server' })
        await form.getByLabel('Method').selectOption('headers')
        await form.getByRole('button', { name: 'Add header' }).click()
        assert.deepEqual(await overflow(), { scroll: 0, wide: [] })
      })
      await check(`phone ${width} settings: no unexpected requests or page errors`, () => assert.deepEqual(state.errors, []))
      await context.close()
    }
    {
      const { context, page, state, emitState, shot, overflow } = await open({ viewport, navigation: chatNavigation })
      await page.locator('#messages-title', { hasText: 'Triage parser issues' }).waitFor()
      await emitState(chat)
      await check(`phone ${width}: the MCP control takes its own header row and the panel is a full-screen sheet`, async () => {
        const control = page.locator('.conversation-mcp-button')
        await control.getByText('2 tools · ~3.1k tokens').waitFor()
        const [header, button] = await Promise.all([page.locator('[data-view="chat"] .workspace-content > .workspace-header .workspace-toolbar').boundingBox(), control.boundingBox()])
        assert.ok(Math.abs(button.width - header.width) < 2, 'the control spans the toolbar row')
        assert.deepEqual(await overflow(), { scroll: 0, wide: [] })
        await shot(`phone-${width}-chat-header`)
        await control.click()
        const dialog = page.getByRole('dialog', { name: 'MCP tools' })
        await dialog.waitFor()
        await dialog.getByRole('button', { name: 'Show github tools' }).click()
        const box = await dialog.boundingBox()
        assert.deepEqual([Math.round(box.width), Math.round(box.height)], [width, 844])
        const wide = await dialog.evaluate(element => [...element.querySelectorAll('*')].filter(child => child.getBoundingClientRect().right > innerWidth + 1)
          .map(child => `${child.tagName.toLowerCase()}.${[...child.classList].join('.')}`).slice(0, 5))
        assert.deepEqual(wide, [])
        await shot(`phone-${width}-chat-panel`)
      })
      await check(`phone ${width} chat: no unexpected requests or page errors`, () => assert.deepEqual(state.errors, []))
      await context.close()
    }
  }

  // 4. Forced colours: selection and status stay distinguishable with system colours.
  {
    const { context, page, state, emitState, shot } = await open({ navigation: settingsNavigation, forcedColors: 'active' })
    const systemColor = (property, value) => page.evaluate(([name, color]) => {
      const probe = document.createElement('span'); probe.style[name] = color; probe.style.forcedColorAdjust = 'none'; document.body.append(probe)
      const result = getComputedStyle(probe)[name]; probe.remove(); return result
    }, [property, value])
    await check('forced colors: the current registry tab and the selected server use Highlight; tool cards keep a border', async () => {
      const rail = page.locator('[data-view="settings"] .workspace-rail')
      await rail.getByRole('button', { name: /github/ }).click()
      const highlight = await systemColor('backgroundColor', 'Highlight')
      assert.equal(await rail.getByRole('button', { name: 'MCP servers' }).evaluate(element => getComputedStyle(element).backgroundColor), highlight)
      assert.equal(await rail.getByRole('button', { name: /github/ }).evaluate(element => getComputedStyle(element).backgroundColor), highlight)
      const card = page.locator('.mcp-tool').first()
      await card.waitFor()
      assert.equal(await card.evaluate(element => getComputedStyle(element).borderTopStyle), 'solid')
      await shot('desktop-forced-colors-settings')
    })
    await check('forced colors: the transport choice shows the pressed option with Highlight', async () => {
      const content = page.locator('[data-view="settings"] .workspace-content')
      const pressed = content.getByRole('button', { name: 'Auto', exact: true })
      assert.equal(await pressed.evaluate(element => getComputedStyle(element).backgroundColor), await systemColor('backgroundColor', 'Highlight'))
    })
    await check('forced colors settings: no unexpected requests or page errors', () => assert.deepEqual(state.errors, []))
    await context.close()
    const chatPage = await open({ navigation: chatNavigation, forcedColors: 'active' })
    await chatPage.page.locator('#messages-title', { hasText: 'Triage parser issues' }).waitFor()
    await chatPage.emitState(chat)
    await check('forced colors: the panel has a system border and its server cards stay outlined', async () => {
      await chatPage.page.locator('.conversation-mcp-button').click()
      const dialog = chatPage.page.getByRole('dialog', { name: 'MCP tools' })
      await dialog.waitFor()
      const canvasText = await chatPage.page.evaluate(() => { const probe = document.createElement('span'); probe.style.color = 'CanvasText'; document.body.append(probe); const value = getComputedStyle(probe).color; probe.remove(); return value })
      assert.equal(await dialog.locator('.mcp-panel-server').first().evaluate(element => getComputedStyle(element).borderTopColor), canvasText)
      await chatPage.shot('desktop-forced-colors-panel')
    })
    await check('forced colors chat: no unexpected requests or page errors', () => assert.deepEqual(chatPage.state.errors, []))
    await chatPage.context.close()
  }

  // 5. M3 in Settings: what a server offers, its prompts as commands, resource counts, Harness's resource tools
  //    and the "Offer prompts as commands" switch.
  {
    const { context, page, state, shot } = await open({ navigation: settingsNavigation, setup: withResourceTools })
    const rail = page.locator('[data-view="settings"] .workspace-rail')
    const content = page.locator('[data-view="settings"] .workspace-content')
    const prompts = content.getByRole('region', { name: 'Prompts', exact: true })
    const promptRow = (name) => prompts.locator('.mcp-prompt').filter({ has: page.locator('.mcp-tool-name code', { hasText: name }) })
    await check('M3 settings: a server shows what it offers, its resource counts and its prompts with their commands and arguments', async () => {
      await rail.getByRole('button', { name: /github/ }).click()
      const status = content.getByRole('region', { name: 'Connection', exact: true })
      await status.locator('div', { has: page.getByText('Offers', { exact: true }) }).getByText('Prompts, Resources, Completions').waitFor()
      await status.locator('div', { has: page.getByText('Resources', { exact: true }) }).getByText('3 resources · 2 templates').waitFor()
      await prompts.getByText('2 prompts listed · 1 offered as slash command').waitFor()
      assert.ok(state.requests.some(item => item.method === 'GET' && item.path === `/api/mcp/servers/${github}/prompts`))
      assert.deepEqual(await prompts.locator('.mcp-prompt .mcp-tool-name code').allTextContents(), ['/github-review', 'triage', 'old_summary'])
      const review = promptRow('/github-review')
      await review.getByText('Review a pull request').waitFor()
      await review.getByText('Server prompt review_pr').waitFor()
      assert.deepEqual(await review.getByRole('list', { name: 'review_pr arguments' }).getByRole('listitem').evaluateAll(items => items.map(item =>
        [...item.children].map(child => child.textContent))), [['repo', 'required', 'Repository', 'owner/name'], ['focus', 'optional']])
      await promptRow('triage').getByText('Not offered', { exact: true }).waitFor()
      await promptRow('triage').getByText('Not offered as a command: The command /github-triage is already a workspace template.').waitFor()
      const removed = promptRow('old_summary')
      await removed.getByText(/^Removed /).waitFor()
      assert.match(await removed.getAttribute('class'), /\bremoved\b/, 'a removed prompt is de-emphasized')
      assert.equal(await removed.evaluate(element => Number(getComputedStyle(element).opacity) < 1), true)
      await prompts.scrollIntoViewIfNeeded()
      await shot('desktop-settings-prompts')
    })
    const tools = content.getByRole('region', { name: 'Tools' })
    const toolRow = (name) => tools.locator('.mcp-tool').filter({ has: page.locator('.mcp-tool-name code', { hasText: new RegExp(`^${name}$`) }) })
    await check('M3 settings: Harness resource tools are labelled, explained and have no read-only switch', async () => {
      for (const [name, summary] of [['harness:read_resource', /read one of this server’s resources by URI/], ['harness:list_resources', /list this server’s resources and resource templates/]]) {
        const row = toolRow(name)
        await row.getByText('Resources · by Harness').waitFor()
        await row.getByText(summary).waitFor()
        assert.equal(await row.getByLabel(/Read-only \(usable in Plan mode\)/).count(), 0, `${name} has no read-only switch`)
        assert.equal(await row.getByLabel('On by default').count(), 1)
      }
      assert.equal(await toolRow('create_issue').getByLabel(/Read-only \(usable in Plan mode\)/).count(), 1, 'server tools keep theirs')
      assert.equal(await toolRow('create_issue').getByText('Resources · by Harness').count(), 0)
      await toolRow('harness:read_resource').getByLabel('On by default').click()
      await toolRow('harness:read_resource').getByLabel('On by default').and(page.locator(':checked')).waitFor()
      assert.deepEqual(state.bodies.filter(item => item.path.endsWith('/tools/harness%3Aread_resource')).map(item => [item.method, item.body]),
        [['PUT', { defaultEnabled: true }]])
    })
    await check('M3 settings: “Offer prompts as commands” saves through the revisioned form and the prompt list follows', async () => {
      const form = content.getByRole('region', { name: 'Server settings' })
      const offer = form.getByLabel('Offer prompts as commands')
      assert.equal(await offer.isChecked(), true)
      const reads = () => state.requests.filter(item => item.method === 'GET' && item.path === `/api/mcp/servers/${github}/prompts`).length
      const before = reads()
      await offer.uncheck()
      await form.getByRole('button', { name: 'Save changes' }).click()
      await content.getByText('github: settings saved.').waitFor()
      const puts = () => state.bodies.filter(item => item.method === 'PUT' && item.path === `/api/mcp/servers/${github}`).map(item => item.body)
      const expected = (revision, offerPrompts) => ({ expectedRevision: revision, url: 'https://github.mcp.example.com/mcp', transport: 'auto', authKind: 'bearer',
        allowPrivateNetwork: false, trustAnnotations: false, defaultEnabled: true, offerPrompts, connectTimeoutSeconds: 30, callTimeoutSeconds: 120,
        resultModelBytes: 32768, credential: { action: 'keep' } })
      assert.deepEqual(puts(), [expected(4, false)])
      await prompts.getByText('2 prompts listed · not offered as commands').waitFor()
      await prompts.getByText(/“Offer prompts as commands” is off/).waitFor()
      assert.ok(reads() > before, 'saving a changed offer re-reads the prompts')
      assert.equal(await offer.isChecked(), false, 'the form shows the saved value')
      await offer.check()
      await form.getByRole('button', { name: 'Save changes' }).click()
      await prompts.getByText('2 prompts listed · 1 offered as slash command').waitFor()
      assert.deepEqual(puts(), [expected(4, false), expected(5, true)])
    })
    await check('M3 settings: no unexpected requests or page errors', () => assert.deepEqual(state.errors, []))
    await context.close()
  }

  // 6. M3 in the chat: MCP prompts in the slash menu with argument completion, the resource picker, and Attach
  //    on the resource links of an MCP tool receipt.
  {
    const { context, page, state, emitState, shot } = await open({ navigation: chatNavigation, setup: value => {
      withResourceTools(value); value.receipts = true } })
    await page.locator('#messages-title', { hasText: 'Triage parser issues' }).waitFor()
    await emitState(chat, { receipts: true })
    const composer = page.locator('#message')
    const completions = () => state.bodies.filter(item => item.path === `/api/conversations/${chat}/mcp/complete`).map(item => item.body)
    const promptRef = { type: 'prompt', name: 'review_pr' }
    // Several edits in one task: debouncing must leave one request for the last value, however slow the machine.
    const typeAtOnce = (locator, ...edits) => locator.evaluate((element, steps) => {
      element.focus()
      for (const step of steps) step === '\b' ? document.execCommand('delete') : document.execCommand('insertText', false, step)
    }, edits)
    const suggestions = page.getByRole('listbox', { name: /^Suggestions for / })
    await check('M3 chat: the slash menu offers the MCP prompt with its server, description and argument hint', async () => {
      await composer.click()
      await composer.pressSequentially('/g')
      const option = page.getByRole('listbox', { name: 'Slash commands' }).getByRole('option', { name: /\/github-review/ })
      await option.waitFor()
      await option.getByText('repo=<…> [focus=<…>]').waitFor()
      await option.getByText('MCP · github').waitFor()
      await option.getByText('github: Review a pull request').waitFor()
      await shot('desktop-chat-mcp-prompt-menu')
      await page.keyboard.press('Tab')
      assert.equal(await composer.inputValue(), '/github-review ')
    })
    await check('M3 chat: argument help marks the current argument and suggests values for it after a pause', async () => {
      const menu = page.locator('.mcp-argument-menu')
      await menu.getByText('MCP · github').waitFor()
      assert.deepEqual(await menu.getByRole('list', { name: '/github-review arguments' }).getByRole('listitem').evaluateAll(items =>
        items.map(item => [item.textContent, item.getAttribute('aria-current')])), [['reporequired', 'true'], ['focusoptional', null]])
      await suggestions.getByRole('option').first().waitFor()
      assert.deepEqual(await suggestions.getByRole('option').allTextContents(), ['acme/web', 'acme/api', 'other/lib'])
      assert.deepEqual(completions(), [{ serverId: github, ref: promptRef, argument: 'repo', value: '', context: null }])
      assert.equal(await composer.getAttribute('aria-controls'), await suggestions.getAttribute('id'))
      assert.equal(await composer.getAttribute('aria-expanded'), 'true')
      assert.equal(await composer.getAttribute('aria-activedescendant'), null, 'no suggestion is active until chosen')
    })
    await check('M3 chat: typing is debounced into one request and a changed value cancels the request in flight', async () => {
      await typeAtOnce(composer, 'a', 'c')
      await page.waitForFunction(() => document.querySelectorAll('[role="listbox"][aria-label="Suggestions for repo"] [role="option"]').length === 2)
      assert.deepEqual(completions().slice(1), [{ serverId: github, ref: promptRef, argument: 'repo', value: 'ac', context: null }], 'no request for “a”')
      state.completionDelay = 1_500
      await typeAtOnce(composer, 'me/w')
      const deadline = Date.now() + 5_000
      while (!completions().some(item => item.value === 'acme/w') && Date.now() < deadline) await page.waitForTimeout(25)
      state.completionDelay = 0
      await composer.pressSequentially('e')
      await suggestions.getByRole('option', { name: 'acme/web' }).waitFor()
      await page.waitForFunction(() => document.querySelectorAll('[role="listbox"][aria-label="Suggestions for repo"] [role="option"]').length === 1)
      assert.deepEqual(completions().slice(2).map(item => item.value), ['acme/w', 'acme/we'])
      assert.deepEqual(state.failed.filter(item => item.path.endsWith('/mcp/complete')).map(item => [item.body.value, item.failure]), [['acme/w', 'net::ERR_ABORTED']],
        'the slow request was cancelled when the value changed')
    })
    await check('M3 chat: a chosen suggestion is inserted, quoted when it has spaces, with the other values as context', async () => {
      await page.keyboard.press('ArrowDown')
      assert.match(await composer.getAttribute('aria-activedescendant'), /-0$/)
      await page.keyboard.press('Enter')
      assert.equal(await composer.inputValue(), '/github-review acme/web ')
      assert.equal(state.bodies.some(item => item.path.endsWith('/commands')), false, 'choosing a suggestion does not send')
      await composer.pressSequentially('focus=err')
      await suggestions.getByRole('option', { name: 'error handling' }).waitFor()
      assert.deepEqual(completions().at(-1), { serverId: github, ref: promptRef, argument: 'focus', value: 'err', context: { repo: 'acme/web' } })
      await page.keyboard.press('Tab')
      assert.equal(await composer.inputValue(), '/github-review acme/web focus="error handling" ')
      assert.equal(await composer.evaluate(element => element.selectionStart), '/github-review acme/web focus="error handling" '.length)
      await shot('desktop-chat-mcp-arguments')
      // Escape closes the help for this draft.
      await page.keyboard.press('Escape')
      await page.locator('.mcp-argument-menu').waitFor({ state: 'hidden' })
    })
    await check('M3 chat: a prompt command missing a required argument fails like other commands, with the server’s reason', async () => {
      await composer.fill('')
      await composer.pressSequentially('/github-review focus=x')
      await page.keyboard.press('Enter')
      await page.getByText('The prompt review_pr needs its required argument repo.').waitFor()
      const sent = state.bodies.filter(item => item.path === `/api/conversations/${chat}/commands`).map(item => item.body)
      assert.equal(sent.length, 1)
      assert.deepEqual({ ...sent[0], requestId: typeof sent[0].requestId }, { name: 'github-review', arguments: 'focus=x', requestId: 'string' })
      assert.equal(await composer.inputValue(), '/github-review focus=x', 'the draft is kept')
      await composer.fill('')
    })
    const attach = page.getByRole('button', { name: 'Attach MCP resource' })
    const dialog = page.getByRole('dialog', { name: 'Attach MCP resource' })
    const staged = page.getByRole('list', { name: 'Files ready to send' })
    const attachBodies = () => state.bodies.filter(item => item.path === `/api/conversations/${chat}/mcp/resources/attach`).map(item => item.body)
    await check('M3 chat: the resource picker lists resources and templates page by page', async () => {
      assert.equal(await attach.isDisabled(), false)
      await attach.click()
      await dialog.waitFor()
      const resources = dialog.getByRole('list', { name: 'github resources' })
      const templates = dialog.getByRole('list', { name: 'github resource templates' })
      await resources.waitFor()
      await dialog.getByText('Resources of github.').waitFor()
      assert.deepEqual(await resources.locator('.mcp-resource-body strong').allTextContents(), ['Readme', 'CHANGELOG.md'])
      await resources.getByRole('listitem').first().getByText('text/markdown · 2.0 KiB').waitFor()
      assert.deepEqual(await templates.locator('.mcp-resource-body code').allTextContents(), [issueTemplate])
      await dialog.getByRole('button', { name: 'Load more' }).click()
      await resources.getByText('LICENSE', { exact: true }).waitFor()
      assert.deepEqual(await resources.locator('.mcp-resource-body strong').allTextContents(), ['Readme', 'CHANGELOG.md', 'LICENSE'])
      assert.deepEqual(await templates.locator('.mcp-resource-body strong').allTextContents(), ['Issue', 'Repository file'])
      assert.equal(await dialog.getByRole('button', { name: 'Load more' }).count(), 0, 'the last page has no cursor')
      // StrictMode's discarded first mount may start (and abort) a read; the answered reads are exactly these.
      assert.deepEqual(state.finished.filter(item => item.path === `/api/conversations/${chat}/mcp/resources`).map(item => item.search),
        [`?serverId=${github}`, `?serverId=${github}&cursor=cursor-2`])
      await shot('desktop-chat-resource-picker')
    })
    await check('M3 chat: a refused resource shows the server’s reason; an attached one is staged for the next turn', async () => {
      await dialog.getByRole('button', { name: 'Attach LICENSE' }).click()
      await dialog.getByRole('alert').getByText('The resource is empty; nothing was attached.').waitFor()
      await dialog.getByRole('button', { name: 'Attach Readme' }).click()
      await dialog.waitFor({ state: 'detached' })
      assert.deepEqual(attachBodies(), [{ serverId: github, uri: 'file:///repo/LICENSE' }, { serverId: github, uri: 'file:///repo/README.md' }])
      await staged.getByText('README.md').waitFor()
      assert.equal(await page.evaluate(() => document.activeElement?.textContent), 'Attach MCP resource', 'focus returns to the action')
    })
    await check('M3 chat: a template is attached with its variables, completing them with the entered values as context', async () => {
      await attach.click()
      await dialog.getByRole('button', { name: 'Fill in Issue' }).click()
      const owner = dialog.getByRole('combobox', { name: 'owner' })
      await owner.waitFor()
      assert.equal(await owner.evaluate(element => element === document.activeElement), true, 'the first variable takes focus')
      await typeAtOnce(owner, 'a', 'c')
      const list = dialog.getByRole('listbox', { name: 'Suggestions for owner' })
      await list.getByRole('option', { name: 'acme' }).waitFor()
      // Escape closes the suggestions, not the dialog; editing the value offers them again.
      await page.keyboard.press('Escape')
      await list.waitFor({ state: 'detached' })
      assert.equal(await dialog.isVisible(), true)
      await typeAtOnce(owner, '\b', 'c')
      await list.getByRole('option', { name: 'acme' }).waitFor()
      await page.keyboard.press('ArrowDown')
      await page.keyboard.press('Enter')
      assert.equal(await owner.inputValue(), 'acme')
      assert.equal(await dialog.isVisible(), true, 'Enter on a suggestion neither submits nor closes')
      await dialog.getByRole('combobox', { name: 'name' }).fill('web')
      await dialog.getByRole('listbox', { name: 'Suggestions for name' }).getByRole('option', { name: 'web' }).waitFor()
      await dialog.getByRole('combobox', { name: 'number' }).fill('42')
      await dialog.getByText('No suggestions.').waitFor()
      const ref = { type: 'resource_template', uri: issueTemplate }
      const template = completions().filter(item => item.ref.type === 'resource_template')
      assert.deepEqual(template.find(item => item.argument === 'owner' && item.value === 'ac'), { serverId: github, ref, argument: 'owner', value: 'ac', context: null })
      assert.deepEqual(template.find(item => item.argument === 'name' && item.value === 'web'), { serverId: github, ref, argument: 'name', value: 'web', context: { owner: 'acme' } })
      assert.deepEqual(template.find(item => item.argument === 'number' && item.value === '42'), { serverId: github, ref, argument: 'number', value: '42',
        context: { owner: 'acme', name: 'web' } })
      assert.equal(template.some(item => item.value === 'a'), false, 'typing is debounced')
      await shot('desktop-chat-resource-template')
      await dialog.getByRole('button', { name: 'Attach', exact: true }).click()
      await dialog.waitFor({ state: 'detached' })
      assert.deepEqual(attachBodies().at(-1), { serverId: github, template: issueTemplate, arguments: { owner: 'acme', name: 'web', number: '42' } })
      assert.deepEqual(await staged.locator('strong').allTextContents(), ['README.md', 'issue-42.json'])
    })
    await check('M3 chat: resource links of an MCP receipt attach with feedback; servers outside the selection offer none', async () => {
      await page.locator('.tool-group').first().waitFor()
      for (const group of await page.locator('.tool-group > details').all()) {
        if (!(await group.evaluate(element => element.open))) await group.locator(':scope > summary').click()
        for (const details of await group.locator('.tool-bubble > details').all())
          if (!(await details.evaluate(element => element.open))) await details.locator(':scope > summary').click()
      }
      const links = page.getByRole('group', { name: 'Resource links from github' })
      await links.waitFor()
      assert.equal(await page.getByRole('group', { name: 'Resource links from wiki' }).count(), 0, 'wiki is not in this conversation’s selection')
      await links.getByRole('button', { name: 'Attach Parser crash' }).click()
      await links.getByText('Staged; it is sent with your next message.').waitFor()
      assert.equal(await links.getByRole('button', { name: 'Attach Parser crash' }).textContent(), 'Attached')
      assert.equal(await links.getByRole('button', { name: 'Attach Parser crash' }).isDisabled(), true)
      await links.getByRole('button', { name: 'Attach Lexer hang' }).click()
      await links.getByRole('alert').getByText('github could not be reached: connection refused.').waitFor()
      assert.deepEqual(attachBodies().slice(-2), [{ serverId: github, uri: 'repo://acme/web/issues/7' }, { serverId: github, uri: 'repo://acme/web/issues/8' }])
      assert.deepEqual(await staged.locator('strong').allTextContents(), ['README.md', 'issue-42.json', 'issue-7.json'])
      await links.scrollIntoViewIfNeeded()
      await shot('desktop-chat-resource-links')
    })
    await check('M3 chat: the panel labels Harness’s resource tools', async () => {
      await page.locator('.conversation-mcp-button').click()
      const panel = page.getByRole('dialog', { name: 'MCP tools' })
      await panel.getByRole('button', { name: 'Show github tools' }).click()
      const resourceTool = panel.getByRole('list', { name: 'github tools' }).getByRole('listitem').filter({ hasText: 'harness:read_resource' })
      await resourceTool.getByText('Resources · by Harness').waitFor()
      await page.keyboard.press('Escape')
      await panel.waitFor({ state: 'detached' })
    })
    await check('M3 chat: no unexpected requests or page errors', () => assert.deepEqual(state.errors, []))
    await context.close()
  }
} catch (error) {
  failures.push({ name: 'harness', error: error.stack ?? String(error) })
} finally {
  await Promise.allSettled([browser?.close(), server?.close()])
}
console.log(JSON.stringify({ checks: checks.length, passed: checks, failures, node: process.version, chromium: browser?.version(),
  scope: 'Real App (vite dev, StrictMode) with an isolated MCP API fixture; not a test of the server or of any MCP server.' }, null, 2))
if (failures.length) process.exitCode = 1
