import assert from 'node:assert/strict'
import { readFileSync } from 'node:fs'
import { stripTypeScriptTypes } from 'node:module'
import test from 'node:test'
import { latestRequestGuard } from './appState.ts'
import { jsonRequest } from './appApi.ts'
import { reservePercentage } from './runtimeSettings.ts'
import {
  decodeProviderPlugins, decodeProviders, providerDraft, providerRequest, providerSupports,
  reorderedProviderIds, validateProviderDraft,
} from './providerRegistry.ts'

// Provider-list loading belongs to the shell; settings requests to the settings
// owner; the provider form markup to its lazily loaded view.
const source = ['./App.tsx', './SettingsWorkspace.tsx', './SettingsPanel.tsx']
  .map((file) => readFileSync(new URL(file, import.meta.url), 'utf8')).join('\n')
function extract(begin: string, end: string) {
  const first = source.indexOf(begin), last = source.indexOf(end, first)
  assert.ok(first >= 0 && last > first, `Actual App methods exist: ${begin}`)
  return source.slice(first, last)
}
const methods = extract('  async function loadProviders(', '  async function loadProviderPlugins(') +
  extract('  async function loadRuntimeSettings()', '  async function loadHttpsAutomation()') +
  extract('  function openProviderForm(', '  function refreshRegistryProviderStatus(') +
  extract('  async function saveRuntimeSettings(', '  function updateSettingsPercentage(')
const keys = [
  'providers', 'providerPlugins', 'providerMutation', 'providerFormMode', 'editingProviderId', 'providerForm',
  'providerMutationPendingRef', 'providerDeletionPendingRef', 'providerLoadGenerationRef', 'providerEditorGenerationRef',
  'providerFormReturnFocusRef', 'selectedSettingsProviderIdRef', 'selectedAgentIdRef',
  'setProvidersLoading', 'setProviderError', 'setProviders', 'setSelectedSettingsProviderId', 'setSettingsRegistry',
  'setAuthenticationPluginType', 'setRegistryProviderStatus', 'setRegistryStatusLoading', 'setEditingProviderId',
  'setProviderForm', 'setProviderFormErrors', 'setProviderNotice', 'setProviderFormMode', 'setProviderMutation',
  'setProviderModelCatalog', 'setProviderModelCatalogLoading', 'setProviderDiscoveryConnectionStatus',
  'setProviderStatus', 'setGoalLedgerDeployment', 'setConversations', 'setContextEstimate',
  'acknowledgeContextControlChange',
  'refreshRegistryProviderStatus', 'api', 'decodeProviders', 'latestRequestGuard', 'providerSupports',
  'providerDraft', 'validateProviderDraft', 'providerRequest', 'jsonRequest', 'reorderedProviderIds',
  'providerDeletionBlocker', 'providerDeletionConfirmation', 'providerDeletionPath', 'HTMLElement', 'window', 'document',
  'runtimeSettings', 'settingsSaving', 'settingsTokens', 'settingsValidation', 'settingsValidationTarget',
  'settingsRequestGenerationRef', 'settingsWritePendingRef', 'setSettingsLoading', 'reservePercentage', 'providerStatus', 'setSettingsPercentage',
  'settingsForegroundExecSeconds', 'settingsBackgroundExecSeconds', 'settingsInteractiveSessionLimit',
  'settingsArchiveSummaryCharacters', 'settingsRecentSummaryCharacters', 'settingsGoalLedgerMaxTokens',
  'settingsGoalLedgerMode', 'settingsGoalLedgerEnableThinking', 'settingsCompactionEnableThinking',
  'settingsGoalLedgerPromptCaching', 'settingsCompactionPromptCaching', 'settingsMemoryPromptCaching', 'settingsSkillLearningPromptCaching',
  'setSettingsSaving', 'setSettingsError', 'setSettingsStatus', 'setRuntimeSettings', 'setSettingsTokens',
  'setSettingsForegroundExecSeconds', 'setSettingsBackgroundExecSeconds', 'setSettingsInteractiveSessionLimit',
  'setSettingsArchiveSummaryCharacters', 'setSettingsRecentSummaryCharacters', 'setSettingsGoalLedgerMaxTokens',
  'setSettingsGoalLedgerMode', 'setSettingsGoalLedgerEnableThinking', 'setSettingsCompactionEnableThinking',
  'setSettingsGoalLedgerPromptCaching', 'setSettingsCompactionPromptCaching', 'setSettingsMemoryPromptCaching', 'setSettingsSkillLearningPromptCaching',
]
const create = new Function(stripTypeScriptTypes(`function create({${keys.join(',')}}) {
${methods}
return { loadProviders, openProviderForm, closeProviderForm, saveProvider, mutateProvider,
  deleteProvider, reorderProvider, saveRuntimeSettings, loadRuntimeSettings }
}`, { mode: 'strip' }) + '\nreturn create;')() as (env: Record<string, any>) => Record<string, (...args: any[]) => any>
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
    settingsRequestGenerationRef: { current: 0 }, settingsWritePendingRef: { current: false },
    selectedSettingsProviderIdRef: { current: editing }, selectedAgentIdRef: { current: null },
    providerFormReturnFocusRef: { current: null },
  }
  const state: Record<string, any> = {
    providers: [provider(idA), provider(idB, 1)], providerPlugins: plugins, providerMutation: null,
    providerFormMode: editing ? 'edit' : 'add', editingProviderId: editing,
    providerForm: providerDraft(editing ? provider(editing) : undefined, plugins),
    providersLoading: false, providerError: null, selectedSettingsProviderId: editing, settingsRegistry: 'providers',
    authenticationPluginType: null, registryProviderStatus: null, registryStatusLoading: false,
    providerFormErrors: {}, providerNotice: null, providerStatus: null,
    providerModelCatalog: null, providerModelCatalogLoading: false, providerDiscoveryConnectionStatus: null,
    goalLedgerDeployment: { mode: 'active', observes: true, activeForAll: true, canaryOwnerCount: 0 },
    conversations: [], contextEstimate: null, contextControlRevision: 0,
    settingsSaving: false, settingsError: null, settingsStatus: null, settingsLoading: false, settingsPercentage: '',
    settingsTokens: '4096', settingsValidation: null, settingsValidationTarget: null,
    settingsForegroundExecSeconds: '900', settingsBackgroundExecSeconds: '3600', settingsInteractiveSessionLimit: '3',
    settingsArchiveSummaryCharacters: '4096', settingsRecentSummaryCharacters: '8192', settingsGoalLedgerMaxTokens: '16384',
    settingsGoalLedgerMode: null, settingsGoalLedgerEnableThinking: false, settingsCompactionEnableThinking: false,
    settingsGoalLedgerPromptCaching: false, settingsCompactionPromptCaching: false,
    settingsMemoryPromptCaching: false, settingsSkillLearningPromptCaching: false,
    runtimeSettings: { revision: 1 },
  }
  if (editing === null) state.providerForm = { ...state.providerForm, name: 'New provider', model: 'test-model' }
  const shared: Record<string, any> = {
    ...refs, decodeProviders, latestRequestGuard, providerSupports, providerDraft, validateProviderDraft,
    providerRequest, jsonRequest, reorderedProviderIds, reservePercentage,
    acknowledgeContextControlChange: () => { state.contextControlRevision++ },
    refreshRegistryProviderStatus: (id: string) => { refs.selectedSettingsProviderIdRef.current = id; state.selectedSettingsProviderId = id },
    api: (path: string, init?: RequestInit) => new Promise((resolve, reject) => {
      const call = { path, init, done: false, resolve(value: any) { call.done = true; resolve(value) },
        reject(error: Error) { call.done = true; reject(error) } }
      pending.push(call)
    }),
    providerDeletionBlocker: () => null, providerDeletionConfirmation: () => 'Confirm removal',
    providerDeletionPath: (preview: any) => `/api/providers/${preview.providerId}`,
    HTMLElement: class {}, window: { requestAnimationFrame: (fn: () => void) => fn(), confirm: () => true },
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
      else call.resolve(call.path === '/api/providers' ? state.providers : { mode: 'shadow', observes: true, activeForAll: false })
    }
    await flush()
  }
  return { state, refs, pending, render, finishReads }
}

for (const editing of [null, idA]) {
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

test('a confirmed provider write closes its own form before the ancillary read completes', async () => {
  const f = fixture(null)
  const work = f.render().saveProvider(event)
  f.pending[0].resolve(provider('accepted-provider'))
  await flush()
  assert.equal(f.state.providerFormMode, 'closed')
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
      second === 'reorder' ? handlers.reorderProvider(idA, 1) : handlers.deleteProvider(provider(idA))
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
      firstAction === 'reorder' ? handlers.reorderProvider(idA, 1) : handlers.deleteProvider(provider(idA))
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
  await oldRead
  assert.equal(f.state.providers.length, 2)
  f.pending[1].resolve(undefined)
  await flush(); await f.finishReads(); await save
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

test('provider draft controls cannot be edited while an admitted mutation is pending', () => {
  const form = source.slice(source.indexOf('<form aria-labelledby="provider-form-title"'), source.indexOf('</form>', source.indexOf('<form aria-labelledby="provider-form-title"')))
  const fields = [...form.matchAll(/<input\b[^]*?(?=\s(?:aria-|className|id=|type=|checked=|value=|maxLength=))/g)]
  assert.ok(fields.length >= 6)
  assert.equal((form.match(/<input /g) ?? []).length, (form.match(/<input disabled=\{providerMutation !== null\}/g) ?? []).length)
  assert.match(form, /disabled=\{providerFormMode === 'edit' \|\| providerMutation !== null\}/)
})

const savedRuntime = (mode: string | null) => ({ revision: 2, reservedCompletionTokens: 4096,
  foregroundExecTimeoutSeconds: 900, backgroundExecTimeoutSeconds: 3600, interactiveSessionLimit: 3,
  archiveSummaryTargetCharacters: 4096, recentSummaryTargetCharacters: 8192, goalLedgerMaxTokens: 16384,
  goalLedgerMode: mode, goalLedgerEnableThinking: false, compactionEnableThinking: false,
  goalLedgerPromptCaching: false, compactionPromptCaching: false,
  memoryPromptCaching: false, skillLearningPromptCaching: false })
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
  const effective = { mode: 'active-canary', observes: true, activeForAll: false, canaryOwnerCount: 2 }
  f.pending[1].reject(new Error('chat status unavailable'))
  f.pending[2].resolve(effective)
  await work
  assert.deepEqual(f.state.goalLedgerDeployment, effective)
  assert.equal(f.state.settingsGoalLedgerMode, null)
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
  const latestStatus = { mode: 'shadow', observes: true, activeForAll: false }
  f.pending[4].resolve(latestStatus)
  await save
  f.pending[0].resolve({ ...savedRuntime('active'), revision: 1 })
  f.pending[1].resolve({ mode: 'active', observes: true, activeForAll: true })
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
    f.pending[3].resolve({ mode: 'disabled', observes: false, activeForAll: false })
    await fresh
    if (rejectOld) f.pending[0].reject(new Error('stale failure'))
    else f.pending[0].resolve(savedRuntime('active'))
    f.pending[1].reject(new Error('stale ledger status failure'))
    await old
    assert.deepEqual(f.state.runtimeSettings, newer)
    assert.equal(f.state.settingsError, null)
    assert.deepEqual(f.state.goalLedgerDeployment, { mode: 'disabled', observes: false, activeForAll: false })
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
  f.pending[2].resolve({ mode: 'shadow', observes: true, activeForAll: false })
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
      action === 'reorder' ? h.reorderProvider(idA, 1) : h.deleteProvider(provider(idA))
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
