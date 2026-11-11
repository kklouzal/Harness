import assert from 'node:assert/strict'
import test from 'node:test'
import { formatDateTime } from './dateTime.ts'

test('a timestamp shows a spelled month, the year and no seconds', () => {
  const expected = new Intl.DateTimeFormat(undefined, { dateStyle: 'medium', timeStyle: 'short' }).format(new Date('2026-11-09T15:02:41Z'))
  assert.equal(formatDateTime('2026-11-09T15:02:41Z'), expected)
  assert.equal(formatDateTime(Date.parse('2026-11-09T15:02:41Z')), expected)
  assert.equal(formatDateTime(new Date('2026-11-09T15:02:41Z')), expected)
  assert.doesNotMatch(formatDateTime('2026-11-09T15:02:41Z'), /:41/)
  assert.match(formatDateTime('2026-11-09T15:02:41Z'), /2026/)
})

test('an unreadable timestamp is shown as received instead of "Invalid Date"', () => {
  assert.equal(formatDateTime('not a date'), 'not a date')
})
