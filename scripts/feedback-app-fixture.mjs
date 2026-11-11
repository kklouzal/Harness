// The production App's read routes for scripts/test-feedback.mjs: one agent with a conversation whose transcript has
// Markdown, a table and a code block (what a screenshot must reproduce), the Settings and Memory Wiki reads, and the
// session routes. No provider, no persisted data; every other API path is reported as unexpected.
import { companionFixtureBody } from './companion-test-fixture.mjs'
import { attentionPage } from './attention-test-fixture.mjs'
import { authState, fixtureUserId, installSessionRoutes } from './session-test-fixture.mjs'

export const agentId = '11111111-1111-4111-8111-111111111111'
export const conversationId = '22222222-2222-4222-8222-222222222222'
const providerId = '33333333-3333-4333-8333-333333333333'
const stamp = '2026-11-08T12:00:00Z'

const transcript = [
  'The release check **passed**. Summary:',
  '',
  '- build: `dotnet build` succeeded',
  '- tests: 1,204 passed, *none* skipped',
  '',
  '| Gate | Result |',
  '|---|---|',
  '| Format | clean |',
  '| Web | passed |',
  '',
  '```ts',
  'export function captureViewport(scale: number): Promise<Blob> {',
  "  return render(document.body, { scale, background: '#0b0f10' })",
  '}',
  '```',
].join('\n')

const messages = [
  { id: '40000000-0000-4000-8000-000000000001', conversationId, runId: null, runSequence: null, role: 'user', content: 'Did the release check pass?', createdAt: stamp },
  { id: '40000000-0000-4000-8000-000000000002', conversationId, runId: null, runSequence: null, role: 'assistant', content: transcript, createdAt: stamp },
]
const conversation = { id: conversationId, ownerUserId: fixtureUserId, agentId, title: 'Release check', providerId, providerName: 'Fixture provider',
  selectedModel: 'fixture-model', reasoningEffort: null, projectId: null, parentConversationId: null }
const plugin = { type: 'tensorfold', displayName: 'TensorFold', capabilities: 1, capabilityNames: ['health'], supportedPurposes: ['chat', 'feedbackCuration'],
  configurationFields: [{ key: 'baseUrl', label: 'Base URL', kind: 'httpUrl', required: true, helpText: null, minimum: null, maximum: null,
    maximumLength: 2000, projectionName: 'baseUrl' }] }
// Its address is a public host name, so Settings warns that feedback curation would send feedback outside the network.
const provider = { id: providerId, name: 'Fixture provider', type: 'tensorfold', baseUrl: 'https://fixture.example/v1', model: 'fixture-model', requestTimeoutSeconds: 60,
  enabled: true, displayOrder: 0, embeddingDimensions: null, configuration: { baseUrl: 'https://fixture.example/v1' }, isDefaultChat: true, isDefaultCompaction: false,
  isDefaultMemoryCurator: false, isDefaultEmbedding: false, isDefaultSpeechToText: false, isDefaultTextToSpeech: false, isDefaultImageGeneration: false,
  isDefaultGoalLedger: false, isDefaultSkillLearning: false, isDefaultFeedbackCuration: false, leavesNetwork: true,
  credential: { configured: false, kind: 'none', username: null } }
/** The Feedback curation role's selections, in order (PUT selects, DELETE clears). */
export const curationRoleRequests = []
export { providerId }
const settings = { reservedCompletionTokens: 4096, foregroundExecTimeoutSeconds: 120, backgroundExecTimeoutSeconds: 3600, interactiveSessionLimit: 4,
  archiveSummaryTargetCharacters: 4000, recentSummaryTargetCharacters: 8000, goalLedgerMaxTokens: 16384, goalLedgerMode: 'disabled', goalLedgerEnableThinking: false,
  compactionEnableThinking: false, goalLedgerPromptCaching: true, compactionPromptCaching: true, memoryPromptCaching: true, skillLearningPromptCaching: true, revision: 7 }
const storage = { minimumAgeDays: 120, eligibleBefore: stamp, databaseBytes: 1024, messageCount: 2, messageBytes: 20,
  attachedFileCount: 0, attachedFileBytes: 0, stagedFileCount: 0, stagedFileBytes: 0, eligibleStagedFileCount: 0, eligibleStagedFileBytes: 0,
  semanticIndexCount: 0, semanticIndexBytes: 0, eligibleSemanticIndexCount: 0, retiredSemanticIndexCount: 0,
  wikiPageCount: 0, wikiBytes: 0, dreamBacklog: 0, channelPayloadCount: 0, channelPayloadBytes: 0,
  eligibleChannelPayloadCount: 0, canonicalHistoryAutomaticDeletion: false, pendingManagedCopyRetirements: 0, blockedManagedCopyRetirements: 0 }

// The Memory Wiki's status for an agent with one page and nothing pending (shape as test-app-shell.mjs's fixture).
const maintenance = {
  curation: { readyExplicit: 0, readyDream: 0, delayed: 0, processing: 0, failed: 0, oldestReadyAt: null, nextRetryAt: null,
    state: 'idle', completed: 1, applied: 1, alreadyRepresented: 0, notRetained: 0, headLastError: null, failedErrors: [] },
  pageCount: 1, dreamBacklog: 0, pendingDreamPages: 0, delayedDreamPages: 0, stageOnePages: 0, stageTwoPages: 0,
  stageThreePages: 0, activeDreamTranscripts: 0, unprocessableDreamMessages: 0, messageAgeHours: 6, maintenanceTimeZone: 'America/Phoenix', consolidationAssuranceDays: 30,
  consolidationTargetCatchUpDays: 7, consolidationHardCallLimit: 64, consolidationProgress: null, transcripts: [],
  dream: { status: 'succeeded', cutoffAt: stamp, conversationId: null, providerCalls: 1, callLimit: null, processedCount: 0,
    skippedCount: 0, targetRevision: null, targetPageCount: 0, databasePages: 0, databasePageLimit: null, candidateCount: 0,
    ambiguousCount: 0, chunkCount: 0, consolidationComplete: true, embeddingUnavailable: false, attempts: 1,
    lastError: null, completedAt: stamp, lastSucceededAt: stamp, nextDueAt: stamp },
  consolidation: null,
}
const wikiPage = { id: '50000000-0000-4000-8000-000000000001', path: 'release/checklist', title: 'Release checklist', createdAt: stamp, updatedAt: stamp }

/**
 * Registers the App's read routes. `feedback(request, url)` answers every /api/feedback and /api/admin/feedback request
 * (or returns null for an unexpected one); `role` is the signed-in account's. Unexpected requests are pushed to `errors`.
 */
export async function installAppFixture(page, { origin, errors, feedback, role = 'Administrator' }) {
  await page.route('**/*', async (route) => {
    const request = route.request(), url = new URL(request.url()), pathname = url.pathname
    if (url.origin !== origin) { errors.push('Unexpected external request ' + url.origin); return route.abort() }
    if (!pathname.startsWith('/api/')) return route.continue()
    if (pathname === `/api/providers/default-feedback-curation/${providerId}` && request.method() === 'PUT'
      || pathname === '/api/providers/default-feedback-curation' && request.method() === 'DELETE') {
      curationRoleRequests.push(`${request.method()} ${pathname}`)
      provider.isDefaultFeedbackCuration = request.method() === 'PUT'
      return route.fulfill({ status: 204 })
    }
    if (pathname.startsWith('/api/feedback') || pathname.startsWith('/api/admin/feedback')) {
      const answer = await feedback(request, url)
      if (answer) return route.fulfill(answer)
      errors.push('Unexpected feedback request: ' + request.method() + ' ' + pathname + url.search)
      return route.fulfill({ status: 404, json: { error: 'Unexpected fixture route' } })
    }
    const json = (value) => route.fulfill({ json: value })
    switch (pathname) {
      case '/api/health/live': return json({ status: 'live' })
      case '/api/health/ready': return json({ status: 'ready', database: 'ready' })
      case '/api/provider/status': return json({ provider: 'Fixture', model: 'fixture-model', status: 'reachable', contextMaximum: 8192,
        contextCapabilityStatus: 'available', compatibilityStatus: 'compatible', reservedCompletionTokens: 4096, exactPromptCountingStatus: 'not_probed' })
      case '/api/provider-outages': return json([])
      case '/api/agents': return json([{ id: agentId, ownerUserId: fixtureUserId, name: 'Fixture agent', systemPrompt: 'Prompt', stepLimit: null }])
      case '/api/provider-plugins': return json([plugin])
      case '/api/providers': return json([{ ...provider, scope: 'instance' }])
      case '/api/admin/providers': return json({ providers: [provider], unavailableDefaultRoles: [] })
      case '/api/notifications/state/v2': return json(attentionPage(url))
      case '/api/push/configuration': return json({ available: false, publicKey: null, reminderSeconds: 900, secureContextRequired: true })
      case '/api/settings': return json(settings)
      case '/api/goal-ledger/status': return json({ mode: 'disabled', observes: false, activeForAll: false, canaryOwnerCount: 0, canaryConversationCount: 0,
        providerConfigured: false, providerEligible: false, providerId: null, providerName: null, providerModel: null })
      case '/api/https': return json({ supported: false, configured: false, hostname: null, state: 'unsupported', message: null, httpsUrl: null, externalAddress: null,
        notBefore: null, notAfter: null, renewAt: null, caCertificateAvailable: false, caNotAfter: null, certificateDurationDays: 825, certificateRenewBeforeDays: 95 })
      case '/api/storage': return json(storage)
      case '/api/skills/settings': return json({ mode: 'disabled' })
      case `/api/agents/${agentId}/conversations`: return json([conversation])
      case `/api/conversations/${conversationId}/history-window`: return json({ fromRunId: null })
      case `/api/conversations/${conversationId}/messages`: return json(messages)
      case `/api/conversations/${conversationId}/execution-scopes`: return json({ selectionRequired: false, scopes: [] })
      case `/api/conversations/${conversationId}/mcp`: return json({ readOnly: false, servers: [], totals: { enabledTools: 0, tokenEstimate: 0 } })
      case `/api/conversations/${conversationId}/context-estimate`: return json({ contextMaximum: 8192, currentPromptTokens: 100, promptTokens: 100,
        candidateMessageTokens: 0, availableTokens: 8092 })
      case `/api/providers/${providerId}/models`: return json({ providerId, providerType: 'tensorfold', availability: 'available', error: null,
        connectionStatus: 'reachable', models: [{ id: 'fixture-model', name: null, displayName: null, description: null, contextMaximum: 8192,
          supportedReasoningEfforts: null, defaultReasoningEffort: null, inputModalities: ['text'], isDefault: true }] })
      case `/api/agents/${agentId}/memory-wiki/maintenance`: return json(maintenance)
      case `/api/agents/${agentId}/memory-wiki/directory`: return json({ pages: [wikiPage], hasMore: false, nextCursor: null })
      case `/api/agents/${agentId}/memory-wiki/pages/${wikiPage.id}`: return json({ ...wikiPage,
        markdown: '# Release checklist\n\n1. Build\n2. Test\n3. Deploy\n\n> Keep the dump before a schema change.' })
      // Link inspection is not part of what feedback exercises; the Wiki reports it unavailable, as test-app-shell.mjs's does.
      case `/api/agents/${agentId}/memory-wiki/pages/${wikiPage.id}/links`: return route.fulfill({ status: 503, json: { error: 'Link inspection unavailable' } })
      case '/api/me': return json({ id: fixtureUserId, displayName: 'Fixture user' })
      case `/api/agents/${agentId}/memory-index`: return json({ pending: 0, running: 0, retrying: 0, quarantined: 0, maxAttempts: 8, failures: [] })
      case `/api/providers/${providerId}/status`: return json({ providerId, status: 'reachable', metadata: null })
    }
    if (['runs', 'tool-executions', 'reasoning-messages', 'exec-jobs', 'compactions', 'attachments', 'subagents', 'terminals', 'context-injections',
      'maintenance-failures', 'goals'].some((tail) => pathname === `/api/conversations/${conversationId}/${tail}`)
      || ['/api/channel-plugins', '/api/channel-accounts', '/api/channel-bindings', '/api/command-templates', '/api/rules', '/api/language-packs',
        '/api/mcp/servers', '/api/skills'].includes(pathname)) return json([])
    if (pathname === `/api/conversations/${conversationId}/pending-wake`) return json({ wake: null })
    const companion = companionFixtureBody(pathname, request.method())
    if (companion) return json(companion)
    errors.push('Unexpected API request: ' + request.method() + ' ' + pathname)
    return route.fulfill({ status: 404, json: { error: 'Unexpected fixture route' } })
  })
  await installSessionRoutes(page, { auth: () => authState({ user: { ...authState().user, role } }) })
  // The session fixture answers the badge's poll with zero; this script's feedback model answers it instead.
  await page.route('**/api/admin/feedback/summary', async (route) => route.fulfill(await feedback(route.request(), new URL(route.request().url()))))
}
