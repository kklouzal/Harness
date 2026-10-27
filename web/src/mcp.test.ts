import assert from 'node:assert/strict'
import test from 'node:test'
import { ApiError } from './appApi.ts'
import {
  approximateTokens,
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
  credential: { configured: true, headerNames: [] }, allowPrivateNetwork: false, trustAnnotations: false, defaultEnabled: true,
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
