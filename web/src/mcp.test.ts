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
  isMcpResourceTool,
  mcpCapabilityLabel,
  mcpCompletionStatus,
  mcpPaths,
  mcpReceiptResourceLinks,
  mcpResourceCountLabel,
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
  mcpSuggestionKey,
  readMcpAttachResult,
  readMcpCommandPrompt,
  readMcpCompletion,
  readMcpConnectionResult,
  readMcpConversationSelection,
  readMcpPromptList,
  readMcpResourcePage,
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
  offerPrompts: true, capabilities: { prompts: true, resources: true, completions: false }, promptCount: 2,
  resources: { count: 12, templateCount: 1, complete: true }, revision: 3, createdAt: stamp, updatedAt: stamp, ...overrides,
})
const tool = (overrides: Record<string, unknown> = {}) => ({
  name: 'create_issue', kind: 'tool', harnessName: 'github__create_issue', title: 'Create issue', description: 'Creates an issue.',
  inputSchema: { type: 'object', properties: { title: { type: 'string' } } }, outputSchema: null, annotations: { readOnlyHint: false },
  definitionSha256: 'a'.repeat(64), pendingDefinition: null, pendingSha256: null, defaultEnabled: false, readOnly: false, schemaError: null,
  tokenEstimate: 420, firstSeenAt: stamp, lastSeenAt: stamp, removedAt: null, ...overrides,
})
const conversationTool = (name: string, overrides: Record<string, unknown> = {}) => ({ name, kind: 'tool', harnessName: `github__${name}`, title: null,
  description: null, enabled: false, readOnly: false, tokenEstimate: 100, pending: false, unavailableReason: null, ...overrides })
const selection = (overrides: Record<string, unknown> = {}) => ({
  readOnly: false,
  servers: [
    { serverId: id(1), name: 'github', status: 'connected', lastError: null, enabled: true,
      capabilities: { prompts: true, resources: true, completions: true }, offerPrompts: true, tools: [
      conversationTool('search', { enabled: true, readOnly: true, tokenEstimate: 1200 }),
      conversationTool('create_issue', { enabled: true, tokenEstimate: 800 }),
      conversationTool('broken', { enabled: true, tokenEstimate: 300, unavailableReason: 'Its input schema uses a remote $ref.' }),
    ] },
    { serverId: id(2), name: 'docs', status: 'failed', lastError: 'Connection refused', enabled: false, capabilities: null, offerPrompts: false, tools: [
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
    allowPrivateNetwork: false, trustAnnotations: false, defaultEnabled: false, offerPrompts: true, connectTimeoutSeconds: 30, callTimeoutSeconds: 120,
    resultModelBytes: 32768 })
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

test('servers carry prompt offering, capabilities and resource counts', () => {
  const decoded = readMcpServer(server())
  assert.equal(decoded.offerPrompts, true)
  assert.deepEqual(decoded.capabilities, { prompts: true, resources: true, completions: false })
  assert.equal(decoded.promptCount, 2)
  assert.deepEqual(decoded.resources, { count: 12, templateCount: 1, complete: true })
  // Never connected: no capabilities and no counts.
  assert.equal(readMcpServer(server({ capabilities: null, resources: null, promptCount: 0 })).capabilities, null)
  for (const [field, value] of [['offerPrompts', undefined], ['offerPrompts', 'yes'], ['capabilities', undefined], ['capabilities', { prompts: true, resources: true }],
    ['promptCount', -1], ['promptCount', undefined], ['resources', undefined], ['resources', { count: 1, templateCount: 0 }],
    ['resources', { count: 1.5, templateCount: 0, complete: true }]] as const)
    assert.throws(() => readMcpServer(server({ [field]: value })), new RegExp(`server\\.${field}`), `${field}=${JSON.stringify(value)}`)
  // Counts exist only for a server that advertised resources.
  assert.throws(() => readMcpServer(server({ capabilities: { prompts: true, resources: false, completions: false } })), /server\.resources/)
  assert.throws(() => readMcpServer(server({ capabilities: null })), /server\.resources/)
})

test('resource tools are Harness tools with fixed names and always read-only', () => {
  const read = readMcpTool(tool({ name: 'harness:read_resource', kind: 'resource_read', harnessName: 'github__read_resource', readOnly: true }))
  assert.equal(read.kind, 'resource_read')
  assert.equal(isMcpResourceTool(read), true)
  assert.equal(isMcpResourceTool(readMcpTool(tool())), false)
  assert.equal(readMcpTool(tool({ name: 'harness:list_resources', kind: 'resource_list', readOnly: true })).kind, 'resource_list')
  assert.throws(() => readMcpTool(tool({ kind: 'prompt' })), /tool\.kind/)
  assert.throws(() => readMcpTool(tool({ kind: undefined })), /tool\.kind/)
  assert.throws(() => readMcpTool(tool({ name: 'harness:read_resource', kind: 'resource_read', readOnly: false })), /tool\.readOnly/)
  assert.throws(() => readMcpTool(tool({ name: 'read_resource', kind: 'resource_read', readOnly: true })), /tool\.name/)
  assert.throws(() => readMcpTool(tool({ name: 'harness:read_resource', kind: 'resource_list', readOnly: true })), /tool\.name/)
  // The conversation selection carries kinds and each server's capabilities and prompt offering.
  const view = readMcpConversationSelection(selection())
  assert.equal(view.servers[0]!.tools[0]!.kind, 'tool')
  assert.deepEqual(view.servers[0]!.capabilities, { prompts: true, resources: true, completions: true })
  assert.equal(view.servers[1]!.capabilities, null)
  assert.equal(view.servers[1]!.offerPrompts, false)
  const withResourceTool = selection()
  withResourceTool.servers[0]!.tools.push(conversationTool('harness:read_resource', { kind: 'resource_read', readOnly: false }))
  assert.throws(() => readMcpConversationSelection(withResourceTool), /servers\[0\]\.tools\[3\]\.readOnly/)
  const missing = selection()
  delete (missing.servers[0] as Record<string, unknown>).capabilities
  assert.throws(() => readMcpConversationSelection(missing), /servers\[0\]\.capabilities/)
  assert.throws(() => readMcpConversationSelection({ ...selection(), servers: [{ ...selection().servers[0], offerPrompts: null }] }), /servers\[0\]\.offerPrompts/)
})

const prompt = (overrides: Record<string, unknown> = {}) => ({ name: 'review_pr', title: 'Review a pull request', description: 'Reviews one PR.',
  arguments: [{ name: 'repo', title: null, description: 'owner/name', required: true }, { name: 'focus', title: 'Focus', description: null, required: false }],
  commandName: 'github-review_pr', commandError: null, firstSeenAt: stamp, lastSeenAt: stamp, removedAt: null, ...overrides })

test('prompt lists decode strictly, present prompts before removed ones', () => {
  const prompts = readMcpPromptList({ prompts: [prompt(), prompt({ name: 'triage', commandName: null, commandError: 'The command /github-triage exists.' }),
    prompt({ name: 'old', commandName: null, removedAt: stamp })] })
  assert.deepEqual(prompts.map(item => [item.name, item.commandName, item.removedAt !== null]),
    [['review_pr', 'github-review_pr', false], ['triage', null, false], ['old', null, true]])
  assert.deepEqual(prompts[0]!.arguments[0], { name: 'repo', title: null, description: 'owner/name', required: true })
  assert.throws(() => readMcpPromptList({ prompts: [prompt({ removedAt: stamp }), prompt({ name: 'later' })] }), /prompts \(order\)/)
  assert.throws(() => readMcpPromptList({ prompts: [prompt(), prompt()] }), /duplicate name/)
  for (const [field, value] of [['name', ''], ['name', 'x'.repeat(257)], ['title', 'x'.repeat(201)], ['description', 'x'.repeat(2001)],
    ['commandName', 'Review'], ['commandName', 'x'.repeat(33)], ['commandError', 'x'.repeat(1001)], ['removedAt', 'soon'], ['arguments', null]] as const)
    assert.throws(() => readMcpPromptList({ prompts: [prompt({ [field]: value })] }), new RegExp(`prompts\\[0\\]\\.${field}`), `${field}`)
  const argument = (overrides: Record<string, unknown>) => prompt({ arguments: [{ name: 'repo', title: null, description: null, required: true, ...overrides }] })
  // A prompt that cannot be offered may declare names outside the command grammar; they are still bounded.
  assert.equal(readMcpPromptList({ prompts: [argument({ name: 'has space' })] })[0]!.arguments[0]!.name, 'has space')
  assert.throws(() => readMcpPromptList({ prompts: [argument({ name: '' })] }), /arguments\[0\]\.name/)
  assert.throws(() => readMcpPromptList({ prompts: [argument({ name: 'x'.repeat(65) })] }), /arguments\[0\]\.name/)
  assert.throws(() => readMcpPromptList({ prompts: [argument({ required: 'yes' })] }), /arguments\[0\]\.required/)
  assert.throws(() => readMcpPromptList({ prompts: [argument({ description: 'x'.repeat(1001) })] }), /arguments\[0\]\.description/)
  assert.throws(() => readMcpPromptList({ prompts: [prompt({ arguments: [{ name: 'a', title: null, description: null, required: false },
    { name: 'a', title: null, description: null, required: true }] })] }), /arguments \(duplicate name\)/)
  assert.throws(() => readMcpPromptList({ prompts: [prompt({ arguments: Array.from({ length: 33 }, (_, index) =>
    ({ name: `a${index}`, title: null, description: null, required: false })) })] }), /arguments/)
  assert.throws(() => readMcpPromptList({}), /prompts/)
})

test('a command’s MCP prompt names its server, prompt and arguments', () => {
  const decoded = readMcpCommandPrompt({ serverId: id(1), serverName: 'github', prompt: 'review_pr', arguments: prompt().arguments, completions: true })
  assert.equal(decoded.serverName, 'github')
  assert.equal(decoded.arguments.length, 2)
  for (const [field, value] of [['serverId', 'x'], ['serverName', 'GitHub'], ['prompt', ''], ['completions', null], ['arguments', {}]] as const)
    assert.throws(() => readMcpCommandPrompt({ serverId: id(1), serverName: 'github', prompt: 'p', arguments: [], completions: false, [field]: value }),
      new RegExp(`mcp\\.${field}`))
})

const resource = (overrides: Record<string, unknown> = {}) => ({ uri: 'file:///repo/README.md', name: 'README.md', title: 'Readme', description: 'The readme.',
  mimeType: 'text/markdown', size: 2048, ...overrides })
const template = (overrides: Record<string, unknown> = {}) => ({ uriTemplate: 'repo://{owner}/{name}/issues/{number}', name: 'issue', title: null,
  description: null, mimeType: 'application/json', variables: ['owner', 'name', 'number'], ...overrides })

test('resource pages belong to the requested server and decode resources and templates', () => {
  const page = readMcpResourcePage({ serverId: id(1), resources: [resource(), resource({ uri: 'file:///b', title: null, size: null, mimeType: null })],
    templates: [template()], nextCursor: 'page-2' }, id(1))
  assert.equal(page.resources.length, 2)
  assert.deepEqual(page.templates[0]!.variables, ['owner', 'name', 'number'])
  assert.equal(page.nextCursor, 'page-2')
  assert.equal(readMcpResourcePage({ serverId: id(1), resources: [], templates: [], nextCursor: null }, id(1)).nextCursor, null)
  assert.throws(() => readMcpResourcePage({ serverId: id(2), resources: [], templates: [], nextCursor: null }, id(1)), /serverId/)
  for (const [field, value] of [['uri', ''], ['uri', 'x'.repeat(2049)], ['name', ''], ['description', 'x'.repeat(2001)], ['mimeType', 'x'.repeat(201)], ['size', -1]] as const)
    assert.throws(() => readMcpResourcePage({ serverId: id(1), resources: [resource({ [field]: value })], templates: [], nextCursor: null }, id(1)),
      new RegExp(`resources\\[0\\]\\.${field}`))
  assert.throws(() => readMcpResourcePage({ serverId: id(1), resources: [], templates: [template({ variables: ['a', 'a'] })], nextCursor: null }, id(1)),
    /variables \(duplicate name\)/)
  assert.throws(() => readMcpResourcePage({ serverId: id(1), resources: [], templates: [template({ variables: [''] })], nextCursor: null }, id(1)), /variables\[0\]/)
  assert.throws(() => readMcpResourcePage({ serverId: id(1), resources: [], templates: [template({ uriTemplate: undefined })], nextCursor: null }, id(1)), /uriTemplate/)
  assert.throws(() => readMcpResourcePage({ serverId: id(1), resources: [], templates: [], nextCursor: '' }, id(1)), /nextCursor/)
  assert.throws(() => readMcpResourcePage({ serverId: id(1), resources: [], nextCursor: null }, id(1)), /templates/)
})

const attachment = (n: number) => ({ id: id(900 + n), fileName: `README-${n}.md`, kind: 'file', mediaType: 'text/markdown', previewable: false,
  byteLength: 2048, sha256: 'c'.repeat(64), workspacePath: `.harness/uploads/${id(900 + n)}/README.md`, createdAt: stamp })

test('attach results use the staged-upload shape and completions are bounded', () => {
  assert.deepEqual(readMcpAttachResult({ attachments: [attachment(1)] }).map(item => item.id), [id(901)])
  assert.throws(() => readMcpAttachResult({ attachments: [] }), /attachments/)
  assert.throws(() => readMcpAttachResult({ attachments: Array.from({ length: 7 }, (_, index) => attachment(index)) }), /attachments/)
  assert.throws(() => readMcpAttachResult({ attachments: [{ ...attachment(1), id: 'not-a-uuid' }] }))
  assert.throws(() => readMcpAttachResult([attachment(1)]), /body/)
  assert.deepEqual(readMcpCompletion({ values: ['acme/web', 'acme/api'], total: 12, hasMore: true }), { values: ['acme/web', 'acme/api'], total: 12, hasMore: true })
  assert.equal(readMcpCompletion({ values: [], total: null, hasMore: false }).total, null)
  assert.throws(() => readMcpCompletion({ values: Array.from({ length: 101 }, () => 'v'), total: null, hasMore: false }), /values/)
  assert.throws(() => readMcpCompletion({ values: ['x'.repeat(1001)], total: null, hasMore: false }), /values\[0\]/)
  assert.throws(() => readMcpCompletion({ values: [1], total: null, hasMore: false }), /values\[0\]/)
  assert.throws(() => readMcpCompletion({ values: [], total: -1, hasMore: false }), /total/)
  assert.throws(() => readMcpCompletion({ values: [], total: null }), /hasMore/)
})

test('M3 paths encode the conversation, server and cursor', () => {
  assert.equal(mcpPaths.prompts(id(1)), `/api/mcp/servers/${id(1)}/prompts`)
  assert.equal(mcpPaths.resources(id(5), id(1), null), `/api/conversations/${id(5)}/mcp/resources?serverId=${id(1)}`)
  assert.equal(mcpPaths.resources(id(5), id(1), 'a+b/c=='), `/api/conversations/${id(5)}/mcp/resources?serverId=${id(1)}&cursor=a%2Bb%2Fc%3D%3D`)
  assert.equal(mcpPaths.attachResource(id(5)), `/api/conversations/${id(5)}/mcp/resources/attach`)
  assert.equal(mcpPaths.complete(id(5)), `/api/conversations/${id(5)}/mcp/complete`)
})

test('the server form round-trips “Offer prompts as commands”', () => {
  const saved = readMcpServer(server({ offerPrompts: true }))
  const base = mcpServerDraft(saved)
  assert.equal(base.offerPrompts, true)
  assert.equal(emptyMcpServerDraft().offerPrompts, true, 'new servers offer prompts by default')
  assert.equal(mcpServerDraftChanged(base, saved), false)
  assert.equal(mcpServerDraftChanged({ ...base, offerPrompts: false }, saved), true)
  assert.equal(mcpServerRequestBody({ ...base, offerPrompts: false }, saved).offerPrompts, false)
  assert.equal(mcpServerRequestBody(base, saved).offerPrompts, true)
})

test('capabilities and resource counts are described', () => {
  assert.equal(mcpCapabilityLabel(null), 'Not connected yet')
  assert.equal(mcpCapabilityLabel({ prompts: false, resources: false, completions: false }), 'Tools only')
  assert.equal(mcpCapabilityLabel({ prompts: true, resources: true, completions: true }), 'Prompts, Resources, Completions')
  assert.equal(mcpResourceCountLabel({ count: 12, templateCount: 1, complete: true }), '12 resources · 1 template')
  assert.equal(mcpResourceCountLabel({ count: 1, templateCount: 0, complete: true }), '1 resource · 0 templates')
  assert.equal(mcpResourceCountLabel({ count: 500, templateCount: 20, complete: false }), '500+ resources · 20+ templates')
})

test('resource links are read from MCP receipts of the server’s own tools only', () => {
  const receipt = (overrides: Record<string, unknown> = {}) => JSON.stringify({ status: 'succeeded', server: 'github', tool: 'search', content: [
    { type: 'text', text: 'Found 2.' },
    { type: 'resource_link', uri: 'repo://acme/web/issues/1', name: 'issue-1', title: 'Parser crash', description: null, mime_type: 'application/json', size: 512 },
    { type: 'resource_link', uri: '', name: 'empty' },
    { type: 'resource_link', uri: 'repo://acme/web/issues/2', name: 'issue-2' },
  ], structured_content: null, source: 'Third-party result.', ...overrides })
  const found = mcpReceiptResourceLinks('github__search', receipt())
  assert.equal(found?.server, 'github')
  assert.deepEqual(found?.links, [
    { uri: 'repo://acme/web/issues/1', name: 'issue-1', title: 'Parser crash', description: null, mimeType: 'application/json', size: 512 },
    { uri: 'repo://acme/web/issues/2', name: 'issue-2', title: null, description: null, mimeType: null, size: null }])
  // Another tool's output, or a receipt naming another server, offers nothing.
  assert.equal(mcpReceiptResourceLinks('exec', receipt()), null)
  assert.equal(mcpReceiptResourceLinks('docs__search', receipt()), null)
  assert.equal(mcpReceiptResourceLinks(null, receipt()), null)
  assert.equal(mcpReceiptResourceLinks('github__search', 'not json'), null)
  assert.equal(mcpReceiptResourceLinks('github__search', receipt({ content: [{ type: 'text', text: 'none' }] })), null)
  assert.equal(mcpReceiptResourceLinks('github__search', receipt({ content: 'x' })), null)
})

test('suggestion keys move, take the active value and never swallow a plain Enter', () => {
  const key = (name: string, extra: Partial<{ shiftKey: boolean; modified: boolean; composing: boolean }> = {}) =>
    ({ key: name, shiftKey: false, modified: false, composing: false, ...extra })
  assert.deepEqual(mcpSuggestionKey(true, 3, -1, key('ArrowDown')), { handled: true, choose: null, dismiss: false, step: 1 })
  assert.deepEqual(mcpSuggestionKey(true, 3, 0, key('ArrowUp')), { handled: true, choose: null, dismiss: false, step: -1 })
  // Enter sends the message unless a suggestion was made active; Tab takes the active or the first.
  assert.deepEqual(mcpSuggestionKey(true, 3, -1, key('Enter')), { handled: false })
  assert.deepEqual(mcpSuggestionKey(true, 3, 2, key('Enter')), { handled: true, choose: 2, dismiss: false, step: null })
  assert.deepEqual(mcpSuggestionKey(true, 3, -1, key('Tab')), { handled: true, choose: 0, dismiss: false, step: null })
  assert.deepEqual(mcpSuggestionKey(true, 0, -1, key('Tab')), { handled: false })
  assert.deepEqual(mcpSuggestionKey(true, 0, -1, key('Escape')), { handled: true, choose: null, dismiss: true, step: null })
  assert.deepEqual(mcpSuggestionKey(false, 3, 1, key('Enter')), { handled: false })
  assert.deepEqual(mcpSuggestionKey(true, 3, 1, key('Enter', { composing: true })), { handled: false })
  assert.deepEqual(mcpSuggestionKey(true, 3, 1, key('ArrowDown', { modified: true })), { handled: false })
  assert.deepEqual(mcpSuggestionKey(true, 3, 1, key('Tab', { shiftKey: true })), { handled: false })
})

test('completion status lines stay quiet', () => {
  assert.equal(mcpCompletionStatus({ status: 'loading', values: [], hasMore: false, error: null }), 'Loading suggestions…')
  assert.equal(mcpCompletionStatus({ status: 'loading', values: ['a'], hasMore: false, error: null }), null, 'earlier suggestions stay while loading')
  assert.equal(mcpCompletionStatus({ status: 'loaded', values: [], hasMore: false, error: null }), 'No suggestions.')
  assert.equal(mcpCompletionStatus({ status: 'loaded', values: ['a'], hasMore: true, error: null }), 'More matches exist; keep typing to narrow them.')
  assert.equal(mcpCompletionStatus({ status: 'failed', values: [], hasMore: false, error: 'The server is off here.' }), 'Suggestions unavailable: The server is off here.')
  assert.equal(mcpCompletionStatus({ status: 'idle', values: [], hasMore: false, error: null }), null)
})
