import assert from 'node:assert/strict'
import { readFileSync } from 'node:fs'
import test from 'node:test'
import { ApiError } from './appApi.ts'
import { isConversationState } from './appState.ts'
import {
  applyMcpToolProgress,
  approximateTokens,
  isMcpElicitationList,
  isMcpToolProgress,
  mcpBrowserUrl,
  mcpProgressText,
  readMcpElicitation,
  readMcpElicitations,
  retainMcpToolProgress,
  type McpElicitationField,
  type McpToolProgress,
  mcpHeaderSummary,
  mcpCompletionStatus,
  mcpPaths,
  mcpReceiptResourceLinks,
  mcpNeedsOwnCredential,
  mcpOwnCredentialNoun,
  mcpServerInUse,
  mcpServerNeedsAttention,
  mcpSuggestionKey,
  readMcpAttachResult,
  readMcpCommandPrompt,
  readMcpCompletion,
  readMcpConversationSelection,
  readMcpResourcePage,
} from './mcp.ts'
import {
  readMcpOAuthStart,
  readMcpServerResult,
  emptyMcpServerDraft,
  mcpAccountCredentialBody,
  mcpAccountCredentialsLostNote,
  mcpCredentialModeChangeNote,
  readMcpAccountOAuthStart,
  readMcpAccountServer,
  readMcpAccountServerList,
  readMcpAccountServerResult,
  listedMcpTools,
  mcpDefaultTotals,
  mcpDefinitionDiff,
  mcpSavedNotice,
  mcpSavedTestOutcome,
  mcpSaveFollowUp,
  mcpEffectiveCredentialAction,
  isMcpResourceTool,
  mcpCapabilityLabel,
  mcpConnectionOutcome,
  mcpResourceCountLabel,
  mcpSelectionChanges,
  mcpSelectionDraft,
  mcpSelectionEffect,
  mcpSelectionTotals,
  mcpServerDraft,
  mcpServerDraftChanged,
  mcpServerErrorField,
  mcpServerFenced,
  mcpServerFormUnaffected,
  mcpServerRequestBody,
  mcpServerTotals,
  mcpStatusLabel,
  mcpStatusTone,
  readMcpConnectionResult,
  readMcpPromptList,
  readMcpServer,
  readMcpServerList,
  readMcpTool,
  readMcpToolList,
  validateMcpServerDraft,
  withAllMcpTools,
  withMcpServerEnabled,
  withMcpToolEnabled,
  type McpServerDraft,
} from './mcpRegistry.ts'
import {
  mcpElicitationAnswerText,
  mcpElicitationContent,
  mcpElicitationDraft,
  mcpElicitationErrorField,
  mcpFieldLooksSecret,
  mcpUrlPresentation,
  readMcpElicitationAnswer,
  validateMcpElicitation,
} from './mcpElicitationAnswers.ts'
import { countdownText, remainingText } from './answerDeadline.ts'

const id = (n: number) => `10000000-0000-4000-8000-${String(n).padStart(12, '0')}`
const stamp = '2026-10-26T09:00:00Z'
const server = (overrides: Record<string, unknown> = {}) => ({
  id: id(1), name: 'github', url: 'https://mcp.example.com/mcp', transport: 'auto', authKind: 'bearer',
  credential: { configured: true, headerNames: [] }, oauth: null, allowPrivateNetwork: false, trustAnnotations: false, defaultEnabled: true, enabled: true,
  connectTimeoutSeconds: 30, callTimeoutSeconds: 120, resultModelBytes: 32768, status: 'connected', lastError: null,
  lastCheckedAt: stamp, protocolEra: '2026-07-28', serverInfo: { name: 'github-mcp', version: '1.2.0' }, instructions: 'Use search first.',
  offerPrompts: true, capabilities: { prompts: true, resources: true, completions: false }, promptCount: 2,
  resources: { count: 12, templateCount: 1, complete: true }, credentialMode: 'shared', accountCredentials: null,
  revision: 3, createdAt: stamp, updatedAt: stamp, ...overrides,
})
const tool = (overrides: Record<string, unknown> = {}) => ({
  name: 'create_issue', kind: 'tool', harnessName: 'github__create_issue', title: 'Create issue', description: 'Creates an issue.',
  inputSchema: { type: 'object', properties: { title: { type: 'string' } } }, outputSchema: null, annotations: { readOnlyHint: false },
  definitionSha256: 'a'.repeat(64), pendingDefinition: null, pendingSha256: null, defaultEnabled: false, readOnly: false, awaitingApproval: false, schemaError: null,
  tokenEstimate: 420, firstSeenAt: stamp, lastSeenAt: stamp, removedAt: null, ...overrides,
})
const conversationTool = (name: string, overrides: Record<string, unknown> = {}) => ({ name, kind: 'tool', harnessName: `github__${name}`, title: null,
  description: null, enabled: false, readOnly: false, tokenEstimate: 100, pending: false, unavailableReason: null, ...overrides })
const selection = (overrides: Record<string, unknown> = {}) => ({
  readOnly: false,
  servers: [
    { serverId: id(1), name: 'github', status: 'connected', lastError: null, enabled: true, credentialMode: 'shared', ownCredential: null,
      capabilities: { prompts: true, resources: true, completions: true }, offerPrompts: true, tools: [
      conversationTool('search', { enabled: true, readOnly: true, tokenEstimate: 1200 }),
      conversationTool('create_issue', { enabled: true, tokenEstimate: 800 }),
      conversationTool('broken', { enabled: true, tokenEstimate: 300, unavailableReason: 'Its input schema uses a remote $ref.' }),
    ] },
    { serverId: id(2), name: 'docs', status: 'failed', lastError: 'Connection refused', enabled: false, credentialMode: 'shared', ownCredential: null,
      capabilities: null, offerPrompts: false, tools: [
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

test('the registry says whether a server is enabled and a tool awaits approval, and refuses a response that omits it', () => {
  assert.equal(readMcpServer(server({ enabled: false })).enabled, false)
  const missingEnabled: Record<string, unknown> = server()
  delete missingEnabled.enabled
  assert.throws(() => readMcpServer(missingEnabled), /enabled/)
  assert.equal(readMcpTool(tool({ awaitingApproval: true })).awaitingApproval, true)
  const missingApproval: Record<string, unknown> = tool()
  delete missingApproval.awaitingApproval
  assert.throws(() => readMcpTool(missingApproval), /awaitingApproval/)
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
    tool({ name: 'unsafe', defaultEnabled: true, schemaError: 'Remote $ref.', tokenEstimate: 900 }), tool({ name: 'off', tokenEstimate: 50 }),
    tool({ name: 'held', defaultEnabled: true, awaitingApproval: true, tokenEstimate: 70 })] })
  assert.deepEqual(listedMcpTools(tools).map(item => item.name), ['create_issue', 'unsafe', 'off', 'held'])
  assert.deepEqual(mcpDefaultTotals(tools), { enabledTools: 1, tokenEstimate: 420 })
})

test('a connection result belongs to the tested server', () => {
  const result = readMcpConnectionResult({ server: server({ status: 'failed', lastError: '401 Unauthorized' }), tools: [tool()] }, id(1))
  assert.equal(result.server.status, 'failed')
  assert.equal(result.tools.length, 1)
  assert.throws(() => readMcpConnectionResult({ server: server(), tools: [] }, id(9)), /server\.id/)
  // `error` says why the attempt failed; a server older than the field sends none.
  assert.equal(result.error, null)
  assert.equal(readMcpConnectionResult({ server: server(), tools: [], error: null }, id(1)).error, null)
  assert.equal(readMcpConnectionResult({ server: server(), tools: [], error: 'could not list its tools' }, id(1)).error, 'could not list its tools')
  assert.throws(() => readMcpConnectionResult({ server: server(), tools: [], error: 7 }, id(1)), /error/)
})

test('a finished test or refresh is announced as a success only when it listed the server', () => {
  const result = (overrides: Record<string, unknown>, error: string | null = null) =>
    readMcpConnectionResult({ server: server(overrides), tools: [tool(), tool({ name: 'gone', removedAt: '2026-10-26T09:00:00Z' })], error }, id(1))
  const connected = { status: 'connected', lastError: null }
  assert.deepEqual(mcpConnectionOutcome('test', result(connected)), { notice: 'github: connected, 1 tool listed.', error: null })
  assert.deepEqual(mcpConnectionOutcome('refresh', result(connected)), { notice: 'github: tool list refreshed, 1 tool listed.', error: null })
  // A failed connection is shown by the server's status; nothing is announced twice.
  assert.deepEqual(mcpConnectionOutcome('refresh', result({ status: 'failed', lastError: 'refused' }, 'MCP server \'github\': refused')), { notice: null, error: null })
  assert.deepEqual(mcpConnectionOutcome('test', result({ status: 'failed', lastError: 'refused' })), { notice: null, error: null })
  // A listing that failed on a session that stays connected is shown nowhere else.
  assert.deepEqual(mcpConnectionOutcome('refresh', result(connected, 'could not list its tools')), { notice: null, error: 'could not list its tools' })
  // A server that is off can be tested: its error is the failed attempt's, or null.
  assert.deepEqual(mcpConnectionOutcome('test', result({ enabled: false, status: 'disabled', lastError: null })),
    { notice: 'github: connected, 1 tool listed. It is still off.', error: null })
  assert.deepEqual(mcpConnectionOutcome('test', result({ enabled: false, status: 'disabled', lastError: 'refused' }, 'refused')), { notice: null, error: null })
})

test('a conversation selection decodes strictly', () => {
  const decoded = readMcpConversationSelection(selection())
  assert.equal(decoded.servers[1]!.status, 'failed')
  assert.throws(() => readMcpConversationSelection(selection({ readOnly: 'no' })), /readOnly/)
  assert.equal(readMcpConversationSelection(selection({ newToolsAt: 'next_step' })).newToolsAt, 'next_step')
  assert.equal(decoded.newToolsAt, 'next_turn', 'an older server sends none')
  assert.throws(() => readMcpConversationSelection(selection({ newToolsAt: 'now' })), /newToolsAt/)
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

test('credential and URL checks are the server\'s, so a refusal never costs the typed secrets', () => {
  const headers = (rows: Array<[string, string]>) => draft({ authKind: 'headers', headers: rows.map(([name, value]) => ({ name, value })) })
  assert.match(validateMcpServerDraft(draft({ authKind: 'bearer', token: 'a b' }), null).credential!, /without spaces/)
  assert.ok(validateMcpServerDraft(draft({ authKind: 'bearer', token: 'tökén' }), null).credential)
  assert.match(validateMcpServerDraft(draft({ authKind: 'oauth', clientId: 'my client' }), null).credential!, /without spaces/)
  assert.ok(validateMcpServerDraft(draft({ authKind: 'oauth', clientId: 'client', clientSecret: 'a secret' }), null).credential)
  assert.deepEqual(validateMcpServerDraft(draft({ authKind: 'oauth', clientId: 'client', clientSecret: 's3cr~t' }), null), {})
  assert.ok(validateMcpServerDraft(headers([['X'.repeat(129), 'k']]), null).credential)
  assert.deepEqual(validateMcpServerDraft(headers([['X'.repeat(128), 'k']]), null), {})
  assert.match(validateMcpServerDraft(headers([['X-Api-Key', ' padded']]), null).credential!, /surrounding spaces/)
  assert.deepEqual(validateMcpServerDraft(headers([['Authorization', 'Basic a b']]), null), {})
  assert.ok(validateMcpServerDraft(headers([['X-Api-Key', 'v'.repeat(8193)]]), null).credential)
  assert.match(validateMcpServerDraft(headers([['Host', 'evil']]), null).credential!, /sets the Host header itself/)
  assert.ok(validateMcpServerDraft(headers([['Mcp-Param-Region', 'eu']]), null).credential)
  assert.match(validateMcpServerDraft(headers(Array.from({ length: 33 }, (_, index) => [`X-H${index}`, 'v'] as [string, string])), null).credential!, /At most 32/)
  assert.match(validateMcpServerDraft(draft({ url: 'https://mcp.example.com/mcp#tools' }), null).url!, /fragment/)
})

test('a form goes on after the server was switched, and not after a change of what it edits', () => {
  const base = readMcpServer(server())
  assert.equal('enabled' in mcpServerRequestBody(mcpServerDraft(base), base), false)
  assert.equal(mcpServerFormUnaffected(base, readMcpServer(server({ enabled: false, status: 'disabled', revision: 4 }))), true)
  for (const change of [{ url: 'https://other.example/mcp' }, { callTimeoutSeconds: 60 }, { defaultEnabled: false },
    { credential: { configured: false, headerNames: [] } }])
    assert.equal(mcpServerFormUnaffected(base, readMcpServer(server({ ...change, revision: 4 }))), false, JSON.stringify(change))
})

test('a new server sends its credential only when it has one', () => {
  assert.deepEqual(mcpServerRequestBody(draft(), null), { name: 'github', url: 'https://mcp.example.com/mcp', transport: 'auto', authKind: 'none',
    allowPrivateNetwork: false, trustAnnotations: false, defaultEnabled: false, offerPrompts: true, connectTimeoutSeconds: 30, callTimeoutSeconds: 120,
    resultModelBytes: 32768, credentialMode: 'shared' })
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
    ['Sign-in required', 'checking'], ['Off', ''], ['Not checked', '']])
})

test('token estimates are shown approximately', () => {
  // The same examples pin the /mcp command's formatter (McpUnitTests.TheMcpCommandShowsTokenEstimatesAsThePanelDoes).
  assert.deepEqual([0, 1, 999, 1000, 1049, 1050, 1150, 1250, 3140, 12_345, 99_949, 99_950, 100_499, 100_500, 250_000].map(approximateTokens),
    ['~0 tokens', '~1 token', '~999 tokens', '~1k tokens', '~1k tokens', '~1.1k tokens', '~1.2k tokens', '~1.3k tokens', '~3.1k tokens',
      '~12.3k tokens', '~99.9k tokens', '~100k tokens', '~100k tokens', '~101k tokens', '~250k tokens'])
})

test('a decoding failure tells the person what happened and what to do, and keeps the field for diagnosis', () => {
  assert.throws(() => readMcpServerList([server()]), (failure: unknown) => {
    assert.ok(failure instanceof Error)
    assert.equal(failure.message, 'The MCP data could not be read: the server’s answer was not in the expected form (body). '
      + 'Reload the page; if it keeps happening, the web app and the server are different versions.')
    assert.equal(failure.cause, 'body')
    return true
  })
})

test('a saved server is tested or led to its sign-in when its connection settings changed', () => {
  const saved = readMcpServer(server())
  const draft = mcpServerDraft(saved)
  const oauthState = { signedIn: false, issuer: null, scope: null, expiresAt: null, redirectUri: 'https://harness.example.com/api/mcp/oauth/callback',
    unavailableReason: null, pendingFlow: null, stepUpScope: null }
  const signedOut = readMcpServer(server({ authKind: 'oauth', status: 'sign_in_required', oauth: oauthState }))
  const signedIn = readMcpServer(server({ authKind: 'oauth', status: 'connected', oauth: { ...oauthState, signedIn: true } }))
  // A new server: tested, or led to sign-in when it uses OAuth.
  assert.equal(mcpSaveFollowUp(emptyMcpServerDraft(), null, saved), 'test')
  assert.equal(mcpSaveFollowUp(emptyMcpServerDraft(), null, signedOut), 'sign-in')
  // An edit: only when what the connection uses changed.
  assert.equal(mcpSaveFollowUp(draft, saved, saved), null)
  // Harness does not contact a server that is off by itself.
  assert.equal(mcpSaveFollowUp(draft, saved, { ...saved, url: 'https://other.example/mcp', enabled: false, status: 'disabled' }), null)
  assert.equal(mcpSaveFollowUp(draft, saved, { ...saved, defaultEnabled: !saved.defaultEnabled, callTimeoutSeconds: 300, revision: saved.revision + 1 }), null)
  for (const change of [{ url: 'https://other.example/mcp' }, { transport: 'sse' as const }, { allowPrivateNetwork: !saved.allowPrivateNetwork }])
    assert.equal(mcpSaveFollowUp(draft, saved, { ...saved, ...change }), 'test', JSON.stringify(change))
  assert.equal(mcpSaveFollowUp({ ...draft, credentialAction: 'replace', token: 'secret' }, saved, { ...saved, revision: saved.revision + 1 }), 'test')
  assert.equal(mcpSaveFollowUp(mcpServerDraft(signedIn), signedIn, { ...signedOut, url: 'https://other.example/mcp' }), 'sign-in')
  assert.equal(mcpSaveFollowUp(mcpServerDraft(signedIn), signedIn, { ...signedIn, transport: 'sse' }), 'test')

  assert.equal(mcpSavedNotice(true, signedOut, 'sign-in'), 'github added. Sign in below to list its tools.')
  assert.equal(mcpSavedNotice(false, signedOut, 'sign-in'), 'github: settings saved. Sign in below to use its tools.')
  assert.equal(mcpSavedNotice(true, { ...signedOut, oauth: { ...signedOut.oauth!, redirectUri: null, unavailableReason: 'No callback.' } }, 'sign-in'),
    'github added. Sign-in is unavailable; the Sign-in section below says why.')
  assert.equal(mcpSavedNotice(false, saved, null), 'github: settings saved.')
  assert.equal(mcpSavedNotice(true, saved, null), 'github added. Test the connection to list its tools.')

  const result = (overrides: Record<string, unknown>, error: string | null = null) =>
    readMcpConnectionResult({ server: server(overrides), tools: [tool()], error }, id(1))
  assert.deepEqual(mcpSavedTestOutcome(true, result({ status: 'connected', lastError: null })),
    { notice: 'github added. Connection test: connected, 1 tool listed.', error: null })
  assert.deepEqual(mcpSavedTestOutcome(false, result({ status: 'connected', lastError: null })),
    { notice: 'github: settings saved. Connection test: connected, 1 tool listed.', error: null })
  assert.deepEqual(mcpSavedTestOutcome(true, result({ status: 'failed', lastError: 'Connection refused.' }, 'MCP server \'github\': Connection refused.')),
    { notice: 'github added.', error: 'The connection test failed: Connection refused. Check the URL and authentication below, then test again.' })
  assert.deepEqual(mcpSavedTestOutcome(false, result({ status: 'connected', lastError: null }, 'could not list its tools')),
    { notice: 'github: settings saved.', error: 'could not list its tools' })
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

test('the panel says when a change takes effect and what a new tool costs a running agent', () => {
  assert.equal(mcpSelectionEffect('next_turn', 41_200), 'Switched-off tools stop at once. New tools are available from the next turn.')
  assert.equal(mcpSelectionEffect('next_step', 41_200),
    'Switched-off tools stop at once. New tools reach the running agent at its next step; its prompt is then read again once (~41.2k tokens).')
  assert.match(mcpSelectionEffect('next_step', null), /read again once\.$/)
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
  // The server switch is sent only where it changed: `enabled: true` is refused for a server an Administrator
  // removed, and unchecking one of its tools must still work.
  assert.deepEqual(mcpSelectionChanges(view, draft), { servers: [
    { serverId: id(1), tools: [{ name: 'create_issue', enabled: false }] },
    { serverId: id(2), enabled: true, tools: [] },
  ] })
  assert.equal(mcpServerFenced(github), false)
  assert.equal(mcpServerFenced({ ...github, status: 'disabled' }), true)
  draft = withAllMcpTools(draft, github, false)
  assert.deepEqual(mcpSelectionChanges(view, draft)?.servers[0], { serverId: id(1), tools: [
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
  assert.deepEqual(mcpHeaderSummary(view), { text: '1 of 2 on', short: '1/2' })
  // A switch on its way to the server counts already; a server that is off for everyone does not.
  assert.equal(mcpHeaderSummary(view, new Map([[view.servers[1]!.serverId, true]])).text, '2 of 2 on')
  assert.equal(mcpHeaderSummary(view, new Map([[view.servers[0]!.serverId, false]])).text, 'Off')
  assert.equal(mcpHeaderSummary({ ...view, servers: view.servers.map(server => ({ ...server, status: 'disabled' })) }).text, 'Off')
  assert.equal(mcpHeaderSummary(readMcpConversationSelection({ readOnly: false, servers: [], totals: { enabledTools: 0, tokenEstimate: 0 } })).text, 'No servers')
  // A failing server needs attention only while it is on.
  assert.equal(mcpServerNeedsAttention(view.servers[1]!), false)
  assert.equal(mcpServerNeedsAttention({ ...view.servers[1]!, enabled: true }), true)
  // One that an Administrator switched off is as intended; one that was removed, where this conversation still has it on, is not.
  assert.equal(mcpServerNeedsAttention({ ...view.servers[1]!, enabled: true, status: 'disabled' }), false)
  assert.equal(mcpServerNeedsAttention({ ...view.servers[1]!, enabled: true, status: 'disabled', removed: true }), true)
  assert.equal(mcpServerNeedsAttention({ ...view.servers[1]!, enabled: false, status: 'disabled', removed: true }), false)
  assert.deepEqual([{ enabled: true, status: 'connected' as const }, { enabled: false, status: 'connected' as const }, { enabled: true, status: 'disabled' as const }]
    .map(state => mcpServerInUse({ ...view.servers[1]!, ...state })), [true, false, false])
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
    execJobs: [], interactiveSessions: [], compactions: [], taskLedger: null }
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
  // A required text is always sent, so its minimum applies to an empty one.
  assert.deepEqual(validateMcpElicitation(fields, start), { repo: 'Enter at least 3 characters.', priority: 'Choose an option.' })
  const filled = { ...start, repo: 'abc', priority: 'high' }
  assert.deepEqual(validateMcpElicitation(fields, filled), {})
  const problems = (change: Record<string, unknown>) => validateMcpElicitation(fields, { ...filled, ...change } as never)
  // Lengths are code points (JSON Schema), as the server measures them: an astral character counts once.
  assert.deepEqual(problems({ repo: '😀😀😀' }), {})
  assert.deepEqual(problems({ repo: '😀😀😀😀😀' }), {})
  assert.match(problems({ repo: '😀😀😀😀😀😀' }).repo!, /at most 5/)
  assert.match(problems({ repo: '😀a' }).repo!, /at least 3/)
  assert.match(problems({ repo: 'ab' }).repo!, /at least 3/)
  assert.match(problems({ repo: 'abcdef' }).repo!, /at most 5/)
  assert.ok(problems({ email: 'not-an-email' }).email)
  assert.ok(problems({ email: 'me@localhost' }).email, 'the server requires a dot in the domain')
  assert.deepEqual(problems({ email: 'me@example.com' }), {})
  const unbounded = [field({ name: 'note' })]
  assert.deepEqual(validateMcpElicitation(unbounded, { note: 'n'.repeat(10_000) }), {})
  assert.match(validateMcpElicitation(unbounded, { note: 'n'.repeat(10_001) }).note!, /at most 10,000 UTF-16 code units/)
  // The storage bound stays in UTF-16 code units: 5,000 emoji fill it.
  assert.deepEqual(validateMcpElicitation(unbounded, { note: '😀'.repeat(5_000) }), {})
  assert.match(validateMcpElicitation(unbounded, { note: `${'😀'.repeat(5_000)}a` }).note!, /UTF-16 code units/)
  // Text the server cannot store (an unpaired surrogate, NUL) is refused like the server does.
  for (const note of ['\uD800', 'a\uDC00', '\uDC00\uD800', 'a\u0000b'])
    assert.ok(validateMcpElicitation(unbounded, { note }).note, JSON.stringify(note))
  assert.deepEqual(validateMcpElicitation(unbounded, { note: '\uD83D\uDE00' }), {})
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
  assert.ok(problems({ at: '2026-10-27T14:30Z' }).at, 'RFC 3339 requires seconds')
  assert.deepEqual(problems({ at: '2026-10-27T14:30:00.1234567Z' }), {})
  assert.match(problems({ count: '2.5' }).count!, /whole number/)
  // A whole number in any notation is sent as that JSON number, as the server takes it.
  assert.deepEqual(problems({ count: '1.0' }), {})
  assert.deepEqual(problems({ count: '1e1' }), {})
  assert.deepEqual(mcpElicitationContent(fields, { ...filled, count: '1e1' }).count, 10)
  assert.match(problems({ count: '' }).count!, /required/)
  assert.match(problems({ count: '+3' }).count!, /whole number/)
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
  // A required text is present when empty (MCP and JSON Schema `required`); its own rules still apply.
  const note = [field({ name: 'note', required: true })]
  assert.deepEqual(validateMcpElicitation(note, { note: '' }), {})
  assert.deepEqual(mcpElicitationContent(note, { note: '' }), { note: '' })
  assert.equal(mcpElicitationAnswerText(note[0]!, { note: '' }), 'Empty answer')
  assert.match(validateMcpElicitation([field({ name: 'note', required: true, minLength: 1 })], { note: '' }).note!, /at least 1 character\./)
  assert.match(validateMcpElicitation([field({ name: 'mail', required: true, format: 'email' })], { mail: '' }).mail!, /email/)
  // An optional text left empty is not answered.
  assert.deepEqual(mcpElicitationContent([field({ name: 'note', minLength: 2 })], { note: '' }), {})
})

test('whole numbers beyond 2^53 are taken only when typed exactly, never rounded', () => {
  const count = [field({ name: 'count', type: 'integer' })]
  assert.match(validateMcpElicitation(count, { count: '9007199254740993' }).count!, /whole number/, '2^53 + 1 is not a double')
  assert.deepEqual(validateMcpElicitation(count, { count: '9007199254740992' }), {})
  assert.deepEqual(validateMcpElicitation(count, { count: '100000000000000000000' }), {})
  assert.deepEqual(validateMcpElicitation(count, { count: '1e20' }), {}, '10^20 is a double exactly')
  assert.match(validateMcpElicitation(count, { count: '1e300' }).count!, /whole number/, '10^300 is not a double')
  assert.deepEqual(validateMcpElicitation(count, { count: BigInt(1e300).toString() }), {}, 'the double nearest 10^300, in digits')
  assert.match(validateMcpElicitation(count, { count: '9007199254740993.5' }).count!, /whole number/)
  assert.match(validateMcpElicitation(count, { count: '1e400' }).count!, /whole number/)
  // The refusal of an inexact large whole number says why, instead of asking for a whole number.
  assert.match(validateMcpElicitation(count, { count: '9007199254740993' }).count!, /too large to send exactly/)
  assert.match(validateMcpElicitation(count, { count: '1e300' }).count!, /too large to send exactly/)
  assert.equal(validateMcpElicitation(count, { count: '2.5' }).count, 'Enter a whole number.')
  assert.equal(validateMcpElicitation(count, { count: '1e400' }).count, 'Enter a whole number.')
  assert.equal(mcpElicitationContent(count, { count: '9007199254740992' }).count, 2 ** 53)
  // A whole default the server accepted starts in exact digits and is valid as it stands.
  const huge = [field({ name: 'count', type: 'integer', default: 1e300 })]
  assert.deepEqual(validateMcpElicitation(huge, mcpElicitationDraft(huge)), {})
  assert.equal(mcpElicitationContent(huge, mcpElicitationDraft(huge)).count, 1e300)
  assert.equal(readMcpElicitation(formRequest({ fields: huge })).fields![0]!.default, 1e300, 'integer defaults are any whole number')
})

// The vectors the server's McpElicitationTests validates too (one contract, two implementations).
type AnswerValue = string | number | boolean | string[] | { repeat: string; count: number; suffix: string }
type AnswerGroup = { name: string; field: Partial<McpElicitationField>; accept?: AnswerValue[]; reject?: AnswerValue[]; absent?: 'accept' | 'reject' }
const answerVectors = JSON.parse(readFileSync(new URL('../../tests/fixtures/mcp-elicitation-answers.json', import.meta.url), 'utf8')) as { groups: AnswerGroup[] }

test('answers are accepted and refused exactly as the server does (shared vectors)', () => {
  assert.ok(answerVectors.groups.length >= 15)
  for (const group of answerVectors.groups) {
    const [decoded] = readMcpElicitation(formRequest({ fields: [field({ name: 'f', ...group.field })] })).fields!
    const fields = [decoded!]
    const expand = (value: AnswerValue) =>
      typeof value === 'object' && !Array.isArray(value) ? value.repeat.repeat(value.count) + value.suffix : value
    // What the owner types: numbers in exact digits (as the server would read them back).
    const typed = (value: string | number | boolean | string[]) =>
      typeof value === 'number' ? Number.isSafeInteger(value) || !Number.isInteger(value) ? String(value) : BigInt(value).toString() : value
    for (const [verdict, values] of [[true, group.accept ?? []], [false, group.reject ?? []]] as const)
      for (const raw of values) {
        const value = expand(raw)
        const draft = { f: typed(value) }
        const problems = validateMcpElicitation(fields, draft)
        assert.equal(problems.f === undefined, verdict, `${group.name}: ${JSON.stringify(value).slice(0, 60)} ${problems.f ?? ''}`)
        if (verdict) assert.deepEqual(mcpElicitationContent(fields, draft), { f: value }, `${group.name}: content of ${JSON.stringify(value).slice(0, 60)}`)
      }
    if (group.absent !== undefined) {
      const empty = mcpElicitationDraft([{ ...decoded!, default: null }])
      assert.deepEqual(mcpElicitationContent(fields, empty), {}, `${group.name}: left out`)
      assert.equal(Object.keys(validateMcpElicitation(fields, empty)).length === 0, group.absent === 'accept', `${group.name}: absent`)
    }
  }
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
  assert.equal(remainingText(expires, at(35)), '35 s left')
  assert.equal(remainingText(expires, at(0) - 1), '1 s left')
  assert.equal(remainingText(expires, at(245)), '4 min 05 s left')
  assert.equal(remainingText(expires, at(3_900)), '1 h 05 min left')
  assert.equal(remainingText(expires, at(0)), 'Expired')
  assert.equal(remainingText(expires, at(-5)), 'Expired')
  assert.deepEqual([300, 252, 9, 0, -5, 3_852].map(seconds => countdownText(expires, at(seconds))),
    ['5:00', '4:12', '0:09', '0:00', '0:00', '1:04:12'])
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

// ---- Per-account credentials (docs/mcp.md#per-account-credentials) ----

test('a server carries its credential mode and, exactly when per-account, the count of accounts that signed in', () => {
  assert.deepEqual([readMcpServer(server()).credentialMode, readMcpServer(server()).accountCredentials], ['shared', null])
  const perAccount = readMcpServer(server({ credentialMode: 'per_account', accountCredentials: { count: 3, own: true }, credential: { configured: false, headerNames: [] } }))
  assert.deepEqual([perAccount.credentialMode, perAccount.accountCredentials], ['per_account', { count: 3, own: true }])
  assert.throws(() => readMcpServer(server({ credentialMode: 'per_account' })), /accountCredentials/)
  assert.throws(() => readMcpServer(server({ accountCredentials: { count: 1, own: false } })), /accountCredentials/)
  assert.throws(() => readMcpServer(server({ credentialMode: 'each' })), /credentialMode/)
  assert.throws(() => readMcpServer(server({ credentialMode: 'per_account', accountCredentials: { count: -1, own: false } })), /accountCredentials\.count/)
  const { credentialMode: _, ...withoutMode } = server()
  assert.throws(() => readMcpServer(withoutMode), /credentialMode/)
})

test('the server form sends the mode, takes no shared static credential per account and says what a switch deletes before saving', () => {
  const shared = readMcpServer(server())
  const base = mcpServerDraft(shared)
  assert.equal(base.credentialMode, 'shared')
  assert.equal(emptyMcpServerDraft().credentialMode, 'shared', 'a new server is shared unless set otherwise')
  assert.equal(mcpCredentialModeChangeNote(base, shared), null)
  // Shared with a stored token → per account: the stored credential goes, nothing is entered, and the form is changed.
  const toPerAccount = { ...base, credentialMode: 'per_account' as const }
  assert.equal(mcpServerDraftChanged(toPerAccount, shared), true)
  assert.equal(mcpEffectiveCredentialAction(toPerAccount, shared), 'keep')
  assert.deepEqual(validateMcpServerDraft(toPerAccount, shared), {})
  assert.deepEqual([mcpServerRequestBody(toPerAccount, shared).credentialMode, mcpServerRequestBody(toPerAccount, shared).credential], ['per_account', { action: 'keep' }])
  assert.match(mcpCredentialModeChangeNote(toPerAccount, shared)!, /^Saving deletes the stored shared credential and closes every account’s connection/)
  assert.match(mcpCredentialModeChangeNote(toPerAccount, shared)!, /Account → MCP servers/)
  // A signed-in shared oauth server: the shared sign-in goes, a pre-registered client stays.
  const oauth = readMcpServer(server({ authKind: 'oauth', oauth: { signedIn: true, issuer: 'https://auth.example', scope: null, expiresAt: null,
    redirectUri: 'https://harness.example/api/mcp/oauth/callback', unavailableReason: null, pendingFlow: null, stepUpScope: null } }))
  const oauthNote = mcpCredentialModeChangeNote({ ...mcpServerDraft(oauth), credentialMode: 'per_account' }, oauth)!
  assert.match(oauthNote, /deletes the shared sign-in/)
  assert.match(oauthNote, /The pre-registered client stays\.$/)
  // Per account needs a method.
  assert.match(validateMcpServerDraft({ ...toPerAccount, authKind: 'none' }, shared).authKind!, /Per-account credentials need a method/)
  // Per account → shared: every account's credential goes (the count is named) and the shared one must be entered.
  const perAccount = readMcpServer(server({ credentialMode: 'per_account', accountCredentials: { count: 2, own: false }, credential: { configured: false, headerNames: [] } }))
  const toShared = { ...mcpServerDraft(perAccount), credentialMode: 'shared' as const }
  assert.match(mcpCredentialModeChangeNote(toShared, perAccount)!, /^Saving deletes the credential each of the 2 accounts entered for this server/)
  assert.equal(mcpEffectiveCredentialAction(toShared, perAccount), 'replace')
  assert.match(validateMcpServerDraft(toShared, perAccount).credential!, /Enter the bearer token/)
  const one = readMcpServer(server({ credentialMode: 'per_account', accountCredentials: { count: 1, own: true }, credential: { configured: false, headerNames: [] } }))
  assert.match(mcpCredentialModeChangeNote({ ...mcpServerDraft(one), credentialMode: 'shared' }, one)!, /the 1 account entered/)
  // While per account, a new URL or method deletes every account's credential; other edits do not.
  assert.equal(mcpAccountCredentialsLostNote(mcpServerDraft(perAccount), perAccount), null)
  assert.equal(mcpAccountCredentialsLostNote({ ...mcpServerDraft(perAccount), callTimeoutSeconds: '60' }, perAccount), null)
  assert.match(mcpAccountCredentialsLostNote({ ...mcpServerDraft(perAccount), url: 'https://other.example.com/mcp' }, perAccount)!, /^Changing the URL deletes the credential the 2 accounts have entered/)
  assert.match(mcpAccountCredentialsLostNote({ ...mcpServerDraft(perAccount), authKind: 'headers' }, perAccount)!, /^Changing the method/)
  assert.equal(mcpAccountCredentialsLostNote(base, shared), null)
})

test('after a save, a per-account server is tested only with the Administrator’s own credential and otherwise leads to Account', () => {
  const shared = readMcpServer(server())
  const draft = { ...mcpServerDraft(shared), credentialMode: 'per_account' as const }
  const without = readMcpServer(server({ credentialMode: 'per_account', accountCredentials: { count: 0, own: false }, credential: { configured: false, headerNames: [] } }))
  assert.equal(mcpSaveFollowUp(draft, shared, without), null)
  assert.match(mcpSavedNotice(false, without, null), /Each account now enters its own credential in Account → MCP servers\. Enter yours there/)
  const withOwn = readMcpServer(server({ credentialMode: 'per_account', accountCredentials: { count: 1, own: true }, credential: { configured: false, headerNames: [] } }))
  assert.equal(mcpSaveFollowUp(draft, shared, withOwn), 'test')
  // An unrelated edit of a per-account server follows up with nothing.
  assert.equal(mcpSaveFollowUp({ ...mcpServerDraft(withOwn), callTimeoutSeconds: '60' }, withOwn, withOwn), null)
})

test('a conversation’s per-account server says whether this account signed in; without it nothing of the server counts', () => {
  const perAccount = (ownCredential: unknown, status: string | null = ownCredential === false ? 'sign_in_required' : null) => ({ ...selection().servers[0], credentialMode: 'per_account', ownCredential, ownCredentialKind: 'credential' as unknown, status })
  const needs = readMcpConversationSelection({ ...selection(), servers: [perAccount(false)], totals: { enabledTools: 0, tokenEstimate: 0 } })
  assert.equal(mcpNeedsOwnCredential(needs.servers[0]!), true)
  assert.equal(mcpServerNeedsAttention(needs.servers[0]!), true)
  // The same rule as the server: checked tools are kept but not offered.
  assert.deepEqual(mcpServerTotals(mcpSelectionDraft(needs), needs.servers[0]!), { checkedTools: 3, enabledTools: 0, tokenEstimate: 0 })
  assert.deepEqual(mcpSelectionTotals(mcpSelectionDraft(needs), needs), { enabledTools: 0, tokenEstimate: 0 })
  const has = readMcpConversationSelection({ ...selection(), servers: [perAccount(true)] })
  assert.equal(mcpNeedsOwnCredential(has.servers[0]!), false)
  assert.equal(mcpServerTotals(mcpSelectionDraft(has), has.servers[0]!).enabledTools, 2)
  assert.equal(mcpNeedsOwnCredential(readMcpConversationSelection(selection()).servers[0]!), false)
  // A boolean exactly for a per-account server.
  assert.throws(() => readMcpConversationSelection({ ...selection(), servers: [perAccount(null)] }), /ownCredential/)
  assert.throws(() => readMcpConversationSelection({ ...selection(), servers: [{ ...selection().servers[0], ownCredential: false }] }), /ownCredential/)
  assert.throws(() => readMcpConversationSelection({ ...selection(), servers: [{ ...selection().servers[0], credentialMode: 'mine' }] }), /credentialMode/)
  // What the account enters is named as Account → MCP servers names it: a credential (token or headers) or a sign-in (OAuth).
  assert.equal(mcpOwnCredentialNoun(needs.servers[0]!), 'credential')
  const oauth = readMcpConversationSelection({ ...selection(), servers: [{ ...perAccount(false), ownCredentialKind: 'sign_in' }], totals: { enabledTools: 0, tokenEstimate: 0 } })
  assert.equal(mcpOwnCredentialNoun(oauth.servers[0]!), 'sign-in')
  assert.equal(needs.servers[0]!.ownCredentialKind, 'credential')
  assert.equal(readMcpConversationSelection(selection()).servers[0]!.ownCredentialKind, null)
  // One of the two kinds exactly for a per-account server.
  assert.throws(() => readMcpConversationSelection({ ...selection(), servers: [{ ...perAccount(true), ownCredentialKind: undefined }] }), /ownCredentialKind/)
  assert.throws(() => readMcpConversationSelection({ ...selection(), servers: [{ ...perAccount(true), ownCredentialKind: 'bearer' }] }), /ownCredentialKind/)
  assert.throws(() => readMcpConversationSelection({ ...selection(), servers: [{ ...selection().servers[0], ownCredentialKind: 'sign_in' }] }), /ownCredentialKind/)
})

const accountServer = (overrides: Record<string, unknown> = {}) => ({
  serverId: id(1), name: 'tickets', authKind: 'bearer', enabled: true, revision: 3, credential: { configured: false, headerNames: [], updatedAt: null }, oauth: null,
  status: 'sign_in_required', lastError: 'MCP server \'tickets\' needs your own credential (Account → MCP servers).', ...overrides,
})
const accountOAuth = (overrides: Record<string, unknown> = {}) => ({ signedIn: false, issuer: null, scope: null, expiresAt: null, unavailableReason: null,
  pendingFlow: null, stepUpScope: null, ...overrides })

test('an account’s own credential view is decoded strictly and never carries an address', () => {
  const list = readMcpAccountServerList({ servers: [accountServer(), accountServer({ serverId: id(2), name: 'desk', authKind: 'oauth', oauth: accountOAuth() })] })
  assert.deepEqual(list.map(item => [item.name, item.authKind, item.credential.configured]), [['tickets', 'bearer', false], ['desk', 'oauth', false]])
  assert.equal('url' in list[0]!, false)
  const headers = readMcpAccountServer(accountServer({ authKind: 'headers', credential: { configured: true, headerNames: ['X-Api-Key'], updatedAt: stamp }, status: null, lastError: null }))
  assert.deepEqual(headers.credential, { configured: true, headerNames: ['X-Api-Key'], updatedAt: stamp })
  const signedIn = readMcpAccountServer(accountServer({ authKind: 'oauth', credential: { configured: true, headerNames: [], updatedAt: stamp },
    oauth: accountOAuth({ signedIn: true, issuer: 'https://auth.example', scope: 'read', expiresAt: stamp }), status: 'connected', lastError: null }))
  assert.equal(signedIn.oauth!.issuer, 'https://auth.example')
  assert.throws(() => readMcpAccountServer(accountServer({ authKind: 'none' })), /authKind/)
  // The revision a credential save is made against.
  assert.equal(readMcpAccountServer(accountServer()).revision, 3)
  assert.throws(() => readMcpAccountServer(accountServer({ revision: undefined })), /revision/)
  assert.throws(() => readMcpAccountServer(accountServer({ credential: { configured: false, headerNames: ['X-Api-Key'], updatedAt: null } })), /headerNames/)
  assert.throws(() => readMcpAccountServer(accountServer({ oauth: accountOAuth() })), /oauth/)
  assert.throws(() => readMcpAccountServer(accountServer({ authKind: 'oauth', oauth: accountOAuth({ signedIn: true }) })), /signedIn/)
  assert.throws(() => readMcpAccountServerList({ servers: [accountServer(), accountServer()] }), /duplicate/)
  assert.throws(() => readMcpAccountServerResult({ server: accountServer() }, id(9)), /serverId/)
  const flow = { authorizationUrl: 'https://auth.example/authorize?state=s', flowId: id(7), expiresAt: stamp,
    server: accountServer({ authKind: 'oauth', oauth: accountOAuth({ pendingFlow: { flowId: id(7), expiresAt: stamp } }) }) }
  assert.equal(readMcpAccountOAuthStart(flow, id(1)).authorizationUrl, flow.authorizationUrl)
  assert.throws(() => readMcpAccountOAuthStart({ ...flow, authorizationUrl: 'javascript:alert(1)' }, id(1)), /authorizationUrl/)
  assert.throws(() => readMcpAccountOAuthStart({ ...flow, flowId: null }, id(1)), /flowId/)
})

test('an account’s typed credential becomes the request body or names its problem', () => {
  assert.deepEqual(mcpAccountCredentialBody('bearer', 'my-token', []), { body: { token: 'my-token' } })
  assert.deepEqual(mcpAccountCredentialBody('bearer', '', []), { error: 'Enter your token.' })
  assert.match((mcpAccountCredentialBody('bearer', 'has space', []) as { error: string }).error, /without spaces/)
  assert.deepEqual(mcpAccountCredentialBody('headers', '', [{ name: ' X-Api-Key ', value: 'k' }]), { body: { headers: { 'X-Api-Key': 'k' } } })
  assert.ok('error' in mcpAccountCredentialBody('headers', '', [{ name: '', value: '' }]))
  assert.ok('error' in mcpAccountCredentialBody('headers', '', [{ name: 'Mcp-Session-Id', value: 'x' }]))
  assert.equal(mcpPaths.accountCredential(id(1)), `/api/account/mcp-credentials/${id(1)}`)
  assert.equal(mcpPaths.accountOAuthStart(id(1)), `/api/account/mcp-credentials/${id(1)}/oauth/start`)
})
