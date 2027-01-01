// MCP client UI in isolated Chromium: Settings → MCP servers (registry, status, tools, review, write-only
// credentials, prompts and resource counts), the conversation header's MCP panel, and phase M3 in the chat
// (MCP prompts as slash commands with argument completion, the "Attach MCP resource" picker and Attach on
// receipts' resource links), in the real App (vite dev server, StrictMode) against a
// stateful localhost-only fixture of the MCP API. Never contacts
// a live service or MCP server; every external request fails the run.
// M2 adds OAuth sign-in (Settings and the header), elicitation cards in the transcript and tool progress in the live tail;
// window.open is recorded, never followed, and no authorization or elicitation URL is ever requested.
// Run: npm --prefix web run test:mcp. HARNESS_MCP_SCREENSHOTS=<dir> also saves key states.
import assert from 'node:assert/strict'
import fs from 'node:fs/promises'
import { createRequire } from 'node:module'
import { fileURLToPath } from 'node:url'
import { companionFixtureBody } from './companion-test-fixture.mjs'
import { attentionPage } from './attention-test-fixture.mjs'
import { conversationList } from './conversation-list-fixture.mjs'
import { WORKSPACE_NAVIGATION_KEY as WORKSPACE_NAVIGATION_NAME } from '../web/src/workspaceNavigation.ts'
import { fixtureRoutes, authState, fixtureStorageKey, fixtureUserId, installSessionRoutes, installFetchEventStreams } from './session-test-fixture.mjs'
import { sectionPool } from './smoke-pool-fixture.mjs'

const WORKSPACE_NAVIGATION_KEY = fixtureStorageKey(WORKSPACE_NAVIGATION_NAME)

const root = fileURLToPath(new URL('../', import.meta.url)).replace(/\/$/, '')
const require = createRequire(root + '/web/package.json')
const { createServer } = await import(require.resolve('vite'))
const { chromium } = await import(root + '/src/Harness.BrowserRuntime/node_modules/playwright/index.mjs')
const screenshots = process.env.HARNESS_MCP_SCREENSHOTS || null
if (screenshots) await fs.mkdir(screenshots, { recursive: true })

const uuid = (n) => `10000000-0000-4000-8000-${String(n).padStart(12, '0')}`
const stamp = (minutes) => new Date(Date.UTC(2026, 9, 26, 9, minutes)).toISOString()
const agentA = uuid(1), chat = uuid(11), busy = uuid(12), runBusy = uuid(41)
const github = uuid(201), docs = uuid(202), created = uuid(203), linear = uuid(204), jira = uuid(205), tickets = uuid(206), desk = uuid(207)
const toolRunning = uuid(301), formRequest = uuid(311), urlRequest = uuid(312), refusedRequest = uuid(313), declinedRequest = uuid(314),
  cancelledRequest = uuid(315), expiredRequest = uuid(316), malformedRequest = uuid(317), closedRequest = uuid(318)
const providerId = uuid(62)
const sha = (c) => c.repeat(64)
const SECRET = 'fixture-secret-token-7f3a', HEADER_SECRET = 'fixture-header-value-91c2', CLIENT_SECRET = 'fixture-client-secret-5d0e'
const OWN_SECRET = 'fixture-own-token-c41b'
const AUTHORIZATION_URL = 'https://auth.linear.example/oauth/authorize?client_id=harness&state=fixture-state&code_challenge=abc'
const REDIRECT_URI = 'https://harness.example.com/api/mcp/oauth/callback'
// The sections run concurrently (scripts/smoke-pool-fixture.mjs), each with its own context and fixture state.
const checks = [], failures = [], sections = sectionPool()
let server, browser

const conversation = (id, title) => ({ id, ownerUserId: 'fixture-user', agentId: agentA, title, providerId: 'provider-a',
  providerName: 'Fixture provider', selectedModel: 'fixture-model', reasoningEffort: null, projectId: null, parentConversationId: null })
const mcpServer = (id, name, overrides = {}) => ({ id, name, url: `https://${name}.mcp.example.com/mcp`, transport: 'auto', authKind: 'none',
  credential: { configured: false, headerNames: [] }, allowPrivateNetwork: false, trustAnnotations: false, defaultEnabled: false, enabled: true,
  connectTimeoutSeconds: 30, callTimeoutSeconds: 120, resultModelBytes: 32768, status: null, lastError: null, lastCheckedAt: null,
  oauth: null, protocolEra: null, serverInfo: null, instructions: null, offerPrompts: true, capabilities: null, promptCount: 0, resources: null,
  credentialMode: 'shared', accountCredentials: null, revision: 1, createdAt: stamp(0), updatedAt: stamp(0), ...overrides })
const signedOut = (overrides = {}) => ({ signedIn: false, issuer: null, scope: null, expiresAt: null, redirectUri: REDIRECT_URI, unavailableReason: null,
  pendingFlow: null, stepUpScope: null, ...overrides })
const oauthServer = (id, name, overrides = {}) => mcpServer(id, name, { authKind: 'oauth', status: 'sign_in_required',
  lastError: 'Sign in to use this server’s tools.', oauth: signedOut(), ...overrides })
/** Settings and header sign-in sections add these servers. */
const withOAuthServers = (state) => {
  state.servers.push(oauthServer(linear, 'linear', { revision: 2 }),
    oauthServer(jira, 'jira', { oauth: signedOut({ redirectUri: null, unavailableReason: 'Set Harness’s public address in Settings → HTTPS to enable sign-in.' }) }))
  state.tools[linear] = []; state.tools[jira] = []
  state.selections[chat][linear] = { enabled: true, tools: {} }
}
/** Per-account servers (docs/mcp.md#per-account-credentials): `tickets` takes each account's own token, `desk` each account's own sign-in. */
const withPerAccountServers = (state) => {
  state.servers.push(mcpServer(tickets, 'tickets', { authKind: 'bearer', credentialMode: 'per_account', accountCredentials: { count: 2, own: false }, status: 'connected',
    lastCheckedAt: stamp(6) }),
  mcpServer(desk, 'desk', { authKind: 'oauth', credentialMode: 'per_account', accountCredentials: { count: 0, own: false }, oauth: signedOut() }))
  state.tools[tickets] = [mcpTool('list_tickets', { harnessName: 'tickets__list_tickets', tokenEstimate: 520 })]
  state.tools[desk] = []
  state.selections[chat][tickets] = { enabled: true, tools: { list_tickets: true } }
}
/** The signed-in account's own credential state for a per-account server, as `/api/account/mcp-credentials` returns it. */
function accountServer(state, item) {
  const own = state.own[item.id] ?? null
  return { serverId: item.id, name: item.name, authKind: item.authKind, enabled: item.enabled, revision: item.revision,
    credential: { configured: own !== null, headerNames: own?.headerNames ?? [], updatedAt: own?.updatedAt ?? null },
    oauth: item.authKind !== 'oauth' ? null : { signedIn: own !== null, issuer: own ? 'https://auth.desk.example' : null, scope: own ? 'tickets:read' : null,
      expiresAt: own ? '2026-10-26T10:40:00.000Z' : null, unavailableReason: null, pendingFlow: state.ownPending[item.id] ?? null, stepUpScope: null },
    status: own === null ? 'sign_in_required' : null,
    lastError: own === null ? `MCP server '${item.name}' needs your own ${item.authKind === 'oauth' ? 'sign-in' : 'credential'} (Account → MCP servers).` : null }
}
/** The fixture's authorization server: the pending sign-in finishes once the page has re-read the server this many times. */
function settleSignIn(state) {
  if (state.signInReads === 0 || --state.signInReads > 0) return
  const pending = state.servers.find(item => item.oauth?.pendingFlow)
  if (pending) signIn(pending)
}
// Storing the new tokens advances updatedAt; the revision counts settings saves only.
const signIn = (current) => Object.assign(current, { status: 'connected', lastError: null, lastCheckedAt: stamp(40), updatedAt: new Date().toISOString(),
  oauth: { ...current.oauth, signedIn: true, issuer: 'https://auth.linear.example', scope: 'read write', expiresAt: '2026-10-26T10:40:00.000Z', pendingFlow: null } })
const definition = (title, description, properties = { query: { type: 'string', description: 'What to look for.' } }) =>
  ({ title, description, inputSchema: { type: 'object', properties, required: Object.keys(properties) }, outputSchema: null, annotations: null })
const mcpTool = (name, overrides = {}) => ({ name, kind: 'tool', harnessName: `github__${name}`, ...definition(null, `${name} tool.`), definitionSha256: sha('a'),
  pendingDefinition: null, pendingSha256: null, defaultEnabled: false, readOnly: false, awaitingApproval: false, schemaError: null, tokenEstimate: 300,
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
    // The signed-in account's own credentials for per-account servers (serverId -> { headerNames, updatedAt }) and pending sign-ins.
    own: {}, ownPending: {}, ownSignInReads: 0,
    // conversation -> serverId -> { enabled, tools: name -> enabled }
    selections: {
      [chat]: { [github]: { enabled: true, tools: { search_issues: true, create_issue: true } }, [docs]: { enabled: false, tools: { lookup: true } } },
      [busy]: { [github]: { enabled: true, tools: { search_issues: true } } },
    },
    /** PUT /mcp answers 409 while set (a turn was queued after the panel opened). */
    refuseSelection: false,
    /** Milliseconds a Test or Refresh takes; and a listing failure it reports on a session that stays connected. */
    testDelay: 0,
    listFailure: null,
    connectingReads: 0,
    signInReads: 0,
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
    /** Pending elicitations of the chat conversation's snapshot; answered ones leave it. */
    elicitations: [],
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
  requestedAt: stamp(2), startedAt: stamp(2), completedAt: stamp(2) })
const receiptRows = () => ({
  runs: [{ id: receiptRun, ownerUserId: 'fixture-user', conversationId: chat, status: 'succeeded', createdAt: stamp(2), startedAt: stamp(2), completedAt: stamp(3),
    error: null, promptTokens: null, completionTokens: null, totalTokens: null, cachedPromptTokens: null, cacheWritePromptTokens: null,
    providerId: 'provider-a', providerName: 'Fixture provider', providerModel: 'fixture-model', providerReasoningEffort: null }],
  toolExecutions: [receiptTool(861, 'github', [['repo://acme/web/issues/7', 'Parser crash'], ['repo://acme/web/issues/8', 'Lexer hang']]),
    receiptTool(862, 'wiki', [['wiki://pages/parser', 'Parser page']])],
})

const conversationTool = (item, tool, enabled) => ({ name: tool.name, kind: tool.kind, harnessName: tool.harnessName, title: tool.title,
  description: tool.description, enabled, readOnly: tool.readOnly, tokenEstimate: tool.tokenEstimate, pending: tool.pendingDefinition !== null,
  unavailableReason: item.status === 'disabled' ? `An Administrator ${item.removed ? 'removed' : 'switched'} this MCP server${item.removed ? '' : ' off'}.`
    : tool.schemaError ? `Not offered: ${tool.schemaError}` : null })
function selectionView(state, conversationId) {
  const selected = state.selections[conversationId] ?? {}
  const servers = state.servers.map(item => {
    const row = selected[item.id] ?? { enabled: false, tools: {} }
    const perAccount = item.credentialMode === 'per_account', own = state.own[item.id] !== undefined
    return { serverId: item.id, name: item.name, enabled: row.enabled, removed: item.removed === true,
      status: perAccount ? (own ? null : 'sign_in_required') : item.status,
      lastError: perAccount ? (own ? null : `MCP server '${item.name}' needs your own ${item.authKind === 'oauth' ? 'sign-in' : 'credential'} (Account → MCP servers).`) : item.lastError,
      credentialMode: item.credentialMode, ownCredential: perAccount ? own : null,
      ownCredentialKind: perAccount ? (item.authKind === 'oauth' ? 'sign_in' : 'credential') : null,
      capabilities: item.capabilities, offerPrompts: item.offerPrompts,
      // A per-account server's tools are shown only to an account whose own credential lists them.
      tools: perAccount && !own ? [] : (state.tools[item.id] ?? []).filter(tool => tool.removedAt === null).map(tool => conversationTool(item, tool, row.tools[tool.name] ?? false)) }
  })
  const effective = servers.filter(item => item.enabled && item.ownCredential !== false).flatMap(item => item.tools.filter(tool => tool.enabled && tool.unavailableReason === null))
  return { readOnly: false, newToolsAt: conversationId === busy ? 'next_step' : 'next_turn', servers, totals: { enabledTools: effective.length, tokenEstimate: effective.reduce((sum, tool) => sum + tool.tokenEstimate, 0) } }
}

/** A github__create_issue call of the running run; `status` running or finished. */
const toolExecution = (conversationId, status = 'running') => ({ id: toolRunning, ownerUserId: 'fixture-user', agentId: agentA, conversationId,
  runId: runBusy, sequence: 1, runSequence: 1, providerCallId: 'call-create-issue', providerTurnId: null, providerToolName: 'github__create_issue',
  command: null, status, stdout: status === 'running' ? '' : 'Created issue #42.', stderr: '', error: null, exitCode: null, requestedAt: stamp(3),
  startedAt: stamp(3), completedAt: status === 'running' ? null : stamp(4) })

function snapshot(conversationId, { running = false, receipts = false, tool = null, elicitations = [] } = {}) {
  const receipted = receipts ? receiptRows() : { runs: [], toolExecutions: [] }
  return { conversationId, agentId: agentA, messages: [{ id: uuid(800), conversationId, runId: null, runSequence: null, role: 'user',
    content: 'Find the open parser issues.', createdAt: stamp(2) }],
  runs: receipts ? receipted.runs : running ? [{ id: runBusy, ownerUserId: 'fixture-user', conversationId, status: 'running', createdAt: stamp(3), startedAt: stamp(3),
    completedAt: null, error: null, promptTokens: null, completionTokens: null, totalTokens: null, cachedPromptTokens: null,
    cacheWritePromptTokens: null, providerId: 'provider-a', providerName: 'Fixture provider', providerModel: 'fixture-model',
    providerReasoningEffort: null }] : [],
  reasoningMessages: [], toolExecutions: receipts ? receipted.toolExecutions : tool ? [toolExecution(conversationId, tool)] : [], execJobs: [],
  interactiveSessions: [], compactions: [], taskLedger: null, maintenanceFailures: [], ...(elicitations.length > 0 ? { mcpElicitations: elicitations } : {}) }
}

const elicitationField = (name, overrides = {}) => ({ name, type: 'string', title: null, description: null, required: false, format: null,
  minLength: null, maxLength: null, minimum: null, maximum: null, options: null, minItems: null, maxItems: null, default: null, ...overrides })
/** Expires far enough ahead of the real clock for the countdown; the fixture's own timestamps are fixed. */
const later = () => new Date(Date.now() + 9 * 60_000).toISOString()
const elicitation = (id, overrides = {}) => ({ id, serverId: github, serverName: 'github', runId: runBusy, toolExecutionId: toolRunning,
  toolName: 'create_issue', mode: 'form', message: 'Which repository should the issue go to? **Not markdown** <b>not html</b>',
  fields: [elicitationField('repo', { title: 'Repository', required: true, minLength: 3, description: 'owner/name' }),
    elicitationField('count', { type: 'integer', title: 'Copies', minimum: 1, maximum: 5, default: 2 }),
    elicitationField('priority', { type: 'enum', title: 'Priority', options: [{ value: 'low', title: 'Low' }, { value: 'high', title: 'High' }] }),
    elicitationField('labels', { type: 'multi_enum', title: 'Labels', options: [{ value: 'bug', title: 'Bug' }, { value: 'docs', title: 'Docs' }] }),
    elicitationField('notify', { type: 'boolean', title: 'Notify watchers' }),
    elicitationField('api_token', { title: 'API token' })],
  url: null, createdAt: stamp(3), expiresAt: later(), ...overrides })

function pageSetup() {
  const sources = []
  window.__sources = sources
  // Recorded, never followed: the test asserts the target and features of every page MCP flows open.
  window.__opened = []
  window.open = (url, target, features) => { window.__opened.push({ url: String(url), target, features }); return null }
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
    interactiveSessionLimit: 4, archiveSummaryTargetCharacters: 4000, recentSummaryTargetCharacters: 8000,
    compactionEnableThinking: false, taskLedgerEnabled: true, taskLedgerMaximumContinuations: 3, goalMaximumFollowUps: 50,
    compactionPromptCaching: true, memoryPromptCaching: true, skillLearningPromptCaching: true, revision: 7 })
  if (p === '/api/agents') return json([{ id: agentA, ownerUserId: 'fixture-user', name: 'Coder', systemPrompt: '' }])
  if (p === '/api/provider-plugins') return json([{ type: 'fixture', displayName: 'Fixture', capabilities: 0, capabilityNames: ['chat'],
    supportedPurposes: ['chat'], configurationFields: [] }])
  if (p === '/api/providers') return json([{ scope: 'instance', id: providerId, name: 'Fixture provider', type: 'fixture', baseUrl: null, model: 'fixture-model',
    requestTimeoutSeconds: 60, enabled: true, displayOrder: 0, embeddingDimensions: null, configuration: {}, isDefaultChat: true,
    isDefaultCompaction: false, isDefaultMemoryCurator: false, isDefaultEmbedding: false, isDefaultSpeechToText: false,
    isDefaultTextToSpeech: false, isDefaultImageGeneration: false, isDefaultSkillLearning: false }])
  if (p === '/api/provider-outages') return json([])
  if (p === '/api/admin/providers') return json({ providers: [{ id: providerId, name: 'Fixture provider', type: 'fixture', baseUrl: null, model: 'fixture-model',
    requestTimeoutSeconds: 60, enabled: true, displayOrder: 0, embeddingDimensions: null, configuration: {}, isDefaultChat: true,
    isDefaultCompaction: false, isDefaultMemoryCurator: false, isDefaultEmbedding: false, isDefaultSpeechToText: false,
    isDefaultTextToSpeech: false, isDefaultImageGeneration: false, isDefaultSkillLearning: false, credential: { configured: false, kind: 'none', username: null } }], unavailableDefaultRoles: [] })
  if (/^\/api\/providers\/[^/]+\/models$/.test(p)) return json({ providerId: p.split('/')[3], providerType: 'fixture', availability: 'available',
    error: null, models: [{ id: 'fixture-model', name: null, displayName: 'Fixture model', description: null, contextMaximum: 262144,
      supportedReasoningEfforts: null, defaultReasoningEffort: null, inputModalities: ['text'], isDefault: true }] })
  if (p === '/api/notifications/state/v2') return json(attentionPage(url))
  if (p === '/api/push/configuration') return json({ available: false, publicKey: null, reminderSeconds: 900, secureContextRequired: true })
  if (p === '/api/storage') return json({ error: 'Outside this fixture.' }, 503)
  if (p === '/api/https') return json({ supported: false, configured: false, state: 'unavailable', hostname: null })
  if (p === '/api/projects') return json([])
  if (p === '/api/conversations') return json(conversationList(url, [conversation(chat, 'Triage parser issues'), conversation(busy, 'Busy conversation')]))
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
    settleSignIn(state)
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
      oauth: request.authKind === 'oauth' ? signedOut() : null, status: request.authKind === 'oauth' ? 'sign_in_required' : null,
      credential: credentialView(request) ?? { configured: false, headerNames: [] }, allowPrivateNetwork: request.allowPrivateNetwork,
      trustAnnotations: request.trustAnnotations, defaultEnabled: request.defaultEnabled, enabled: request.enabled ?? true, offerPrompts: request.offerPrompts,
      credentialMode: request.credentialMode, accountCredentials: request.credentialMode === 'per_account' ? { count: 0, own: false } : null,
      connectTimeoutSeconds: request.connectTimeoutSeconds, callTimeoutSeconds: request.callTimeoutSeconds, resultModelBytes: request.resultModelBytes })
    state.servers.push(value)
    state.tools[created] = []
    state.prompts[created] = []
    return json(value, 201)
  }
  // An account's own credential for a per-account server (every role).
  if (p === '/api/account/mcp-credentials' && method === 'GET') {
    if (state.ownSignInReads > 0 && --state.ownSignInReads === 0)
      for (const id of Object.keys(state.ownPending)) { delete state.ownPending[id]; state.own[id] = { headerNames: [], updatedAt: stamp(42) } }
    return json({ servers: state.servers.filter(item => item.credentialMode === 'per_account').map(item => accountServer(state, item)) })
  }
  const ownMatch = /^\/api\/account\/mcp-credentials\/([^/]+)(?:\/(.+))?$/.exec(p)
  if (ownMatch) {
    const [, id, tail] = ownMatch
    const current = state.servers.find(item => item.id === id && item.credentialMode === 'per_account')
    if (!current) return json({ error: 'No MCP server with per-account credentials has this id.', code: 'server_not_found' }, 404)
    if (!tail && method === 'PUT') {
      const request = body()
      // A save names the revision the account saw; one made against an earlier revision stores nothing.
      if (request.expectedRevision !== current.revision)
        return json({ error: `An Administrator changed MCP server '${current.name}' while you were entering your credential, so nothing was saved. Reload, check it is still the service you mean, and enter it again.`, code: 'revision_conflict' }, 409)
      if (typeof request.token === 'string' && request.token.includes('refused'))
        return json({ error: 'A bearer server needs a token of printable ASCII characters without spaces.', code: 'invalid_request', field: 'token' }, 400)
      state.own[id] = { headerNames: request.headers ? Object.keys(request.headers) : [], updatedAt: stamp(41) }
      return json({ server: accountServer(state, current) })
    }
    if (!tail && method === 'DELETE') {
      state.bodies.push({ method, path: p, body: null })
      delete state.own[id]; delete state.ownPending[id]
      return { status: 204 }
    }
    if (tail === 'oauth/start' && method === 'POST') {
      body()
      state.ownPending[id] = { flowId: uuid(950), expiresAt: new Date(Date.now() + 10 * 60_000).toISOString() }
      return json({ authorizationUrl: AUTHORIZATION_URL, flowId: uuid(950), expiresAt: state.ownPending[id].expiresAt, server: accountServer(state, current) })
    }
    if (tail === 'oauth/cancel' && method === 'POST') {
      state.bodies.push({ method, path: p, body: null })
      if (!state.ownPending[id]) return json({ error: 'No sign-in is waiting.', code: 'no_pending_sign_in' }, 409)
      delete state.ownPending[id]
      return json({ server: accountServer(state, current) })
    }
    if (tail === 'oauth/complete' && method === 'POST') {
      const request = body()
      if (!URL.canParse(request.callbackUrl) || !new URL(request.callbackUrl).searchParams.get('code'))
        return json({ error: 'Paste the whole address, including its code and state.', field: 'callbackUrl' }, 400)
      delete state.ownPending[id]; state.own[id] = { headerNames: [], updatedAt: stamp(42) }
      return json({ server: accountServer(state, current) })
    }
  }
  const serverMatch = /^\/api\/mcp\/servers\/([^/]+)(?:\/(.+))?$/.exec(p)
  if (serverMatch) {
    const [, id, tail] = serverMatch
    const current = state.servers.find(item => item.id === id)
    if (!current) return json({ error: 'Not found' }, 404)
    if (!tail && method === 'GET') { const response = json(structuredClone(current)); settleSignIn(state); return response }
    if (!tail && method === 'PUT') {
      const request = body()
      if (request.expectedRevision !== current.revision) return json({ error: 'The server changed since it was read.', code: 'revision_conflict' }, 409)
      // The switch alone: everything else stays.
      if (request.url === undefined) {
        Object.assign(current, { enabled: request.enabled, status: request.enabled ? null : 'disabled', lastError: null, revision: current.revision + 1, updatedAt: stamp(30) })
        return json(current)
      }
      if (request.credential.action === 'replace') state.secrets[id] = request.credential
      // A per-account server takes no shared static credential; changing the mode deletes the other mode's credentials.
      if (request.credentialMode === 'per_account' && request.authKind !== 'oauth' && request.credential.action !== 'keep')
        return json({ error: 'A per-account server takes no shared credential.', code: 'invalid_request', field: 'credential.action' }, 400)
      const modeChanged = request.credentialMode !== current.credentialMode
      if (modeChanged) delete state.own[id]
      // Replacing or removing an oauth client signs out; leaving oauth drops its state.
      const oauth = request.authKind !== 'oauth' ? null : current.oauth === null || request.credential.action !== 'keep' ? signedOut() : current.oauth
      if (oauth?.signedIn === false) Object.assign(current, { status: 'sign_in_required' })
      Object.assign(current, { oauth, url: request.url, transport: request.transport, authKind: request.authKind,
        allowPrivateNetwork: request.allowPrivateNetwork, trustAnnotations: request.trustAnnotations, defaultEnabled: request.defaultEnabled,
        offerPrompts: request.offerPrompts, connectTimeoutSeconds: request.connectTimeoutSeconds, callTimeoutSeconds: request.callTimeoutSeconds, resultModelBytes: request.resultModelBytes,
        credential: request.credential.action === 'remove' || (request.credentialMode === 'per_account' && request.authKind !== 'oauth')
          ? { configured: false, headerNames: [] } : credentialView(request) ?? current.credential,
        credentialMode: request.credentialMode,
        accountCredentials: request.credentialMode !== 'per_account' ? null : modeChanged ? { count: 0, own: false } : current.accountCredentials,
        revision: current.revision + 1, updatedAt: stamp(30) })
      if (modeChanged) Object.assign(current, { status: null, lastError: null })
      // A server that is off reads `disabled`; its error is the last discovery failure, or null.
      if (!current.enabled) Object.assign(current, { status: 'disabled', lastError: null })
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
      if (request.expectedRevision !== current.revision) return json({ error: 'The server changed since it was read.', code: 'revision_conflict' }, 409)
      if (state.testDelay > 0) await new Promise(resolve => setTimeout(resolve, state.testDelay))
      if (state.listFailure) return json({ server: current, tools: state.tools[id], error: state.listFailure })
      const failure = current.name === 'docs' ? 'Connection refused (docs.mcp.example.com:443).' : null
      if (failure) Object.assign(current, { status: 'failed', lastError: failure, lastCheckedAt: stamp(31) })
      else Object.assign(current, { status: 'connected', lastError: null, lastCheckedAt: stamp(31), protocolEra: current.protocolEra ?? '2025-11-25',
        serverInfo: current.serverInfo ?? { name: `${current.name}-server`, version: '0.9.0' } })
      // A server that is off can be tested and stays `disabled`.
      if (!current.enabled) Object.assign(current, { status: 'disabled' })
      if (current.id === created && state.tools[created].length === 0)
        state.tools[created] = [mcpTool('fetch_page', { harnessName: `${current.name}__fetch_page`, tokenEstimate: 410 })]
      return json({ server: current, tools: state.tools[id], error: failure === null ? null : `MCP server '${current.name}': ${failure}` })
    }
    if (tail === 'tools') return json({ tools: state.tools[id] })
    if (tail === 'prompts') return json({ prompts: state.prompts[id] ?? [] })
    if (tail === 'oauth/start') {
      const request = body()
      if (request.expectedRevision !== current.revision) return json({ error: 'The server changed since it was read.' }, 409)
      if (current.oauth?.redirectUri === null) return json({ error: current.oauth.unavailableReason }, 409)
      const flowId = uuid(900 + state.bodies.length), expiresAt = new Date(Date.now() + 10 * 60_000).toISOString()
      Object.assign(current, { oauth: { ...current.oauth, pendingFlow: { flowId, expiresAt } } })
      return json({ authorizationUrl: AUTHORIZATION_URL, flowId, expiresAt, server: current })
    }
    if (tail === 'oauth/complete') {
      const request = body()
      const address = typeof request.callbackUrl === 'string' && URL.canParse(request.callbackUrl) ? new URL(request.callbackUrl) : null
      if (!address?.searchParams.get('code')) return json({ error: 'Paste the whole address, including its code and state.', field: 'callbackUrl' }, 400)
      if (address.searchParams.get('code') === 'used') return json({ error: 'This sign-in was already used or has expired.' }, 409)
      if (!current.oauth?.pendingFlow) return json({ error: 'No sign-in is waiting; start again.' }, 409)
      return json({ server: signIn(current) })
    }
    if (tail === 'oauth/cancel') {
      state.bodies.push({ method, path: p, body: null })
      if (!current.oauth?.pendingFlow) return json({ error: 'No sign-in is waiting.', code: 'no_pending_sign_in' }, 409)
      Object.assign(current, { oauth: { ...current.oauth, pendingFlow: null } })
      return json({ server: current })
    }
    if (tail === 'oauth/sign-out') {
      const request = body()
      if (request.expectedRevision !== current.revision) return json({ error: 'The server changed since it was read.' }, 409)
      Object.assign(current, { status: 'sign_in_required', lastError: 'Signed out.', oauth: signedOut() })
      return json({ server: current })
    }
    const toolMatch = /^tools\/([^/]+)(\/approve)?$/.exec(tail)
    if (toolMatch) {
      const tool = state.tools[id].find(item => item.name === decodeURIComponent(toolMatch[1]))
      if (!tool) return json({ error: 'No such tool.' }, 404)
      const request = body()
      if (toolMatch[2]) {
        if (tool.awaitingApproval && tool.pendingSha256 === null) {
          if (request.pendingSha256 !== tool.definitionSha256) return json({ error: 'The definition changed; review it again.' }, 409)
          tool.awaitingApproval = false
          return json(tool)
        }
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
      if (state.refuseSelection) return json({ error: 'The database is not available.' }, 503)
      const selected = state.selections[id] ??= {}
      // Nothing of a server an Administrator switched off or removed can be switched on; switching off always works.
      if (request.servers.some(change => state.servers.find(item => item.id === change.serverId)?.status === 'disabled'
        && (change.enabled === true || change.tools?.some(tool => tool.enabled))))
        return json({ error: 'An Administrator switched this MCP server off or removed it, so nothing of it can be switched on here.', code: 'server_disabled' }, 409)
      for (const change of request.servers) {
        const row = selected[change.serverId] ??= { enabled: false, tools: {} }
        if (typeof change.enabled === 'boolean') row.enabled = change.enabled
        for (const tool of change.tools ?? []) row.tools[tool.name] = tool.enabled
        // As the server does: a switch alone brings the tools when none is chosen here.
        if (change.enabled && !change.tools && !Object.values(row.tools).includes(true))
          for (const tool of state.tools[change.serverId] ?? []) row.tools[tool.name] = true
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
    const answer = /^mcp\/elicitations\/([^/]+)$/.exec(tail)
    if (answer && method === 'GET' && id === chat) {
      if (answer[1] === malformedRequest) {
        if (state.failAnswerRead) return json({ error: 'Status temporarily unavailable.' }, 503)
        return json({ id: malformedRequest, status: state.pendingAnswerRead ? 'pending' : 'accepted' })
      }
      if (answer[1] === closedRequest) return json({ id: closedRequest, status: 'declined' })
      return json({ error: 'No such request.', code: 'elicitation_not_found' }, 404)
    }
    if (answer && method === 'POST') {
      const request = body()
      const pending = state.elicitations.find(item => item.id === answer[1])
      if (!pending) return json({ error: 'No such request.' }, 404)
      if (pending.id === refusedRequest && request.action === 'accept') return json({ error: 'That repository does not exist.', field: 'content.repo' }, 400)
      if (pending.id === expiredRequest) return json({ error: 'The request is no longer pending.' }, 409)
      if (pending.id === closedRequest) return json({ error: 'The request is no longer pending.', code: 'elicitation_closed' }, 409)
      if (pending.id === malformedRequest) {
        await state.holdAnswer
        return json({ id: uuid(999), status: 'accepted' })
      }
      state.elicitations = state.elicitations.filter(item => item !== pending)
      return json({ id: pending.id, status: { accept: 'accepted', decline: 'declined', cancel: 'cancelled' }[request.action] })
    }
    if (tail === 'commands' && method === 'POST') {
      const request = body()
      if (request.name === 'github-review') return json({ error: 'The prompt review_pr needs its required argument repo.', code: 'mcp_prompt_arguments_missing' }, 422)
      state.commandCount += 1
      // /mcp off docs from a channel or the composer: the panel must show it afterwards.
      if (request.arguments === 'on docs') state.selections[id][docs].enabled = true
      return json({ command: 'mcp', outcome: 'reply', disposition: 'mcp_updated', tone: 'success', conversation: null, turn: null,
        message: 'docs is now on in this conversation.\n\ngithub · connected · 2 of 3 tools on\ndocs · failed · 1 of 1 tools on\n  Connection refused (docs.mcp.example.com:443).' })
    }
    // Whole histories: every window reaches the first run.
    if (tail === 'history-window') return json({ fromRunId: null })
    if (tail === 'messages') return json(snapshot(id).messages)
    if (['runs', 'tool-executions', 'compactions', 'exec-jobs', 'attachments', 'reasoning-messages'].includes(tail)) return json([])
    // A running MCP call asks whether it can go on in the background; here it cannot.
    if (/^tool-executions\/[^/]+\/background$/.test(tail)) return json({ available: false })
    if (tail === 'subagents') return json({ items: [] })
    if (tail === 'pending-wake') return json({ wake: null })
    if (tail === 'execution-scopes') return json({ selectionRequired: false, scopes: [] })
    if (tail === 'context-estimate') return json({ contextMaximum: 262144, promptTokens: 100, currentPromptTokens: 100,
      candidateMessageTokens: 0, availableTokens: 262044 })
  }
  return null
}

/** A code-split dialog (the MCP panel, the resource picker) shows a loading frame until its module arrives. */
/** The popup of the header's MCP button, and the dialog for single tools behind it. */
async function openSwitches(page) {
  await page.locator('.conversation-mcp-button').click()
  const popup = page.getByRole('dialog', { name: 'MCP servers in this conversation' })
  await popup.waitFor()
  return popup
}
async function openTools(page) {
  const popup = await openSwitches(page)
  await popup.getByRole('button', { name: /^(Choose single tools|Show the tools)$/ }).click()
  await popup.waitFor({ state: 'detached' })
}

async function loaded(dialog) {
  await dialog.waitFor()
  await dialog.getByText(/^Loading MCP (tools|resources)…$/).waitFor({ state: 'detached' })
}

async function check(name, action) {
  try { await action(); checks.push(name) } catch (error) { failures.push({ name, error: (error.stack ?? String(error)).split('\n').slice(0, 6).join(' | ') }) }
}

/** The form's Credential control (a segmented control of pressed buttons): one mode's button. */
const credentialMode = (form, label) => form.getByRole('group', { name: 'Credential' }).getByRole('button', { name: label })
const pressed = async (button) => await button.getAttribute('aria-pressed') === 'true'
const SHARED = 'Shared (one for everyone)', PER_ACCOUNT = 'Per account (each person signs in)'
const settingsNavigation = { view: 'settings', agentId: agentA, conversationId: chat, settingsSection: 'mcp', settingsRegistry: 'mcp' }
const chatNavigation = { view: 'chat', agentId: agentA, conversationId: chat, settingsSection: 'connections', settingsRegistry: 'providers' }

async function open({ viewport = { width: 1440, height: 900 }, navigation, forcedColors = 'none', setup = null, role = 'Administrator' } = {}) {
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
  await page.addInitScript(installFetchEventStreams)
  await page.addInitScript(pageSetup)
  await page.addInitScript(([key, value]) => sessionStorage.setItem(key, value), [WORKSPACE_NAVIGATION_KEY, JSON.stringify(navigation)])
  const origin = 'http://127.0.0.1:' + server.httpServer.address().port
  await page.route(fixtureRoutes(origin), async (handle) => {
    const request = handle.request(), url = new URL(request.url())
    if (url.origin !== origin) { state.errors.push('external request: ' + url.origin); return handle.abort() }
    state.requests.push({ method: request.method(), path: url.pathname, search: url.search })
    if (url.pathname.endsWith('/events')) return handle.abort()
    const response = await route(state, request)
    if (response) return handle.fulfill(response).catch(() => {})
    // The conversation header's node control, for a Harness with no devices.
    const companion = companionFixtureBody(url.pathname, request.method())
    if (companion) return handle.fulfill({ json: companion }).catch(() => {})
    state.errors.push(`unexpected API request: ${request.method()} ${url.pathname}${url.search}`)
    return handle.fulfill({ status: 404, json: { error: 'Outside the fixture' } }).catch(() => {})
  })
  await installSessionRoutes(page, { auth: () => authState({ user: { id: fixtureUserId, username: 'fixture', displayName: 'Fixture user', role } }) })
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

// In the viewport, without the document itself having been scrolled under the app frame.
const inView = async (locator, what) => assert.deepEqual(await locator.evaluate(element => {
  const box = element.getBoundingClientRect()
  return [box.top >= 0 && box.bottom <= window.innerHeight, document.scrollingElement.scrollTop]
}), [true, 0], `${what} is in view`)
const secretFree = (state) => {
  for (const text of state.responses) assert.equal(text.includes(SECRET) || text.includes(HEADER_SECRET) || text.includes(CLIENT_SECRET) || text.includes(OWN_SECRET), false,
    'a response echoed a credential')
}

try {
  server = await createServer({ root: root + '/web', configFile: root + '/web/vite.config.ts', server: { host: '127.0.0.1', port: 0 }, logLevel: 'error' })
  await server.listen()
  browser = await chromium.launch({ headless: true, executablePath: process.env.HARNESS_TEST_CHROMIUM_EXECUTABLE || undefined })

  // 1. Settings → MCP servers: registry, status, tools, review and the server form.
  sections.add(async () => {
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
      const filter = tools.getByRole('searchbox', { name: 'Filter github tools' })
      await filter.fill('SEARCH_')
      assert.deepEqual(await tools.locator('.mcp-tool-name code').allTextContents(), ['search_issues'])
      await tools.getByRole('button', { name: 'Clear filter' }).click()
      assert.equal(await filter.evaluate(input => document.activeElement === input), true)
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
    await check('a tool automatic discovery held back is marked and approved by its definition hash after confirmation', async () => {
      state.tools[github].push(mcpTool('triage', { awaitingApproval: true, definitionSha256: sha('c'), defaultEnabled: true, tokenEstimate: 111 }))
      await tools.getByRole('button', { name: 'Reload' }).click()
      await row('triage').getByText('New · awaiting approval').waitFor()
      await tools.getByText('1 awaiting approval').waitFor()
      await tools.getByText(/The server added a tool since the last refresh/).waitFor()
      // Defaults count only what a new conversation would really get.
      await tools.getByText('4 tools advertised · 2 tools on by default (~3.1k tokens)').waitFor()
      await row('triage').getByRole('button', { name: 'Approve the new tool triage' }).click()
      assert.equal(state.bodies.some(item => item.path.endsWith('/tools/triage/approve')), false, 'the first press only arms the approval')
      await row('triage').getByRole('button', { name: 'Confirm approval' }).click()
      await content.getByText('triage: approved; it can now be selected in conversations.').waitFor()
      assert.deepEqual(state.bodies.find(item => item.path.endsWith('/tools/triage/approve')).body, { pendingSha256: sha('c') })
      assert.equal(await row('triage').getByText('New · awaiting approval').count(), 0)
      state.tools[github].pop()
      await tools.getByRole('button', { name: 'Reload' }).click()
      await tools.getByText('3 tools advertised · 2 tools on by default (~3.1k tokens)').waitFor()
    })
    await check('test connection reports a failure with its error and a success with the tool count', async () => {
      await rail.getByRole('button', { name: /docs/ }).click()
      const status = content.getByRole('region', { name: 'Connection', exact: true })
      await status.getByText('Connection refused (docs.mcp.example.com:443).').waitFor()
      // The server is shown as failed before the test too: wait for the answer itself.
      const answered = page.waitForResponse(response => new URL(response.url()).pathname === `/api/mcp/servers/${docs}/test`)
      await status.getByRole('button', { name: 'Test connection' }).click()
      await answered
      await status.locator('.status-chip', { hasText: 'Failed' }).waitFor()
      assert.deepEqual(state.bodies.filter(item => item.path.endsWith('/test')).map(item => [item.path, item.body]),
        [[`/api/mcp/servers/${docs}/test`, { expectedRevision: 1 }]])
      await rail.getByRole('button', { name: /github/ }).click()
      await content.getByRole('region', { name: 'Connection', exact: true }).getByRole('button', { name: 'Test connection' }).click()
      await content.getByText('github: connected, 3 tools listed.').waitFor()
      await content.getByRole('region', { name: 'Connection', exact: true }).getByRole('button', { name: 'Refresh tools' }).click()
      await content.getByText('github: tool list refreshed, 3 tools listed.').waitFor()
    })
    await check('a listing that fails on a connected session is reported, not announced as refreshed', async () => {
      state.listFailure = 'MCP server \'github\' could not list its tools: the server closed the stream.'
      const status = content.getByRole('region', { name: 'Connection', exact: true })
      await status.getByRole('button', { name: 'Refresh tools' }).click()
      await content.getByRole('alert').getByText('MCP server \'github\' could not list its tools: the server closed the stream.').waitFor()
      assert.equal(await content.getByText(/tool list refreshed/).count(), 0)
      await status.locator('.status-chip', { hasText: 'Connected' }).waitFor()
      state.listFailure = null
    })
    await check('a test that finishes after another server was chosen leaves the shown server’s tools and prompts in place', async () => {
      state.testDelay = 600
      await content.getByRole('region', { name: 'Connection', exact: true }).getByRole('button', { name: 'Test connection' }).click()
      await rail.getByRole('button', { name: /docs/ }).click()
      await content.getByRole('heading', { name: 'docs', level: 2 }).waitFor()
      await content.getByText('github: connected, 3 tools listed.').waitFor()
      state.testDelay = 0
      const docsTools = content.getByRole('region', { name: 'Tools' })
      await docsTools.getByRole('list', { name: 'docs tools' }).getByText('lookup', { exact: true }).waitFor()
      assert.equal(await content.locator('.mcp-tool-list[aria-label$=" tools"]').count(), 1, 'switching servers unmounts the previous tool list')
      assert.equal(await content.locator('.mcp-server-form').count(), 1, 'only the selected server has an editor')
      assert.equal(await docsTools.getByRole('button', { name: 'Reload' }).isDisabled(), false, 'the docs tools were not replaced by the github result')
      assert.equal(await content.getByRole('region', { name: 'Prompts' }).getByRole('button', { name: 'Reload' }).isDisabled(), false)
      await rail.getByRole('button', { name: /github/ }).click()
      await content.getByRole('heading', { name: 'github', level: 2 }).waitFor()
      await tools.getByRole('list', { name: 'github tools' }).waitFor()
    })
    await check('reselecting a server returns from another section and leaves its open draft alone', async () => {
      await rail.getByRole('button', { name: /^Storage/ }).click()
      await content.getByRole('heading', { name: 'Storage', level: 2 }).waitFor()
      const server = rail.getByRole('button', { name: /github/ })
      await server.click()
      await content.getByRole('heading', { name: 'github', level: 2 }).waitFor()
      const timeout = content.getByLabel('Call timeout')
      const initial = await timeout.inputValue()
      await timeout.fill('301')
      await server.click()
      assert.equal(await page.getByRole('dialog').count(), 0)
      assert.equal(await timeout.inputValue(), '301')
      await timeout.fill(initial)
    })
    await check('editing keeps a stored credential by default and replaces it only with a new value', async () => {
      const form = content.getByRole('region', { name: 'Server settings' })
      await form.getByText('A bearer token is stored.').waitFor()
      assert.equal(await form.getByRole('radio', { name: 'Keep it' }).isChecked(), true)
      assert.equal(await form.getByRole('button', { name: 'Save changes' }).isDisabled(), true, 'nothing to save yet')
      await content.getByRole('button', { name: 'Edit settings', exact: true }).click()
      assert.equal(await form.getByLabel('URL').evaluate(input => input === document.activeElement), true)
      await form.getByLabel('Call timeout').fill('300')
      await rail.getByRole('button', { name: /docs/ }).click()
      const discard = page.getByRole('dialog', { name: 'Discard unsaved changes?' })
      await discard.getByRole('button', { name: 'Keep editing' }).click()
      assert.equal(await form.getByLabel('Call timeout').inputValue(), '300')
      await content.getByRole('heading', { name: 'github', level: 2 }).waitFor()
      // Two submissions before the busy state renders: one is saved, the other says why it did nothing.
      const puts = state.bodies.filter(item => item.method === 'PUT').length
      await form.locator('form').evaluate(element => { element.requestSubmit(); element.requestSubmit() })
      await content.getByText('github: settings saved.', { exact: true }).waitFor()
      await content.getByRole('alert').getByText('Another change to MCP servers is still in progress; try again when it finishes.').waitFor()
      assert.equal(state.bodies.filter(item => item.method === 'PUT').length, puts + 1)
      let put = state.bodies.filter(item => item.method === 'PUT' && item.path === `/api/mcp/servers/${github}`).at(-1).body
      assert.equal(put.callTimeoutSeconds, 300)
      assert.equal(put.expectedRevision, 4)
      assert.deepEqual(put.credential, { action: 'keep' })
      assert.equal('name' in put, false, 'the tool prefix is fixed')
      await form.getByRole('radio', { name: 'Replace it' }).check()
      const token = form.getByLabel('New bearer token')
      assert.equal(await token.getAttribute('type'), 'password')
      await token.fill(SECRET)
      await form.getByRole('radio', { name: 'Keep it' }).check()
      await form.getByRole('radio', { name: 'Replace it' }).check()
      assert.equal(await token.inputValue(), '', 'an abandoned replacement must not be resubmitted')
      await token.fill(SECRET)
      // A changed credential is tested by the save itself; a change to a timeout (above) is not.
      const tests = state.bodies.filter(item => item.path === `/api/mcp/servers/${github}/test`).length
      await form.getByRole('button', { name: 'Save changes' }).click()
      await content.getByText('github: settings saved. Connection test: connected, 3 tools listed.', { exact: true }).waitFor()
      assert.equal(state.bodies.filter(item => item.path === `/api/mcp/servers/${github}/test`).length, tests + 1)
      put = state.bodies.filter(item => item.method === 'PUT' && item.path === `/api/mcp/servers/${github}`).at(-1).body
      assert.deepEqual(put.credential, { action: 'replace', token: SECRET })
      assert.equal(await form.getByRole('radio', { name: 'Keep it' }).isChecked(), true, 'the form returns to keep')
      assert.equal(await page.locator('input[type="password"]').count(), 0, 'no secret field stays filled or shown')
      secretFree(state)
    })
    await check('a stale revision is refused, the current server is loaded and the form offers to take it', async () => {
      Object.assign(state.servers.find(item => item.id === github), { revision: state.servers.find(item => item.id === github).revision + 1, resultModelBytes: 16384 })
      const form = content.getByRole('region', { name: 'Server settings' })
      await form.getByLabel('Call timeout').fill('240')
      await form.getByRole('button', { name: 'Save changes' }).click()
      await content.getByRole('alert').getByText(/The server changed since it was read\. Its current settings are being loaded/).waitFor()
      // No dead end: the refusal re-reads the registry, and the form can adopt the newer revision.
      await form.getByText(/This server changed after you started editing/).waitFor()
      assert.equal(await form.getByRole('button', { name: 'Save changes' }).isDisabled(), true, 'never write a stale draft with the new revision')
      await form.getByRole('button', { name: 'Discard your changes and load it' }).click()
      assert.equal(await form.getByLabel('Call timeout').inputValue(), '300')
      await form.getByLabel('Call timeout').fill('240')
      await form.getByRole('button', { name: 'Save changes' }).click()
      await content.getByText('github: settings saved.').waitFor()
    })
    await check('one switch in the list and in the editor turns a server off and on, saved at once beside a changed form', async () => {
      const form = content.getByRole('region', { name: 'Server settings' })
      const card = rail.locator('.provider-rail-card', { hasText: 'github' })
      const inList = card.getByRole('switch', { name: 'Use github' })
      const inEditor = content.getByRole('switch', { name: 'Use this server' })
      assert.deepEqual([await inList.isChecked(), await inEditor.isChecked()], [true, true])
      await form.getByLabel('Call timeout').fill('200')
      const revision = state.servers.find(item => item.id === github).revision
      const tests = state.bodies.filter(item => item.path === `/api/mcp/servers/${github}/test`).length
      // A click, not uncheck(): the switch changes when the save returns.
      await inList.click()
      await content.getByText('github is off for every account. Its settings and what each conversation chose are kept.').waitFor()
      // The switch and nothing else, and no connection for a server that is off.
      assert.deepEqual(state.bodies.filter(item => item.method === 'PUT' && item.path === `/api/mcp/servers/${github}`).at(-1).body, { expectedRevision: revision, enabled: false, credential: { action: 'keep' } })
      assert.equal(state.bodies.filter(item => item.path === `/api/mcp/servers/${github}/test`).length, tests)
      assert.deepEqual([await inList.isChecked(), await inEditor.isChecked()], [false, false])
      // The rail says it once, at the switch.
      assert.equal(await card.getByText('Off', { exact: true }).count(), 1)
      const status = content.getByRole('region', { name: 'Connection', exact: true })
      await status.locator('.status-chip', { hasText: 'Off' }).waitFor()
      await status.getByText(/Off for every account: no agent gets its tools or instructions, and Harness does not connect to it\./).waitFor()
      // What was typed is still there and can be saved.
      assert.equal(await form.getByLabel('Call timeout').inputValue(), '200')
      assert.equal(await form.getByText(/This server changed after you started editing/).count(), 0)
      await form.getByRole('button', { name: 'Save changes' }).click()
      await content.getByText('github: settings saved.').waitFor()
      assert.equal(state.servers.find(item => item.id === github).enabled, false, 'saving the form leaves the switch')
      await status.getByRole('button', { name: 'Test connection' }).click()
      await content.getByText('github: connected, 3 tools listed. It is still off.').waitFor()
      await status.scrollIntoViewIfNeeded()
      await shot('desktop-settings-off')
      await inEditor.focus()
      await page.keyboard.press('Space')
      await content.getByText('github is on.', { exact: true }).waitFor()
      assert.equal(await inList.isChecked(), true)
      // The switch is disabled while it saves; the keyboard is back on it afterwards.
      await page.waitForFunction(() => document.activeElement?.getAttribute('aria-label') === 'Use this server', null, { timeout: 5000 })
      await status.getByRole('button', { name: 'Test connection' }).click()
      await content.getByText('github: connected, 3 tools listed.', { exact: true }).waitFor()
    })
    await check('a new server is validated, refused fields are shown in place and the credential is write-only', async () => {
      await rail.getByRole('button', { name: /Add server/ }).click()
      await content.getByRole('heading', { name: 'Add MCP server', level: 2 }).waitFor()
      const form = content.getByRole('region', { name: 'New MCP server' })
      await form.getByRole('button', { name: 'Add server' }).click()
      await form.getByText('Use 1–32 lowercase letters, digits and hyphens, starting with a letter or digit.').waitFor()
      await form.getByText('Enter the server’s MCP endpoint URL.').waitFor()
      // The app moves focus on the next animation frame after rendering the errors.
      await page.waitForFunction(() => document.activeElement?.getAttribute('aria-invalid') === 'true', null, { timeout: 5000 })
        .catch(() => assert.fail('focus moves to the first invalid field'))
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
      // The new server is tested by the same click: its tools are listed without a second one.
      const tests = state.bodies.filter(item => item.path.endsWith('/test')).length
      await form.getByRole('button', { name: 'Add server' }).click()
      await content.getByText('lan-wiki added. Connection test: connected, 1 tool listed.', { exact: true }).waitFor()
      // The form does not carry the server's switch, so saving it never switches a server on or off.
      const posted = state.bodies.filter(item => item.path === '/api/mcp/servers').at(-1).body
      assert.deepEqual(posted, { name: 'lan-wiki', url: 'http://10.0.0.8:8080/mcp', transport: 'sse', authKind: 'headers', allowPrivateNetwork: true,
        trustAnnotations: false, defaultEnabled: false, offerPrompts: true, connectTimeoutSeconds: 30, callTimeoutSeconds: 120, resultModelBytes: 32768,
        credentialMode: 'shared', credential: { action: 'replace', headers: { 'X-Api-Key': HEADER_SECRET } } })
      await content.getByRole('heading', { name: 'lan-wiki', level: 2 }).waitFor()
      await content.getByText('Stored headers: X-Api-Key.').waitFor()
      assert.equal(await page.locator('input[type="password"]').count(), 0)
      await rail.getByRole('button', { name: /lan-wiki/ }).locator('.status-chip', { hasText: 'Connected' }).waitFor()
      await row('fetch_page').waitFor()
      assert.deepEqual(state.bodies.filter(item => item.path.endsWith('/test')).slice(tests).map(item => [item.path, item.body]),
        [[`/api/mcp/servers/${created}/test`, { expectedRevision: 1 }]])
      await inView(content.getByText('lan-wiki added. Connection test: connected, 1 tool listed.', { exact: true }), 'the test’s outcome')
      await shot('desktop-settings-added-and-tested')
      secretFree(state)
    })
    await check('a saved change to the URL is tested at once, and a failed test says why beside the confirmation', async () => {
      await rail.getByRole('button', { name: /docs/ }).click()
      await content.getByRole('heading', { name: 'docs', level: 2 }).waitFor()
      const form = content.getByRole('region', { name: 'Server settings' })
      const before = state.bodies.length
      await form.getByLabel('URL').fill('https://docs.mcp.example.com/v2/mcp')
      await form.getByRole('button', { name: 'Save changes' }).click()
      await content.getByRole('alert').getByText('The connection test failed: Connection refused (docs.mcp.example.com:443). Check the URL and authentication below, then test again.', { exact: true }).waitFor()
      await content.getByText('docs: settings saved.', { exact: true }).waitFor()
      // One revision for the edit: one PUT, then the test with the revision it produced.
      const sent = state.bodies.slice(before)
      assert.deepEqual(sent.map(item => [item.method, item.path.split('/').at(-1)]), [['PUT', docs], ['POST', 'test']])
      assert.equal(sent[1].body.expectedRevision, sent[0].body.expectedRevision + 1)
      await inView(content.getByRole('alert').getByText(/The connection test failed/), 'why the test failed')
      await shot('desktop-settings-saved-test-failed')
      await rail.getByRole('button', { name: /lan-wiki/ }).click()
      await content.getByRole('heading', { name: 'lan-wiki', level: 2 }).waitFor()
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
    await check('a new OAuth server is not tested: the page leads to its Sign in', async () => {
      await rail.getByRole('button', { name: /Add server/ }).click()
      const form = content.getByRole('region', { name: 'New MCP server' })
      await form.getByLabel('Name').fill('notion')
      await form.getByLabel('URL').fill('https://mcp.notion.example/mcp')
      await form.getByLabel('Method').selectOption('oauth')
      const before = state.bodies.length
      await form.getByRole('button', { name: 'Add server' }).click()
      await content.getByText('notion added. Sign in below to list its tools.', { exact: true }).waitFor()
      const signIn = content.getByRole('region', { name: 'Sign-in', exact: true }).getByRole('button', { name: 'Sign in', exact: true })
      await page.waitForFunction(() => document.activeElement?.textContent === 'Sign in', null, { timeout: 5000 })
        .catch(() => assert.fail('focus moves to Sign in'))
      assert.equal(await signIn.evaluate(element => element === document.activeElement), true)
      await inView(signIn, 'Sign in')
      // Nothing was contacted: no test, and no sign-in before the Administrator asks for it.
      assert.deepEqual(state.bodies.slice(before).map(item => [item.method, item.path]), [['POST', '/api/mcp/servers']])
      await shot('desktop-settings-added-oauth')
    })
    await check('settings: no unexpected requests or page errors', () => assert.deepEqual(state.errors, []))
    await context.close()
  })

  // 1b. A connection attempt in progress is polled until it settles.
  sections.add(async () => {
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
  })

  // 2. The conversation header's MCP control and panel.
  sections.add(async () => {
    const { context, page, state, emitState, shot } = await open({ navigation: chatNavigation })
    await page.locator('#messages-title', { hasText: 'Triage parser issues' }).waitFor()
    await emitState(chat)
    const control = page.locator('.conversation-mcp-button')
    await check('the header shows the conversation’s MCP summary beside Provider, Model, Thinking and Subagents', async () => {
      await control.getByText('1 of 2 on').waitFor()
      // The selection controls sit in a wrapper (a sheet where the header has no room for all, transparent to the layout else).
      const order = await page.locator('[data-view="chat"] .workspace-content > .workspace-header .workspace-toolbar :is(.conversation-selection-field, .conversation-mcp-button)')
        .evaluateAll(items => items.map(item => item.querySelector('span')?.textContent ?? item.textContent))
      assert.deepEqual(order, ['Provider', 'Model', 'Thinking', 'Subagents', 'MCP'])
      assert.equal(await control.textContent(), 'MCP 1 of 2 on')
      assert.equal(await control.getAttribute('aria-haspopup'), 'dialog')
      await shot('desktop-chat-header')
    })
    const dialog = page.getByRole('dialog', { name: 'MCP tools' })
    await check('the panel lists every server with status, per-server totals and a running total', async () => {
      const reads = state.requests.filter(item => item.path === `/api/conversations/${chat}/mcp`).length
      await openTools(page)
      await loaded(dialog)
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
      const searchRow = tools.getByRole('listitem').filter({ hasText: 'search_issues' })
      const description = searchRow.locator('.mcp-panel-tool-description')
      const more = searchRow.getByRole('button', { name: 'Show full description' })
      assert.equal(await more.getAttribute('aria-controls'), await description.getAttribute('id'))
      await more.press('Enter')
      assert.equal(await searchRow.getByRole('button', { name: 'Show less' }).getAttribute('aria-expanded'), 'true')
      assert.equal(await description.evaluate(el => el.scrollHeight <= el.clientHeight + 1), true)
      assert.equal(await search.isChecked(), true, 'reading the full tool description leaves selection untouched')
      await shot('desktop-chat-panel-description')
      await searchRow.getByRole('button', { name: 'Show less' }).click()
      assert.equal(await more.getAttribute('aria-expanded'), 'false')
      const filter = dialog.getByRole('searchbox', { name: 'Filter github tools' })
      await filter.fill('create')
      assert.deepEqual(await tools.locator('.mcp-panel-tool-name code').allTextContents(), ['create_issue'])
      assert.equal(await dialog.getByRole('button', { name: 'Select every github tool' }).count(), 0, 'bulk actions must not silently affect hidden tools')
      await filter.fill('missing-tool')
      await dialog.getByText('No matching tools.').waitFor()
      await dialog.getByRole('button', { name: 'Clear filter' }).click()
      assert.equal(await search.isChecked(), true)
      assert.equal(await dialog.getByRole('button', { name: 'Save', exact: true }).isDisabled(), true)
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
      // The server switch is sent only where it changed.
      assert.deepEqual(put.map(item => item.body), [{ servers: [
        { serverId: github, tools: [{ name: 'create_issue', enabled: false }, { name: 'run_script', enabled: true }] },
        { serverId: docs, enabled: true, tools: [] }] }])
      await control.getByText('2 of 2 on').waitFor()
      assert.equal(await page.evaluate(() => document.activeElement?.classList.contains('conversation-mcp-button')), true, 'focus returns to the control')
      // An enabled failing server is flagged on the control.
      assert.equal(await control.getAttribute('data-attention'), 'true')
    })
    await check('keyboard: the control opens with Enter, the switch toggles with Space and Escape closes without saving', async () => {
      await control.focus()
      await page.keyboard.press('Enter')
      await page.getByRole('button', { name: 'Choose single tools' }).press('Enter')
      await loaded(dialog)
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
    await check('a save that failed keeps the choices and says why', async () => {
      state.refuseSelection = true
      await openTools(page)
      await loaded(dialog)
      await dialog.getByRole('switch', { name: 'docs' }).uncheck()
      await dialog.getByRole('button', { name: 'Save' }).click()
      await dialog.getByRole('alert').getByText('The database is not available.').waitFor()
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
      await page.waitForFunction(() => document.querySelector('.conversation-mcp-button')?.textContent?.includes('2 of 2 on'))
      assert.ok(state.requests.filter(item => item.method === 'GET' && item.path === `/api/conversations/${chat}/mcp`).length > reads, 'the reply refreshes the selection')
      await shot('desktop-chat-mcp-command')
    })
    await check('a running turn locks the model selector but not the panel, which says when a change takes effect', async () => {
      await page.locator('[data-view="chat"] .workspace-rail').getByRole('button', { name: /Busy conversation/ }).click()
      await page.locator('#messages-title', { hasText: 'Busy conversation' }).waitFor()
      await emitState(busy, { running: true })
      await page.locator('.provider-switch-note', { hasText: 'The provider, model and thinking level are locked while work is queued or running.' }).first().waitFor()
      assert.equal(await page.locator('#conversation-model').isDisabled(), true)
      await control.getByText('1 of 2 on').waitFor()
      await openTools(page)
      await dialog.waitFor()
      await dialog.getByText('Switched-off tools stop at once. New tools reach the running agent at its next step; its prompt is then read again once (~100 tokens).').waitFor()
      await shot('desktop-chat-panel-running')
      await dialog.getByRole('switch', { name: 'github' }).uncheck()
      await dialog.getByRole('button', { name: 'Save' }).click()
      await dialog.waitFor({ state: 'detached' })
      assert.deepEqual(state.bodies.filter(item => item.method === 'PUT' && item.path === `/api/conversations/${busy}/mcp`).map(item => item.body),
        [{ servers: [{ serverId: github, enabled: false, tools: [] }] }])
      await control.getByText('Off').waitFor()
    })
    await check('chat: no credential in any response, no unexpected requests or page errors', () => { secretFree(state); assert.deepEqual(state.errors, []) })
    await context.close()
  })

  // 2a. The popup of the header's MCP button: a switch per server that acts at once.
  sections.add(async () => {
    const { context, page, state, emitState, shot } = await open({ navigation: chatNavigation })
    await page.locator('#messages-title', { hasText: 'Triage parser issues' }).waitFor()
    await emitState(chat)
    const control = page.locator('.conversation-mcp-button'), popup = page.getByRole('dialog', { name: 'MCP servers in this conversation' })
    const puts = (id = chat) => state.bodies.filter(item => item.method === 'PUT' && item.path === `/api/conversations/${id}/mcp`).map(item => item.body)
    const focused = (locator) => locator.evaluate(element => element === document.activeElement)
    await check('popup: a line per server says whether it is on, its state, its tools and their size, and what a change costs', async () => {
      await control.click()
      await popup.waitFor()
      assert.equal(await control.getAttribute('aria-expanded'), 'true')
      const rows = popup.getByRole('listitem')
      assert.deepEqual(await rows.allInnerTexts(), ['github\n2 tools · ~3.1k tokens', 'docs\nNot reachable · 1 tool'])
      assert.deepEqual([await popup.getByRole('switch', { name: 'github' }).isChecked(), await popup.getByRole('switch', { name: 'docs' }).isChecked()], [true, false])
      assert.match(await popup.innerText(), /Switching off takes effect at once, switching on with the next message\. After a change the model reads the conversation again once/)
      await page.waitForFunction(() => document.activeElement?.getAttribute('role') === 'switch')
      await shot('desktop-chat-switches')
    })
    await check('popup: switches act at once and those flicked after each other are one request; one flicked back is none', async () => {
      // The words and the space around them belong to the switch.
      await popup.getByText('Not reachable').click()
      await popup.getByRole('switch', { name: 'github' }).press('Space')
      assert.equal(await popup.isVisible(), true)
      assert.equal(await control.textContent(), 'MCP 1 of 2 on')
      await popup.getByRole('switch', { name: 'github' }).press('Space')
      assert.equal(await control.textContent(), 'MCP 2 of 2 on')
      await popup.getByRole('switch', { name: 'github' }).press('Space')
      assert.deepEqual(puts(), [], 'nothing is sent while the person is switching')
      await page.waitForFunction(() => !document.querySelector('.conversation-mcp-button')?.textContent?.includes('Loading'))
      await page.waitForTimeout(1_200)
      assert.deepEqual(puts(), [{ servers: [{ serverId: docs, enabled: true }, { serverId: github, enabled: false }] }])
      assert.deepEqual([await popup.getByRole('switch', { name: 'github' }).isChecked(), await popup.getByRole('switch', { name: 'docs' }).isChecked()], [false, true])
      assert.equal(await popup.getByRole('listitem').nth(0).innerText(), 'github\n2 tools')
      assert.equal(await control.textContent(), 'MCP 1 of 2 on, an enabled server needs attention')
      await popup.getByRole('switch', { name: 'docs' }).click()
      await popup.getByRole('switch', { name: 'docs' }).click()
      await page.waitForTimeout(1_200)
      assert.equal(puts().length, 1)
    })
    await check('popup: Escape, Done, a press outside and the focus leaving close it, and what was switched last is saved at once', async () => {
      await popup.getByRole('switch', { name: 'github' }).focus()
      await page.keyboard.press('Space')
      await page.keyboard.press('Escape')
      await popup.waitFor({ state: 'detached' })
      assert.equal(await focused(control), true)
      await page.waitForFunction(() => document.querySelector('.conversation-mcp-button')?.textContent?.includes('2 of 2 on'))
      assert.deepEqual(puts().at(-1), { servers: [{ serverId: github, enabled: true }] })
      await openSwitches(page)
      await popup.getByRole('button', { name: 'Done' }).click()
      await popup.waitFor({ state: 'detached' })
      assert.equal(await focused(control), true)
      await openSwitches(page)
      await popup.getByText('MCP servers in this conversation').click()
      await popup.getByText('After a change').click()
      assert.equal(await popup.isVisible(), true, 'a press on its text or its edge leaves it open')
      await page.locator('#messages-title').click()
      await popup.waitFor({ state: 'detached' })
      await openSwitches(page)
      await control.click()
      await popup.waitFor({ state: 'detached' })
      await openSwitches(page)
      await popup.getByRole('button', { name: 'Choose single tools' }).focus()
      await page.keyboard.press('Tab')
      await popup.waitFor({ state: 'detached' })
      assert.equal(await focused(control), false, 'the focus goes on to what follows')
    })
    await check('popup: a change that failed goes back and says why; after closing, the button names it', async () => {
      state.refuseSelection = true
      await openSwitches(page)
      await popup.getByRole('switch', { name: 'github' }).click()
      await popup.getByRole('alert').getByText('The database is not available.').waitFor()
      assert.equal(await popup.getByRole('switch', { name: 'github' }).isChecked(), true)
      await popup.getByRole('switch', { name: 'github' }).click()
      await page.keyboard.press('Escape')
      await control.getByText('Not saved').waitFor()
      assert.equal(await control.getAttribute('title'), 'The database is not available.')
      state.refuseSelection = false
      await openSwitches(page)
      await popup.getByRole('alert').getByText('The database is not available.').waitFor()
      await page.keyboard.press('Escape')
      await control.getByText('2 of 2 on').waitFor()
    })
    await check('popup: a switch thrown just before another conversation is opened is saved for the one it was thrown in', async () => {
      const count = puts().length
      await openSwitches(page)
      await popup.getByRole('switch', { name: 'github' }).click()
      await page.locator('[data-view="chat"] .workspace-rail').getByRole('button', { name: /Busy conversation/ }).click()
      await page.locator('#messages-title', { hasText: 'Busy conversation' }).waitFor()
      await popup.waitFor({ state: 'detached' })
      await control.getByText('1 of 2 on').waitFor()
      await page.waitForTimeout(300)
      assert.deepEqual([puts().length - count, puts().at(-1), puts(busy)], [1, { servers: [{ serverId: github, enabled: false }] }, []])
      assert.equal(await control.textContent(), 'MCP 1 of 2 on', 'its answer is not taken for the conversation shown now')
      await emitState(busy, { running: true })
      await openSwitches(page)
      await popup.getByText('Switching off takes effect at once, switching on with the agent’s next step.').waitFor()
      // A server that never had a tool chosen here comes on with its tools.
      await popup.getByRole('switch', { name: 'docs' }).click()
      await popup.getByText('Not reachable · 1 tool · ~640 tokens').waitFor()
      await page.keyboard.press('Escape')
    })
    await check('popup: no unexpected requests or page errors', () => assert.deepEqual(state.errors, []))
    await context.close()
  })
  sections.add(async () => {
    const { context, page, state, emitState, shot, overflow } = await open({ viewport: { width: 390, height: 844 }, navigation: chatNavigation, role: 'User', setup: fixture => {
      withPerAccountServers(fixture)
      Object.assign(fixture.servers.find(item => item.name === 'github'), { status: 'disabled', lastError: 'An Administrator switched MCP server \'github\' off for every account.' })
    } })
    await page.locator('#messages-title', { hasText: 'Triage parser issues' }).waitFor()
    await emitState(chat)
    const popup = page.getByRole('dialog', { name: 'MCP servers in this conversation' })
    await check('popup on a phone: a sheet at the bottom with large lines; a server that is off for everyone stays off and one that needs a sign-in leads to it', async () => {
      await openSwitches(page)
      const box = await popup.boundingBox()
      assert.deepEqual([box.x, box.width, Math.round(box.y + box.height)], [0, 390, 844])
      assert.ok(await popup.locator('label').evaluateAll(rows => rows.every(row => row.getBoundingClientRect().height >= 43)), 'the lines are easy to touch')
      assert.deepEqual(await overflow(), { scroll: 0, wide: [] })
      await popup.getByText('Switched off by an Administrator').waitFor()
      const off = popup.getByRole('switch', { name: 'github' })
      assert.deepEqual([await off.isChecked(), await off.isDisabled()], [false, true])
      await shot('phone-390-chat-switches')
      await popup.getByRole('button', { name: 'Enter it for tickets' }).click()
      await page.locator('[data-view="account"]').getByRole('region', { name: 'Your MCP sign-ins' }).waitFor()
      assert.deepEqual(state.errors, [])
    })
    await context.close()
  })

  // 1c. OAuth sign-in in Settings: start, the new tab, waiting, completion, paste fallback, sign-out, client fields, unavailable.
  sections.add(async () => {
    const { context, page, state, shot } = await open({ navigation: settingsNavigation, setup: withOAuthServers })
    const rail = page.locator('[data-view="settings"] .workspace-rail')
    const content = page.locator('[data-view="settings"] .workspace-content')
    const section = content.getByRole('region', { name: 'Sign-in', exact: true })
    const opened = () => page.evaluate(() => window.__opened)
    const external = () => state.errors.filter(item => item.startsWith('external request'))
    await check('an oauth server shows its sign-in state, the redirect URI and why it needs sign-in', async () => {
      await rail.getByRole('button', { name: /linear/ }).click()
      await content.getByRole('heading', { name: 'linear', level: 2 }).waitFor()
      await section.locator('.status-chip', { hasText: 'Sign-in required' }).waitFor()
      await section.getByText('Sign in to use this server’s tools.').waitFor()
      await section.getByText(REDIRECT_URI).waitFor()
      assert.equal(await section.getByRole('button', { name: 'Sign in', exact: true }).isDisabled(), false)
      assert.equal(await section.getByRole('button', { name: 'Sign out' }).count(), 0)
      await content.getByRole('region', { name: 'Connection', exact: true }).getByText('Connect this server in the Sign-in section below.').waitFor()
      assert.equal(await content.getByText(/later update/).count(), 0)
    })
    await check('Sign in starts the flow, opens the authorization page in a new tab without opener or referrer and waits', async () => {
      await section.getByRole('button', { name: 'Sign in', exact: true }).click()
      await section.getByText('Waiting for sign-in in the other tab.').waitFor()
      await section.locator('.status-chip', { hasText: 'Waiting for sign-in' }).waitFor()
      assert.deepEqual(state.bodies.filter(item => item.path.endsWith('/oauth/start')).map(item => [item.path, item.body]),
        [[`/api/mcp/servers/${linear}/oauth/start`, { expectedRevision: 2 }]])
      assert.deepEqual(await opened(), [{ url: AUTHORIZATION_URL, target: '_blank', features: 'noopener,noreferrer' }])
      // The popup may have been blocked: the same page can be opened again, explicitly.
      await section.getByRole('button', { name: 'Open the sign-in page again' }).click()
      assert.equal((await opened()).length, 2)
      assert.deepEqual(external(), [], 'the authorization page is never fetched')
      assert.equal(await section.getByRole('button', { name: 'Sign out' }).count(), 0, 'no stored shared sign-in to remove')
      assert.equal(state.bodies.filter(item => item.path.endsWith('/oauth/start')).length, 1, 'reopening uses the existing flow')
      await shot('desktop-settings-oauth-waiting')
      await section.getByRole('button', { name: 'Restart sign-in' }).click()
      assert.equal(state.bodies.filter(item => item.path.endsWith('/oauth/start')).length, 1)
      await section.getByRole('button', { name: 'Confirm restart' }).click()
      await page.waitForFunction(() => window.__opened.length === 3)
      assert.equal(state.bodies.filter(item => item.path.endsWith('/oauth/start')).length, 2)
      await section.getByRole('button', { name: 'Open the sign-in page again' }).waitFor()
    })
    await check('the waiting state polls the server until the sign-in finishes and then shows the granted access', async () => {
      state.signInReads = 2
      await content.getByText('linear: signed in and connected.').waitFor({ timeout: 15_000 })
      await section.locator('.status-chip', { hasText: 'Signed in' }).waitFor()
      await section.getByText('https://auth.linear.example').waitFor()
      await section.getByText('read write').waitFor()
      assert.equal(await section.getByText('Waiting for sign-in in the other tab.').count(), 0)
      await rail.getByRole('button', { name: /linear/ }).locator('.status-chip', { hasText: 'Connected' }).waitFor()
      const reads = state.requests.filter(item => item.method === 'GET' && item.path === '/api/mcp/servers').length
      await page.waitForTimeout(2_500)
      assert.equal(state.requests.filter(item => item.method === 'GET' && item.path === '/api/mcp/servers').length, reads, 'polling stops after sign-in')
    })
    await check('a new sign-in started while signed in can be cancelled, and the server stays signed in', async () => {
      await section.getByRole('button', { name: 'Sign in again', exact: true }).click()
      await section.getByText('Waiting for sign-in in the other tab.').waitFor()
      await section.getByRole('button', { name: 'Cancel sign-in', exact: true }).click()
      await content.getByText('linear: the new sign-in was cancelled. The server is still signed in.').waitFor()
      await section.locator('.status-chip', { hasText: 'Signed in' }).waitFor()
      assert.equal(await section.getByText('Waiting for sign-in in the other tab.').count(), 0)
      assert.equal(await section.getByRole('button', { name: 'Cancel sign-in', exact: true }).count(), 0)
      assert.equal(state.bodies.filter(item => item.path === `/api/mcp/servers/${linear}/oauth/cancel`).length, 1)
      assert.equal(state.bodies.filter(item => item.path.endsWith('/oauth/sign-out')).length, 0)
      await section.getByText('https://auth.linear.example').waitFor()
    })
    await check('a new sign-in that was denied or expired is reported as unfinished while the earlier one stays in use', async () => {
      await section.getByRole('button', { name: 'Sign in again', exact: true }).click()
      await section.getByText('Waiting for sign-in in the other tab.').waitFor()
      state.servers.find(item => item.id === linear).oauth.pendingFlow = null
      await content.getByRole('alert').getByText('linear: the new sign-in did not finish. The earlier sign-in is kept.').waitFor({ timeout: 15_000 })
      assert.equal(await content.getByText('linear: signed in and connected.').count(), 0)
      await section.locator('.status-chip', { hasText: 'Signed in' }).waitFor()
    })
    await check('Sign out deletes the tokens and returns to sign-in required', async () => {
      await section.getByRole('button', { name: 'Sign out' }).click()
      await section.getByText(/Signing out removes the shared tokens and closes every account/).waitFor()
      assert.equal(state.bodies.filter(item => item.path.endsWith('/oauth/sign-out')).length, 0)
      await section.getByRole('button', { name: 'Confirm sign out' }).click()
      await content.getByText('linear: signed out. Its tools cannot be used until you sign in again.').waitFor()
      await section.locator('.status-chip', { hasText: 'Sign-in required' }).waitFor()
      assert.deepEqual(state.bodies.filter(item => item.path.endsWith('/oauth/sign-out')).map(item => item.body), [{ expectedRevision: 2 }])
    })
    await check('the paste fallback reports malformed, used and failed addresses and completes a valid one', async () => {
      await section.getByRole('button', { name: 'Sign in', exact: true }).click()
      await section.getByRole('button', { name: 'Paste the address instead' }).click()
      const dialog = page.getByRole('dialog', { name: 'Paste the address' })
      await dialog.waitFor()
      await dialog.getByText(REDIRECT_URI).waitFor()
      await dialog.getByRole('button', { name: 'Complete sign-in' }).click()
      await dialog.getByText('Paste the full address from the address bar.').waitFor()
      assert.equal(state.bodies.some(item => item.path.endsWith('/oauth/complete')), false, 'an empty address is not sent')
      const address = dialog.getByLabel('Address after sign-in')
      await address.fill('the code was 1234')
      await dialog.getByRole('button', { name: 'Complete sign-in' }).click()
      await dialog.getByText('Paste the whole address, including its code and state.').waitFor()
      assert.equal(await address.getAttribute('aria-invalid'), 'true')
      await address.fill(`${REDIRECT_URI}?code=used&state=fixture-state`)
      await dialog.getByRole('button', { name: 'Complete sign-in' }).click()
      await dialog.getByRole('alert').getByText('This sign-in was already used or has expired. Close this and sign in again.').waitFor()
      await shot('desktop-settings-oauth-paste')
      await address.fill(`${REDIRECT_URI}?code=fixture-code&state=fixture-state`)
      await dialog.getByRole('button', { name: 'Complete sign-in' }).click()
      await dialog.waitFor({ state: 'detached' })
      await content.getByText('linear: signed in and connected.').waitFor()
      assert.deepEqual(state.bodies.filter(item => item.path.endsWith('/oauth/complete')).map(item => item.body.callbackUrl), ['the code was 1234',
        `${REDIRECT_URI}?code=used&state=fixture-state`, `${REDIRECT_URI}?code=fixture-code&state=fixture-state`])
    })
    await check('a pre-registered client is write-only: never prefilled, sent only when typed, kept or removed', async () => {
      const form = content.getByRole('region', { name: 'Server settings' })
      const clientId = form.getByLabel('Client ID'), clientSecret = form.getByLabel('Client secret')
      assert.equal(await clientId.inputValue(), '')
      assert.equal(await clientId.getAttribute('placeholder'), 'Leave empty to register automatically')
      assert.equal(await clientSecret.getAttribute('type'), 'password')
      await clientId.fill('harness-client')
      await clientSecret.fill(CLIENT_SECRET)
      await form.getByRole('button', { name: 'Save changes' }).click()
      await content.getByText('linear: settings saved. Sign in below to use its tools.', { exact: true }).waitFor()
      let put = state.bodies.filter(item => item.method === 'PUT' && item.path === `/api/mcp/servers/${linear}`).at(-1).body
      assert.deepEqual(put.credential, { action: 'replace', clientId: 'harness-client', clientSecret: CLIENT_SECRET })
      assert.equal(put.authKind, 'oauth')
      // The stored client is never echoed back; the fields start empty and say one is stored.
      const newId = form.getByLabel('New client ID'), newSecret = form.getByLabel('New client secret')
      assert.equal(await newId.inputValue(), '')
      assert.equal(await newSecret.inputValue(), '')
      assert.equal(await newId.getAttribute('placeholder'), 'A client is stored; leave empty to keep it')
      assert.equal(await page.locator('input[type="password"]').evaluateAll(items => items.filter(item => item.value !== '').length), 0)
      // Replacing the client signed out.
      await section.locator('.status-chip', { hasText: 'Sign-in required' }).waitFor()
      await form.getByLabel('Call timeout').fill('200')
      await form.getByRole('button', { name: 'Save changes' }).click()
      await content.getByText('linear: settings saved.').waitFor()
      put = state.bodies.filter(item => item.method === 'PUT' && item.path === `/api/mcp/servers/${linear}`).at(-1).body
      assert.deepEqual(put.credential, { action: 'keep' })
      // A secret alone is refused before any request.
      const before = state.bodies.length
      await newSecret.fill('orphan-secret')
      await form.getByRole('button', { name: 'Save changes' }).click()
      await form.getByText('Enter the client ID that goes with this client secret.').waitFor()
      assert.equal(state.bodies.length, before)
      await form.getByRole('button', { name: 'Discard changes' }).click()
      await form.getByLabel('Remove the stored client').check()
      assert.equal(await form.getByLabel('New client ID').count(), 0)
      await form.getByRole('button', { name: 'Save changes' }).click()
      await content.getByText('linear: settings saved.').waitFor()
      put = state.bodies.filter(item => item.method === 'PUT' && item.path === `/api/mcp/servers/${linear}`).at(-1).body
      assert.deepEqual(put.credential, { action: 'remove' })
      secretFree(state)
    })
    await check('sign-in is unavailable without a redirect URI: the reason is shown and Sign in is disabled', async () => {
      await rail.getByRole('button', { name: /jira/ }).click()
      await content.getByRole('heading', { name: 'jira', level: 2 }).waitFor()
      await section.getByText('Sign-in is unavailable: Set Harness’s public address in Settings → HTTPS to enable sign-in.').waitFor()
      assert.equal(await section.getByRole('button', { name: 'Sign in', exact: true }).isDisabled(), true)
      await section.getByText('Unavailable', { exact: true }).waitFor()
      await shot('desktop-settings-oauth-unavailable')
    })
    await check('oauth settings: no external, unexpected requests or page errors', () => assert.deepEqual(state.errors, []))
    await context.close()
  })

  // 2b. The header's MCP control: a server that needs sign-in, and Sign in from the panel.
  sections.add(async () => {
    const { context, page, state, emitState, shot } = await open({ navigation: chatNavigation, setup: withOAuthServers })
    await page.locator('#messages-title', { hasText: 'Triage parser issues' }).waitFor()
    await emitState(chat)
    const control = page.locator('.conversation-mcp-button')
    const dialog = page.getByRole('dialog', { name: 'MCP tools' })
    await check('the header control names an enabled server that needs sign-in', async () => {
      await control.getByText('Sign-in required').waitFor()
      assert.equal(await control.getAttribute('data-attention'), 'true')
      assert.equal(await control.getAttribute('title'), 'An enabled MCP server needs sign-in')
      // It stays when the header's other controls are put away.
      await page.getByRole('button', { name: 'Conversation controls' }).click()
      assert.deepEqual([await control.isVisible(), await page.locator('#conversation-model').isVisible()], [true, false])
    })
    await check('Sign in in the panel reads the server’s revision, opens the authorization page and waits for the result', async () => {
      await openTools(page)
      await loaded(dialog)
      const row = dialog.getByRole('list', { name: 'MCP servers' }).locator(':scope > li').filter({ hasText: 'linear' })
      await row.getByText('Sign-in required: Sign in to use this server’s tools.').waitFor()
      await row.locator('.status-chip', { hasText: 'Sign-in required' }).waitFor()
      // The unavailable server says why instead of opening anything.
      const jiraRow = dialog.getByRole('list', { name: 'MCP servers' }).locator(':scope > li').filter({ hasText: 'jira' })
      await jiraRow.getByRole('button', { name: 'Sign in to jira' }).click()
      await jiraRow.getByRole('alert').getByText('jira: Set Harness’s public address in Settings → HTTPS to enable sign-in.').waitFor()
      assert.equal(state.bodies.some(item => item.path === `/api/mcp/servers/${jira}/oauth/start`), false)
      await row.getByRole('button', { name: 'Sign in to linear' }).click()
      await row.getByText('Waiting for sign-in in the other tab.').waitFor()
      assert.ok(state.requests.some(item => item.method === 'GET' && item.path === `/api/mcp/servers/${linear}`), 'the revision is read first')
      assert.deepEqual(state.bodies.filter(item => item.path.endsWith('/oauth/start')).map(item => [item.path, item.body]),
        [[`/api/mcp/servers/${linear}/oauth/start`, { expectedRevision: 2 }]])
      assert.deepEqual(await page.evaluate(() => window.__opened), [{ url: AUTHORIZATION_URL, target: '_blank', features: 'noopener,noreferrer' }])
      await shot('desktop-chat-panel-sign-in')
      state.signInReads = 2
      await row.getByText('linear: signed in and connected.').waitFor({ timeout: 15_000 })
      // The selection is read again and shows the connected server.
      await row.locator('.status-chip', { hasText: 'Connected' }).waitFor()
      await page.keyboard.press('Escape')
      await dialog.waitFor({ state: 'detached' })
      await page.waitForFunction(() => !document.querySelector('.conversation-mcp-button')?.textContent?.includes('Sign-in required'))
      // Nothing needs attention now: the control goes away with the others, but not before it has given the focus back.
      assert.deepEqual([await control.isVisible(), await control.evaluate(element => element === document.activeElement)], [true, true])
      await page.keyboard.press('Tab')
      assert.equal(await control.isVisible(), false)
    })
    await check('header sign-in: no external, unexpected requests or page errors', () => assert.deepEqual(state.errors, []))
    await context.close()
  })

  // 2b'. A User consumes from the same panel: what an Administrator must do is named, and nothing administrative is requested.
  sections.add(async () => {
    const { context, page, state, emitState } = await open({ navigation: chatNavigation, role: 'User', setup: (fixture) => {
      withOAuthServers(fixture)
      Object.assign(fixture.servers.find(item => item.name === 'github'), { status: 'disabled', lastError: 'An Administrator switched MCP server \'github\' off for every account.' })
      Object.assign(fixture.servers.find(item => item.name === 'docs'), { status: 'failed', lastError: 'no response within 30 s.' })
      fixture.selections[chat][docs] = { enabled: true, tools: {} }
    } })
    await page.locator('#messages-title', { hasText: 'Triage parser issues' }).waitFor()
    await emitState(chat)
    const dialog = page.getByRole('dialog', { name: 'MCP tools' })
    await check('a User sees why each shared server is unavailable and how to retry its own connection, with no sign-in', async () => {
      await openTools(page)
      await loaded(dialog)
      await dialog.getByText('Its tools cannot be called until an Administrator signs this server in; your selection here is kept.').first().waitFor()
      assert.equal(await dialog.getByRole('button', { name: /^Sign in/ }).count(), 0)
      await dialog.getByText(/An Administrator switched MCP server 'github' off for every account\. What this conversation chose is kept and counts again when the server is switched on\./).waitFor()
      await dialog.locator('.mcp-panel-warning', { hasText: 'no response within 30 s.' }).locator('code', { hasText: '/mcp reconnect docs' }).waitFor()
    })
    await check('a server that is off is shown as off, with what the conversation chose kept as it is', async () => {
      const githubSwitch = dialog.getByRole('switch', { name: 'github' })
      assert.deepEqual([await githubSwitch.isChecked(), await githubSwitch.isDisabled()], [false, true])
      await dialog.getByText('On here once it is on again · 2 of 3 tools checked').waitFor()
      await dialog.getByRole('button', { name: 'Show github tools' }).click()
      const checked = dialog.getByRole('list', { name: 'github tools' }).getByRole('checkbox', { name: /search_issues/ })
      assert.deepEqual([await checked.isChecked(), await checked.isDisabled()], [true, true])
      assert.equal(await dialog.getByRole('button', { name: 'Select every github tool' }).isDisabled(), true)
      if (screenshots) await page.screenshot({ path: `${screenshots}/desktop-chat-panel-server-off.png` })
      await page.keyboard.press('Escape')
      await dialog.waitFor({ state: 'detached' })
    })
    await check('a removed server’s tools can be switched off but nothing of it switched on', async () => {
      Object.assign(state.servers.find(item => item.id === github), { removed: true, lastError: 'An Administrator removed MCP server \'github\'.' })
      await openTools(page)
      await loaded(dialog)
      await dialog.getByText('An Administrator removed MCP server \'github\'. Its tools cannot be called.').waitFor()
      await dialog.getByRole('button', { name: 'Show github tools' }).click()
      const tools = dialog.getByRole('list', { name: 'github tools' })
      // On in this conversation: it can be unchecked (and, until saved, checked again); what is off cannot be checked.
      assert.equal(await tools.getByRole('checkbox', { name: /search_issues/ }).isDisabled(), false)
      assert.equal(await tools.getByRole('checkbox', { name: /run_script/ }).isDisabled(), true)
      assert.equal(await dialog.getByRole('button', { name: 'Select every github tool' }).isDisabled(), true)
      if (screenshots) await page.screenshot({ path: `${screenshots}/desktop-chat-panel-removed-server.png` })
      await tools.getByRole('checkbox', { name: /search_issues/ }).uncheck()
      assert.equal(await tools.getByRole('checkbox', { name: /search_issues/ }).isDisabled(), false)
      await dialog.getByRole('button', { name: 'Save' }).click()
      await dialog.waitFor({ state: 'detached' })
      // The unchanged server switch is not sent, so the server does not read the change as switching it on.
      assert.deepEqual(state.bodies.filter(item => item.method === 'PUT' && item.path === `/api/conversations/${chat}/mcp`).at(-1).body,
        { servers: [{ serverId: github, tools: [{ name: 'search_issues', enabled: false }] }] })
      await openTools(page)
      await loaded(dialog)
      const githubSwitch = dialog.getByRole('switch', { name: 'github' })
      await githubSwitch.uncheck()
      assert.equal(await githubSwitch.isDisabled(), false, 'an unsaved switch-off can be undone')
      await dialog.getByRole('button', { name: 'Save' }).click()
      await dialog.waitFor({ state: 'detached' })
      await openTools(page)
      await loaded(dialog)
      assert.equal(await dialog.getByRole('switch', { name: 'github' }).isDisabled(), true, 'a removed server that is off cannot be switched on')
      await page.keyboard.press('Escape')
      await dialog.waitFor({ state: 'detached' })
    })
    await check('a User: no request reaches the administrative MCP routes, and no page errors', () => {
      assert.deepEqual(state.requests.filter(item => item.path.startsWith('/api/mcp/')), [])
      assert.deepEqual(state.errors, [])
    })
    await context.close()
  })

  // 2c. Elicitation cards and tool progress in the transcript of a running conversation.
  sections.add(async () => {
    const { context, page, state, shot } = await open({ navigation: chatNavigation })
    await page.locator('#messages-title', { hasText: 'Triage parser issues' }).waitFor()
    const events = `/conversations/${chat}/events`
    await page.waitForFunction((value) => window.__sources.some(source => source.readyState !== 2 && source.url.includes(value)), events)
    const emit = (type, data) => page.evaluate(([match, kind, value]) => window.__emit(match, kind, value), [events, type, data])
    const publish = (tool = 'running') => emit('conversation-state', snapshot(chat, { running: true, tool, elicitations: state.elicitations }))
    const card = (message) => page.locator('.mcp-elicitation-card').filter({ hasText: message })
    const answers = () => state.bodies.filter(item => item.path.includes('/mcp/elicitations/')).map(item => [item.path.split('/').at(-1), item.body])
    state.elicitations = [
      elicitation(formRequest),
      elicitation(urlRequest, { mode: 'url', fields: null, toolExecutionId: uuid(399), message: 'Approve the GitHub device login.',
        url: 'https://xn--gthub-n2e.com/login/device?code=WXYZ' }),
    ]
    await publish()
    const form = card('Which repository should the issue go to?')
    await check('a form request sits right after its running tool call, names the server and shows its message as plain text', async () => {
      await form.waitFor()
      await form.getByRole('heading', { name: 'github is asking', level: 3 }).waitFor()
      assert.equal(await form.locator('.mcp-elicitation-message').textContent(), 'Which repository should the issue go to? **Not markdown** <b>not html</b>')
      assert.equal(await form.locator('.mcp-elicitation-message b, .mcp-elicitation-message strong').count(), 0)
      assert.equal(await form.evaluate(element => element.previousElementSibling?.classList.contains('tool-group')), true, 'beside its tool call')
      await form.getByText('MCP servers must not ask for passwords, API keys or other secrets. Decline if this asks for one.').waitFor()
      await form.getByText('This looks like a secret. Servers must not ask for one; decline unless you are sure.').waitFor()
      assert.match(await form.locator('time').textContent(), /^(8|9) min \d\d s left$/)
      assert.equal(await form.getByLabel('Copies').inputValue(), '2', 'defaults are prefilled')
      await form.getByText('owner/name').waitFor()
      await shot('desktop-chat-elicitation-form')
    })
    await check('a url request without a shown tool call ends the live tail; its host is emphasized and punycode is flagged', async () => {
      const url = card('Approve the GitHub device login.')
      await url.waitFor()
      assert.equal(await page.locator('.messages .mcp-elicitation-card').last().textContent().then(text => text.includes('Approve the GitHub device login.')), true)
      assert.equal(await url.locator('.mcp-elicitation-host').textContent(), 'xn--gthub-n2e.com')
      assert.equal(await url.locator('.mcp-elicitation-url').textContent(), 'https://xn--gthub-n2e.com/login/device?code=WXYZ')
      await url.getByText(/The site name uses international characters/).waitFor()
      assert.equal(await url.locator('a, img, iframe').count(), 0, 'never a link, image or frame')
      await shot('desktop-chat-elicitation-url')
    })
    await check('the form validates before review, reviews the values and sends typed content on accept', async () => {
      await form.getByRole('button', { name: 'Review answer' }).click()
      // A required text is sent even when empty, so its minimum is what refuses it.
      await form.getByText('Enter at least 3 characters.').waitFor()
      // The app moves focus on the next animation frame after rendering the errors.
      await page.waitForFunction(() => document.activeElement?.getAttribute('aria-invalid') === 'true', null, { timeout: 5000 })
        .catch(() => assert.fail('focus moves to the first invalid field'))
      await form.getByLabel(/^Repository/).fill('ab')
      await form.getByText('Enter at least 3 characters.').waitFor()
      await form.getByLabel(/^Repository/).fill('harness/web')
      await form.getByLabel('Copies').fill('9')
      // Keyboard: Enter in a field submits the form to its review step, which validates first.
      await form.getByLabel(/^Repository/).press('Enter')
      await form.getByText('Enter 5 or less.').waitFor()
      await form.getByLabel('Copies').fill('3')
      await form.getByRole('radio', { name: 'High' }).check()
      await form.getByRole('checkbox', { name: 'Bug' }).check()
      assert.deepEqual(answers(), [], 'nothing is sent before the review')
      await form.getByRole('button', { name: 'Review answer' }).click()
      const review = form.getByRole('region', { name: 'Review what github receives' })
      await review.waitFor()
      assert.deepEqual(await review.locator('dl > div').evaluateAll(rows => rows.map(row => [row.querySelector('dt').textContent, row.querySelector('dd').textContent])),
        [['Repository', 'harness/web'], ['Copies', '3'], ['Priority', 'High'], ['Labels', 'Bug'], ['Notify watchers', 'No'], ['API token', 'Not answered']])
      await review.getByRole('button', { name: 'Edit' }).click()
      await form.getByRole('checkbox', { name: 'Notify watchers' }).check()
      await form.getByRole('button', { name: 'Review answer' }).click()
      await shot('desktop-chat-elicitation-review')
      const cancel = form.getByRole('button', { name: 'Cancel', exact: true })
      await cancel.scrollIntoViewIfNeeded()
      assert.equal(await cancel.evaluate(button => {
        const rect = button.getBoundingClientRect()
        return button.contains(document.elementFromPoint(rect.x + rect.width / 2, rect.y + rect.height / 2))
      }), true, 'Cancel remains clickable when viewing a request above the latest message')
      await form.getByRole('button', { name: 'Accept and send' }).click()
      await form.getByText('Answer sent').waitFor()
      assert.deepEqual(answers(), [[formRequest, { action: 'accept', content: { repo: 'harness/web', count: 3, priority: 'high', labels: ['bug'], notify: true } }]])
      await publish()
      await form.waitFor({ state: 'detached' })
    })
    await check('opening a url request happens only on click, in a new tab without opener or referrer, and consents', async () => {
      const url = card('Approve the GitHub device login.')
      assert.deepEqual(await page.evaluate(() => window.__opened), [])
      // The displayed seconds have not ticked yet. Opening the third-party page
      // is subject to the same actual deadline as sending the answer.
      await url.getByRole('button', { name: 'Open and consent' }).evaluate(button => {
        const now = Date.now
        try {
          Date.now = () => Date.UTC(2090, 0)
          button.click()
        } finally { Date.now = now }
      })
      assert.deepEqual(await page.evaluate(() => window.__opened), [])
      assert.equal(answers().filter(([id]) => id === urlRequest).length, 0)
      await url.getByRole('button', { name: 'Open and consent' }).click()
      await url.getByText('Answer sent').waitFor()
      assert.deepEqual(await page.evaluate(() => window.__opened), [{ url: 'https://xn--gthub-n2e.com/login/device?code=WXYZ', target: '_blank', features: 'noopener,noreferrer' }])
      assert.deepEqual(answers().at(-1), [urlRequest, { action: 'accept' }])
      await publish()
      await url.waitFor({ state: 'detached' })
    })
    await check('a refused value returns to its field and a legacy conflict makes no delivery claim', async () => {
      state.elicitations = [elicitation(refusedRequest, { message: 'Pick a repository (refused).', fields: [elicitationField('repo', { title: 'Repository', required: true })] }),
        elicitation(expiredRequest, { message: 'This one is no longer pending.', fields: [elicitationField('note', { title: 'Note' })] })]
      await publish()
      const refused = card('Pick a repository (refused).')
      await refused.getByLabel(/^Repository/).fill('missing/repo')
      await refused.getByRole('button', { name: 'Review answer' }).click()
      await refused.getByRole('button', { name: 'Accept and send' }).click()
      await refused.getByText('That repository does not exist.').waitFor()
      assert.equal(await refused.getByLabel(/^Repository/).getAttribute('aria-invalid'), 'true')
      const expired = card('This one is no longer pending.')
      await expired.getByRole('button', { name: 'Decline' }).click()
      await expired.getByRole('alert').filter({ hasText: /^The request is no longer pending\.$/ }).waitFor()
      assert.equal(await expired.getByText(/nothing was sent/i).count(), 0)
    })
    await check('a malformed acknowledgement stays locked across failed reads and resolves without a second submission', async () => {
      state.elicitations = [
        elicitation(malformedRequest, { message: 'Send the repository?', fields: [elicitationField('repo', { title: 'Repository', required: true })] }),
        elicitation(closedRequest, { message: 'An answer from another client.', fields: [elicitationField('note', { title: 'Note' })] }),
      ]
      await publish()
      const target = card('Send the repository?')
      const closed = card('An answer from another client.')
      const elsewhere = closed.getByLabel('Note')
      const history = id => state.requests.filter(item => item.path === `/api/conversations/${chat}/mcp/elicitations/${id}`).map(item => item.method)
      await target.getByLabel('Repository').fill('acme/web')
      await target.getByRole('button', { name: 'Review answer' }).click()
      const hold = Promise.withResolvers()
      state.holdAnswer = hold.promise
      try {
        await target.getByRole('button', { name: 'Accept and send' }).evaluate(button => { button.click(); button.click() })
        await target.locator('.mcp-elicitation-header').getByText('Sending…').waitFor()
        await elsewhere.focus()
      } finally { hold.resolve() }
      const read = target.getByRole('button', { name: 'Check status' })
      await read.waitFor()
      await target.getByText('Answer unconfirmed', { exact: true }).waitFor()
      assert.equal(await elsewhere.evaluate(input => input === document.activeElement), true)
      assert.equal(await target.locator('.mcp-elicitation-actions button').count(), 0)
      assert.deepEqual(history(malformedRequest), ['POST'])
      state.failAnswerRead = true
      const failed = page.waitForResponse(response => response.url().endsWith(`/mcp/elicitations/${malformedRequest}`) && response.status() === 503)
      await read.click()
      await failed
      await target.getByRole('alert').filter({ hasText: 'The status could not be verified.' }).waitFor()
      assert.equal(await target.getByRole('button', { name: 'Accept and send' }).count(), 0)
      state.failAnswerRead = false
      state.pendingAnswerRead = true
      await read.click()
      await target.getByText('Pending', { exact: true }).waitFor()
      await target.getByRole('button', { name: 'Review choices' }).waitFor()
      assert.equal(await target.locator('.mcp-elicitation-actions button').count(), 0)
      state.pendingAnswerRead = false
      await read.click()
      await target.getByText('Answer sent', { exact: true }).waitFor()
      assert.deepEqual(history(malformedRequest), ['POST', 'GET', 'GET', 'GET'])
      assert.deepEqual(answers().filter(([id]) => id === malformedRequest), [[malformedRequest, { action: 'accept', content: { repo: 'acme/web' } }]])
      await closed.getByRole('button', { name: 'Cancel', exact: true }).click()
      await closed.getByText('Closed', { exact: true }).waitFor()
      await closed.getByRole('button', { name: 'Check status' }).click()
      await closed.getByText('Declined', { exact: true }).waitFor()
      assert.equal(await closed.getByText('Cancelled', { exact: true }).count(), 0, 'the stored outcome supersedes local intent')
      assert.deepEqual(history(closedRequest), ['POST', 'GET'])
    })
    await check('Decline and Cancel send only their action', async () => {
      const priority = elicitationField('priority', { type: 'enum', title: 'Priority', required: true,
        options: [{ value: 'low', title: 'Low' }, { value: 'high', title: 'High' }] })
      state.elicitations = [elicitation(declinedRequest, { message: 'Decline me.', fields: [priority] }), elicitation(cancelledRequest, { message: 'Cancel me.' })]
      await publish()
      const declined = card('Decline me.')
      await declined.getByRole('button', { name: 'Review answer' }).click()
      await declined.getByText('Choose an option.').waitFor()
      await declined.locator('input[type="radio"][aria-invalid="true"]:focus').waitFor()
      await declined.getByRole('button', { name: 'Decline' }).click()
      await card('Decline me.').getByText('Declined', { exact: true }).waitFor()
      await card('Cancel me.').getByRole('button', { name: 'Cancel', exact: true }).focus()
      await page.keyboard.press('Enter')
      await card('Cancel me.').getByText('Cancelled', { exact: true }).waitFor()
      assert.deepEqual(answers().slice(-2), [[declinedRequest, { action: 'decline' }], [cancelledRequest, { action: 'cancel' }]])
      state.elicitations = []
      await publish()
      await page.locator('.mcp-elicitation-card').first().waitFor({ state: 'detached' })
    })
    await check('tool progress shows on the running call (bar with a total, count without) and drops when it finishes or reconnects', async () => {
      await page.getByRole('button', { name: 'Conversation display options' }).click()
      await page.getByRole('checkbox', { name: 'Expand Tools' }).check()
      await page.keyboard.press('Escape')
      const bubble = page.locator('.tool-bubble').filter({ has: page.locator('.tool-progress') })
      const base = { conversationId: chat, runId: runBusy, toolExecutionId: toolRunning }
      await emit('tool-progress', { ...base, sequence: 1, progress: 3, total: 10, message: 'Indexing files' })
      await bubble.locator('progress').waitFor()
      assert.deepEqual(await bubble.locator('progress').evaluate(element => [element.value, element.max]), [3, 10])
      assert.equal(await bubble.locator('.tool-progress small').textContent(), '3 of 10 · Indexing files')
      await shot('desktop-chat-tool-progress')
      // An older report is ignored; reports of another conversation or a malformed one change nothing.
      await emit('tool-progress', { ...base, sequence: 0, progress: 1, total: 10, message: null })
      await emit('tool-progress', { ...base, conversationId: busy, sequence: 9, progress: 9, total: 10, message: null })
      await emit('tool-progress', { ...base, sequence: 9, progress: -1, total: 10, message: null })
      await emit('tool-progress', { ...base, sequence: 2, progress: 7, total: null, message: null })
      await page.waitForFunction(() => document.querySelector('.tool-progress small')?.textContent === '7')
      assert.equal(await bubble.locator('progress').count(), 0, 'no bar without a total')
      // A reconnect may have missed reports: none survives it.
      await page.evaluate((match) => [...window.__sources].reverse().find(source => source.url.includes(match))?.onerror?.(new Event('error')), events)
      await page.locator('.tool-progress').waitFor({ state: 'detached' })
      // The server's next snapshot follows the reconnect (the fixture's history reads list no runs).
      await page.waitForFunction(() => !document.querySelector('.tool-bubble'))
      await publish('running')
      await page.locator('.tool-bubble').waitFor()
      await emit('tool-progress', { ...base, sequence: 3, progress: 8, total: null, message: 'Almost there' })
      await page.locator('.tool-progress small', { hasText: '8 · Almost there' }).waitFor()
      // The snapshot reports the call finished.
      await publish('succeeded')
      await page.locator('.tool-progress').waitFor({ state: 'detached' })
    })
    await check('elicitations and progress: no external, unexpected requests or page errors', () => assert.deepEqual(state.errors, []))
    await context.close()
  })

  // 2c. Per-account credentials (docs/mcp.md#per-account-credentials): the mode in Settings, with what a switch deletes said before saving.
  sections.add(async () => {
    const { context, page, state, shot } = await open({ navigation: settingsNavigation, setup: withPerAccountServers })
    const frame = page.locator('[data-view="settings"]'), rail = frame.locator('.workspace-rail'), content = frame.locator('.workspace-content')
    await check('a per-account server shows its mode, how many accounts signed in (never who) and that tests use the Administrator’s own credential', async () => {
      await rail.locator('article', { hasText: 'tickets' }).locator('.provider-badges').getByText('Per account', { exact: true }).waitFor()
      assert.equal(await rail.locator('article', { hasText: 'github' }).locator('.provider-badges').getByText('Per account').count(), 0)
      await rail.getByRole('button', { name: /tickets/ }).click()
      const section = content.getByRole('region', { name: 'Per-account credentials' })
      await section.getByTestId('mcp-account-count').getByText('2 accounts have entered a credential').waitFor()
      await section.getByText('Who has is not shown here.').waitFor()
      await section.getByText('You have not entered a credential for your own account yet, so Test connection and Refresh tools cannot list this server’s tools.').waitFor()
      await content.getByRole('region', { name: 'Connection' }).getByText(/a test or refresh connects once with\s+your own\s+credential/).waitFor()
      const form = content.getByRole('region', { name: 'Server settings' })
      assert.equal(await pressed(credentialMode(form, PER_ACCOUNT)), true)
      await form.getByText('No credential is entered here: each account enters its own token under Account → MCP servers.').waitFor()
      assert.equal(await form.getByLabel(/earer token/).count(), 0, 'no shared token field on a per-account server')
      assert.equal(await content.getByRole('region', { name: 'Sign-in', exact: true }).count(), 0)
      await shot('desktop-settings-per-account')
    })
    await check('switching to shared says it deletes each account’s credential, asks for the shared one and saves the mode in the one edit', async () => {
      const form = content.getByRole('region', { name: 'Server settings' })
      await credentialMode(form, SHARED).click()
      await form.locator('.mcp-mode-change-note').getByText('Saving deletes the credential each of the 2 accounts entered for this server and closes every account’s connection. Every account then uses the one shared credential you enter here.').waitFor()
      await form.getByRole('button', { name: 'Save changes' }).click()
      await form.getByText('Enter the bearer token.').waitFor()
      await form.getByLabel('Bearer token').fill(SECRET)
      await form.getByRole('button', { name: 'Save changes' }).click()
      await content.getByRole('region', { name: 'Per-account credentials' }).waitFor({ state: 'detached' })
      const sent = state.bodies.filter(item => item.method === 'PUT' && item.path === `/api/mcp/servers/${tickets}`).at(-1).body
      assert.deepEqual([sent.credentialMode, sent.credential, sent.expectedRevision], ['shared', { action: 'replace', token: SECRET }, 1])
      assert.equal(await pressed(credentialMode(form, SHARED)), true)
    })
    await check('switching a shared server to per account says it deletes the stored credential, hides its field and leads to Account', async () => {
      await rail.getByRole('button', { name: /github/ }).click()
      const form = content.getByRole('region', { name: 'Server settings' })
      await credentialMode(form, PER_ACCOUNT).click()
      await form.locator('.mcp-mode-change-note').getByText(/^Saving deletes the stored shared credential and closes every account’s connection to this server\. From then on each account uses only the credential it enters for itself in Account → MCP servers/).waitFor()
      assert.equal(await form.getByRole('radio', { name: 'Keep it' }).count(), 0, 'the stored-credential choices are gone')
      await shot('desktop-settings-mode-switch')
      await form.getByRole('button', { name: 'Save changes' }).click()
      const section = content.getByRole('region', { name: 'Per-account credentials' })
      await section.getByTestId('mcp-account-count').getByText('0 accounts have entered a credential').waitFor()
      const sent = state.bodies.filter(item => item.method === 'PUT' && item.path === `/api/mcp/servers/${github}`).at(-1).body
      assert.deepEqual([sent.credentialMode, sent.credential], ['per_account', { action: 'keep' }])
      await page.getByText(/github: settings saved\. Each account now enters its own credential in Account → MCP servers\./).waitFor()
      // No test follows: the Administrator has not entered their own credential.
      assert.equal(state.bodies.some(item => item.path === `/api/mcp/servers/${github}/test`), false)
      await section.getByRole('button', { name: 'Enter your credential under Account → MCP servers' }).click()
      await page.locator('[data-view="account"]').getByRole('region', { name: 'Your MCP sign-ins' }).getByRole('listitem').filter({ hasText: 'github' }).waitFor()
    })
    await check('a new server offers the mode only with a method, and None returns it to shared', async () => {
      await page.goBack()
      await rail.getByRole('button', { name: /Add server/ }).click()
      const form = content.getByRole('region', { name: 'New MCP server' })
      assert.equal(await credentialMode(form, PER_ACCOUNT).count(), 0)
      await form.getByLabel('Method').selectOption('oauth')
      await credentialMode(form, PER_ACCOUNT).click()
      await form.getByText(/Each account signs in under Account → MCP servers, and its agents use only that\./).waitFor()
      await form.getByLabel('Method').selectOption('none')
      await form.getByLabel('Method').selectOption('bearer')
      assert.equal(await pressed(credentialMode(form, SHARED)), true)
    })
    await check('per-account settings: no credential echoed, no unexpected requests or page errors', () => { secretFree(state); assert.deepEqual(state.errors, []) })
    await context.close()
  })

  // 2d. Per-account credentials for a User: the conversation says the server needs the account's own sign-in and leads to
  // Account → MCP servers, where the account enters, replaces and removes its own token and signs in for itself.
  for (const viewport of [{ width: 1440, height: 900 }, { width: 390, height: 844 }]) sections.add(async () => {
    const size = viewport.width === 1440 ? 'desktop' : `phone-${viewport.width}`
    const { context, page, state, emitState, shot, overflow } = await open({ viewport, navigation: chatNavigation, role: 'User', setup: withPerAccountServers })
    await page.locator('#messages-title', { hasText: 'Triage parser issues' }).waitFor()
    await emitState(chat)
    const control = page.locator('.conversation-mcp-button'), dialog = page.getByRole('dialog', { name: 'MCP tools' })
    const account = page.locator('[data-view="account"]'), panel = account.getByRole('region', { name: 'Your MCP sign-ins' })
    const own = (name) => panel.getByRole('listitem').filter({ has: page.locator('.mcp-account-heading strong', { hasText: new RegExp(`^${name}$`) }) })
    await check(`${size}: the conversation names a server that needs the account’s own credential (a token here, so not “sign-in”), offers none of its tools and leads to Account`, async () => {
      await control.getByText('Needs your credential').waitFor()
      assert.equal(await control.getAttribute('title'), 'An enabled MCP server needs your own credential (Account → MCP servers)')
      await openTools(page)
      await loaded(dialog)
      const row = dialog.getByRole('list', { name: 'MCP servers' }).locator(':scope > li').filter({ hasText: 'tickets' })
      await row.locator('.status-chip', { hasText: 'Needs your credential' }).waitFor()
      await row.getByText('Not offered yet · 0 of 0 tools checked').waitFor()
      await row.getByText(/everyone enters their own, and your agents use only yours\. Until you have entered it, none of its tools is offered to your agents/).waitFor()
      // An OAuth server in the same dialog is a sign-in, as in Account.
      const oauthRow = dialog.getByRole('list', { name: 'MCP servers' }).locator(':scope > li').filter({ hasText: 'desk' })
      await oauthRow.locator('.status-chip', { hasText: 'Needs your sign-in' }).waitFor()
      assert.equal(await row.getByRole('button', { name: /^Sign in to tickets$/ }).count(), 0, 'no Administrator sign-in for a per-account server')
      // Only github's two tools count: tickets' checked tool is not offered.
      await dialog.locator('.mcp-dialog-total').getByText('2 tools').waitFor()
      assert.deepEqual(await overflow(), { scroll: 0, wide: [] })
      await shot(`${size}-chat-panel-needs-own-sign-in`)
      const openAccount = row.getByRole('button', { name: 'Open Account → MCP servers to enter your credential for tickets' })
      const githubSwitch = dialog.getByRole('switch', { name: 'github' })
      await githubSwitch.click()
      await openAccount.click()
      const discard = page.getByRole('dialog', { name: 'Discard unsaved changes?' })
      await discard.getByRole('button', { name: 'Keep editing' }).click()
      assert.equal(await githubSwitch.isChecked(), false)
      assert.equal(new URL(page.url()).hash, '#/chat')
      await openAccount.click()
      await discard.getByRole('button', { name: 'Discard', exact: true }).click()
      await dialog.waitFor({ state: 'detached' })
      await own('tickets').locator('.status-chip', { hasText: 'Needs your credential' }).waitFor()
      await own('desk').locator('.status-chip', { hasText: 'Needs your sign-in' }).waitFor()
      assert.equal(new URL(page.url()).hash, '#/account')
      // At phone width the rail is behind the open panel, so it is out of the accessibility tree.
      assert.equal(await account.getByRole('button', { name: /MCP servers/, includeHidden: true }).getAttribute('aria-current'), 'true')
      assert.deepEqual(await overflow(), { scroll: 0, wide: [] })
      await shot(`${size}-account-mcp-empty`)
    })
    await check(`${size}: the account enters its own token (write-only), replaces it and removes it after confirmation`, async () => {
      const row = own('tickets')
      await row.getByRole('button', { name: 'Save token' }).click()
      await row.getByText('Enter your token.').waitFor()
      await row.getByLabel('Your token').fill('with space')
      await row.getByRole('button', { name: 'Save token' }).click()
      await row.getByText(/^The token is 1–.* ASCII characters without spaces or line breaks\.$/).waitFor()
      assert.equal(state.bodies.some(item => item.path === `/api/account/mcp-credentials/${tickets}`), false, 'a token the page refuses is not sent')
      await row.getByLabel('Your token').fill('refused-token')
      await row.getByRole('button', { name: 'Save token' }).click()
      await row.getByText('A bearer server needs a token of printable ASCII characters without spaces.').waitFor()
      // An Administrator changed the server while the token was being typed: nothing is saved, the row is read again,
      // and the next save is made against the server as it is now.
      state.servers.find(item => item.id === tickets).revision++
      const reread = page.waitForResponse(response => new URL(response.url()).pathname === '/api/account/mcp-credentials' && response.request().method() === 'GET')
      await row.getByLabel('Your token').fill(OWN_SECRET)
      await row.getByRole('button', { name: 'Save token' }).click()
      await row.getByText(/^An Administrator changed MCP server 'tickets' while you were entering your credential, so nothing was saved\./).waitFor()
      await reread
      assert.equal(await row.getByLabel('Your token').inputValue(), '', 'the refused token does not stay on the page')
      await row.getByLabel('Your token').fill(OWN_SECRET)
      await row.getByRole('button', { name: 'Save token' }).click()
      await row.getByText('Your token for tickets is saved. Your agents use it from their next call.').waitFor()
      await row.locator('.status-chip', { hasText: 'Credential saved' }).waitFor()
      assert.deepEqual(state.bodies.filter(item => item.method === 'PUT' && item.path === `/api/account/mcp-credentials/${tickets}`).at(-1).body, { token: OWN_SECRET, expectedRevision: 2 })
      assert.equal(await row.locator('input').count(), 0, 'the saved token is not shown or prefilled')
      await row.getByRole('button', { name: 'Replace your token for tickets' }).click()
      assert.equal(await row.getByLabel('New token').inputValue(), '')
      await row.getByRole('button', { name: 'Cancel' }).click()
      await shot(`${size}-account-mcp-saved`)
      await row.getByRole('button', { name: 'Remove your credential for tickets' }).click()
      await row.getByText(/Remove your token for tickets\? Its tools are then not offered to your agents until you enter it again\. Nobody else is affected\./).waitFor()
      await row.getByRole('button', { name: 'Confirm removing your token for tickets' }).click()
      await row.locator('.status-chip', { hasText: 'Needs your credential' }).waitFor()
      assert.ok(state.bodies.some(item => item.method === 'DELETE' && item.path === `/api/account/mcp-credentials/${tickets}`))
    })
    await check(`${size}: the account signs in for itself: the authorization page opens in a new tab and the panel waits for the result`, async () => {
      const row = own('desk')
      await row.getByRole('button', { name: 'Sign in to desk' }).click()
      await row.getByText('Waiting for sign-in in the other tab.').waitFor()
      assert.deepEqual(await page.evaluate(() => window.__opened), [{ url: AUTHORIZATION_URL, target: '_blank', features: 'noopener,noreferrer' }])
      assert.deepEqual(state.bodies.filter(item => item.path.endsWith('/oauth/start')).map(item => [item.path, item.body]),
        [[`/api/account/mcp-credentials/${desk}/oauth/start`, {}]])
      await row.getByRole('button', { name: 'Paste the address instead' }).click()
      const address = row.getByLabel('Address after sign-in')
      await address.waitFor()
      assert.equal(await address.evaluate(field => field === document.activeElement), true)
      assert.equal(await row.getByRole('button', { name: 'Hide address field' }).getAttribute('aria-expanded'), 'true')
      assert.deepEqual(await overflow(), { scroll: 0, wide: [] })
      await shot(`${size}-account-mcp-waiting`)
      // Cancelling a sign-in that stored nothing needs no confirmation and is not reported as a failure.
      await row.getByRole('button', { name: 'Cancel the sign-in to desk' }).click()
      await row.getByText('The sign-in to desk was cancelled.').waitFor()
      await row.locator('.status-chip', { hasText: 'Needs your sign-in' }).waitFor()
      await row.getByRole('button', { name: 'Sign in to desk' }).waitFor()
      assert.equal(await row.getByText(/did not finish/).count(), 0)
      assert.equal(await row.getByText('Waiting for sign-in in the other tab.').count(), 0)
      await row.getByRole('button', { name: 'Sign in to desk' }).click()
      await row.getByText('Waiting for sign-in in the other tab.').waitFor()
      state.ownSignInReads = 2
      await row.getByText('Signed in to desk.').waitFor({ timeout: 15_000 })
      await row.locator('.status-chip', { hasText: 'Signed in' }).waitFor()
      await row.getByText(/Signed in at/).locator('code', { hasText: 'https://auth.desk.example' }).waitFor()
      await row.getByRole('button', { name: 'Sign out of desk' }).waitFor()
      // Signed in, a new sign-in is started and taken back: the account stays signed in and nothing was removed.
      const removals = state.bodies.filter(item => item.method === 'DELETE' && item.path === `/api/account/mcp-credentials/${desk}`).length
      await row.getByRole('button', { name: 'Sign in again to desk' }).click()
      await row.getByText('Waiting for sign-in in the other tab.').waitFor()
      await row.getByRole('button', { name: 'Cancel the sign-in to desk' }).click()
      await row.getByText('The new sign-in to desk was cancelled. You are still signed in.').waitFor()
      await row.locator('.status-chip', { hasText: 'Signed in' }).waitFor()
      assert.equal(await row.getByText('Waiting for sign-in in the other tab.').count(), 0)
      assert.equal(state.bodies.filter(item => item.method === 'DELETE' && item.path === `/api/account/mcp-credentials/${desk}`).length, removals)
      assert.equal(await row.getByText(/did not finish/).count(), 0)
      // Cancel went with the sign-in it ended: the keyboard stays in the server's row.
      await page.waitForFunction(() => document.activeElement !== document.body)
      assert.equal(await row.evaluate(element => element.contains(document.activeElement)), true)
      // One that is denied or expires leaves the earlier sign-in in use, and is not reported as a success.
      await row.getByRole('button', { name: 'Sign in again to desk' }).click()
      await row.getByText('Waiting for sign-in in the other tab.').waitFor()
      delete state.ownPending[desk]
      await row.getByRole('alert').getByText('The new sign-in to desk did not finish. Your earlier sign-in is kept.').waitFor({ timeout: 15_000 })
      assert.equal(await row.getByText('Signed in to desk.').count(), 0)
      await row.locator('.status-chip', { hasText: 'Signed in' }).waitFor()
    })
    await check(`${size} per-account: a User requests nothing administrative, no credential is echoed, no page errors`, () => {
      assert.deepEqual(state.requests.filter(item => item.path.startsWith('/api/mcp/')), [])
      secretFree(state)
      assert.deepEqual(state.errors, [])
    })
    await context.close()
  })

  // 3. Phones: one pane in Settings, a full-screen sheet for the panel, nothing wider than 320 px.
  for (const width of [390, 320]) sections.add(async () => {
    const viewport = { width, height: 844 }
    {
      const { context, page, state, shot, overflow } = await open({ viewport, navigation: settingsNavigation, setup: withOAuthServers })
      await check(`phone ${width}: the registry rail and a server's detail fit`, async () => {
        const frame = page.locator('[data-view="settings"]')
        await frame.getByRole('button', { name: 'Settings', exact: true }).click()
        const rail = frame.locator('.workspace-rail')
        await rail.getByRole('navigation', { name: 'Settings registries' }).getByRole('button', { name: 'MCP servers', exact: true }).waitFor()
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
      await check(`phone ${width}: an oauth server's sign-in section and client fields fit`, async () => {
        const frame = page.locator('[data-view="settings"]')
        await frame.getByRole('button', { name: 'Settings', exact: true }).click()
        await frame.locator('.workspace-rail').getByRole('button', { name: /linear/ }).click()
        // The new-server form above was left with a changed method: leaving it asks, once.
        await page.getByRole('dialog', { name: 'Discard unsaved changes?' }).getByRole('button', { name: 'Discard', exact: true }).click()
        const section = frame.locator('.workspace-content').getByRole('region', { name: 'Sign-in', exact: true })
        await section.getByRole('button', { name: 'Sign in', exact: true }).click()
        await section.getByText('Waiting for sign-in in the other tab.').waitFor()
        assert.deepEqual(await overflow(), { scroll: 0, wide: [] })
        await shot(`phone-${width}-settings-oauth`)
        await frame.locator('.workspace-content').getByLabel('Client ID').scrollIntoViewIfNeeded()
        assert.deepEqual(await overflow(), { scroll: 0, wide: [] })
      })
      await check(`phone ${width} settings: no unexpected requests or page errors`, () => assert.deepEqual(state.errors, []))
      await context.close()
    }
    {
      const { context, page, state, emitState, shot, overflow } = await open({ viewport, navigation: chatNavigation })
      await page.locator('#messages-title', { hasText: 'Triage parser issues' }).waitFor()
      await emitState(chat)
      await check(`phone ${width}: the MCP control shares one row with the model button and the panel is a full-screen sheet`, async () => {
        const control = page.locator('.conversation-mcp-button')
        await control.getByText('1 of 2 on').waitFor()
        // The header keeps to two rows on a phone, so that the messages get the height: the title, and these controls.
        const [toolbar, model, button] = await Promise.all(['.workspace-toolbar', '.conversation-settings-toggle', '.conversation-mcp-button']
          .map(selector => page.locator(`[data-view="chat"] .workspace-content > .workspace-header ${selector}`).boundingBox()))
        assert.ok(Math.abs(model.y - button.y) < 2 && toolbar.height <= 48, `one row: ${JSON.stringify({ toolbar, model, button })}`)
        assert.ok(model.height >= 40 && button.height >= 40 && button.width >= 80, 'both stay easy to touch')
        assert.deepEqual(await overflow(), { scroll: 0, wide: [] })
        await shot(`phone-${width}-chat-header`)
        await openTools(page)
        const dialog = page.getByRole('dialog', { name: 'MCP tools' })
        await loaded(dialog)
        await dialog.getByRole('button', { name: 'Show github tools' }).click()
        const box = await dialog.boundingBox()
        assert.deepEqual([Math.round(box.width), Math.round(box.height)], [width, 844])
        const wide = await dialog.evaluate(element => [...element.querySelectorAll('*')].filter(child => child.getBoundingClientRect().right > innerWidth + 1)
          .map(child => `${child.tagName.toLowerCase()}.${[...child.classList].join('.')}`).slice(0, 5))
        assert.deepEqual(wide, [])
        await shot(`phone-${width}-chat-panel`)
        const searchRow = dialog.locator('.mcp-panel-tool').filter({ hasText: 'search_issues' })
        await searchRow.getByRole('button', { name: 'Show full description' }).click()
        const description = searchRow.locator('.mcp-panel-tool-description')
        assert.equal(await description.evaluate(el => el.scrollHeight <= el.clientHeight + 1 && el.scrollWidth <= el.clientWidth + 1), true)
        await shot(`phone-${width}-chat-panel-description`)
        await page.keyboard.press('Escape')
        await dialog.waitFor({ state: 'detached' })
      })
      await check(`phone ${width}: elicitation cards and tool progress fit`, async () => {
        const data = snapshot(chat, { running: true, tool: 'running', elicitations: [elicitation(formRequest),
          elicitation(urlRequest, { mode: 'url', fields: null, message: 'Approve the device.', url: 'https://xn--gthub-n2e.com/login/device?code=' + 'W'.repeat(80) })] })
        await page.evaluate(([match, value]) => window.__emit(match, 'conversation-state', value), [`/conversations/${chat}/events`, data])
        await page.evaluate(([match, value]) => window.__emit(match, 'tool-progress', value), [`/conversations/${chat}/events`,
          { conversationId: chat, runId: runBusy, sequence: 1, toolExecutionId: toolRunning, progress: 4, total: 9, message: 'Copying a long list of files'.repeat(4) }])
        await page.locator('.mcp-elicitation-card').nth(1).waitFor()
        const group = page.locator('.tool-group > details')
        assert.equal(await group.evaluate(element => element.open), false, 'elicitation cards stay visible while the tool group starts collapsed')
        await group.locator(':scope > summary').click()
        await page.locator('.tool-progress progress').waitFor()
        assert.deepEqual(await overflow(), { scroll: 0, wide: [] })
        await shot(`phone-${width}-chat-elicitations`)
        await page.locator('.mcp-elicitation-card').first().getByRole('button', { name: 'Review answer' }).scrollIntoViewIfNeeded()
        assert.deepEqual(await overflow(), { scroll: 0, wide: [] })
      })
      await check(`phone ${width} chat: no unexpected requests or page errors`, () => assert.deepEqual(state.errors, []))
      await context.close()
    }
  })

  // 4. Forced colours: selection and status stay distinguishable with system colours.
  sections.add(async () => {
    const { context, page, state, emitState, shot } = await open({ navigation: settingsNavigation, forcedColors: 'active' })
    const systemColor = (property, value) => page.evaluate(([name, color]) => {
      const probe = document.createElement('span'); probe.style[name] = color; probe.style.forcedColorAdjust = 'none'; document.body.append(probe)
      const result = getComputedStyle(probe)[name]; probe.remove(); return result
    }, [property, value])
    await check('forced colors: the current registry tab and the selected server use Highlight; tool cards keep a border', async () => {
      const rail = page.locator('[data-view="settings"] .workspace-rail')
      await rail.getByRole('button', { name: /github/ }).click()
      const highlight = await systemColor('backgroundColor', 'Highlight')
      assert.equal(await rail.getByRole('navigation', { name: 'Settings registries' }).getByRole('button', { name: 'MCP servers', exact: true }).evaluate(element => getComputedStyle(element).backgroundColor), highlight)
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
      await openTools(chatPage.page)
      const dialog = chatPage.page.getByRole('dialog', { name: 'MCP tools' })
      await loaded(dialog)
      const canvasText = await chatPage.page.evaluate(() => { const probe = document.createElement('span'); probe.style.color = 'CanvasText'; document.body.append(probe); const value = getComputedStyle(probe).color; probe.remove(); return value })
      assert.equal(await dialog.locator('.mcp-panel-server').first().evaluate(element => getComputedStyle(element).borderTopColor), canvasText)
      await chatPage.shot('desktop-forced-colors-panel')
    })
    await check('forced colors chat: no unexpected requests or page errors', () => assert.deepEqual(chatPage.state.errors, []))
    await chatPage.context.close()
  })

  // 5. M3 in Settings: what a server offers, its prompts as commands, resource counts, Harness's resource tools
  //    and the "Offer prompts as commands" switch.
  sections.add(async () => {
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
        resultModelBytes: 32768, credentialMode: 'shared', credential: { action: 'keep' } })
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
  })

  // 6. M3 in the chat: MCP prompts in the slash menu with argument completion, the resource picker, and Attach
  //    on the resource links of an MCP tool receipt.
  sections.add(async () => {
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
    // A list stays on screen while the request for an edited value waits out its debounce, so a wait for one option can
    // pass on the previous value's list; wait for the edited value's whole list (or its request) instead.
    const suggestionsAre = (argument, values) => page.waitForFunction(([label, expected]) =>
      [...document.querySelectorAll(`[role="listbox"][aria-label="${label}"] [role="option"]`)].map(option => option.textContent).join('\n') === expected,
    [`Suggestions for ${argument}`, values.join('\n')])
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
      assert.equal(await composer.and(page.getByRole('textbox', { name: /^New user message/ })).count(), 1)
      assert.equal(await composer.getAttribute('aria-haspopup'), 'listbox')
      assert.equal(await composer.getAttribute('aria-autocomplete'), 'list')
      assert.equal(await composer.getAttribute('aria-expanded'), null)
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
      // Late frames, as on a loaded machine: keys typed right after a choice must keep their order, so the chosen
      // value's caret cannot wait for a frame (it would jump back before them).
      await page.evaluate(() => {
        const frame = window.requestAnimationFrame.bind(window)
        window.__restoreFrames = () => { window.requestAnimationFrame = frame }
        window.requestAnimationFrame = callback => { setTimeout(() => frame(callback), 200); return 0 }
      })
      try {
        await page.keyboard.press('ArrowDown')
        assert.match(await composer.getAttribute('aria-activedescendant'), /-0$/)
        await page.keyboard.press('Enter')
        assert.equal(await composer.inputValue(), '/github-review acme/web ')
        // The caret is after the chosen value at once, not on a (delayed) later frame.
        assert.equal(await composer.evaluate(element => element.selectionStart), '/github-review acme/web '.length)
        assert.equal(state.bodies.some(item => item.path.endsWith('/commands')), false, 'choosing a suggestion does not send')
        await composer.pressSequentially('focus=err')
        assert.equal(await composer.inputValue(), '/github-review acme/web focus=err')
        // “e”, “er” and “err” list the same suggestion.
        const deadline = Date.now() + 10_000
        while (completions().at(-1)?.value !== 'err' && Date.now() < deadline) await page.waitForTimeout(25)
        await suggestions.getByRole('option', { name: 'error handling' }).waitFor()
        assert.deepEqual(completions().at(-1), { serverId: github, ref: promptRef, argument: 'focus', value: 'err', context: { repo: 'acme/web' } })
        await page.keyboard.press('Tab')
        assert.equal(await composer.inputValue(), '/github-review acme/web focus="error handling" ')
        assert.equal(await composer.evaluate(element => element.selectionStart), '/github-review acme/web focus="error handling" '.length)
      } finally {
        await page.evaluate(() => window.__restoreFrames?.())
      }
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
      await loaded(dialog)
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
      await suggestionsAre('owner', ['acme'])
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
      await suggestionsAre('name', ['web'])
      await dialog.getByRole('combobox', { name: 'number' }).fill('42')
      await dialog.getByText('No suggestions.').waitFor()
      const discard = page.getByRole('dialog', { name: 'Discard unsaved changes?' })
      await dialog.getByRole('button', { name: 'Attach Readme' }).click()
      await discard.getByRole('button', { name: 'Keep editing' }).click()
      assert.equal(attachBodies().length, 2, 'switching resources must not attach before consent')
      assert.equal(await owner.inputValue(), 'acme')
      assert.equal(await dialog.getByRole('combobox', { name: 'number' }).inputValue(), '42')
      const ref = { type: 'resource_template', uri: issueTemplate }
      const template = completions().filter(item => item.ref.type === 'resource_template')
      assert.deepEqual(template.find(item => item.argument === 'owner' && item.value === 'ac'), { serverId: github, ref, argument: 'owner', value: 'ac', context: null })
      assert.deepEqual(template.find(item => item.argument === 'name' && item.value === 'web'), { serverId: github, ref, argument: 'name', value: 'web', context: { owner: 'acme' } })
      assert.deepEqual(template.find(item => item.argument === 'number' && item.value === '42'), { serverId: github, ref, argument: 'number', value: '42',
        context: { owner: 'acme', name: 'web' } })
      assert.equal(template.some(item => item.value === 'a'), false, 'typing is debounced')
      const submit = dialog.getByRole('button', { name: 'Attach', exact: true })
      assert.equal(await submit.evaluate(button => {
        const box = button.getBoundingClientRect()
        return button.form?.getAttribute('aria-label') === 'Issue variables'
          && button.contains(document.elementFromPoint(box.left + box.width / 2, box.top + box.height / 2))
      }), true, 'the selected template’s submit is visible and targets that form without scrolling')
      await shot('desktop-chat-resource-template')
      await submit.click()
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
      await openTools(page)
      const panel = page.getByRole('dialog', { name: 'MCP tools' })
      await panel.getByRole('button', { name: 'Show github tools' }).click()
      const resourceTool = panel.getByRole('list', { name: 'github tools' }).getByRole('listitem').filter({ hasText: 'harness:read_resource' })
      await resourceTool.getByText('Resources · by Harness').waitFor()
      await page.keyboard.press('Escape')
      await panel.waitFor({ state: 'detached' })
    })
    await check('M3 chat: no unexpected requests or page errors', () => assert.deepEqual(state.errors, []))
    await context.close()
  })
  for (const role of ['Administrator', 'User']) sections.add(async () => {
    const { context, page, state } = await open({ navigation: chatNavigation, role, setup: value => { value.servers = [] } })
    await check(`${role}: the empty MCP selection offers configuration only to administrators`, async () => {
      await page.locator('#messages-title', { hasText: 'Triage parser issues' }).waitFor()
      const dialog = await openSwitches(page)
      await dialog.getByText(/No MCP servers are set up/).waitFor()
      if (role === 'Administrator') {
        const settings = dialog.getByRole('link', { name: 'Add one in Settings → MCP servers' })
        assert.equal(await settings.getAttribute('href'), '#/settings/mcp')
        await settings.click()
        await dialog.waitFor({ state: 'detached' })
        await page.locator('[data-view="settings"] .workspace-content').getByRole('heading', { name: 'MCP servers', level: 3 }).waitFor()
        assert.equal(new URL(page.url()).hash, '#/settings/mcp')
      } else {
        await dialog.getByText(/An Administrator can add one/).waitFor()
        assert.equal(await dialog.locator('a[href*="settings"]').count(), 0)
        assert.equal(state.requests.some(item => item.path.startsWith('/api/mcp/servers')), false)
      }
      assert.deepEqual(state.errors, [])
    })
    await context.close()
  })
  sections.add(async () => {
    const { context, page, state, emitState } = await open({ navigation: chatNavigation, setup: withOAuthServers })
    await check('header OAuth paste owns its flow through late poll failures and a held completion', async () => {
      await page.locator('#messages-title', { hasText: 'Triage parser issues' }).waitFor()
      await emitState(chat)
      await openTools(page)
      const panel = page.getByRole('dialog', { name: 'MCP tools' })
      await loaded(panel)
      const row = panel.getByRole('list', { name: 'MCP servers' }).locator(':scope > li').filter({ hasText: 'linear' })
      const start = row.getByRole('button', { name: 'Sign in to linear' })
      const paste = row.getByRole('button', { name: 'Paste the address instead' })
      const form = page.getByRole('dialog', { name: 'Paste the address' })
      const address = form.getByLabel('Address after sign-in')
      const path = `/api/mcp/servers/${linear}`
      const server = state.servers.find(item => item.id === linear)
      const startAndWaitForPoll = async () => {
        server.oauth.pendingFlow = null
        await Promise.all([page.waitForRequest(request => request.url().endsWith(path) && !!server.oauth.pendingFlow), start.click()])
      }
      const reads = [Promise.withResolvers(), Promise.withResolvers()]
      const completion = Promise.withResolvers()
      let readCount = 0
      await page.route('**' + path, async route => {
        if (!server.oauth.pendingFlow) return route.fallback()
        const index = readCount++
        if (index === 0) {
          server.oauth.pendingFlow.flowId = uuid(9999)
          return route.fulfill({ json: server })
        }
        if (index === 2) return route.fulfill({ status: 503, json: { error: 'Current status read failed.' } })
        const held = reads[index === 1 ? 0 : 1]
        await held.promise
        await route.fulfill({ status: 503, json: { error: 'Retired status read failed.' } }).catch(() => {})
      })
      await page.route('**' + path + '/oauth/complete', async route => {
        await completion.promise
        return route.fallback()
      })
      const callback = `${REDIRECT_URI}?code=fixture-code&state=fixture-state`
      try {
        await startAndWaitForPoll()
        await row.getByText(/Another sign-in replaced this one/).waitFor()
        assert.equal(await paste.count(), 0)
        await startAndWaitForPoll()
        await paste.click()
        await address.fill(callback)
        assert.equal(readCount, 2)
        reads[0].resolve()
        await form.getByRole('button', { name: 'Cancel' }).click()
        await row.getByText('Current status read failed.').waitFor()
        await startAndWaitForPoll()
        await paste.waitFor()
        assert.equal(await form.count(), 0)
        await paste.click()
        assert.equal(await address.inputValue(), '')
        await address.fill(callback)
        await Promise.all([page.waitForRequest(request => request.url().endsWith(path + '/oauth/complete')),
          form.getByRole('button', { name: 'Complete sign-in' }).click()])
        assert.equal(readCount, 4)
        reads[1].resolve()
        await form.getByRole('button', { name: 'Completing…' }).waitFor()
        assert.equal(await address.inputValue(), callback)
        completion.resolve()
        await row.getByText('linear: signed in and connected.').waitFor()
        assert.deepEqual(state.bodies.filter(item => item.path.endsWith('/oauth/complete')).map(item => item.body.callbackUrl), [callback])
        assert.deepEqual(state.errors, [])
      } finally {
        for (const held of reads) held.resolve()
        completion.resolve()
      }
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
console.log(JSON.stringify({ checks: checks.length, passed: checks, failures, node: process.version, chromium: browser?.version(),
  scope: 'Real App (vite dev, StrictMode) with an isolated MCP API fixture; not a test of the server or of any MCP server.' }, null, 2))
if (failures.length) process.exitCode = 1
