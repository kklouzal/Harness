import assert from 'node:assert/strict'
import test from 'node:test'
import {
  decodeHeartbeatView, heartbeatDraft, heartbeatIsSettling, heartbeatNextText, heartbeatOutcome, heartbeatRequest, heartbeatStatus, sameHeartbeatDraft,
  type Heartbeat, type HeartbeatDraft,
} from './agentHeartbeat.ts'

const id = (digit: number) => `00000000-0000-4000-8000-00000000000${digit}`
const heartbeat = (overrides: Partial<Heartbeat> = {}): Heartbeat => ({
  jobId: id(1), revision: 3, enabled: true, pausedByFailures: false, prompt: 'Look at the build server.', intervalSeconds: 1_800,
  activeFrom: '08:00', activeUntil: '22:00', activeDays: 31, providerId: 'provider-a', providerName: 'Provider A', model: 'model-a', reasoningEffort: null,
  conversationId: null, conversationTitle: null, conversationMissing: false, deliveryBinding: null, nextRunAt: '2026-12-01T12:30:00Z', waiting: null,
  lastRun: null, lastReply: null, ...overrides,
})
const run = (overrides: Record<string, unknown> = {}) => ({
  id: 'run-a', status: 'succeeded', createdAt: '2026-12-01T12:00:00Z', scheduledFor: '2026-12-01T12:00:00Z', startedAt: '2026-12-01T12:00:00Z',
  completedAt: '2026-12-01T12:01:00Z', cancellationRequestedAt: null, timedOutAt: null, error: null, delivery: 'nothing', ...overrides,
}) as unknown as NonNullable<Heartbeat['lastRun']>
const view = (value: unknown) => ({ timeZone: 'America/New_York', conversations: [{ id: id(2), title: 'Planning' }], heartbeat: value })

test('the settings are read whole or refused', () => {
  assert.deepEqual(decodeHeartbeatView(view(null), 'agent-a'), view(null))
  assert.deepEqual(decodeHeartbeatView(view(heartbeat({ lastRun: run() })), 'agent-a').heartbeat, heartbeat({ lastRun: run() }))
  for (const invalid of [null, {}, { ...view(null), conversations: [{ id: 'x', title: 'Planning' }] }, view(undefined), view(heartbeat({ jobId: 'x' })),
    view(heartbeat({ activeUntil: null })), view(heartbeat({ activeFrom: '8:00' })), view(heartbeat({ activeDays: 128 })), view(heartbeat({ prompt: '' })),
    view(heartbeat({ nextRunAt: 'soon' })), view(heartbeat({ waiting: 'later' as never })), view(heartbeat({ revision: -1 }))])
    assert.throws(() => decodeHeartbeatView(invalid, 'agent-a'))
})

test('a saved heartbeat round-trips through its fields', () => {
  for (const saved of [heartbeat(), heartbeat({ intervalSeconds: 7_200, activeFrom: null, activeUntil: null, activeDays: null }),
    heartbeat({ intervalSeconds: 86_400, conversationId: id(2), conversationTitle: 'Planning', reasoningEffort: 'low' })]) {
    const request = heartbeatRequest(heartbeatDraft(saved, 'other'), saved.revision)
    assert.ok('body' in request)
    assert.deepEqual(request.body, {
      enabled: true, prompt: saved.prompt, intervalSeconds: saved.intervalSeconds, activeFrom: saved.activeFrom, activeUntil: saved.activeUntil,
      activeDays: saved.activeDays, providerId: 'provider-a', model: 'model-a', reasoningEffort: saved.reasoningEffort,
      conversationId: saved.conversationId, deliveryBindingId: null, expectedRevision: 3,
    })
  }
  assert.deepEqual([heartbeatDraft(heartbeat({ intervalSeconds: 7_200 }), '')].map(({ every, unit }) => [every, unit]), [['2', 'hours']])
})

test('a new heartbeat is off, and each field that keeps it from being saved is named', () => {
  const first = heartbeatDraft(null, 'provider-a')
  assert.equal(first.enabled, false)
  assert.ok(sameHeartbeatDraft(first, heartbeatDraft(null, 'provider-a')))
  const draft: HeartbeatDraft = { ...first, prompt: 'Look.', model: 'model-a' }
  assert.ok('body' in heartbeatRequest(draft, null))
  assert.ok(!sameHeartbeatDraft(first, draft))
  const refused = (overrides: Partial<HeartbeatDraft>) => {
    const request = heartbeatRequest({ ...draft, ...overrides }, null)
    return 'field' in request ? request.field : null
  }
  assert.equal(refused({ prompt: ' \n' }), 'prompt')
  for (const [every, unit] of [['4', 'minutes'], ['8', 'days'], ['1.5', 'hours'], ['', 'hours'], ['-1', 'days']] as const)
    assert.equal(refused({ every, unit }), 'every')
  assert.equal(refused({ every: '5', unit: 'minutes' }), null)
  assert.equal(refused({ from: '09:00' }), 'hours')
  assert.equal(refused({ from: '09:00', until: '09:00' }), 'hours')
  assert.equal(refused({ from: '22:00', until: '06:00' }), null)
  assert.equal(refused({ days: 0 }), 'days')
  assert.equal(refused({ model: '' }), 'model')
})

test('the card says what the heartbeat does now and what the last beat came to', () => {
  const status = (overrides: Partial<Heartbeat>) => heartbeatStatus(heartbeat(overrides)).label
  assert.equal(heartbeatStatus(null).label, 'Off')
  assert.equal(status({}), 'On')
  assert.equal(status({ enabled: false }), 'Off')
  assert.equal(status({ enabled: false, pausedByFailures: true }), 'Paused after failures')
  assert.equal(status({ waiting: 'busy' }), 'Waiting')
  assert.equal(status({ enabled: false, lastRun: run({ status: 'running', completedAt: null }) }), 'Running')
  assert.equal(heartbeatNextText(heartbeat(), () => 'at 12:30'), 'Next beat at 12:30')
  assert.equal(heartbeatNextText(heartbeat({ enabled: false })), null)
  assert.match(heartbeatNextText(heartbeat({ enabled: false, pausedByFailures: true }))!, /five times in a row/)

  assert.equal(heartbeatOutcome(heartbeat({ lastRun: run({ status: 'running', completedAt: null }) })), null)
  assert.deepEqual(heartbeatOutcome(heartbeat({ lastRun: run(), lastReply: ' NO_REPLY\n' })), { note: 'Nothing new to report.' })
  assert.deepEqual(heartbeatOutcome(heartbeat({ lastRun: run(), lastReply: 'Build 7 failed.' })), { report: 'Build 7 failed.' })
  assert.equal(heartbeatOutcome(heartbeat({ lastRun: run({ status: 'failed', error: 'Refused.' }) })), null)
  assert.match((heartbeatOutcome(heartbeat({ lastRun: run({ status: 'cancelled', timedOutAt: '2026-12-01T12:10:00Z' }) })) as { note: string }).note, /10 minutes/)
  // The card reads again until the report has gone where it goes.
  assert.equal(heartbeatIsSettling(heartbeat({ lastRun: run({ delivery: null }) })), true)
  assert.equal(heartbeatIsSettling(heartbeat({ lastRun: run() })), false)
})
