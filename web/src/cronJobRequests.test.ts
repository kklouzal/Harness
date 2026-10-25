import assert from 'node:assert/strict'
import { readFileSync } from 'node:fs'
import { stripTypeScriptTypes } from 'node:module'
import test from 'node:test'
import { captureEditRevision, latestRequestGuard } from './appState.ts'
import { cronAgentRequestIsCurrent, durationParts, durationSeconds } from './cronJobs.ts'

const source = readFileSync(new URL('./CronJobsView.tsx', import.meta.url), 'utf8')
const start = source.indexOf('  async function refreshJobs(')
const end = source.indexOf('\n  return (', start)
const editStart = source.indexOf('  function openEdit(')
const editEnd = source.indexOf('\n  function chooseProvider(', editStart)
assert.ok(start >= 0 && end > start && editStart >= 0 && editEnd > editStart)
const names = [
  'agent', 'saving', 'formMode', 'editRevision', 'formError', 'selection', 'promptError',
  'cadenceError', 'maximumDurationError', 'selectionErrorTarget', 'prompt', 'cadence',
  'maximumDuration', 'isolated', 'oneShot', 'mutatingJobId', 'request',
  'currentAgentIdRef', 'currentAgentGenerationRef', 'editorGenerationRef', 'draftGenerationRef',
  'loadGenerationRef', 'selectedJobIdRef', 'defaultSelectionOnCatalog',
  'durationSeconds', 'durationParts', 'cronAgentRequestIsCurrent', 'jsonRequest',
  'captureEditRevision', 'latestRequestGuard', 'window', 'document',
  'setSaving', 'setError', 'setNotice', 'setJobs', 'setLoadError', 'setLoading',
  'setMutatingJobId', 'setSelectedJobId', 'setFormMode', 'setEditRevision', 'setPrompt',
  'setCadence', 'setMaximumDuration', 'setIsolated', 'setOneShot', 'setSelection',
  'setPromptEdited', 'setSaveAttempted',
]
const js = stripTypeScriptTypes(`function create({${names.join(',')}}) {
${source.slice(editStart, editEnd)}
${source.slice(start, end)}
return { save, cancel, remove, refreshJobs };
}`, { mode: 'strip' })
const create = new Function(js + '\nreturn create;')() as (env: Record<string, unknown>) => {
  save(event: { preventDefault(): void }): Promise<void>
  cancel(job: Record<string, unknown>): Promise<void>
  remove(job: Record<string, unknown>): Promise<void>
  refreshJobs(agent: string, generation: number): Promise<boolean>
}

const job = (id: string, revision = 1, oneShot = false) => ({
  id, revision, oneShot, prompt: 'Check the system', intervalSeconds: 3600,
  maxRunDurationSeconds: 600, isolated: false, providerId: 'provider', selectedModel: 'model',
  reasoningEffort: null,
})
const flush = () => new Promise<void>((resolve) => setImmediate(resolve))
function fixture(mode: 'create' | 'edit' = 'create', selected = 'job-a') {
  const pending: Array<{ path: string; init?: RequestInit | undefined; resolve(value: unknown): void; reject(error: Error): void }> = []
  const events: string[] = []
  const refs = {
    currentAgentIdRef: { current: 'agent-a' as string | null }, currentAgentGenerationRef: { current: 1 },
    editorGenerationRef: { current: 1 }, draftGenerationRef: { current: 0 }, loadGenerationRef: { current: 0 },
    selectedJobIdRef: { current: mode === 'edit' ? selected : null }, defaultSelectionOnCatalog: { current: false },
  }
  const state: Record<string, any> = {
    saving: false, error: null, notice: null, jobs: mode === 'edit' ? [job(selected)] : [],
    loadError: null, loading: false, mutatingJobId: null,
    selectedJobId: mode === 'edit' ? selected : null, formMode: mode,
    editRevision: mode === 'edit' ? { id: selected, revision: 1 } : null,
    prompt: 'draft', cadence: durationParts(3600), maximumDuration: durationParts(600),
    isolated: false, oneShot: false, selection: { providerId: 'provider', model: 'model', reasoningEffort: null },
    promptEdited: true, saveAttempted: false,
  }
  const env: Record<string, unknown> = {
    ...state, ...refs, agent: { id: 'agent-a' }, formError: null, promptError: null, cadenceError: null,
    maximumDurationError: null, selectionErrorTarget: 'cron-provider',
    durationSeconds, durationParts, cronAgentRequestIsCurrent, captureEditRevision, latestRequestGuard,
    jsonRequest: (body: unknown, method: string) => ({ method, headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body) }),
    request: (path: string, init?: RequestInit) => new Promise((resolve, reject) => pending.push({ path, init, resolve, reject })),
    window: { requestAnimationFrame: (fn: () => void) => fn() },
    document: { getElementById: () => ({ focus() {} }) },
  }
  for (const key of Object.keys(state)) env[`set${key[0].toUpperCase()}${key.slice(1)}`] = (value: unknown) => {
    events.push(key)
    state[key] = typeof value === 'function' ? value(state[key]) : value
    if (key === 'selectedJobId') refs.selectedJobIdRef.current = state[key]
  }
  return { pending, events, refs, state, handlers: create(env) }
}

for (const mode of ['create', 'edit'] as const) {
  test(`cron ${mode}: accepted identity and revision survive a failed post-save refresh`, async () => {
    const f = fixture(mode)
    const work = f.handlers.save({ preventDefault() {} })
    const accepted = job(mode === 'create' ? 'new-job' : 'job-a', 7)
    assert.equal(f.pending[0].init?.method, mode === 'create' ? 'POST' : 'PUT')
    f.pending[0].resolve(accepted)
    await flush()
    // The response identity must be retained before the list refresh succeeds.
    assert.equal(f.state.selectedJobId, accepted.id)
    assert.deepEqual(f.state.editRevision, { id: accepted.id, revision: 7 })
    assert.equal(f.state.formMode, 'edit')
    assert.deepEqual(f.state.jobs, [accepted])
    assert.equal(f.pending.length, 2)
    f.pending[1].reject(new Error('list read failed'))
    await work
    assert.match(f.state.notice, mode === 'create' ? /created/ : /updated/)
    assert.match(f.state.loadError, /list.*could not be refreshed.*list read failed/i)
    assert.equal(f.state.error, null)
    assert.equal(f.state.saving, false)
    assert.equal(f.pending.filter(p => p.init?.method === 'POST' || p.init?.method === 'PUT').length, 1)
  })
}

test('cron delete: confirmed removal survives a failed refresh', async () => {
  const f = fixture('edit')
  const work = f.handlers.remove(job('job-a'))
  f.pending[0].resolve(undefined)
  await flush()
  assert.deepEqual(f.state.jobs, [])
  assert.equal(f.state.selectedJobId, null)
  assert.equal(f.state.formMode, 'closed')
  f.pending[1].reject(new Error('read unavailable'))
  await work
  assert.match(f.state.notice, /deleted/)
  assert.match(f.state.loadError, /deleted.*could not be refreshed/)
  assert.equal(f.state.error, null)
  assert.equal(f.state.mutatingJobId, null)
})

test('cron delete: removing another row does not close the current editor', async () => {
  const f = fixture('edit', 'job-b')
  f.state.jobs = [job('job-a'), job('job-b')]
  const work = f.handlers.remove(job('job-a'))
  f.pending[0].resolve(undefined)
  await flush()
  f.pending[1].resolve([job('job-b')])
  await work
  assert.equal(f.state.selectedJobId, 'job-b')
  assert.equal(f.state.formMode, 'edit')
  assert.deepEqual(f.state.jobs, [job('job-b')])
})

for (const oneShot of [false, true]) {
  test(`cron cancellation: accepted ${oneShot ? 'one-shot' : 'recurring'} request is not undone by refresh failure`, async () => {
    const f = fixture('edit')
    const work = f.handlers.cancel(job('job-a', 1, oneShot))
    f.pending[0].resolve(undefined)
    await flush()
    f.pending[1].reject(new Error('read failed'))
    await work
    assert.match(f.state.notice, /Cancellation requested/)
    if (oneShot) {
      assert.match(f.state.notice, /one-shot/)
      assert.doesNotMatch(f.state.notice, /Future cadence remains active/)
    } else assert.match(f.state.notice, /Future cadence remains active/)
    assert.match(f.state.loadError, /could not be refreshed/)
    assert.equal(f.state.error, null)
  })
}

for (const action of ['save', 'cancel', 'remove'] as const) {
  test(`cron ${action}: rejected mutation is not presented as committed`, async () => {
    const f = fixture('edit')
    const work = action === 'save' ? f.handlers.save({ preventDefault() {} }) : f.handlers[action](job('job-a'))
    f.pending[0].reject(new Error('mutation rejected'))
    await work
    assert.equal(f.pending.length, 1)
    assert.equal(f.state.error, 'mutation rejected')
    assert.equal(f.state.notice, null)
    assert.equal(f.state.loadError, null)
    assert.equal(f.state.selectedJobId, 'job-a')
    assert.deepEqual(f.state.jobs, [job('job-a')])
  })

  test(`cron ${action}: stale completion after leaving and returning to an agent cannot change its new state`, async () => {
    const f = fixture('edit')
    const work = action === 'save' ? f.handlers.save({ preventDefault() {} }) : f.handlers[action](job('job-a'))
    f.refs.currentAgentGenerationRef.current += 2
    f.events.length = 0
    f.pending[0].resolve(job('job-a', 2))
    await work
    assert.deepEqual(f.events, [])
    assert.equal(f.pending.length, 1)
  })
}

test('cron save: an independently opened editor survives the earlier save result', async () => {
  const f = fixture('create')
  const work = f.handlers.save({ preventDefault() {} })
  f.refs.editorGenerationRef.current++
  f.refs.selectedJobIdRef.current = 'other'
  f.state.selectedJobId = 'other'
  f.state.prompt = 'A different unsaved task'
  f.pending[0].resolve(job('new-job', 1))
  await flush()
  f.pending[1].resolve([job('new-job', 1)])
  await work
  assert.equal(f.state.selectedJobId, 'other')
  assert.equal(f.state.prompt, 'A different unsaved task')
  assert.deepEqual(f.state.jobs, [job('new-job', 1)])
})

test('cron refresh: an older failed read cannot overwrite a newer successful poll', async () => {
  const f = fixture('edit')
  const work = f.handlers.cancel(job('job-a'))
  f.pending[0].resolve(undefined)
  await flush()
  const poll = f.handlers.refreshJobs('agent-a', 1)
  f.pending[2].resolve([job('job-a', 8)])
  await poll
  f.pending[1].reject(new Error('stale list failure'))
  await work
  assert.deepEqual(f.state.jobs, [job('job-a', 8)])
  assert.equal(f.state.loadError, null)
  assert.equal(f.state.error, null)
  assert.match(f.state.notice, /Cancellation requested/)
})

test('cron refresh: agent departure suppresses errors after a confirmed mutation', async () => {
  const f = fixture('edit')
  const work = f.handlers.cancel(job('job-a'))
  f.pending[0].resolve(undefined)
  await flush()
  f.refs.currentAgentIdRef.current = 'another-agent'
  f.refs.currentAgentGenerationRef.current++
  f.events.length = 0
  f.pending[1].reject(new Error('late read failure'))
  await work
  assert.deepEqual(f.events, [])
})

test('cron empty-state claim is suppressed when the list failed to load', () => {
  assert.match(source, /agent && !loading && !loadError && jobs\.length === 0 &&/)
})
