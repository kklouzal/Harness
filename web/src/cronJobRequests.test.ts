import assert from 'node:assert/strict'
import { readFileSync } from 'node:fs'
import { stripTypeScriptTypes } from 'node:module'
import test from 'node:test'
import { captureEditRevision, latestRequestGuard } from './appState.ts'
import {
  acknowledgedCronJobPath, cronAgentRequestIsCurrent, cronJobIsActive, decodeCronJob, decodeCronJobs, durationParts, durationSeconds, localDateTimeInputValue,
  mergeCronJobSnapshot, validateCronNextRun,
} from './cronJobs.ts'
import { AcknowledgedResponseError, ApiError, type ApiResponseAcknowledgement } from './appApi.ts'
import { nodeWriteField } from './nodes.ts'

const source = readFileSync(new URL('./CronJobsView.tsx', import.meta.url), 'utf8')
const start = source.indexOf('  async function refreshJobs(')
const end = source.indexOf('\n  return (', start)
const editStart = source.indexOf('  function openEdit(')
const editEnd = source.indexOf('\n  function chooseProvider(', editStart)
assert.ok(start >= 0 && end > start && editStart >= 0 && editEnd > editStart)
const names = [
  'agent', 'saving', 'unconfirmedWrite', 'formMode', 'editRevision', 'formError', 'selection', 'promptError',
  'cadenceError', 'maximumDurationError', 'selectionErrorTarget', 'prompt', 'cadence',
  'maximumDuration', 'isolated', 'oneShot', 'nodeId', 'selectedJob', 'cronJobIsActive', 'nodeWriteField', 'mutation', 'request',
  'currentAgentIdRef', 'currentAgentGenerationRef', 'editorGenerationRef', 'draftGenerationRef',
  'loadGenerationRef', 'selectedJobIdRef', 'defaultSelectionOnCatalog', 'jobsRef',
  'durationSeconds', 'durationParts', 'cronAgentRequestIsCurrent', 'jsonRequest',
  'AcknowledgedResponseError', 'ApiError', 'acknowledgedCronJobPath', 'decodeCronJob', 'decodeCronJobs', 'mergeCronJobSnapshot',
  'captureEditRevision', 'latestRequestGuard', 'window', 'document',
  'setSaving', 'setUnconfirmedWrite', 'setError', 'setNotice', 'setJobs', 'setLoadError', 'setLoading',
  'setMutation', 'setSelectedJobId', 'setFormMode', 'setEditRevision', 'setPrompt',
  'setCadence', 'setMaximumDuration', 'setIsolated', 'setOneShot', 'setNodeId', 'setSelection',
  'setPromptEdited', 'setSaveAttempted',
  'nextRun', 'nextRunEdited', 'nextRunError', 'setNextRun', 'setNextRunEdited', 'setHistoryJobId',
  'validateCronNextRun', 'localDateTimeInputValue', 'setDirty',
  'calendar', 'calendarError', 'scheduleKind', 'localTime', 'weekdays', 'destination',
  'setScheduleKind', 'setLocalTime', 'setWeekdays', 'setDestination', 'CRON_WEEKDAYS', 'destinationOf', 'destinationBinding',
]
const busy = source.match(/^  const busy = .+$/m)
const defaultCadence = source.match(/^const DEFAULT_CADENCE_SECONDS = .+$/m)
assert.ok(busy && defaultCadence)
const js = stripTypeScriptTypes(`function create({${names.join(',')}}) {
${defaultCadence[0]}
${busy[0]}
${source.slice(editStart, editEnd)}
${source.slice(start, end)}
return { save, cancel, remove, refreshJobs, runNow, setPaused };
}`, { mode: 'strip' })
const create = new Function(js + '\nreturn create;')() as (env: Record<string, unknown>) => {
  save(event: { preventDefault(): void }): Promise<void>
  cancel(job: Record<string, unknown>): Promise<void>
  remove(job: Record<string, unknown>): Promise<void>
  refreshJobs(agent: string, generation: number): Promise<boolean>
  setPaused(job: Record<string, unknown>, paused: boolean): Promise<void>
}

const job = (id: string, revision = 1, oneShot = false) => ({
  id, revision, oneShot, ownerUserId: 'user-a', agentId: 'agent-a', pending: false,
  createdAt: '2026-10-25T12:00:00Z', updatedAt: '2026-10-25T12:00:00Z', nextRunAt: '2026-10-25T13:00:00Z',
  providerName: 'Provider', lastRun: null, prompt: 'Check the system', intervalSeconds: 3600,
  maxRunDurationSeconds: 600, isolated: false, providerId: 'provider', selectedModel: 'model',
  reasoningEffort: null,
})
const calendarEnv = (view: { env: Record<string, unknown>; state: Record<string, unknown> }) => ({ ...view.env, ...view.state })
const flush = () => new Promise<void>((resolve) => setImmediate(resolve))
function fixture(mode: 'create' | 'edit' = 'create', selected = 'job-a') {
  const pending: Array<{ path: string; init?: RequestInit | undefined; acknowledgement: ApiResponseAcknowledgement; resolve(value: unknown): void; reject(error: Error): void }> = []
  const events: string[] = []
  const refs = {
    currentAgentIdRef: { current: 'agent-a' as string | null }, currentAgentGenerationRef: { current: 1 },
    editorGenerationRef: { current: 1 }, draftGenerationRef: { current: 0 }, loadGenerationRef: { current: 0 },
    selectedJobIdRef: { current: mode === 'edit' ? selected : null }, defaultSelectionOnCatalog: { current: false },
    jobsRef: { current: mode === 'edit' ? [job(selected)] : [] },
  }
  const state: Record<string, any> = {
    saving: false, unconfirmedWrite: false, error: null, notice: null, jobs: mode === 'edit' ? [job(selected)] : [],
    loadError: null, loading: false, mutation: null,
    selectedJobId: mode === 'edit' ? selected : null, formMode: mode,
    editRevision: mode === 'edit' ? { id: selected, revision: 1 } : null,
    prompt: 'draft', cadence: durationParts(3600), maximumDuration: durationParts(600),
    isolated: false, oneShot: false, nodeId: null, selection: { providerId: 'provider', model: 'model', reasoningEffort: null },
    promptEdited: true, saveAttempted: false, nextRun: '', nextRunEdited: false, historyJobId: null, dirty: false,
    scheduleKind: 'interval', localTime: '09:00', weekdays: 31, destination: 'none',
  }
  const env: Record<string, unknown> = {
    ...state, ...refs, agent: { id: 'agent-a' }, formError: null, promptError: null, cadenceError: null,
    maximumDurationError: null, nextRunError: null, selectionErrorTarget: 'cron-provider',
    calendar: false, calendarError: null, CRON_WEEKDAYS: 31,
    destinationOf: (item: { deliveryBinding?: { id: string } | null; deliverToOrigin?: boolean }) =>
      item.deliveryBinding ? `binding:${item.deliveryBinding.id}` : item.deliverToOrigin ? 'origin' : 'none',
    destinationBinding: (value: string) => value.startsWith('binding:') ? value.slice('binding:'.length) : null,
    validateCronNextRun, localDateTimeInputValue,
    selectedJob: mode === 'edit' ? job(selected) : null, cronJobIsActive, nodeWriteField,
    durationSeconds, durationParts, cronAgentRequestIsCurrent, captureEditRevision, latestRequestGuard,
    AcknowledgedResponseError, ApiError, acknowledgedCronJobPath, decodeCronJob, decodeCronJobs, mergeCronJobSnapshot,
    jsonRequest: (body: unknown, method: string) => ({ method, headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body) }),
    request: (path: string, init?: RequestInit, onAcknowledged?: (receipt: ApiResponseAcknowledgement) => void) => new Promise((resolve, reject) => {
      const call = { path, init, acknowledgement: { status: init?.method === 'POST' ? 201 : 200, location: null } as ApiResponseAcknowledgement,
        resolve(value: unknown) { onAcknowledged?.(call.acknowledgement); resolve(value) },
        reject(error: Error) {
          if (error instanceof AcknowledgedResponseError) onAcknowledged?.({ status: error.status, location: error.location })
          reject(error)
        } }
      pending.push(call)
    }),
    window: { requestAnimationFrame: (fn: () => void) => fn() },
    document: { getElementById: () => ({ focus() {} }) },
  }
  for (const key of Object.keys(state)) env[`set${key[0].toUpperCase()}${key.slice(1)}`] = (value: unknown) => {
    events.push(key)
    state[key] = typeof value === 'function' ? value(state[key]) : value
    if (key === 'selectedJobId') refs.selectedJobIdRef.current = state[key]
  }
  return { pending, events, refs, state, env, handlers: create(env), render: () => create({ ...env, ...state }) }
}

test('cron node: a write names the node only when it changed, and an edit reopens on the saved node', async () => {
  const device = '10000000-0000-4000-8000-000000000009'
  const node = { id: device, kind: 'device', label: 'dev-01', state: 'active', online: true, agentStopped: false, updating: false, removed: false, lastSeenAt: null }
  const bodyOf = (f: ReturnType<typeof fixture>) => JSON.parse(String(f.pending[0].init?.body))

  const unchanged = fixture('edit')
  void unchanged.handlers.save({ preventDefault() {} })
  assert.equal('nodeId' in bodyOf(unchanged), false)

  const created = fixture('create')
  void created.handlers.save({ preventDefault() {} })
  assert.equal('nodeId' in bodyOf(created), false)

  const changed = fixture('edit')
  const changedHandlers = changed.render
  changed.state.nodeId = device
  void changedHandlers().save({ preventDefault() {} })
  assert.equal(bodyOf(changed).nodeId, device)

  const back = fixture('edit')
  back.state.selectedJob = { ...job('job-a'), nodeId: device, node }
  void back.render().save({ preventDefault() {} })
  assert.equal(bodyOf(back).nodeId, null, 'moving a job back to Harness is an explicit null')

  const accepted = fixture('edit')
  void accepted.handlers.save({ preventDefault() {} })
  accepted.pending[0].resolve({ ...job('job-a', 2), nodeId: device, node })
  await flush()
  assert.equal(accepted.state.nodeId, device)
  assert.throws(() => decodeCronJob({ ...job('job-a'), nodeId: 'not-a-uuid' }, 'agent-a'))
  assert.throws(() => decodeCronJob({ ...job('job-a'), nodeId: device, node: { ...node, id: null, kind: 'harness' } }, 'agent-a'))
})

for (const mode of ['create', 'edit'] as const) {
  test(`cron ${mode}: accepted identity and revision survive a failed post-save refresh`, async () => {
    const f = fixture(mode)
    const work = f.handlers.save({ preventDefault() {} })
    // SQL creation starts at0; full PUT advances the submitted revision once.
    const accepted = job(mode === 'create' ? 'new-job' : 'job-a', mode === 'create' ? 0 : 2)
    assert.equal(f.pending[0].init?.method, mode === 'create' ? 'POST' : 'PUT')
    f.pending[0].resolve(accepted)
    await flush()
    // The response identity must be retained before the list refresh succeeds.
    assert.equal(f.state.selectedJobId, accepted.id)
    assert.deepEqual(f.state.editRevision, { id: accepted.id, revision: accepted.revision })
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

test('Cron creation reconciles the authoritative Location when a valid same-agent body names another revision0 job', async () => {
  const f = fixture()
  const existingId = '10000000-0000-4000-8000-000000000001'
  const createdId = '10000000-0000-4000-8000-000000000002'
  const work = f.handlers.save({ preventDefault() {} })
  f.refs.draftGenerationRef.current++
  f.state.prompt = 'Newer local draft'
  f.pending[0].acknowledgement = { status: 201, location: `/api/cron-jobs/${createdId}` }
  f.pending[0].resolve(job(existingId, 0))
  await flush()
  assert.equal(f.pending[1].path, '/api/agents/agent-a/cron-jobs')
  f.pending[1].resolve([job(existingId, 0), job(createdId, 0)])
  await work
  assert.deepEqual(f.state.editRevision, { id: createdId, revision: 0 })
  assert.equal(f.state.selectedJobId, createdId)
  assert.equal(f.state.prompt, 'Newer local draft')
  assert.equal(f.pending.filter(call => call.init?.method === 'POST').length, 1)
})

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
  assert.equal(f.state.mutation, null)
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

test('cron save: a revision conflict reads the changed job at once and keeps the edit and its error', async () => {
  const f = fixture('edit')
  const work = f.handlers.save({ preventDefault() {} })
  f.pending[0].reject(new ApiError('Cron job changed since it was loaded.', 409, 'cron_revision_conflict'))
  await flush()
  assert.equal(f.pending.length, 2)
  assert.equal(f.pending[1].init?.method ?? 'GET', 'GET')
  f.pending[1].resolve([job('job-a', 2)])
  await work
  assert.equal(f.state.jobs[0].revision, 2)
  assert.deepEqual(f.state.editRevision, { id: 'job-a', revision: 1 }, 'only the person may choose to replace the other change')
  assert.equal(f.state.prompt, 'draft')
  assert.equal(f.state.error, 'Cron job changed since it was loaded.')
  assert.equal(f.state.saving, false)
})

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
  f.pending[0].resolve(job('new-job', 0))
  await flush()
  f.pending[1].resolve([job('new-job', 0)])
  await work
  assert.equal(f.state.selectedJobId, 'other')
  assert.equal(f.state.prompt, 'A different unsaved task')
  assert.deepEqual(f.state.jobs, [job('new-job', 0)])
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

for (const malformedJson of [true, false]) {
  test(`cron accepted creation ${malformedJson ? 'unreadable body' : 'invalid DTO'} reconciles only its authoritative Location and retains newer edits`, async () => {
    const f = fixture()
    const id = '10000000-0000-4000-8000-000000000001'
    const path = `/api/cron-jobs/${id}`
    const work = f.handlers.save({ preventDefault() {} })
    f.refs.draftGenerationRef.current++
    f.state.prompt = 'Newer draft'
    if (malformedJson) f.pending[0].reject(new AcknowledgedResponseError(201, new SyntaxError('Controlled body failure.'), path))
    else { f.pending[0].acknowledgement = { status: 201, location: path }; f.pending[0].resolve({}) }
    await flush()
    assert.equal(f.pending[1].path, '/api/agents/agent-a/cron-jobs')
    assert.equal(f.pending[1].init?.method, undefined)
    f.pending[1].resolve([job(id, 0)])
    await flush()
    assert.equal(f.state.selectedJobId, id)
    assert.deepEqual(f.state.editRevision, { id, revision: 0 })
    assert.equal(f.state.prompt, 'Newer draft')
    assert.match(f.state.notice, /initial receipt.*verified.*Newer edits remain unsaved/)
    await work
    assert.equal(f.pending.length, 2)
    assert.equal(f.pending.filter(call => call.init?.method === 'POST').length, 1)
  })
}

test('cron accepted creation without usable identity retains a newer draft and blocks replay until explicit selection', async () => {
  const f = fixture()
  const work = f.handlers.save({ preventDefault() {} })
  f.refs.draftGenerationRef.current++
  f.state.prompt = 'Newer draft'
  f.pending[0].reject(new AcknowledgedResponseError(201, new SyntaxError('Controlled body failure.'), 'https://external.example/job'))
  await flush()
  assert.equal(f.pending[1].path, '/api/agents/agent-a/cron-jobs')
  assert.equal(f.state.unconfirmedWrite, true)
  assert.equal(f.state.prompt, 'Newer draft')
  assert.match(f.state.error, /creation was acknowledged.*could not be verified/)
  f.pending[1].resolve([job('server-job', 0)])
  await work
  await f.render().save({ preventDefault() {} })
  assert.equal(f.pending.filter(call => call.init?.method === 'POST').length, 1)
})

test('cron accepted creation with unchanged draft consumes that creation instead of offering another POST', async () => {
  const f = fixture()
  const work = f.handlers.save({ preventDefault() {} })
  f.pending[0].resolve({})
  await flush()
  assert.equal(f.state.formMode, 'closed')
  assert.equal(f.state.prompt, '')
  assert.match(f.state.error, /creation was acknowledged/)
  f.pending[1].resolve([job('server-job', 0)])
  await work
})

test('cron canonical readback rejects foreign agent/identity instead of adopting its resource', async () => {
  const f = fixture()
  const path = '/api/cron-jobs/10000000-0000-4000-8000-000000000001'
  const work = f.handlers.save({ preventDefault() {} })
  f.pending[0].reject(new AcknowledgedResponseError(201, new SyntaxError('Controlled body failure.'), path))
  await flush()
  f.pending[1].resolve([{ ...job('foreign-job'), agentId: 'other-agent' }])
  await flush()
  assert.equal(f.state.selectedJobId, null)
  assert.match(f.state.error, /Readback failed.*invalid.*another agent/)
  await work
  assert.equal(f.pending.length, 2)
  assert.deepEqual(f.state.jobs, [])
})

for (const mode of ['create', 'edit'] as const) {
  for (const malformedBody of [false, true]) {
    test(`cron ${mode}: ${malformedBody ? 'unreadable' : 'later valid'} receipt never rebases a newer draft onto another writer revision`, async () => {
      const f = fixture(mode)
      const id = mode === 'create' ? '10000000-0000-4000-8000-000000000001' : 'job-a'
      const ownRevision = mode === 'create' ? 0 : 2
      const previousAuthority = f.state.editRevision
      const external = { ...job(id, ownRevision + 1), prompt: 'Other writer prompt' }
      const work = f.handlers.save({ preventDefault() {} })
      f.refs.draftGenerationRef.current++
      f.state.prompt = 'Retained local draft'
      if (malformedBody) f.pending[0].reject(new AcknowledgedResponseError(mode === 'create' ? 201 : 200,
        new SyntaxError('Controlled body failure.'), mode === 'create' ? `/api/cron-jobs/${id}` : null))
      else {
        f.pending[0].acknowledgement = { status: mode === 'create' ? 201 : 200, location: mode === 'create' ? `/api/cron-jobs/${id}` : null }
        f.pending[0].resolve(external)
      }
      await flush()
      f.pending[1].resolve([external])
      await work
      assert.deepEqual(f.state.jobs, [external])
      assert.deepEqual(f.state.editRevision, previousAuthority)
      assert.equal(f.state.prompt, 'Retained local draft')
      assert.equal(f.state.unconfirmedWrite, true)
      assert.match(f.state.error, /acknowledged.*changed after this write/)
      await f.render().save({ preventDefault() {} })
      assert.equal(f.pending.length, 2)
    })
  }

  test(`cron ${mode}: an exact own receipt followed by a later canonical revision keeps the original write authority`, async () => {
    const f = fixture(mode)
    const id = mode === 'create' ? 'new-job' : 'job-a'
    const ownRevision = mode === 'create' ? 0 : 2
    const external = { ...job(id, ownRevision + 1), prompt: 'Other writer prompt' }
    const work = f.handlers.save({ preventDefault() {} })
    f.refs.draftGenerationRef.current++
    f.state.prompt = 'Retained local draft'
    f.pending[0].resolve(job(id, ownRevision))
    await flush()
    f.pending[1].resolve([external])
    await work
    assert.deepEqual(f.state.jobs, [external])
    assert.deepEqual(f.state.editRevision, { id, revision: ownRevision })
    const next = f.render().save({ preventDefault() {} })
    assert.equal(JSON.parse(f.pending[2].init!.body as string).expectedRevision, ownRevision)
    f.pending[2].reject(new ApiError('Controlled revision conflict.', 409))
    await flush()
    // The refusal reads the job again.
    f.pending[3].resolve([external])
    await next
    assert.deepEqual(f.state.editRevision, { id, revision: ownRevision })
    assert.equal(f.state.prompt, 'Retained local draft')
    assert.deepEqual(f.state.jobs, [external])
    assert.match(f.state.error, /revision conflict/)
  })
}

test('cron next run: sent as an instant only after the user changed the field; Run now posts to the job and reports the request', async () => {
  const bodyOf = (f: ReturnType<typeof fixture>) => JSON.parse(String(f.pending[0].init?.body))
  // Reopening a job fills the field with its next run, which an ordinary edit must not send back.
  const untouched = fixture('edit')
  void untouched.render().save({ preventDefault() {} })
  assert.equal('nextRunAt' in bodyOf(untouched), false)

  const chosen = fixture('edit')
  const later = new Date(Date.now() + 3 * 3_600_000)
  later.setSeconds(0, 0)
  chosen.state.nextRun = localDateTimeInputValue(later)
  chosen.state.nextRunEdited = true
  void chosen.render().save({ preventDefault() {} })
  assert.equal(bodyOf(chosen).nextRunAt, later.toISOString())

  // Cleared by the user: nothing is sent, so the server's rule applies.
  const cleared = fixture('create')
  cleared.state.nextRunEdited = true
  void cleared.render().save({ preventDefault() {} })
  assert.equal('nextRunAt' in bodyOf(cleared), false)

  const run = fixture('edit')
  const handlers = create({ ...run.refs, ...run.state, agent: { id: 'agent-a' }, cronAgentRequestIsCurrent, latestRequestGuard, decodeCronJobs,
    mergeCronJobSnapshot, request: (path: string, init?: RequestInit) => new Promise((resolve, reject) => {
      run.pending.push({ path, init, acknowledgement: { status: 204, location: null }, resolve, reject })
    }),
    ...Object.fromEntries(['setMutation', 'setError', 'setNotice', 'setJobs', 'setLoadError', 'setLoading'].map((name) => [name, (value: unknown) => {
      const key = name[3].toLowerCase() + name.slice(4)
      run.state[key] = typeof value === 'function' ? (value as (current: unknown) => unknown)(run.state[key]) : value
    }])) }) as unknown as { runNow(job: Record<string, unknown>): Promise<void> }
  const requested = handlers.runNow(job('job-a'))
  assert.deepEqual([run.pending[0].path, run.pending[0].init?.method, run.state.mutation], ['/api/cron-jobs/job-a/run', 'POST', { jobId: 'job-a', action: 'run' }])
  await run.render().save({ preventDefault() {} })
  await run.render().remove(job('job-a'))
  assert.equal(run.pending.length, 1, 'a requested run blocks both Save and Delete while held')
  run.pending[0].resolve(undefined)
  await flush()
  assert.equal(run.state.notice, 'Run requested. It starts within a few seconds; the schedule is unchanged.')
  // The list is read again at once, so the waiting occurrence shows without the idle poll's minute.
  assert.equal(run.pending[1].path, '/api/agents/agent-a/cron-jobs')
  run.pending[1].resolve([{ ...job('job-a'), pending: true }])
  await requested
  assert.deepEqual([run.state.jobs[0].pending, run.state.mutation, run.state.error], [true, null, null])
})

test('a calendar schedule is sent as a time of day and weekdays, without a chosen next run; the destination as chosen', async () => {
  const interval = fixture('create')
  void interval.handlers.save({ preventDefault() {} })
  const intervalBody = JSON.parse(String(interval.pending[0]!.init!.body))
  assert.equal(intervalBody.schedule, 'interval')
  // A new job has no origin: nothing about delivery is sent unless a channel is chosen.
  assert.equal('localTime' in intervalBody || 'weekdays' in intervalBody || 'deliverToOrigin' in intervalBody || 'deliveryBindingId' in intervalBody, false)
  const channel = fixture('create')
  void create({ ...calendarEnv(channel), destination: 'binding:0b5c1c3e-7a51-4c35-9b8f-2d9c6f1e4a10' }).save({ preventDefault() {} })
  const channelBody = JSON.parse(String(channel.pending[0]!.init!.body))
  assert.deepEqual([channelBody.deliveryBindingId, 'deliverToOrigin' in channelBody], ['0b5c1c3e-7a51-4c35-9b8f-2d9c6f1e4a10', false])

  const newCalendar = fixture('create')
  void create({ ...calendarEnv(newCalendar), calendar: true, scheduleKind: 'calendar', cadence: durationParts(0) })
    .save({ preventDefault() {} })
  assert.equal(JSON.parse(String(newCalendar.pending[0]!.init!.body)).intervalSeconds, 86_400)

  const calendar = fixture('edit')
  // The user had also typed a next run before switching to a time of day: it is not sent.
  void create({ ...calendarEnv(calendar), calendar: true, scheduleKind: 'calendar', localTime: '18:30', weekdays: 96, destination: 'origin',
    nextRun: '2099-01-01T09:00', nextRunEdited: true, selectedJob: { ...job('job-a'), origin: { kind: 'conversation', title: 'Planning', available: true } } })
    .save({ preventDefault() {} })
  const body = JSON.parse(String(calendar.pending[0]!.init!.body))
  assert.equal(body.intervalSeconds, job('job-a').intervalSeconds)
  assert.deepEqual([body.schedule, body.localTime, body.weekdays, body.deliverToOrigin, body.deliveryBindingId, 'nextRunAt' in body],
    ['calendar', '18:30', 96, true, null, false])

  // An edit names the destination in full: a channel (not the origin), or nowhere.
  for (const [destination, expected] of [['binding:0b5c1c3e-7a51-4c35-9b8f-2d9c6f1e4a10', [false, '0b5c1c3e-7a51-4c35-9b8f-2d9c6f1e4a10']], ['none', [false, null]]] as const) {
    const edit = fixture('edit')
    void create({ ...calendarEnv(edit), destination }).save({ preventDefault() {} })
    const sent = JSON.parse(String(edit.pending[0]!.init!.body))
    assert.deepEqual([sent.deliverToOrigin, sent.deliveryBindingId], expected)
  }
})

test('pause and resume post to the job and re-read the list; a refusal is shown and nothing is re-read', async () => {
  const view = fixture('edit')
  const pausing = view.handlers.setPaused(job('job-a'), true)
  assert.deepEqual([view.pending[0]!.path, view.pending[0]!.init?.method], ['/api/cron-jobs/job-a/pause', 'POST'])
  view.pending[0]!.resolve(undefined)
  await flush()
  assert.equal(view.pending[1]!.path, '/api/agents/agent-a/cron-jobs')
  view.pending[1]!.resolve([{ ...job('job-a'), pausedAt: '2026-11-11T12:00:00Z' }])
  await pausing
  assert.match(view.state.notice, /^Job paused\./)
  assert.equal(view.state.jobs[0].pausedAt, '2026-11-11T12:00:00Z')
  assert.equal(view.state.mutation, null)

  const refused = fixture('edit')
  const resuming = refused.handlers.setPaused(job('job-a'), false)
  assert.equal(refused.pending[0]!.path, '/api/cron-jobs/job-a/resume')
  refused.pending[0]!.reject(new ApiError('This scheduled job is not paused.', 409))
  await resuming
  assert.equal(refused.state.error, 'This scheduled job is not paused.')
  assert.equal(refused.pending.length, 1)
})
