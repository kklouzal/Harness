import assert from 'node:assert/strict'
import test from 'node:test'
import { formatDate, formatDateTime, formatTime } from './dateTime.ts'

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

test('a day alone has the spelled month and the year, and no time', () => {
  const expected = new Intl.DateTimeFormat(undefined, { dateStyle: 'medium' }).format(new Date('2026-11-09T15:02:41Z'))
  assert.equal(formatDate('2026-11-09T15:02:41Z'), expected)
  assert.doesNotMatch(formatDate('2026-11-09T15:02:41Z'), /:/)
  assert.equal(formatDate('not a date'), 'not a date')
})

test('a time of day under a dated heading has no seconds and no date', () => {
  const expected = new Intl.DateTimeFormat(undefined, { timeStyle: 'short' }).format(new Date('2026-11-09T15:02:41Z'))
  assert.equal(formatTime('2026-11-09T15:02:41Z'), expected)
  assert.doesNotMatch(formatTime('2026-11-09T15:02:41Z'), /:41|2026/)
  assert.equal(formatTime('not a date'), 'not a date')
})
