import assert from 'node:assert/strict'
import test from 'node:test'
import { decodeProviderOutages, formatWaitDuration, liveOrKeptPartial, providerWaitNoticeText } from './providerWait.ts'

test('wait durations read in whole seconds, minutes and hours', () => {
  assert.equal(formatWaitDuration(-5000), '0 s')
  assert.equal(formatWaitDuration(999), '0 s')
  assert.equal(formatWaitDuration(45_400), '45 s')
  assert.equal(formatWaitDuration(60_000), '1 min 0 s')
  assert.equal(formatWaitDuration(135_000), '2 min 15 s')
  assert.equal(formatWaitDuration(3_600_000), '1 h 0 min')
  assert.equal(formatWaitDuration(3_785_000), '1 h 3 min')
})

const wait = { since: '2026-11-08T10:00:30Z', resuming: false, outageSince: '2026-11-08T10:00:00Z',
  nextAttemptAt: '2026-11-08T10:03:00Z', failure: 'HTTP 503', partialContent: null, partialReasoning: null }
const at = (time: string) => Date.parse(`2026-11-08T${time}Z`)

test('the status row counts down from the outage start and toward the next attempt', () => {
  assert.deepEqual(providerWaitNoticeText(wait, 'TensorFold', at('10:02:15')), {
    headline: 'TensorFold is not responding (HTTP 503)', elapsed: 'down 2 min 15 s', next: 'next attempt in 45 s' })
  // The run's own pause is the fallback start; a past or missing attempt is being retried.
  assert.deepEqual(providerWaitNoticeText({ ...wait, outageSince: null, failure: null }, 'vLLM', at('10:03:00.500')), {
    headline: 'vLLM is not responding', elapsed: 'down 2 min 30 s', next: 'retrying now…' })
  assert.equal(providerWaitNoticeText({ ...wait, nextAttemptAt: null }, 'vLLM', at('10:01:00')).next, 'retrying now…')
  assert.deepEqual(providerWaitNoticeText({ ...wait, resuming: true, outageSince: null, nextAttemptAt: null, failure: null },
    'TensorFold', at('10:01:00')), { headline: 'TensorFold answered', elapsed: 'paused 30 s', next: 'resuming the reply…' })
})

test('a paused run shows its kept partial until the live stream holds that run', () => {
  // Not paused: the live tail is unchanged.
  assert.equal(liveOrKeptPartial(null, null, null, 'kept'), null)
  assert.equal(liveOrKeptPartial({ runId: 'a' }, 'live', null, null), 'live')
  // Paused with no live partial for the run (a reload, or another run's leftover): the kept text.
  assert.equal(liveOrKeptPartial(null, null, 'run', 'kept'), 'kept')
  assert.equal(liveOrKeptPartial({ runId: 'old' }, 'old text', 'run', 'kept'), 'kept')
  assert.equal(liveOrKeptPartial({ runId: 'old' }, 'old text', 'run', ' \n'), 'old text')
  // Resumed deltas for the run take over, so the partial is never shown twice.
  assert.equal(liveOrKeptPartial({ runId: 'run' }, 'kept and more', 'run', 'kept'), 'kept and more')
  assert.equal(liveOrKeptPartial({ runId: 'run' }, null, 'run', 'kept'), null)
})

test('provider outages decode strictly', () => {
  const outage = { providerId: 'p', providerName: 'TensorFold', since: '2026-11-08T10:00:00Z',
    nextAttemptAt: '2026-11-08T10:01:30Z', failedAttempts: 2, failure: 'connection failure', pausedConversationIds: ['c'] }
  assert.deepEqual(decodeProviderOutages([]), [])
  assert.deepEqual(decodeProviderOutages([outage]), [outage])
  for (const value of [null, {}, [{ ...outage, providerName: '' }], [{ ...outage, since: 'later' }],
    [{ ...outage, nextAttemptAt: null }], [{ ...outage, failedAttempts: -1 }], [{ ...outage, failedAttempts: 1.5 }],
    [{ ...outage, failure: null }], [{ ...outage, pausedConversationIds: [''] }], [{ ...outage, pausedConversationIds: null }]])
    assert.throws(() => decodeProviderOutages(value), /Provider outages returned an invalid response/)
})
