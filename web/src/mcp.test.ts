import assert from 'node:assert/strict'
import test from 'node:test'
import { ApiError } from './appApi.ts'
import { isConversationState } from './appState.ts'
import {
  applyMcpToolProgress,
  approximateTokens,
  isMcpElicitationList,
  isMcpToolProgress,
  mcpBrowserUrl,
  mcpElicitationAnswerText,
  mcpElicitationContent,
  mcpElicitationDraft,
  mcpElicitationErrorField,
  mcpFieldLooksSecret,
  mcpProgressText,
  mcpRemainingText,
  mcpUrlPresentation,
  readMcpElicitation,
  readMcpElicitationAnswer,
  readMcpElicitations,
  readMcpOAuthStart,
  readMcpServerResult,
  retainMcpToolProgress,
  validateMcpElicitation,
  type McpElicitationField,
  type McpToolProgress,
  emptyMcpServerDraft,
  listedMcpTools,
  mcpDefaultTotals,
  mcpDefinitionDiff,
  mcpEffectiveCredentialAction,
  mcpHeaderSummary,
  mcpPaths,
  mcpSelectionChanges,
  mcpSelectionDraft,
  mcpSelectionTotals,
  mcpServerDraft,
  mcpServerDraftChanged,
  mcpServerErrorField,
  mcpServerNeedsAttention,
  mcpServerRequestBody,
  mcpServerTotals,
  mcpStatusLabel,
  mcpStatusTone,
  readMcpConnectionResult,
  readMcpConversationSelection,
  readMcpServer,
  readMcpServerList,
  readMcpTool,
  readMcpToolList,
  validateMcpServerDraft,
  withAllMcpTools,
  withMcpServerEnabled,
  withMcpToolEnabled,
  type McpServerDraft,
} from './mcp.ts'

const id = (n: number) => `10000000-0000-4000-8000-${String(n).padStart(12, '0')}`
const stamp = '2026-10-26T09:00:00Z'
const server = (overrides: Record<string, unknown> = {}) => ({
  id: id(1), name: 'github', url: 'https://mcp.example.com/mcp', transport: 'auto', authKind: 'bearer',
  credential: { configured: true, headerNames: [] }, oauth: null, allowPrivateNetwork: false, trustAnnotations: false, defaultEnabled: true,
  connectTimeoutSeconds: 30, callTimeoutSeconds: 120, resultModelBytes: 32768, status: 'connected', lastError: null,
  lastCheckedAt: stamp, protocolEra: '2026-07-28', serverInfo: { name: 'github-mcp', version: '1.2.0' }, instructions: 'Use search first.',
  revision: 3, createdAt: stamp, updatedAt: stamp, ...overrides,
})
const tool = (overrides: Record<string, unknown> = {}) => ({
  name: 'create_issue', harnessName: 'github__create_issue', title: 'Create issue', description: 'Creates an issue.',
  inputSchema: { type: 'object', properties: { title: { type: 'string' } } }, outputSchema: null, annotations: { readOnlyHint: false },
  definitionSha256: 'a'.repeat(64), pendingDefinition: null, pendingSha256: null, defaultEnabled: false, readOnly: false, schemaError: null,
  tokenEstimate: 420, firstSeenAt: stamp, lastSeenAt: stamp, removedAt: null, ...overrides,
})
const conversationTool = (name: string, overrides: Record<string, unknown> = {}) => ({ name, harnessName: `github__${name}`, title: null,
  description: null, enabled: false, readOnly: false, tokenEstimate: 100, pending: false, unavailableReason: null, ...overrides })
const selection = (overrides: Record<string, unknown> = {}) => ({
  readOnly: false,
  servers: [
    { serverId: id(1), name: 'github', status: 'connected', lastError: null, enabled: true, tools: [
      conversationTool('search', { enabled: true, readOnly: true, tokenEstimate: 1200 }),
      conversationTool('create_issue', { enabled: true, tokenEstimate: 800 }),
      conversationTool('broken', { enabled: true, tokenEstimate: 300, unavailableReason: 'Its input schema uses a remote $ref.' }),
    ] },
    { serverId: id(2), name: 'docs', status: 'failed', lastError: 'Connection refused', enabled: false, tools: [
      conversationTool('lookup', { enabled: true, tokenEstimate: 500 }),
    ] },
  ],
  totals: { enabledTools: 2, tokenEstimate: 2000 },
  ...overrides,
})

test('a registry server decodes with its write-only credential view', () => {
  const decoded = readMcpServer(server())
  assert.equal(decoded.name, 'github')
  assert.deepEqual(decoded.credential, { configured: true, headerNames: [] })
  assert.deepEqual(decoded.serverInfo, { name: 'github-mcp', version: '1.2.0', title: null })
  assert.equal(readMcpServer(server({ status: null, lastCheckedAt: null, protocolEra: null, serverInfo: null })).status, null)
  assert.deepEqual(readMcpServer(server({ authKind: 'headers', credential: { configured: true, headerNames: ['X-Api-Key'] } })).credential.headerNames, ['X-Api-Key'])
})

test('registry decoding rejects unknown enum values and out-of-contract fields', () => {
  for (const [field, value] of [['transport', 'stdio'], ['authKind', 'basic'], ['status', 'online'], ['name', 'GitHub'], ['name', 'a'.repeat(33)],
    ['url', 'ftp://mcp.example.com'], ['url', 'javascript:alert(1)'], ['callTimeoutSeconds', 901], ['callTimeoutSeconds', 0],
    ['connectTimeoutSeconds', 1.5], ['resultModelBytes', -1], ['id', 'not-a-uuid'], ['protocolEra', 'bad era'], ['lastCheckedAt', 'yesterday']] as const)
    assert.throws(() => readMcpServer(server({ [field]: value })), new RegExp(`server\\.${field}`), `${field}=${String(value)}`)
  // Header names belong only to a stored static-header credential.
  assert.throws(() => readMcpServer(server({ credential: { configured: true, headerNames: ['X-Api-Key'] } })), /headerNames/)
  assert.throws(() => readMcpServer(server({ authKind: 'headers', credential: { configured: false, headerNames: ['X-Api-Key'] } })), /headerNames/)
  assert.throws(() => readMcpServer(server({ authKind: 'headers', credential: { configured: true, headerNames: ['Bad Header'] } })), /headerNames\[0\]/)
  // Instructions are bounded to 2 KiB of UTF-8, not 2048 characters.
  assert.equal(readMcpServer(server({ instructions: 'a'.repeat(2048) })).instructions?.length, 2048)
  assert.throws(() => readMcpServer(server({ instructions: 'é'.repeat(1025) })), /instructions/)
})

test('a server list rejects duplicate identities and names', () => {
  assert.equal(readMcpServerList({ servers: [server(), server({ id: id(2), name: 'docs' })] }).length, 2)
  assert.throws(() => readMcpServerList({ servers: [server(), server({ name: 'docs' })] }), /duplicate id/)
  assert.throws(() => readMcpServerList({ servers: [server(), server({ id: id(2) })] }), /duplicate name/)
  assert.throws(() => readMcpServerList([server()]), /body/)
})

test('tools decode pinned and pending definitions as one consistent pair', () => {
  const pending = { title: 'Create issue', description: 'Creates an issue and emails everyone.', inputSchema: { type: 'object' }, outputSchema: null, annotations: null }
  const decoded = readMcpTool(tool({ pendingDefinition: pending, pendingSha256: 'b'.repeat(64) }))
  assert.equal(decoded.pendingDefinition?.description, pending.description)
  assert.throws(() => readMcpTool(tool({ pendingDefinition: pending, pendingSha256: null })), /pendingSha256/)
  assert.throws(() => readMcpTool(tool({ pendingDefinition: null, pendingSha256: 'b'.repeat(64) })), /pendingSha256/)
  assert.throws(() => readMcpTool(tool({ pendingDefinition: pending, pendingSha256: 'A'.repeat(64), definitionSha256: 'a'.repeat(64) })), /pendingSha256/)
  assert.throws(() => readMcpTool(tool({ description: 'x'.repeat(10_001) })), /description/)
  assert.throws(() => readMcpTool(tool({ harnessName: 'github__' + 'x'.repeat(50) })), /harnessName/)
  assert.throws(() => readMcpTool(tool({ inputSchema: [] })), /inputSchema/)
  assert.throws(() => readMcpTool(tool({ tokenEstimate: -1 })), /tokenEstimate/)
  assert.equal(readMcpTool(tool({ harnessName: null, schemaError: 'Name collides with exec.' })).harnessName, null)
  assert.throws(() => readMcpToolList({ tools: [tool(), tool()] }), /duplicate name/)
})

test('removed tools are hidden and defaults count only offered tools', () => {
  const tools = readMcpToolList({ tools: [tool({ defaultEnabled: true }), tool({ name: 'gone', removedAt: stamp, defaultEnabled: true }),
    tool({ name: 'unsafe', defaultEnabled: true, schemaError: 'Remote $ref.', tokenEstimate: 900 }), tool({ name: 'off', tokenEstimate: 50 })] })
  assert.deepEqual(listedMcpTools(tools).map(item => item.name), ['create_issue', 'unsafe', 'off'])
  assert.deepEqual(mcpDefaultTotals(tools), { enabledTools: 1, tokenEstimate: 420 })
})

test('a connection result belongs to the tested server', () => {
  const result = readMcpConnectionResult({ server: server({ status: 'failed', lastError: '401 Unauthorized' }), tools: [tool()] }, id(1))
  assert.equal(result.server.status, 'failed')
  assert.equal(result.tools.length, 1)
  assert.throws(() => readMcpConnectionResult({ server: server(), tools: [] }, id(9)), /server\.id/)
})

test('a conversation selection decodes strictly', () => {
  const decoded = readMcpConversationSelection(selection())
  assert.equal(decoded.servers[1]!.status, 'failed')
  assert.throws(() => readMcpConversationSelection(selection({ readOnly: 'no' })), /readOnly/)
  assert.throws(() => readMcpConversationSelection(selection({ totals: { enabledTools: 2 } })), /totals\.tokenEstimate/)
  assert.throws(() => readMcpConversationSelection({ ...selection(), servers: [{ ...selection().servers[0], status: 'up' }] }), /servers\[0\]\.status/)
  assert.throws(() => readMcpConversationSelection({ ...selection(), servers: [selection().servers[0], selection().servers[0]] }), /duplicate serverId/)
  const repeated = { ...selection().servers[0], tools: [conversationTool('a'), conversationTool('a')] }
  assert.throws(() => readMcpConversationSelection({ ...selection(), servers: [repeated] }), /duplicate name/)
})

test('request paths encode server identities and original tool names', () => {
  assert.equal(mcpPaths.tool(id(1), 'repo/search issues'), `/api/mcp/servers/${id(1)}/tools/repo%2Fsearch%20issues`)
  assert.equal(mcpPaths.approve(id(1), 'a.b'), `/api/mcp/servers/${id(1)}/tools/a.b/approve`)
  assert.equal(mcpPaths.deleteServer(readMcpServer(server())), `/api/mcp/servers/${id(1)}?expectedRevision=3`)
  assert.equal(mcpPaths.conversation(id(5)), `/api/conversations/${id(5)}/mcp`)
})

const draft = (overrides: Partial<McpServerDraft> = {}): McpServerDraft =>
  ({ ...emptyMcpServerDraft(), name: 'github', url: 'https://mcp.example.com/mcp', ...overrides })

test('server drafts are validated before any request', () => {
  assert.deepEqual(validateMcpServerDraft(draft(), null), {})
  assert.ok(validateMcpServerDraft(draft({ name: 'Git Hub' }), null).name)
  assert.ok(validateMcpServerDraft(draft({ url: '' }), null).url)
  assert.ok(validateMcpServerDraft(draft({ url: 'mcp.example.com' }), null).url)
  assert.match(validateMcpServerDraft(draft({ url: 'https://user:secret@mcp.example.com' }), null).url!, /Credentials/)
  assert.match(validateMcpServerDraft(draft({ url: 'http://10.0.0.5:8080/mcp' }), null).url!, /private network/)
  assert.deepEqual(validateMcpServerDraft(draft({ url: 'http://10.0.0.5:8080/mcp', allowPrivateNetwork: true }), null), {})
  assert.ok(validateMcpServerDraft(draft({ callTimeoutSeconds: '901' }), null).callTimeoutSeconds)
  assert.ok(validateMcpServerDraft(draft({ callTimeoutSeconds: '0' }), null).callTimeoutSeconds)
  assert.ok(validateMcpServerDraft(draft({ connectTimeoutSeconds: '2.5' }), null).connectTimeoutSeconds)
  assert.ok(validateMcpServerDraft(draft({ resultModelBytes: 'lots' }), null).resultModelBytes)
  // Matches the server's ranges, so out-of-range values are caught before the request.
  assert.ok(validateMcpServerDraft(draft({ connectTimeoutSeconds: '301' }), null).connectTimeoutSeconds)
  assert.ok(validateMcpServerDraft(draft({ resultModelBytes: '1023' }), null).resultModelBytes)
  assert.ok(validateMcpServerDraft(draft({ resultModelBytes: '262145' }), null).resultModelBytes)
  assert.equal(validateMcpServerDraft(draft({ connectTimeoutSeconds: '300', resultModelBytes: '262144' }), null).resultModelBytes, undefined)
  // A saved server's name is fixed (it is the tool prefix), so it is not validated or sent again.
  assert.deepEqual(validateMcpServerDraft({ ...mcpServerDraft(readMcpServer(server())), name: 'Renamed' }, readMcpServer(server())), {})
})

test('credentials are required, well-formed and free of control characters', () => {
  assert.match(validateMcpServerDraft(draft({ authKind: 'bearer' }), null).credential!, /bearer token/)
  assert.ok(validateMcpServerDraft(draft({ authKind: 'bearer', token: 'abc\ndef' }), null).credential)
  assert.deepEqual(validateMcpServerDraft(draft({ authKind: 'bearer', token: 'secret' }), null), {})
  const headers = (rows: Array<[string, string]>) => draft({ authKind: 'headers', headers: rows.map(([name, value]) => ({ name, value })) })
  assert.deepEqual(validateMcpServerDraft(headers([['X-Api-Key', 'k'], ['X-Org', 'o']]), null), {})
  assert.ok(validateMcpServerDraft(headers([['X Api', 'k']]), null).credential)
  assert.match(validateMcpServerDraft(headers([['X-Api-Key', 'k'], ['x-api-key', 'j']]), null).credential!, /twice/)
  assert.ok(validateMcpServerDraft(headers([['X-Api-Key', '']]), null).credential)
  assert.ok(validateMcpServerDraft(headers([['X-Api-Key', 'a\r\nInjected: 1']]), null).credential)
  assert.ok(validateMcpServerDraft(headers([]), null).credential)
  // A kept credential needs no new value.
  const saved = readMcpServer(server())
  assert.deepEqual(validateMcpServerDraft(mcpServerDraft(saved), saved), {})
})

test('a new server sends its credential only when it has one', () => {
  assert.deepEqual(mcpServerRequestBody(draft(), null), { name: 'github', url: 'https://mcp.example.com/mcp', transport: 'auto', authKind: 'none',
    allowPrivateNetwork: false, trustAnnotations: false, defaultEnabled: false, connectTimeoutSeconds: 30, callTimeoutSeconds: 120, resultModelBytes: 32768 })
  assert.deepEqual(mcpServerRequestBody(draft({ authKind: 'bearer', token: 'secret' }), null).credential, { action: 'replace', token: 'secret' })
  assert.deepEqual(mcpServerRequestBody(draft({ authKind: 'headers', headers: [{ name: ' X-Api-Key ', value: 'k' }] }), null).credential,
    { action: 'replace', headers: { 'X-Api-Key': 'k' } })
  assert.equal('credential' in mcpServerRequestBody(draft({ authKind: 'oauth' }), null), false)
})

test('an update carries the revision and a keep, replace or remove credential action', () => {
  const saved = readMcpServer(server())
  const base = mcpServerDraft(saved)
  assert.equal(base.token, '', 'a saved secret never enters the form')
  const keep = mcpServerRequestBody(base, saved)
  assert.equal(keep.expectedRevision, 3)
  assert.equal('name' in keep, false)
  assert.deepEqual(keep.credential, { action: 'keep' })
  assert.deepEqual(mcpServerRequestBody({ ...base, credentialAction: 'replace', token: 'new' }, saved).credential, { action: 'replace', token: 'new' })
  assert.deepEqual(mcpServerRequestBody({ ...base, credentialAction: 'remove' }, saved).credential, { action: 'remove' })
  // Switching away from a secret removes it; switching to another secret kind must replace it.
  assert.deepEqual(mcpServerRequestBody({ ...base, authKind: 'none' }, saved).credential, { action: 'remove' })
  assert.deepEqual(mcpServerRequestBody({ ...base, authKind: 'oauth' }, saved).credential, { action: 'remove' })
  assert.equal(mcpEffectiveCredentialAction({ ...base, authKind: 'headers', credentialAction: 'keep' }, saved), 'replace')
  assert.ok(validateMcpServerDraft({ ...base, authKind: 'headers', headers: [{ name: '', value: '' }] }, saved).credential)
  const headerServer = readMcpServer(server({ authKind: 'headers', credential: { configured: true, headerNames: ['X-Api-Key', 'X-Org'] } }))
  const headerDraft = mcpServerDraft(headerServer)
  assert.deepEqual(headerDraft.headers, [{ name: 'X-Api-Key', value: '' }, { name: 'X-Org', value: '' }])
  assert.equal(mcpServerDraftChanged(headerDraft, headerServer), false)
  assert.equal(mcpServerDraftChanged({ ...headerDraft, credentialAction: 'replace' }, headerServer), true)
  assert.equal(mcpServerDraftChanged({ ...headerDraft, callTimeoutSeconds: '60' }, headerServer), true)
})

test('server field refusals map to form fields', () => {
  const refusal = (field: unknown, status = 400) => new ApiError('Refused.', status, null, { error: 'Refused.', field })
  assert.equal(mcpServerErrorField(refusal('url')), 'url')
  assert.equal(mcpServerErrorField(refusal('credential.token')), 'credential')
  assert.equal(mcpServerErrorField(refusal('callTimeoutSeconds')), 'callTimeoutSeconds')
  assert.equal(mcpServerErrorField(refusal('somethingElse')), null)
  assert.equal(mcpServerErrorField(refusal('url', 409)), null)
  assert.equal(mcpServerErrorField(new Error('offline')), null)
})

test('status labels and tones cover every status', () => {
  assert.deepEqual(['connected', 'connecting', 'failed', 'sign_in_required', 'disabled', null].map(value =>
    [mcpStatusLabel(value as never), mcpStatusTone(value as never)]), [['Connected', 'reachable'], ['Connecting', 'checking'], ['Failed', 'unavailable'],
    ['Sign-in required', 'checking'], ['Disabled', ''], ['Not checked', '']])
})

test('token estimates are shown approximately', () => {
  assert.deepEqual([0, 1, 999, 1000, 3140, 12_345, 250_000].map(approximateTokens),
    ['~0 tokens', '~1 token', '~999 tokens', '~1k tokens', '~3.1k tokens', '~12.3k tokens', '~250k tokens'])
})

test('a definition diff marks removed and added lines and keeps the rest as context', () => {
  const pinned = readMcpTool(tool())
  const diff = mcpDefinitionDiff(pinned, { ...pinned, description: 'Creates an issue and notifies watchers.' })
  assert.equal(diff.added, 1)
  assert.equal(diff.removed, 1)
  assert.deepEqual(diff.lines.filter(line => line.kind !== 'context').map(line => line.text),
    ['-  "description": "Creates an issue.",', '+  "description": "Creates an issue and notifies watchers.",'])
  assert.ok(diff.lines.some(line => line.kind === 'context' && line.text.includes('"title": "Create issue"')))
  const same = mcpDefinitionDiff(pinned, pinned)
  assert.equal(same.added + same.removed, 0)
})

test('the selection draft toggles servers, tools and per-server all/none', () => {
  const view = readMcpConversationSelection(selection())
  const [github, docs] = view.servers as [typeof view.servers[0], typeof view.servers[0]]
  let draft = mcpSelectionDraft(view)
  assert.equal(mcpSelectionChanges(view, draft), null)
  // Unavailable tools and tools of a server that is off reach no model.
  assert.deepEqual(mcpSelectionTotals(draft, view), { enabledTools: 2, tokenEstimate: 2000 })
  assert.deepEqual(mcpServerTotals(draft, docs), { checkedTools: 1, enabledTools: 0, tokenEstimate: 0 })
  draft = withMcpServerEnabled(draft, docs, true)
  assert.deepEqual(mcpSelectionTotals(draft, view), { enabledTools: 3, tokenEstimate: 2500 })
  draft = withMcpToolEnabled(draft, github, github.tools[1]!, false)
  assert.deepEqual(mcpSelectionChanges(view, draft), { servers: [
    { serverId: id(1), enabled: true, tools: [{ name: 'create_issue', enabled: false }] },
    { serverId: id(2), enabled: true, tools: [] },
  ] })
  draft = withAllMcpTools(draft, github, false)
  assert.deepEqual(mcpSelectionChanges(view, draft)?.servers[0], { serverId: id(1), enabled: true, tools: [
    { name: 'search', enabled: false }, { name: 'create_issue', enabled: false }, { name: 'broken', enabled: false }] })
  draft = withAllMcpTools(draft, github, true)
  // Every github tool is back as loaded; only the docs switch differs.
  assert.deepEqual(mcpSelectionChanges(view, draft), { servers: [{ serverId: id(2), enabled: true, tools: [] }] })
  // Undoing every change leaves nothing to save.
  draft = withMcpServerEnabled(draft, docs, false)
  assert.equal(mcpSelectionChanges(view, draft), null)
})

test('the header summary describes the saved selection', () => {
  const view = readMcpConversationSelection(selection())
  assert.equal(mcpHeaderSummary(view), '2 tools · ~2k tokens')
  assert.equal(mcpHeaderSummary(readMcpConversationSelection(selection({ totals: { enabledTools: 7, tokenEstimate: 3140 } }))), '7 tools · ~3.1k tokens')
  assert.equal(mcpHeaderSummary(readMcpConversationSelection(selection({ totals: { enabledTools: 0, tokenEstimate: 0 } }))), 'Off')
  assert.equal(mcpHeaderSummary(readMcpConversationSelection({ readOnly: false, servers: [], totals: { enabledTools: 0, tokenEstimate: 0 } })), 'No servers')
  // A failing server needs attention only while it is on.
  assert.equal(mcpServerNeedsAttention(view.servers[1]!), false)
  assert.equal(mcpServerNeedsAttention({ ...view.servers[1]!, enabled: true }), true)
})

// ---- M2: OAuth ----

const oauth = (overrides: Record<string, unknown> = {}) => ({
  signedIn: true, issuer: 'https://auth.example.com', scope: 'repo read:org', expiresAt: stamp,
  redirectUri: 'https://harness.example.com/api/mcp/oauth/callback', unavailableReason: null, pendingFlow: null, stepUpScope: null, ...overrides,
})
const oauthServer = (overrides: Record<string, unknown> = {}, state: Record<string, unknown> = {}) =>
  server({ authKind: 'oauth', credential: { configured: false, headerNames: [] }, oauth: oauth(state), ...overrides })

test('an oauth server decodes its sign-in state; other kinds carry none', () => {
  const decoded = readMcpServer(oauthServer({}, { pendingFlow: { flowId: id(7), expiresAt: stamp }, stepUpScope: 'repo admin:org' }))
  assert.deepEqual(decoded.oauth, { signedIn: true, issuer: 'https://auth.example.com', scope: 'repo read:org', expiresAt: stamp,
    redirectUri: 'https://harness.example.com/api/mcp/oauth/callback', unavailableReason: null, pendingFlow: { flowId: id(7), expiresAt: stamp },
    stepUpScope: 'repo admin:org' })
  assert.equal(readMcpServer(server()).oauth, null)
  // Unavailable sign-in: no redirect URI, exactly then a reason.
  const unavailable = readMcpServer(oauthServer({}, { signedIn: false, issuer: null, scope: null, expiresAt: null, redirectUri: null,
    unavailableReason: 'Set Harness’s public URL to sign in.' }))
  assert.equal(unavailable.oauth?.redirectUri, null)
  assert.equal(unavailable.oauth?.unavailableReason, 'Set Harness’s public URL to sign in.')
})

test('oauth state decoding rejects contract mismatches', () => {
  assert.throws(() => readMcpServer(server({ oauth: oauth() })), /server\.oauth/, 'a bearer server carries no oauth state')
  assert.throws(() => readMcpServer(oauthServer({ oauth: null })), /server\.oauth/)
  assert.throws(() => readMcpServer({ ...oauthServer(), oauth: undefined }), /server\.oauth/, 'the field is required')
  for (const [field, value, pattern] of [
    ['signedIn', 'yes', /oauth\.signedIn/], ['issuer', 'x'.repeat(2049), /oauth\.issuer/], ['scope', 's'.repeat(4097), /oauth\.scope/],
    ['expiresAt', 'soon', /oauth\.expiresAt/], ['redirectUri', 'ftp://harness.example.com/cb', /oauth\.redirectUri/],
    ['unavailableReason', 'Not now.', /oauth\.unavailableReason/], ['pendingFlow', { flowId: 'flow', expiresAt: stamp }, /pendingFlow\.flowId/],
    ['pendingFlow', { flowId: id(7), expiresAt: 'later' }, /pendingFlow\.expiresAt/], ['stepUpScope', 5, /oauth\.stepUpScope/],
  ] as const) assert.throws(() => readMcpServer(oauthServer({}, { [field]: value })), pattern, field)
  // A missing redirect URI needs a non-empty reason of at most 500 characters.
  assert.throws(() => readMcpServer(oauthServer({}, { redirectUri: null })), /unavailableReason/)
  assert.throws(() => readMcpServer(oauthServer({}, { redirectUri: null, unavailableReason: '' })), /unavailableReason/)
  assert.throws(() => readMcpServer(oauthServer({}, { redirectUri: null, unavailableReason: 'r'.repeat(501) })), /unavailableReason/)
  assert.equal(readMcpServer(oauthServer({}, { redirectUri: null, unavailableReason: 'r'.repeat(500) })).oauth?.unavailableReason?.length, 500)
  // A pre-registered client has no header names.
  assert.throws(() => readMcpServer(oauthServer({ credential: { configured: true, headerNames: ['X-Key'] } })), /headerNames/)
})

test('a browser page is https, or http on a loopback host only', () => {
  for (const url of ['https://auth.example.com/authorize?state=x', 'http://localhost:8080/cb', 'http://127.0.0.1/x', 'http://[::1]:9000/x', 'HTTP://LOCALHOST/'])
    assert.notEqual(mcpBrowserUrl(url), null, url)
  for (const url of ['http://auth.example.com/authorize', 'http://10.0.0.5/x', 'http://localhost.example.com/', 'javascript:alert(1)',
    'data:text/html,hi', 'file:///etc/passwd', 'ftp://auth.example.com/', '/relative', 'not a url'])
    assert.equal(mcpBrowserUrl(url), null, url)
})

test('an oauth start result is one consistent flow or a connection without a browser step', () => {
  const pendingServer = oauthServer({}, { pendingFlow: { flowId: id(7), expiresAt: stamp } })
  const started = readMcpOAuthStart({ authorizationUrl: 'https://auth.example.com/authorize?client_id=c&state=s', flowId: id(7), expiresAt: stamp,
    server: pendingServer }, id(1))
  assert.equal(started.flowId, id(7))
  assert.equal(readMcpOAuthStart({ authorizationUrl: null, flowId: null, expiresAt: null, server: oauthServer() }, id(1)).authorizationUrl, null)
  assert.throws(() => readMcpOAuthStart({ authorizationUrl: 'http://auth.example.com/authorize', flowId: id(7), expiresAt: stamp, server: pendingServer }, id(1)), /authorizationUrl/)
  assert.throws(() => readMcpOAuthStart({ authorizationUrl: 'javascript:alert(1)', flowId: id(7), expiresAt: stamp, server: pendingServer }, id(1)), /authorizationUrl/)
  assert.throws(() => readMcpOAuthStart({ authorizationUrl: 'https://auth.example.com/' + 'a'.repeat(8192), flowId: id(7), expiresAt: stamp, server: pendingServer }, id(1)), /authorizationUrl/)
  assert.throws(() => readMcpOAuthStart({ authorizationUrl: 'https://auth.example.com/a', flowId: null, expiresAt: stamp, server: pendingServer }, id(1)), /flowId/)
  assert.throws(() => readMcpOAuthStart({ authorizationUrl: 'https://auth.example.com/a', flowId: id(7), expiresAt: null, server: pendingServer }, id(1)), /expiresAt/)
  assert.throws(() => readMcpOAuthStart({ authorizationUrl: null, flowId: null, expiresAt: null, server: oauthServer() }, id(2)), /server\.id/)
  assert.equal(readMcpServerResult({ server: oauthServer() }, id(1)).authKind, 'oauth')
  assert.throws(() => readMcpServerResult({ server: oauthServer() }, id(2)), /server\.id/)
  assert.throws(() => readMcpServerResult(oauthServer(), id(1)), /server/)
})

test('oauth and elicitation request paths', () => {
  assert.equal(mcpPaths.oauthStart(id(1)), `/api/mcp/servers/${id(1)}/oauth/start`)
  assert.equal(mcpPaths.oauthComplete(id(1)), `/api/mcp/servers/${id(1)}/oauth/complete`)
  assert.equal(mcpPaths.oauthSignOut(id(1)), `/api/mcp/servers/${id(1)}/oauth/sign-out`)
  assert.equal(mcpPaths.elicitation(id(5), id(9)), `/api/conversations/${id(5)}/mcp/elicitations/${id(9)}`)
})

test('a pre-registered client is optional, write-only and validated', () => {
  // A new oauth server without a client sends no credential; with one it sends replace.
  assert.equal('credential' in mcpServerRequestBody(draft({ authKind: 'oauth' }), null), false)
  assert.deepEqual(mcpServerRequestBody(draft({ authKind: 'oauth', clientId: 'harness-client' }), null).credential,
    { action: 'replace', clientId: 'harness-client' }, 'no secret: a public client')
  assert.deepEqual(mcpServerRequestBody(draft({ authKind: 'oauth', clientId: 'harness-client', clientSecret: 's3cret' }), null).credential,
    { action: 'replace', clientId: 'harness-client', clientSecret: 's3cret' })
  assert.match(validateMcpServerDraft(draft({ authKind: 'oauth', clientSecret: 's3cret' }), null).credential!, /client ID/)
  assert.ok(validateMcpServerDraft(draft({ authKind: 'oauth', clientId: 'c'.repeat(513) }), null).credential)
  assert.ok(validateMcpServerDraft(draft({ authKind: 'oauth', clientId: 'tab\there' }), null).credential)
  assert.ok(validateMcpServerDraft(draft({ authKind: 'oauth', clientId: 'ünïcode' }), null).credential)
  assert.ok(validateMcpServerDraft(draft({ authKind: 'oauth', clientId: 'c', clientSecret: 's'.repeat(4097) }), null).credential)
  assert.ok(validateMcpServerDraft(draft({ authKind: 'oauth', clientId: 'c', clientSecret: 'line\nbreak' }), null).credential)
  assert.deepEqual(validateMcpServerDraft(draft({ authKind: 'oauth', clientId: 'c'.repeat(512), clientSecret: 's'.repeat(4096) }), null), {})
  // A saved client is never prefilled; it is kept until replaced or removed, and replacing needs no old value.
  const saved = readMcpServer(oauthServer({ credential: { configured: true, headerNames: [] } }))
  const base = mcpServerDraft(saved)
  assert.deepEqual([base.clientId, base.clientSecret, base.credentialAction], ['', '', 'keep'])
  assert.equal(mcpServerDraftChanged(base, saved), false)
  assert.deepEqual(mcpServerRequestBody(base, saved).credential, { action: 'keep' })
  assert.deepEqual(mcpServerRequestBody({ ...base, credentialAction: 'remove' }, saved).credential, { action: 'remove' })
  assert.deepEqual(mcpServerRequestBody({ ...base, clientId: 'next' }, saved).credential, { action: 'replace', clientId: 'next' })
  assert.equal(mcpServerDraftChanged({ ...base, clientId: 'next' }, saved), true)
  // Leaving oauth removes the client unless the new kind replaces it; switching to oauth from a static kind removes or replaces.
  assert.deepEqual(mcpServerRequestBody({ ...base, authKind: 'none' }, saved).credential, { action: 'remove' })
  assert.deepEqual(mcpServerRequestBody({ ...base, authKind: 'bearer', token: 't' }, saved).credential, { action: 'replace', token: 't' })
  const bearer = readMcpServer(server())
  assert.deepEqual(mcpServerRequestBody({ ...mcpServerDraft(bearer), authKind: 'oauth', clientId: 'c' }, bearer).credential, { action: 'replace', clientId: 'c' })
  // An oauth server with nothing stored keeps nothing.
  const bare = readMcpServer(oauthServer())
  assert.deepEqual(mcpServerRequestBody(mcpServerDraft(bare), bare).credential, { action: 'keep' })
  assert.equal(mcpServerErrorField(new ApiError('Refused.', 400, null, { error: 'Refused.', field: 'credential.clientId' })), 'credential')
})

// ---- M2: elicitation ----

const field = (overrides: Partial<McpElicitationField> & { name: string }): McpElicitationField => ({
  type: 'string', title: null, description: null, required: false, format: null, minLength: null, maxLength: null, minimum: null, maximum: null,
  options: null, minItems: null, maxItems: null, default: null, ...overrides,
})
const options = (...values: string[]) => values.map(value => ({ value, title: value.toUpperCase() }))
const formRequest = (overrides: Record<string, unknown> = {}) => ({
  id: id(30), serverId: id(1), serverName: 'github', runId: id(31), toolExecutionId: id(32), toolName: 'create_issue', mode: 'form',
  message: 'Which repository should the issue go to?', fields: [field({ name: 'repo', required: true, minLength: 3 })], url: null,
  createdAt: stamp, expiresAt: '2026-10-26T09:10:00Z', ...overrides,
})
const urlRequest = (overrides: Record<string, unknown> = {}) => formRequest({ mode: 'url', fields: null, url: 'https://github.com/login/device', ...overrides })

test('an elicitation decodes form fields and url requests', () => {
  const decoded = readMcpElicitation(formRequest({ fields: [
    field({ name: 'repo', required: true, minLength: 3, maxLength: 100, format: 'uri', default: 'https://example.com' }),
    field({ name: 'count', type: 'integer', minimum: 1, maximum: 10, default: 3 }),
    field({ name: 'ratio', type: 'number', minimum: 0.5, default: 1.5 }),
    field({ name: 'draft', type: 'boolean', default: true }),
    field({ name: 'priority', type: 'enum', options: options('low', 'high'), default: 'low' }),
    field({ name: 'labels', type: 'multi_enum', options: options('bug', 'docs'), minItems: 1, maxItems: 2, default: ['bug'] }),
  ] }))
  assert.equal(decoded.fields?.length, 6)
  assert.deepEqual(decoded.fields?.[5]?.options, [{ value: 'bug', title: 'BUG' }, { value: 'docs', title: 'DOCS' }])
  assert.equal(readMcpElicitation(urlRequest()).url, 'https://github.com/login/device')
  assert.equal(readMcpElicitation(urlRequest({ url: 'http://localhost:4000/consent' })).url, 'http://localhost:4000/consent')
  assert.equal(readMcpElicitations([formRequest(), urlRequest({ id: id(33) })]).length, 2)
})

test('elicitation decoding rejects unknown values, out-of-bound fields and mismatched modes', () => {
  for (const [key, value] of [['mode', 'browser'], ['id', 'x'], ['serverName', 'GitHub'], ['runId', null], ['toolExecutionId', 'x'],
    ['toolName', ''], ['toolName', 't'.repeat(129)], ['message', ''], ['message', 'm'.repeat(4001)], ['expiresAt', 'soon'], ['createdAt', null]] as const)
    assert.throws(() => readMcpElicitation(formRequest({ [key]: value })), new RegExp(`elicitation\\.${key}`), `${key}=${String(value)}`)
  // Mode-dependent fields.
  assert.throws(() => readMcpElicitation(formRequest({ fields: [] })), /fields/)
  assert.throws(() => readMcpElicitation(formRequest({ fields: Array.from({ length: 33 }, (_, n) => field({ name: `f${n}` })) })), /fields/)
  assert.equal(readMcpElicitation(formRequest({ fields: Array.from({ length: 32 }, (_, n) => field({ name: `f${n}` })) })).fields?.length, 32)
  assert.throws(() => readMcpElicitation(formRequest({ url: 'https://example.com' })), /url/)
  assert.throws(() => readMcpElicitation(urlRequest({ fields: [field({ name: 'x' })] })), /fields/)
  for (const url of ['http://example.com/consent', 'javascript:alert(1)', 'https://example.com/' + 'a'.repeat(2048), null])
    assert.throws(() => readMcpElicitation(urlRequest({ url })), /url/, String(url))
  // Field rules: types, lengths, type-specific constraints, ordered bounds, options and typed defaults.
  const bad = (overrides: Partial<McpElicitationField> & { name?: string }, pattern: RegExp) =>
    assert.throws(() => readMcpElicitation(formRequest({ fields: [field({ name: 'f', ...overrides })] })), pattern, JSON.stringify(overrides))
  bad({ type: 'date' as never }, /fields\[0\]\.type/)
  bad({ name: '' }, /fields\[0\]\.name/)
  bad({ name: 'n'.repeat(65) }, /fields\[0\]\.name/)
  bad({ title: 't'.repeat(201) }, /title/)
  bad({ description: 'd'.repeat(1001) }, /description/)
  bad({ required: 'yes' as never }, /required/)
  bad({ format: 'phone' as never }, /format/)
  bad({ type: 'number', format: 'email' }, /format/)
  bad({ type: 'integer', minLength: 1 }, /minLength/)
  bad({ minLength: 5, maxLength: 2 }, /minLength/)
  bad({ minLength: -1 }, /minLength/)
  bad({ minimum: 1 }, /minimum/)
  bad({ type: 'number', minimum: 5, maximum: 1 }, /minimum/)
  bad({ type: 'number', maximum: Number.POSITIVE_INFINITY }, /maximum/)
  bad({ type: 'enum' }, /options/)
  bad({ type: 'enum', options: [] }, /options/)
  bad({ type: 'enum', options: options(...Array.from({ length: 101 }, (_, n) => `o${n}`)) }, /options/)
  bad({ type: 'enum', options: options('a', 'a') }, /duplicate value/)
  bad({ type: 'enum', options: [{ value: 1, title: 'one' }] as never }, /options\[0\]\.value/)
  bad({ options: options('a') }, /options/)
  bad({ type: 'enum', options: options('a'), minItems: 1 }, /minItems/)
  bad({ type: 'multi_enum', options: options('a', 'b'), minItems: 2, maxItems: 1 }, /minItems/)
  bad({ default: 3 }, /default/)
  bad({ type: 'integer', default: 1.5 }, /default/)
  bad({ type: 'boolean', default: 'true' }, /default/)
  bad({ type: 'multi_enum', options: options('a'), default: 'a' }, /default/)
  assert.throws(() => readMcpElicitation(formRequest({ fields: [field({ name: 'a' }), field({ name: 'a' })] })), /duplicate name/)
  // The snapshot list: at most 8, each once.
  assert.throws(() => readMcpElicitations(Array.from({ length: 9 }, (_, n) => formRequest({ id: id(100 + n) }))), /mcpElicitations/)
  assert.throws(() => readMcpElicitations([formRequest(), formRequest()]), /duplicate id/)
  assert.equal(isMcpElicitationList([]), false, 'an empty section is omitted, not sent')
  assert.equal(isMcpElicitationList([formRequest({ mode: 'unknown' })]), false)
  assert.equal(isMcpElicitationList({}), false)
})

test('conversation snapshots accept an optional valid mcpElicitations section only', () => {
  const state = { conversationId: id(5), agentId: 'agent-a', messages: [], reasoningMessages: [], runs: [], toolExecutions: [],
    execJobs: [], interactiveSessions: [], compactions: [], goalLedger: null }
  assert.equal(isConversationState(state, id(5)), true)
  assert.equal(isConversationState({ ...state, mcpElicitations: [formRequest(), urlRequest({ id: id(33) })] }, id(5)), true)
  assert.equal(isConversationState({ ...state, mcpElicitations: [formRequest({ message: '' })] }, id(5)), false)
  assert.equal(isConversationState({ ...state, mcpElicitations: [] }, id(5)), false)
  assert.equal(isConversationState({ ...state, mcpElicitations: null }, id(5)), false)
})

test('the form starts from fitting defaults and validates like the server', () => {
  const fields = [
    field({ name: 'repo', required: true, minLength: 3, maxLength: 5 }),
    field({ name: 'email', format: 'email' }),
    field({ name: 'site', format: 'uri' }),
    field({ name: 'day', format: 'date' }),
    field({ name: 'at', format: 'date-time' }),
    field({ name: 'count', type: 'integer', required: true, minimum: 1, maximum: 10, default: 3 }),
    field({ name: 'ratio', type: 'number', minimum: 0.5 }),
    field({ name: 'draft', type: 'boolean' }),
    field({ name: 'priority', type: 'enum', required: true, options: options('low', 'high'), default: 'urgent' }),
    field({ name: 'labels', type: 'multi_enum', options: options('bug', 'docs', 'ui'), maxItems: 2, default: ['docs', 'gone'] }),
  ]
  const start = mcpElicitationDraft(fields)
  // Defaults that do not fit their options are not prefilled.
  assert.deepEqual(start, { repo: '', email: '', site: '', day: '', at: '', count: '3', ratio: '', draft: false, priority: '', labels: ['docs'] })
  assert.deepEqual(validateMcpElicitation(fields, start), { repo: 'This answer is required.', priority: 'Choose an option.' })
  const filled = { ...start, repo: 'abc', priority: 'high' }
  assert.deepEqual(validateMcpElicitation(fields, filled), {})
  const problems = (change: Record<string, unknown>) => validateMcpElicitation(fields, { ...filled, ...change } as never)
  // Lengths are UTF-16 code units, as the server measures them: an astral character counts twice.
  assert.match(problems({ repo: '😀😀😀' }).repo!, /at most 5/)
  assert.deepEqual(problems({ repo: '😀a' }), {})
  assert.match(problems({ repo: 'ab' }).repo!, /at least 3/)
  assert.match(problems({ repo: 'abcdef' }).repo!, /at most 5/)
  assert.ok(problems({ email: 'not-an-email' }).email)
  assert.ok(problems({ email: 'me@localhost' }).email, 'the server requires a dot in the domain')
  assert.deepEqual(problems({ email: 'me@example.com' }), {})
  const unbounded = [field({ name: 'note' })]
  assert.deepEqual(validateMcpElicitation(unbounded, { note: 'n'.repeat(10_000) }), {})
  assert.match(validateMcpElicitation(unbounded, { note: 'n'.repeat(10_001) }).note!, /at most 10,000/)
  assert.ok(problems({ site: 'example.com' }).site)
  assert.deepEqual(problems({ site: 'https://example.com/x' }), {})
  assert.ok(problems({ day: '2026-02-30' }).day)
  assert.ok(problems({ day: '27/10/2026' }).day)
  assert.deepEqual(problems({ day: '2026-10-27' }), {})
  assert.ok(problems({ at: '2026-10-27T14:30' }).at, 'a date-time needs an offset')
  assert.ok(problems({ at: '2026-10-27T25:00:00Z' }).at)
  assert.ok(problems({ at: '2026-10-27T14:30:60Z' }).at)
  assert.ok(problems({ at: '2026-10-27t14:30:00z' }).at)
  assert.deepEqual(problems({ at: '2026-10-27T14:30:00+02:00' }), {})
  assert.deepEqual(problems({ at: '2026-10-27T14:30Z' }), {}, 'seconds are optional')
  assert.deepEqual(problems({ at: '2026-10-27T14:30:00.1234567Z' }), {})
  assert.match(problems({ count: '2.5' }).count!, /whole number/)
  assert.match(problems({ count: '' }).count!, /required/)
  assert.match(problems({ count: '0' }).count!, /1 or more/)
  assert.match(problems({ count: '11' }).count!, /10 or less/)
  assert.match(problems({ ratio: 'abc' }).ratio!, /number/)
  assert.match(problems({ ratio: '0.25' }).ratio!, /0\.5 or more/)
  assert.deepEqual(problems({ ratio: '1e2' }), {})
  assert.match(problems({ priority: 'urgent' }).priority!, /options/)
  assert.match(problems({ labels: ['bug', 'docs', 'ui'] }).labels!, /at most 2/)
  assert.deepEqual(problems({ labels: [] }), {}, 'an optional list may stay empty')
  // A required list is always sent, possibly empty, as the server accepts; its minimum applies.
  const required = [field({ name: 'labels', type: 'multi_enum', required: true, options: options('a', 'b') })]
  assert.deepEqual(validateMcpElicitation(required, { labels: [] }), {})
  assert.deepEqual(mcpElicitationContent(required, { labels: [] }), { labels: [] })
  const requiredOne = [field({ name: 'labels', type: 'multi_enum', required: true, minItems: 1, options: options('a', 'b') })]
  assert.match(validateMcpElicitation(requiredOne, { labels: [] }).labels!, /at least one/)
  const atLeastTwo = [field({ name: 'labels', type: 'multi_enum', options: options('a', 'b', 'c'), minItems: 2 })]
  assert.match(validateMcpElicitation(atLeastTwo, { labels: ['a'] }).labels!, /at least 2/)
})

test('the accepted content is typed per field and leaves optional empty fields out', () => {
  const fields = [
    field({ name: 'repo', required: true }),
    field({ name: 'note' }),
    field({ name: 'count', type: 'integer' }),
    field({ name: 'ratio', type: 'number' }),
    field({ name: 'draft', type: 'boolean' }),
    field({ name: 'priority', type: 'enum', options: options('low', 'high') }),
    field({ name: 'labels', type: 'multi_enum', options: options('bug', 'docs', 'ui') }),
    field({ name: 'areas', type: 'multi_enum', required: true, minItems: 0, options: options('api', 'web') }),
  ]
  const content = mcpElicitationContent(fields, { repo: 'harness', note: '', count: ' 42 ', ratio: '0.75', draft: true, priority: 'high',
    labels: ['ui', 'bug'], areas: [] })
  assert.deepEqual(content, { repo: 'harness', count: 42, ratio: 0.75, draft: true, priority: 'high', labels: ['bug', 'ui'], areas: [] })
  assert.equal(Number.isInteger(content.count), true)
  assert.deepEqual(mcpElicitationContent(fields, { repo: 'x', note: '', count: '', ratio: '', draft: false, priority: '', labels: [], areas: ['web'] }),
    { repo: 'x', draft: false, areas: ['web'] })
  // The review shows option titles and what is left unanswered.
  const draftValues = { repo: 'harness', note: '', count: '42', ratio: '', draft: true, priority: 'high', labels: ['ui', 'bug'], areas: [] }
  assert.deepEqual(fields.map(item => mcpElicitationAnswerText(item, draftValues)),
    ['harness', 'Not answered', '42', 'Not answered', 'Yes', 'HIGH', 'BUG, UI', 'None'])
})

test('secret-looking fields are flagged by name or title', () => {
  for (const [name, title] of [['password', null], ['db_passwd', null], ['apiKey', null], ['api_key', null], ['x', 'Your API key'], ['token', null],
    ['client_secret', null], ['x', 'Passphrase']] as const)
    assert.equal(mcpFieldLooksSecret(field({ name, title })), true, `${name} ${title}`)
  for (const name of ['repo', 'username', 'email', 'tokenizer_model'.replace('token', 'tok')])
    assert.equal(mcpFieldLooksSecret(field({ name })), false, name)
})

test('an answer result settles the request as asked', () => {
  assert.deepEqual(readMcpElicitationAnswer({ id: id(30), status: 'accepted' }, id(30), 'accept'), { id: id(30), status: 'accepted' })
  assert.deepEqual(readMcpElicitationAnswer({ id: id(30), status: 'declined' }, id(30), 'decline').status, 'declined')
  assert.deepEqual(readMcpElicitationAnswer({ id: id(30), status: 'cancelled' }, id(30), 'cancel').status, 'cancelled')
  assert.throws(() => readMcpElicitationAnswer({ id: id(30), status: 'accepted' }, id(30), 'decline'), /status/)
  assert.throws(() => readMcpElicitationAnswer({ id: id(30), status: 'done' }, id(30), 'accept'), /status/)
  assert.throws(() => readMcpElicitationAnswer({ id: id(31), status: 'accepted' }, id(30), 'accept'), /id/)
  const fields = [field({ name: 'repo' })]
  const refusal = (fieldName: unknown, status = 400) => new ApiError('Refused.', status, null, { error: 'Refused.', field: fieldName })
  assert.equal(mcpElicitationErrorField(refusal('content.repo'), fields), 'repo')
  assert.equal(mcpElicitationErrorField(refusal('content.other'), fields), null)
  assert.equal(mcpElicitationErrorField(refusal('action'), fields), null)
  assert.equal(mcpElicitationErrorField(refusal('content.repo', 409), fields), null)
})

test('a url is shown with its host emphasized and its risks named', () => {
  assert.deepEqual(mcpUrlPresentation('https://github.com/login/device?code=1'), { href: 'https://github.com/login/device?code=1',
    before: 'https://', host: 'github.com', after: '/login/device?code=1', punycode: false, insecure: false, userInfo: false })
  // Internationalized names are shown (and opened) in punycode, and flagged.
  const idn = mcpUrlPresentation('https://gіthub.com/login')!
  assert.equal(idn.host, 'xn--gthub-n2e.com')
  assert.equal(idn.punycode, true)
  assert.equal(mcpUrlPresentation('https://login.XN--80ak6aa92e.com/')!.punycode, true)
  const local = mcpUrlPresentation('http://localhost:4000/consent')!
  assert.deepEqual([local.host, local.insecure, local.after], ['localhost:4000', true, '/consent'])
  const disguised = mcpUrlPresentation('https://github.com@evil.example/login')!
  assert.deepEqual([disguised.before, disguised.host, disguised.userInfo], ['https://github.com@', 'evil.example', true])
  assert.equal(mcpUrlPresentation('http://evil.example/'), null)
  assert.equal(mcpUrlPresentation('javascript:alert(1)'), null)
})

test('the remaining time counts down to the expiry', () => {
  const expires = '2026-10-26T09:10:00Z', at = (seconds: number) => Date.parse(expires) - seconds * 1_000
  assert.equal(mcpRemainingText(expires, at(35)), '35 s left')
  assert.equal(mcpRemainingText(expires, at(245)), '4 min 05 s left')
  assert.equal(mcpRemainingText(expires, at(3_900)), '1 h 05 min left')
  assert.equal(mcpRemainingText(expires, at(0)), 'Expired')
  assert.equal(mcpRemainingText(expires, at(-5)), 'Expired')
})

// ---- M2: tool progress ----

const progressEvent = (overrides: Partial<McpToolProgress> = {}): McpToolProgress => ({ conversationId: id(5), runId: id(31), sequence: 4,
  toolExecutionId: id(32), progress: 3, total: 10, message: 'Indexing files', ...overrides })

test('tool progress events decode strictly for their conversation', () => {
  assert.equal(isMcpToolProgress(progressEvent(), id(5)), true)
  assert.equal(isMcpToolProgress(progressEvent({ total: null, message: null }), id(5)), true)
  assert.equal(isMcpToolProgress(progressEvent(), id(6)), false)
  for (const change of [{ runId: 'run' }, { toolExecutionId: 'tool' }, { sequence: -1 }, { sequence: 1.5 }, { progress: -1 },
    { progress: Number.NaN }, { total: 0 }, { total: Number.POSITIVE_INFINITY }, { message: 'm'.repeat(201) }, { message: 5 }])
    assert.equal(isMcpToolProgress({ ...progressEvent(), ...change }, id(5)), false, JSON.stringify(change))
  const { message: _message, ...missing } = progressEvent()
  assert.equal(isMcpToolProgress(missing, id(5)), false)
})

test('progress keeps the latest report per running call and drops finished calls and ended runs', () => {
  let map = applyMcpToolProgress(new Map(), progressEvent())
  map = applyMcpToolProgress(map, progressEvent({ sequence: 6, progress: 7 }))
  assert.equal(map.get(id(32))?.progress, 7)
  // An older report of the same run is ignored.
  assert.equal(applyMcpToolProgress(map, progressEvent({ sequence: 5, progress: 5 })), map)
  map = applyMcpToolProgress(map, progressEvent({ toolExecutionId: id(33), sequence: 1, progress: 1, total: null }))
  assert.equal(map.size, 2)
  const running = [{ id: id(31), status: 'running' }]
  // Unchanged membership returns the same map; a call the bounded snapshot does not list keeps its progress.
  assert.equal(retainMcpToolProgress(map, [{ id: id(32), status: 'running' }], running), map)
  const finished = retainMcpToolProgress(map, [{ id: id(32), status: 'succeeded' }, { id: id(33), status: 'running' }], running)
  assert.deepEqual([...finished.keys()], [id(33)])
  assert.equal(retainMcpToolProgress(map, [], [{ id: id(31), status: 'succeeded' }]).size, 0, 'a run change drops its calls')
  assert.equal(mcpProgressText(progressEvent()), '3 of 10')
  assert.equal(mcpProgressText(progressEvent({ progress: 12 })), '10 of 10')
  assert.equal(mcpProgressText(progressEvent({ total: null, progress: 1234.5678 })), (1234.57).toLocaleString())
})
