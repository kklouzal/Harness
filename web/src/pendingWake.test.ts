import assert from 'node:assert/strict'
import test from 'node:test'
import { decodePendingWake, pausedUntilText } from './pendingWake.ts'

test('the pending timer decodes to its time and reason, or to none', () => {
  assert.equal(decodePendingWake({ wake: null }), null)
  const wake = { id: '44444444-4444-4444-8444-444444444401', wakeAt: '2026-11-11T17:00:00Z', reason: 'Check the deploy.' }
  assert.deepEqual(decodePendingWake({ wake }), wake)
  assert.equal(decodePendingWake({ wake: { ...wake, reason: null } })?.reason, null)
  for (const bad of [null, {}, { wake: { ...wake, id: 'timer' } }, { wake: { ...wake, wakeAt: 'later' } }, { wake: { ...wake, reason: 5 } }])
    assert.throws(() => decodePendingWake(bad), /could not be read/)
})

test('a timer today names its time; on another day, its date too', () => {
  const now = new Date('2026-11-11T12:00:00Z')
  assert.equal(pausedUntilText('2026-11-11T17:00:00Z', now, 'en-US', 'America/Phoenix'), 'Paused until 10:00 AM')
  assert.equal(pausedUntilText('2026-11-12T17:00:00Z', now, 'en-US', 'America/Phoenix'), 'Paused until Nov 12, 10:00 AM')
  // The same instant is tomorrow for a viewer further east.
  assert.equal(pausedUntilText('2026-11-11T23:30:00Z', now, 'en-US', 'Europe/London'), 'Paused until 11:30 PM')
  assert.equal(pausedUntilText('2026-11-11T23:30:00Z', now, 'en-US', 'Asia/Tokyo'), 'Paused until Nov 12, 8:30 AM')
})
