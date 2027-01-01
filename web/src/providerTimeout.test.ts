import assert from 'node:assert/strict'
import test from 'node:test'
import { secondsInWords, timeoutReading } from './providerTimeout.ts'

test('a timeout reads in the units a person thinks in', () => {
  assert.equal(secondsInWords(900), '15 minutes')
  assert.equal(secondsInWords(60), '1 minute')
  assert.equal(secondsInWords(5_401), '1 hour 30 minutes 1 second')
  assert.equal(secondsInWords(86_400), '24 hours')
  for (const none of [0, 59, 90.5, Number.NaN]) assert.equal(secondsInWords(none), null)
})

test('what is typed is only explained when it is a number that needs it', () => {
  assert.equal(timeoutReading('3600'), '3,600 = 1 hour. ')
  for (const typed of ['', ' ', '30', 'abc', '1.5']) assert.equal(timeoutReading(typed), '')
})
