import assert from 'node:assert/strict'
import test from 'node:test'
import { latestRequestGuard } from './appState.ts'
import { AcknowledgedResponseError, jsonRequest } from './appApi.ts'
import { reservePercentage } from './runtimeSettings.ts'
import {
  decodeProviderPlugins, decodeProviders, providerDraft, providerRequest, providerSupports,
  reorderedProviderIds, validateProviderDraft,
} from './providerRegistry.ts'
import { createProviderListLoader, createProviderRegistryActions, createRuntimeSettingsActions } from './settingsActions.ts'

// The shell's provider-list loader and the settings owner's actual actions, all
// created from one controlled environment exactly as one render creates them.
function create(environment: Record<string, any>): Record<string, (...args: any[]) => any> {
  const loadProviders = createProviderListLoader(environment as never)
  return {
    loadProviders,
    ...createProviderRegistryActions({ ...environment, loadProviders } as never),
    ...createRuntimeSettingsActions(environment as never),
  }
}
const idA = '10000000-0000-0000-0000-000000000001', idB = '10000000-0000-0000-0000-000000000002'
const plugins = decodeProviderPlugins([{
  type: 'codex', displayName: 'Codex', capabilities: 0, capabilityNames: ['health'],
  supportedPurposes: ['chat'], configurationFields: [],
}])
const provider = (id: string, order = 0) => ({
  id, name: id === idA ? 'Provider A' : 'Provider B', type: 'codex', baseUrl: null,
  model: 'test-model', requestTimeoutSeconds: 120, enabled: true, displayOrder: order,
  configuration: {}, embeddingDimensions: null,
  isDefaultChat: false, isDefaultCompaction: false, isDefaultMemoryCurator: false,
  isDefaultEmbedding: false, isDefaultSpeechToText: false, isDefaultTextToSpeech: false,
  isDefaultGoalLedger: false, isDefaultImageGeneration: false, isDefaultSkillLearning: false,
  credential: { configured: false, kind: 'none', username: null },
})
const flush = () => new Promise<void>(resolve => setImmediate(resolve))
const event = { preventDefault() {} }
function fixture(editing: string | null = idA) {
  const pending: Array<{ path: string; init?: RequestInit; resolve(value: any): void; reject(error: Error): void; done: boolean }> = []
  const writeRef = { current: false }
  const refs = {
    // Old name exists only in this harness so the same test can reproduce the
    // original implementation's failures without changing original source.
    providerMutationPendingRef: writeRef, providerDeletionPendingRef: writeRef,
    providerLoadGenerationRef: { current: 0 }, providerEditorGenerationRef: { current: 1 },
    settingsRequestGenerationRef: { current: 0 }, settingsWritePendingRef: { current: false }, settingsDraftGenerationRef: { current: 0 },
    settingsDraftPopulatedGenerationRef: { current: 0 },
    providerFormRef: { current: null as any }, providerDiscoveryRequestRef: { current: null }, providerDiscoveryAbortRef: { current: null },
    selectedSettingsProviderIdRef: { current: editing }, selectedAgentIdRef: { current: null },
    providerFormReturnFocusRef: { current: null },
  }
  const state: Record<string, any> = {
    providers: [provider(idA), provider(idB, 1)], providerPlugins: plugins, providerMutation: null,
    providerListPath: '/api/admin/providers', decodeProviderList: decodeProviders,
    providerFormMode: editing ? 'edit' : 'add', editingProviderId: editing,
    providerForm: providerDraft(editing ? provider(editing) : undefined, plugins),
    providersLoading: false, providerError: null, selectedSettingsProviderId: editing, settingsRegistry: 'providers',
    registryProviderStatus: null, registryStatusLoading: false,
    providerFormErrors: {}, providerNotice: null, providerStatus: null,
    providerModelCatalog: null, providerModelCatalogLoading: false, providerDiscoveryConnectionStatus: null,
    goalLedgerDeployment: { mode: 'active', observes: true, activeForAll: true, canaryOwnerCount: 0 },
    conversations: [], contextEstimate: null, contextControlRevision: 0,
    settingsSaving: false, settingsError: null, settingsStatus: null, settingsLoading: false, settingsPercentage: '',
    settingsTokens: '4096', settingsValidation: null, settingsValidationTarget: null,
    settingsForegroundExecSeconds: '900', settingsBackgroundExecSeconds: '3600', settingsInteractiveSessionLimit: '3',
    settingsArchiveSummaryCharacters: '4096', settingsRecentSummaryCharacters: '8192', settingsGoalLedgerMaxTokens: '16384',
    settingsDeviceCaptureRetentionDays: '',
    settingsGoalLedgerMode: null, settingsGoalLedgerEnableThinking: false, settingsCompactionEnableThinking: false,
    settingsGoalLedgerPromptCaching: false, settingsCompactionPromptCaching: false,
    settingsMemoryPromptCaching: false, settingsSkillLearningPromptCaching: false,
    runtimeSettings: { revision: 1 }, providerRemovalReview: null, goalLedgerDeploymentError: null,
  }
  if (editing === null) state.providerForm = { ...state.providerForm, name: 'New provider', model: 'test-model' }
  const shared: Record<string, any> = {
    ...refs, decodeProviders, latestRequestGuard, providerSupports, providerDraft, validateProviderDraft,
    providerRequest, jsonRequest, reorderedProviderIds, reservePercentage,
    acknowledgeContextControlChange: (edited?: string) => {
      state.contextControlRevision++
      state.editedProvider = edited
    },
    refreshRegistryProviderStatus: (id: string) => { refs.selectedSettingsProviderIdRef.current = id; state.selectedSettingsProviderId = id },
    // Like the real api: resolving is a 2xx, which acknowledges before the body is read.
    api: (path: string, init?: RequestInit, onAcknowledged?: () => void) => new Promise((resolve, reject) => {
      const call = { path, init, done: false, resolve(value: any) { call.done = true; onAcknowledged?.(); resolve(value) },
        reject(error: Error) { call.done = true; reject(error) } }
      pending.push(call)
    }),
    HTMLElement: class {}, window: { requestAnimationFrame: (fn: () => void) => fn() },
    document: { activeElement: null, getElementById: () => ({ focus() {} }) },
  }
  for (const key of Object.keys(state)) shared[`set${key[0].toUpperCase()}${key.slice(1)}`] = (value: any) => {
    state[key] = typeof value === 'function' ? value(state[key]) : value
    if (key === 'selectedSettingsProviderId') refs.selectedSettingsProviderIdRef.current = state[key]
  }
  const render = () => create({ ...state, ...shared })
  const finishReads = async (failure = false) => {
    for (const call of pending.filter(call => !call.done && !call.init?.method)) {
      if (failure) call.reject(new Error('Registry read failed'))
      else call.resolve(call.path === '/api/providers' ? state.providers : deployment())
    }
    await flush()
  }
  return { state, refs, pending, render, finishReads }
}

for (const editing of [null, idA]) {
  test(`acknowledged provider ${editing ? 'update' : 'creation'} consumes its editor and never repeats a write after body failure`, async () => {
    const f = fixture(editing)
    const work = f.render().saveProvider(event)
    f.pending[0].reject(new AcknowledgedResponseError(201, new SyntaxError('Controlled body failure.')))
    await flush()
    assert.equal(f.state.providerFormMode, 'closed')
    assert.equal(f.state.editedProvider, editing ? idA : undefined, 'only an edit invalidates an existing provider catalog')
    assert.equal(f.state.contextControlRevision, 1)
    assert.match(f.state.providerNotice, /was acknowledged.*response could not be read/)
    assert.equal(f.pending.filter(call => call.init?.method).length, 1)
    await f.finishReads(true)
    await work
    assert.match(f.state.providerNotice, /was acknowledged/)
    assert.equal(f.state.providerMutation, null)
    assert.equal(f.refs.providerMutationPendingRef.current, false)
  })

  test(`acknowledged provider ${editing ? 'update' : 'creation'} cannot consume another editor generation`, async () => {
    const f = fixture(editing)
    const handlers = f.render()
    const work = handlers.saveProvider(event)
    handlers.openProviderForm(provider(idB, 1))
    f.pending[0].reject(new AcknowledgedResponseError(201, new SyntaxError('Controlled body failure.')))
    await flush()
    assert.equal(f.state.editingProviderId, idB)
    assert.equal(f.state.providerForm.name, 'Provider B')
    assert.equal(f.state.providerFormMode, 'edit')
    assert.match(f.state.providerNotice, /was acknowledged/)
    assert.equal(f.state.contextControlRevision, 1)
    await f.finishReads()
    await work
    assert.equal(f.state.editingProviderId, idB)
    assert.equal(f.pending.filter(call => call.init?.method).length, 1)
  })

  test(`provider ${editing ? 'update' : 'create'} does not close a different editor opened during the write`, async () => {
    const f = fixture(editing)
    const work = f.render().saveProvider(event)
    assert.equal(f.pending[0].init?.method, editing ? 'PUT' : 'POST')
    f.render().openProviderForm(provider(idB, 1))
    f.pending[0].resolve(editing ? undefined : provider('new-provider'))
    await flush()
    assert.equal(f.state.providerFormMode, 'edit')
    assert.equal(f.state.editingProviderId, idB)
    assert.equal(f.state.providerForm.name, 'Provider B')
    await f.finishReads()
    await work
    assert.equal(f.state.editingProviderId, idB)
    assert.equal(f.state.providerMutation, null)
    assert.equal(f.refs.providerMutationPendingRef.current, false)
  })
}

test('same provider closed and reopened during an update is a different editor generation', async () => {
  const f = fixture()
  const work = f.render().saveProvider(event)
  f.render().closeProviderForm()
  f.render().openProviderForm(provider(idA))
  f.pending[0].resolve(undefined)
  await flush()
  await f.finishReads()
  await work
  assert.equal(f.state.providerFormMode, 'edit')
  assert.equal(f.state.editingProviderId, idA)
})

test('a confirmed provider creation stays open as that provider before the ancillary read completes', async () => {
  const f = fixture(null)
  f.state.providerForm = { ...f.state.providerForm, credential: { ...f.state.providerForm.credential, kind: 'bearer', action: 'replace', token: 'typed-secret' } }
  const work = f.render().saveProvider(event)
  f.pending[0].resolve(provider('accepted-provider'))
  await flush()
  // The new provider is the one being edited, selected for its status, with no typed secret left in the draft.
  assert.equal(f.state.providerFormMode, 'edit')
  assert.equal(f.state.editingProviderId, 'accepted-provider')
  assert.equal(f.state.providerForm.credential.token, '')
  assert.equal(f.state.providerForm.credential.action, 'keep')
  assert.equal(f.state.providerNotice, 'Provider added.')
  assert.equal(f.state.contextControlRevision, 1)
  await f.finishReads(true)
  await work
  assert.equal(f.state.providerNotice, 'Provider added.')
  assert.match(f.state.providerError, /Registry read failed/)
  assert.equal(f.pending.filter(call => call.init?.method === 'POST').length, 1)
})

test('an edited provider disappearing from the latest list never turns PUT into POST', async () => {
  const f = fixture()
  f.state.providers = [provider(idB)]
  const save = f.render().saveProvider(event)
  assert.equal(f.pending.length, 0)
  await save
  assert.match(f.state.providerError, /no longer.*registry/)
  assert.equal(f.state.providerMutation, null)
})

for (const second of ['save', 'default', 'reorder', 'delete']) {
  test(`in-flight provider save blocks a same-tick ${second} mutation without relying on rerender`, async () => {
    const f = fixture()
    const handlers = f.render() // Old closure deliberately still sees providerMutation=null.
    const first = handlers.saveProvider(event)
    const other = second === 'save' ? handlers.saveProvider(event) :
      second === 'default' ? handlers.mutateProvider('/api/providers/default-chat/x', 'PUT', 'default-chat:x', 'Saved') :
      second === 'reorder' ? handlers.reorderProvider(idA, 1) : handlers.reviewProviderRemoval(provider(idA))
    assert.equal(f.pending.length, 1)
    await other
    f.pending[0].resolve(undefined)
    await flush(); await f.finishReads(); await first
  })
}

for (const firstAction of ['default', 'reorder', 'delete']) {
  test(`pending ${firstAction} operation blocks provider save and releases its lock on failure`, async () => {
    const f = fixture()
    const handlers = f.render()
    const first = firstAction === 'default' ? handlers.mutateProvider('/api/providers/default-chat/x', 'PUT', 'default-chat:x', 'Saved') :
      firstAction === 'reorder' ? handlers.reorderProvider(idA, 1) : handlers.reviewProviderRemoval(provider(idA))
    const second = handlers.saveProvider(event)
    assert.equal(f.pending.length, 1)
    await second
    f.pending[0].reject(new Error('Operation rejected'))
    await first
    assert.equal(f.refs.providerMutationPendingRef.current, false)
    assert.equal(f.state.providerMutation, null)
  })
}

test('a superseded pre-write registry read cannot remove providers after admission', async () => {
  const f = fixture()
  const h = f.render()
  const oldRead = h.loadProviders()
  const save = h.saveProvider(event)
  f.pending[0].resolve([])
  assert.equal(await oldRead, false)
  assert.equal(f.state.providers.length, 2)
  f.pending[1].resolve(undefined)
  await flush(); await f.finishReads(); await save
})

test('provider registry publication reports successful current snapshots and preserves empty-list truth', async () => {
  for (const loaded of [[provider(idA), { ...provider(idB), name: 'Current provider' }], []]) {
    const f = fixture()
    const work = f.render().loadProviders()
    f.pending[0].resolve(loaded)
    assert.equal(await work, true)
    assert.deepEqual(f.state.providers, decodeProviders(loaded, plugins))
    assert.equal(f.state.providersLoading, false)
  }
})

test('failed or malformed registry reads report no publication and retain the previous snapshot', async () => {
  for (const malformed of [false, true]) {
    const f = fixture()
    const before = f.state.providers
    const work = f.render().loadProviders()
    if (malformed) f.pending[0].resolve({ providers: [] })
    else f.pending[0].reject(new Error('Controlled registry failure'))
    assert.equal(await work, false)
    assert.equal(f.state.providers, before)
    assert.notEqual(f.state.providerError, null)
    assert.equal(f.state.providersLoading, false)
  }
})

test('aborted and superseded registry reads cannot claim a published snapshot', async () => {
  const beforeStart = fixture()
  const preAborted = new AbortController()
  preAborted.abort()
  assert.equal(await beforeStart.render().loadProviders(preAborted.signal), false)
  assert.equal(beforeStart.pending.length, 0)

  const interrupted = fixture()
  const before = interrupted.state.providers
  const controller = new AbortController()
  const work = interrupted.render().loadProviders(controller.signal)
  controller.abort()
  interrupted.pending[0].resolve([])
  assert.equal(await work, false)
  assert.equal(interrupted.state.providers, before)

  const ordered = fixture()
  const actions = ordered.render()
  const old = actions.loadProviders(), fresh = actions.loadProviders()
  ordered.pending[1].resolve([provider(idA)])
  assert.equal(await fresh, true)
  ordered.pending[0].resolve([])
  assert.equal(await old, false)
  assert.equal(ordered.state.providers.length, 1)
})

test('rejected provider update leaves its form available and does not claim saved state', async () => {
  const f = fixture()
  const work = f.render().saveProvider(event)
  f.pending[0].reject(new Error('Provider still in use'))
  await work
  assert.equal(f.state.providerFormMode, 'edit')
  assert.equal(f.state.editingProviderId, idA)
  assert.equal(f.state.providerNotice, null)
  assert.equal(f.state.contextControlRevision, 0)
  assert.equal(f.state.providerError, 'Provider still in use')
  assert.equal(f.refs.providerMutationPendingRef.current, false)
})

// Draft controls disabled during an admitted mutation: scripts/test-app-shell.mjs.

// GET /api/goal-ledger/status as the server shapes it.
const deployment = (overrides: Record<string, unknown> = {}) => ({ mode: 'shadow', observes: true, activeForAll: false,
  canaryOwnerCount: 0, canaryConversationCount: 0, providerConfigured: false, providerEligible: false,
  providerId: null, providerName: null, providerModel: null, ...overrides })
// PUT/GET /api/settings return the resolved wire mode for any saved override (null: deployment default).
const wireMode = (mode: string | null) => mode === null ? 'shadow' : mode === 'active-canary' ? 'activeCanary' : mode
const savedRuntime = (mode: string | null) => ({ revision: 2, reservedCompletionTokens: 4096,
  foregroundExecTimeoutSeconds: 900, backgroundExecTimeoutSeconds: 3600, interactiveSessionLimit: 3,
  archiveSummaryTargetCharacters: 4096, recentSummaryTargetCharacters: 8192, goalLedgerMaxTokens: 16384,
  goalLedgerMode: wireMode(mode), goalLedgerEnableThinking: false, compactionEnableThinking: false,
  goalLedgerPromptCaching: false, compactionPromptCaching: false,
  memoryPromptCaching: false, skillLearningPromptCaching: false })

test('accepted runtime revisions advance without replacing edits made while the write was pending', async () => {
  const f = fixture()
  const work = f.render().saveRuntimeSettings(event)
  f.refs.settingsDraftGenerationRef.current += 1
  f.state.settingsTokens = '7000'
  f.state.settingsForegroundExecSeconds = '250'
  f.pending[0].resolve(savedRuntime('shadow'))
  await flush()
  assert.equal(f.state.runtimeSettings.revision, 2)
  assert.equal(f.state.settingsTokens, '7000')
  assert.equal(f.state.settingsForegroundExecSeconds, '250')
  assert.match(f.state.settingsStatus, /Newer edits remain unsaved/)
  f.pending[1].reject(new Error('Provider status unavailable'))
  f.pending[2].resolve(deployment())
  await work
  assert.match(f.state.settingsStatus, /Newer edits remain unsaved/)
  assert.match(f.state.settingsStatus, /status could not be refreshed/)

  const next = f.render().saveRuntimeSettings(event)
  const body = JSON.parse(f.pending[3].init!.body as string)
  assert.equal(body.expectedRevision, 2)
  assert.equal(body.reservedCompletionTokens, 7000)
  assert.equal(body.foregroundExecTimeoutSeconds, 250)
  f.pending[3].resolve({ ...savedRuntime('shadow'), revision: 3, reservedCompletionTokens: 7000, foregroundExecTimeoutSeconds: 250 })
  await flush()
  f.pending[4].reject(new Error('Provider status unavailable'))
  f.pending[5].resolve(deployment())
  await next
  assert.equal(f.state.runtimeSettings.revision, 3)
})
for (const mode of [null, 'disabled', 'shadow', 'active-canary', 'active']) {
  test(`saved goal override ${String(mode)} does not fabricate effective deployment status on read failure`, async () => {
    const f = fixture()
    f.state.settingsGoalLedgerMode = mode
    const work = f.render().saveRuntimeSettings(event)
    const saved = savedRuntime(mode)
    f.pending[0].resolve(saved)
    await flush()
    assert.deepEqual(f.state.runtimeSettings, saved)
    assert.equal(f.state.contextControlRevision, 1)
    assert.equal(f.state.goalLedgerDeployment, null)
    f.pending[1].resolve({ available: true })
    f.pending[2].reject(new Error('status unavailable'))
    await work
    assert.equal(f.state.goalLedgerDeployment, null)
    assert.equal(f.state.settingsError, null)
    assert.match(f.state.settingsStatus, /Settings saved/)
    assert.match(f.state.settingsStatus, /goal-ledger status/)
  })
}

test('successful status read, not the nullable override, supplies the effective canary state', async () => {
  const f = fixture()
  const work = f.render().saveRuntimeSettings(event)
  f.pending[0].resolve(savedRuntime(null))
  await flush()
  const effective = deployment({ mode: 'activeCanary', canaryOwnerCount: 2 })
  f.pending[1].reject(new Error('chat status unavailable'))
  f.pending[2].resolve(effective)
  await work
  assert.deepEqual(f.state.goalLedgerDeployment, effective)
  // The settings response carries the resolved wire mode, never the null override.
  assert.equal(f.state.settingsGoalLedgerMode, 'shadow')
  assert.equal(f.state.settingsError, null)
})

test('rejected runtime write keeps existing configuration and does not clear effective status', async () => {
  const f = fixture()
  const effective = f.state.goalLedgerDeployment
  const work = f.render().saveRuntimeSettings(event)
  f.pending[0].reject(new Error('Revision conflict'))
  await work
  assert.equal(f.state.goalLedgerDeployment, effective)
  assert.deepEqual(f.state.runtimeSettings, { revision: 1 })
  assert.equal(f.state.settingsError, 'Revision conflict')
})


test('an older runtime load cannot replace a confirmed newer settings write', async () => {
  const f = fixture()
  const h = f.render()
  const oldRead = h.loadRuntimeSettings()
  const save = h.saveRuntimeSettings(event)
  assert.equal(f.pending[2].init?.method, 'PUT')
  const accepted = savedRuntime('shadow')
  f.pending[2].resolve(accepted)
  await flush()
  f.pending[3].resolve({ available: true })
  const latestStatus = deployment()
  f.pending[4].resolve(latestStatus)
  await save
  f.pending[0].resolve({ ...savedRuntime('active'), revision: 1 })
  f.pending[1].resolve(deployment({ mode: 'active', activeForAll: true }))
  await oldRead
  assert.deepEqual(f.state.runtimeSettings, accepted)
  assert.deepEqual(f.state.goalLedgerDeployment, latestStatus)
  assert.equal(f.state.settingsLoading, false)
  assert.equal(f.refs.settingsWritePendingRef.current, false)
})

for (const rejectOld of [true, false]) {
  test(`superseded runtime ${rejectOld ? 'failure' : 'success'} cannot replace newer status`, async () => {
    const f = fixture()
    const h = f.render()
    const old = h.loadRuntimeSettings()
    const fresh = h.loadRuntimeSettings()
    const newer = { ...savedRuntime('disabled'), revision: 9 }
    f.pending[2].resolve(newer)
    f.pending[3].resolve(deployment({ mode: 'disabled', observes: false }))
    await fresh
    if (rejectOld) f.pending[0].reject(new Error('stale failure'))
    else f.pending[0].resolve(savedRuntime('active'))
    f.pending[1].reject(new Error('stale ledger status failure'))
    await old
    assert.deepEqual(f.state.runtimeSettings, newer)
    assert.equal(f.state.settingsError, null)
    assert.deepEqual(f.state.goalLedgerDeployment, deployment({ mode: 'disabled', observes: false }))
    assert.equal(f.state.settingsLoading, false)
  })
}

test('runtime save serializes writes and prevents a reload from superseding its result', async () => {
  const f = fixture()
  const h = f.render()
  const work = h.saveRuntimeSettings(event)
  const repeated = h.saveRuntimeSettings(event)
  const reload = h.loadRuntimeSettings()
  assert.equal(f.pending.length, 1)
  await repeated
  await reload
  f.pending[0].reject(new Error('Revision conflict'))
  await work
  assert.equal(f.refs.settingsWritePendingRef.current, false)
  assert.equal(f.state.settingsSaving, false)
  const fresh = f.render().loadRuntimeSettings()
  assert.equal(f.pending.length, 3)
  f.pending[1].resolve(savedRuntime(null))
  f.pending[2].resolve(deployment())
  await fresh
  assert.equal(f.state.settingsError, null)
})


test('failed save from an earlier editor identifies its own provider without replacing the new draft', async () => {
  const f = fixture()
  const work = f.render().saveProvider(event)
  f.render().openProviderForm(provider(idB, 1))
  f.pending[0].reject(new Error('Still in use'))
  await work
  assert.equal(f.state.editingProviderId, idB)
  assert.equal(f.state.providerForm.name, 'Provider B')
  assert.match(f.state.providerError, /Earlier save for “Provider A” failed: Still in use/)
})

for (const action of ['save', 'default', 'reorder', 'delete']) {
  test(`failed ${action} releases a superseded registry loading indicator without accepting the old read`, async () => {
    const f = fixture()
    const h = f.render()
    const read = h.loadProviders()
    assert.equal(f.state.providersLoading, true)
    const write = action === 'save' ? h.saveProvider(event) :
      action === 'default' ? h.mutateProvider('/api/providers/default-chat/x', 'PUT', 'default-chat:x', 'Saved') :
      action === 'reorder' ? h.reorderProvider(idA, 1) : h.reviewProviderRemoval(provider(idA))
    f.pending[1].reject(new Error('Mutation failed'))
    await write
    assert.equal(f.state.providersLoading, false)
    f.pending[0].resolve([])
    await read
    assert.equal(f.state.providersLoading, false)
    assert.equal(f.state.providers.length, 2)
    assert.equal(f.state.providerError, 'Mutation failed')
  })
}

const removalPreview = (overrides: Record<string, unknown> = {}) => ({ providerId: idA, providerName: 'Provider A',
  conversationCount: 2, defaultRoles: [], activeWork: false, replacementProviderId: idB, replacementProviderName: 'Provider B',
  replacementModel: 'test-model', blocker: null, ...overrides })

test('a reviewed removal sends one DELETE bound to the reviewed consequences', async () => {
  const f = fixture()
  const review = f.render().reviewProviderRemoval(provider(idA))
  assert.equal(f.pending[0].path, `/api/providers/${idA}/deletion-preview`)
  f.pending[0].resolve(removalPreview())
  await review
  assert.equal(f.state.providerRemovalReview.conversationCount, 2)
  assert.equal(f.refs.providerMutationPendingRef.current, false)
  assert.equal(f.pending.filter((call) => call.init?.method === 'DELETE').length, 0, 'reviewing never deletes')
  const removal = f.render().removeReviewedProvider()
  const deletes = f.pending.filter((call) => call.init?.method === 'DELETE')
  assert.equal(deletes.length, 1)
  const url = new URL(deletes[0].path, 'https://harness.example')
  assert.equal(url.pathname, `/api/providers/${idA}`)
  assert.equal(url.searchParams.get('expectedConversationCount'), '2')
  assert.equal(url.searchParams.get('expectedReplacementProviderId'), idB)
  f.render().removeReviewedProvider() // same-tick repeat is not admitted
  assert.equal(f.pending.filter((call) => call.init?.method === 'DELETE').length, 1)
  deletes[0].resolve(undefined)
  await flush(); await f.finishReads(); await removal
  assert.equal(f.state.providerRemovalReview, null)
  assert.equal(f.state.providerNotice, 'Provider removed. Conversations and historical attribution were preserved.')
  assert.equal(f.state.contextControlRevision, 1)
})

test('a blocked, foreign or deselected removal review never deletes', async () => {
  for (const [preview, selected] of [[removalPreview({ defaultRoles: ['chat'] }), idA], [removalPreview(), idB]] as const) {
    const f = fixture(selected)
    f.state.providerRemovalReview = preview
    await f.render().removeReviewedProvider()
    assert.equal(f.pending.length, 0)
  }
  const f = fixture()
  const review = f.render().reviewProviderRemoval(provider(idA))
  f.pending[0].resolve(removalPreview({ providerId: idB }))
  await review
  assert.equal(f.state.providerRemovalReview, null)
  assert.match(f.state.providerError, /preview is invalid/)
})

test('an accepted settings write with an invalid body is reported as saved, never as unsaved', async () => {
  const f = fixture()
  const work = f.render().saveRuntimeSettings(event)
  f.pending[0].resolve({ ...savedRuntime('shadow'), interactiveSessionLimit: 99 })
  await work
  assert.equal(f.state.contextControlRevision, 1)
  assert.match(f.state.settingsError, /were saved, but the server returned invalid values/)
  assert.equal(f.pending.filter((call) => call.init?.method === 'PUT').length, 1)
  assert.equal(f.refs.settingsWritePendingRef.current, false)
})

test('a runtime save sends device capture retention only when the server reported the setting', async () => {
  const without = fixture()
  without.state.runtimeSettings = savedRuntime('shadow')
  void without.render().saveRuntimeSettings(event)
  assert.equal('deviceCaptureRetentionDays' in JSON.parse(without.pending[0].init!.body as string), false)
  const reported = fixture()
  reported.state.runtimeSettings = { ...savedRuntime('shadow'), deviceCaptureRetentionDays: 7 }
  reported.state.settingsDeviceCaptureRetentionDays = '30'
  const work = reported.render().saveRuntimeSettings(event)
  assert.equal(JSON.parse(reported.pending[0].init!.body as string).deviceCaptureRetentionDays, 30)
  reported.pending[0].resolve({ ...savedRuntime('shadow'), revision: 3, deviceCaptureRetentionDays: 30 })
  await flush()
  assert.equal(reported.state.settingsDeviceCaptureRetentionDays, '30')
  assert.equal(reported.state.runtimeSettings.deviceCaptureRetentionDays, 30)
  for (const call of reported.pending.filter((call) => !call.done)) call.resolve(call.path === '/api/goal-ledger/status' ? deployment() : {})
  await work
})

test('a malformed goal-ledger status read is visible and never shown as a deployment', async () => {
  const f = fixture()
  const load = f.render().loadRuntimeSettings()
  f.pending[0].resolve(savedRuntime('shadow'))
  f.pending[1].resolve({ mode: 'shadow', observes: true, activeForAll: false })
  await load
  assert.equal(f.state.goalLedgerDeployment, null)
  assert.match(f.state.goalLedgerDeploymentError, /Goal-ledger status returned an invalid response/)
  assert.equal(f.state.settingsError, null)
})

test('reopening Settings keeps unsaved runtime edits while their saved revision is current', async () => {
  const f = fixture()
  f.refs.settingsDraftGenerationRef.current += 1
  f.state.settingsTokens = '7000'
  const load = f.render().loadRuntimeSettings()
  f.pending[0].resolve({ ...savedRuntime('shadow'), revision: 1 })
  f.pending[1].resolve(deployment())
  await load
  assert.equal(f.state.settingsTokens, '7000')
  assert.equal(f.state.runtimeSettings.revision, 1)
  assert.equal(f.state.settingsLoading, false)
  assert.deepEqual(f.state.goalLedgerDeployment, deployment())

  const save = f.render().saveRuntimeSettings(event)
  const body = JSON.parse(f.pending[2].init!.body as string)
  assert.equal(body.reservedCompletionTokens, 7000)
  assert.equal(body.expectedRevision, 1)
  f.pending[2].resolve({ ...savedRuntime('shadow'), revision: 2, reservedCompletionTokens: 7000 })
  await flush()
  f.pending[3].resolve({ available: true })
  f.pending[4].resolve(deployment())
  await save
  // The save consumed the draft, so the next reopen shows the server's values.
  const reload = f.render().loadRuntimeSettings()
  f.pending[5].resolve({ ...savedRuntime('shadow'), revision: 3, reservedCompletionTokens: 5000 })
  f.pending[6].resolve(deployment())
  await reload
  assert.equal(f.state.settingsTokens, '5000')
  assert.doesNotMatch(f.state.settingsStatus ?? '', /changed elsewhere/)
})

test('reopening Settings replaces unsaved runtime edits made against an outdated revision and says so', async () => {
  const f = fixture()
  f.refs.settingsDraftGenerationRef.current += 1
  f.state.settingsTokens = '7000'
  const load = f.render().loadRuntimeSettings()
  f.pending[0].resolve({ ...savedRuntime('shadow'), revision: 4 })
  f.pending[1].resolve(deployment())
  await load
  assert.equal(f.state.settingsTokens, '4096')
  assert.equal(f.state.runtimeSettings.revision, 4)
  assert.match(f.state.settingsStatus, /changed elsewhere since your unsaved edits/)
  // Those values are now the clean baseline for the next reopen.
  const again = f.render().loadRuntimeSettings()
  f.pending[2].resolve({ ...savedRuntime('shadow'), revision: 5, reservedCompletionTokens: 6000 })
  f.pending[3].resolve(deployment())
  await again
  assert.equal(f.state.settingsTokens, '6000')
})

for (const listed of [true, false]) {
  test(`model discovery ${listed ? 'keeps a listed' : 'replaces an unlisted'} draft model`, async () => {
    const f = fixture()
    f.state.providerForm = { ...f.state.providerForm, model: listed ? 'test-model' : 'manual-model' }
    f.refs.providerFormRef.current = f.state.providerForm
    f.render().discoverProviderModels()
    assert.equal(f.pending[0].path, '/api/providers/model-catalog')
    const model = (id: string, isDefault: boolean) => ({ id, name: null, displayName: null, description: null, contextMaximum: 8192,
      supportedReasoningEfforts: null, defaultReasoningEffort: null, inputModalities: ['text'], isDefault })
    f.pending[0].resolve({ providerId: 'draft', providerType: 'codex', availability: 'available', error: null,
      connectionStatus: 'reachable', models: [model('catalog-default', true), model('test-model', false)] })
    await flush()
    assert.equal(f.state.providerModelCatalog.models.length, 2)
    assert.equal(f.state.providerForm.model, listed ? 'test-model' : 'catalog-default')
    assert.equal(f.state.providerModelCatalogLoading, false)
  })
}

// ---- Write-only credentials of shared HTTP providers ----

const httpPlugins = decodeProviderPlugins([{
  type: 'vllm', displayName: 'vLLM', capabilities: 0, capabilityNames: ['health'], supportedPurposes: ['chat'],
  configurationFields: [{ key: 'baseUrl', label: 'Base URL', kind: 'httpUrl', required: true, helpText: null, minimum: null, maximum: null,
    maximumLength: 2000, projectionName: 'baseUrl' }],
}])
const SECRET = 'synthetic-provider-password'
const httpProvider = (credential: Record<string, unknown> = { configured: true, kind: 'basic', username: 'admin' }) => decodeProviders([{
  ...provider(idA), type: 'vllm', baseUrl: 'http://vllm.invalid', configuration: { baseUrl: 'http://vllm.invalid' }, credential,
}], httpPlugins)[0]!
function httpFixture(editing: boolean, credential?: Record<string, unknown>) {
  const f = fixture(editing ? idA : null)
  const saved = httpProvider(credential)
  f.state.providerPlugins = httpPlugins
  f.state.providers = [saved]
  f.state.providerForm = editing ? providerDraft(saved, httpPlugins)
    : { ...providerDraft(undefined, httpPlugins), name: 'New provider', model: 'test-model', configuration: { baseUrl: 'http://vllm.invalid' } }
  f.refs.providerFormRef.current = f.state.providerForm
  return f
}
const typeCredential = (f: ReturnType<typeof fixture>, change: Record<string, unknown>) => {
  f.state.providerForm = { ...f.state.providerForm, credential: { ...f.state.providerForm.credential, ...change } }
  f.refs.providerFormRef.current = f.state.providerForm
}
const bodyOf = (call: { init?: RequestInit }) => JSON.parse(String(call.init?.body))

test('discovery while editing names the provider and sends the credential draft, never a typed value with keep', () => {
  const f = httpFixture(true)
  typeCredential(f, { password: SECRET })
  f.render().discoverProviderModels()
  assert.equal(f.pending[0]!.path, '/api/providers/model-catalog')
  const kept = bodyOf(f.pending[0]!)
  assert.equal(kept.providerId, idA)
  assert.deepEqual(kept.credential, { action: 'keep' })
  assert.doesNotMatch(JSON.stringify(kept), new RegExp(SECRET))
  // A replacement is probed with the typed credential.
  const g = httpFixture(true)
  typeCredential(g, { action: 'replace', password: SECRET })
  g.render().discoverProviderModels()
  assert.deepEqual(bodyOf(g.pending[0]!).credential, { action: 'replace', kind: 'basic', username: 'admin', password: SECRET })
  assert.doesNotMatch(g.pending[0]!.path, new RegExp(SECRET))
  // A moved origin cannot probe with the stored credential: replace needs the new values first.
  const h = httpFixture(true)
  h.state.providerForm = { ...h.state.providerForm, configuration: { baseUrl: 'http://elsewhere.invalid' } }
  h.render().discoverProviderModels()
  assert.equal(h.pending.length, 0)
  assert.equal(h.state.providerFormErrors.credential, 'Enter the password.')
  typeCredential(h, { action: 'remove' })
  h.render().discoverProviderModels()
  assert.deepEqual(bodyOf(h.pending[0]!).credential, { action: 'remove' })
})

test('discovery for a new provider has no provider ID and sends only a credential to use', () => {
  const f = httpFixture(false)
  f.render().discoverProviderModels()
  const body = bodyOf(f.pending[0]!)
  assert.equal('providerId' in body, false)
  assert.equal('credential' in body, false)
  const g = httpFixture(false)
  typeCredential(g, { kind: 'bearer', token: SECRET })
  g.render().discoverProviderModels()
  assert.deepEqual(bodyOf(g.pending[0]!).credential, { action: 'replace', kind: 'bearer', token: SECRET })
})

test('a credential save sends secrets only in the request body and clears them once saved', async () => {
  const logged: unknown[] = []
  const original = { log: console.log, info: console.info, warn: console.warn, error: console.error, debug: console.debug }
  for (const level of Object.keys(original) as Array<keyof typeof original>) console[level] = (...values: unknown[]) => { logged.push(values) }
  try {
    const f = httpFixture(true)
    typeCredential(f, { action: 'replace', password: SECRET })
    const work = f.render().saveProvider(event)
    const write = f.pending[0]!
    assert.equal(write.path, `/api/providers/${idA}`)
    assert.equal(write.init?.method, 'PUT')
    assert.deepEqual(bodyOf(write).credential, { action: 'replace', kind: 'basic', username: 'admin', password: SECRET })
    write.resolve(undefined)
    await flush(); await f.finishReads(); await work
    assert.equal(f.state.providerFormMode, 'closed')
    assert.equal(f.state.providerForm.credential.password, '', 'a saved secret leaves the form state')
    assert.equal(f.state.providerForm.credential.username, 'admin')
    for (const call of f.pending) assert.doesNotMatch(call.path, new RegExp(SECRET))
    assert.doesNotMatch(JSON.stringify([f.state.providerNotice, f.state.providerError, logged]), new RegExp(SECRET))
    // A refused save keeps the typed values for a corrected retry, and reports the server's message.
    const g = httpFixture(true)
    typeCredential(g, { action: 'replace', password: SECRET })
    const refused = g.render().saveProvider(event)
    g.pending[0]!.reject(new Error('Provider credentials cannot be stored: the credential key is not configured.'))
    await refused
    assert.equal(g.state.providerForm.credential.password, SECRET)
    assert.match(g.state.providerError, /credential key is not configured/)
    assert.equal(logged.length, 0)
  } finally {
    Object.assign(console, original)
  }
})

test('a credential that fails validation sends nothing', async () => {
  const f = httpFixture(false)
  typeCredential(f, { kind: 'basic', username: 'admin', password: '' })
  await f.render().saveProvider(event)
  assert.equal(f.pending.length, 0)
  assert.equal(f.state.providerFormErrors.credential, 'Enter the password.')
})

test('a failed provider-list read is reported as failed, and the next published list clears it', async () => {
  const reads: boolean[] = []
  let answer: () => Promise<unknown> = () => Promise.reject(new Error('Network down'))
  const loadProviders = createProviderListLoader({
    providerPlugins: plugins, providerLoadGenerationRef: { current: 0 }, providerListPath: '/api/admin/providers',
    decodeProviderList: decodeProviders, setProviders: () => undefined, setProvidersLoading: () => undefined,
    setProviderError: () => undefined, setProvidersReadFailed: (failed: boolean) => reads.push(failed),
    setSelectedSettingsProviderId: () => undefined, api: (() => answer()) as never,
  })
  assert.equal(await loadProviders(), false)
  answer = () => Promise.resolve([])
  assert.equal(await loadProviders(), true)
  assert.deepEqual(reads, [true, false])
})


test('feedback edit review sees only validated destination fields and precedes dispatch', async () => {
  const f = httpFixture(true)
  f.state.providers[0].isDefaultFeedbackCuration = true
  typeCredential(f, { action: 'replace', password: SECRET })
  f.state.providerForm.configuration = { baseUrl: 'https://name:password@host.invalid' }
  await f.render().saveProvider(event, () => assert.fail('invalid destination shown for review'))
  assert.equal(f.pending.length, 0)
  f.state.providerForm.configuration = { baseUrl: 'https://other.invalid/path' }
  const reviews: unknown[][] = []
  await f.render().saveProvider(event, (...fields: unknown[]) => { reviews.push(fields); return false })
  assert.deepEqual(reviews, [['https://other.invalid/path', 'test-model']])
  assert.equal(f.pending.length, 0)
  const sent = f.render().saveProvider(event, () => true)
  assert.deepEqual(bodyOf(f.pending[0]!).expectedFeedbackCuration,
    { assigned: true, baseUrl: 'http://vllm.invalid', model: 'test-model' })
  assert.equal(bodyOf(f.pending[0]!).credential.password, SECRET)
  f.pending[0]!.reject(new Error('Refused'))
  await sent
})

test('the role expectation is specific to shared edits and a trailing slash alone is not a destination change', async () => {
  for (const editing of [true, false]) {
    const f = httpFixture(editing)
    f.state.providers[0].isDefaultFeedbackCuration = true
    f.state.providerForm.configuration = { baseUrl: 'http://vllm.invalid/' }
    const sent = f.render().saveProvider(event, () => assert.fail('unnecessary review'))
    const body = bodyOf(f.pending[0]!)
    assert.equal('expectedFeedbackCuration' in body, editing)
    f.pending[0]!.reject(new Error('Refused'))
    await sent
  }
})
