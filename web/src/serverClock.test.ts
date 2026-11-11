import assert from 'node:assert/strict'
import test from 'node:test'
import { providerWaitNoticeText } from './providerWait.ts'
import { decodeServerTime, elapsedTurnSeconds, nextServerClockOffset, serverNow } from './serverClock.ts'

const server = (iso: string) => Date.parse(iso)

test('the offset is the server clock minus the page clock, taken from the best sample', () => {
  const at = '2026-11-11T12:00:00.000Z'
  // The page's clock is five minutes behind.
  const client = server(at) - 300_000
  let offset = nextServerClockOffset(null, at, client)
  assert.equal(offset, 300_000)
  // A slower event (its sample is lower by its delay) and a marginally faster one change nothing.
  offset = nextServerClockOffset(offset, at, client + 400)
  assert.equal(offset, 300_000)
  offset = nextServerClockOffset(offset, at, client - 20)
  assert.equal(offset, 300_000)
  // A clearly faster event is a better measurement.
  offset = nextServerClockOffset(offset, at, client - 120)
  assert.equal(offset, 300_120)
  // The page's clock is corrected (set forward five minutes): the next sample replaces the offset.
  offset = nextServerClockOffset(offset, at, client + 300_000)
  assert.equal(offset, 0)
  // ... and set back again.
  offset = nextServerClockOffset(offset, at, client)
  assert.equal(offset, 300_000)
  // Invalid samples are ignored.
  for (const invalid of [null, undefined, 5, '', 'yesterday'])
    assert.equal(nextServerClockOffset(offset, invalid, client), 300_000)
  assert.equal(nextServerClockOffset(null, 'yesterday', client), null)
  assert.equal(nextServerClockOffset(offset, at, Number.NaN), 300_000)
})

test('a turn timer measured against the server clock is right whatever the page clock says', () => {
  const createdAt = '2026-11-11T12:00:00.000Z'
  const trueNow = server('2026-11-11T12:01:05.400Z')
  for (const skew of [0, -3_600_000, 7_200_000, -90_000]) {
    // The page clock reads trueNow + skew; the last server-time sample arrived 30 s ago.
    const offset = nextServerClockOffset(null, new Date(trueNow - 30_000).toISOString(), trueNow - 30_000 + skew)
    assert.equal(elapsedTurnSeconds(createdAt, serverNow(offset, trueNow + skew)), 65, `skew ${skew}`)
  }
  // Without an offset the page clock is used, as before: a clock an hour behind sticks at zero, one ahead overshoots.
  assert.equal(elapsedTurnSeconds(createdAt, serverNow(null, trueNow - 3_600_000)), 0)
  assert.equal(elapsedTurnSeconds(createdAt, serverNow(null, trueNow + 7_200_000)), 7265)
  // A finished turn is measured between two server timestamps and needs no clock.
  assert.equal(elapsedTurnSeconds(createdAt, server('2026-11-11T12:00:42.900Z')), 42)
  assert.equal(elapsedTurnSeconds('never', trueNow), null)
  assert.equal(elapsedTurnSeconds(createdAt, Number.NaN), null)
})

test('the provider-wait countdown runs against the server clock', () => {
  const wait = { since: '2026-11-11T12:00:00Z', resuming: false, outageSince: '2026-11-11T11:58:00Z',
    nextAttemptAt: '2026-11-11T12:01:00Z', failure: null, partialContent: null, partialReasoning: null }
  const trueNow = server('2026-11-11T12:00:15Z')
  const skew = -600_000
  const offset = nextServerClockOffset(null, new Date(trueNow).toISOString(), trueNow + skew)
  const text = providerWaitNoticeText(wait, 'GB10', serverNow(offset, trueNow + skew))
  assert.equal(text.elapsed, 'down 2 min 15 s')
  assert.equal(text.next, 'next attempt in 45 s')
  // Against the page clock alone the same wait would read as not yet begun and ten minutes from its next attempt.
  assert.equal(providerWaitNoticeText(wait, 'GB10', trueNow + skew).next, 'next attempt in 10 min 45 s')
})

test('a server-time event carries one timestamp', () => {
  assert.equal(decodeServerTime('{"now":"2026-11-11T12:00:00.123456Z"}'), '2026-11-11T12:00:00.123456Z')
  for (const invalid of [null, 5, '', '{}', '[]', '{"now":5}', '{"now":"soon"}', 'x', `{"now":"2026-11-11T12:00:00Z","pad":"${'x'.repeat(200)}"}`])
    assert.equal(decodeServerTime(invalid), null)
})
