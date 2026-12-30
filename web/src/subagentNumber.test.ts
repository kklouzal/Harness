import assert from 'node:assert/strict'
import test from 'node:test'
import { isSubagentNumber, subagentNumberFromOption, subagentNumberOptions } from './subagentNumber.ts'

test('a number of subagents is Automatic (-1), none (0) or 1 to 32', () => {
  for (const valid of [-1, 0, 1, 32]) assert.equal(isSubagentNumber(valid), true, String(valid))
  for (const invalid of [-2, 33, 1.5, '3', null, undefined, Number.NaN]) assert.equal(isSubagentNumber(invalid), false, String(invalid))
})

test('the choices name the number in effect and where it comes from', () => {
  const agent = subagentNumberOptions()
  assert.equal(agent.length, 34)
  assert.deepEqual(agent.slice(0, 3), [{ value: '-1', label: 'Automatic' }, { value: '0', label: 'None' }, { value: '1', label: '1' }])
  assert.deepEqual(subagentNumberOptions(3)[0], { value: '', label: '3 (agent)' })
  assert.deepEqual(subagentNumberOptions(-1)[0], { value: '', label: 'Automatic (agent)' })
  assert.deepEqual(subagentNumberOptions(3).slice(1), agent)
  assert.equal(subagentNumberFromOption(''), null)
  for (const { value } of agent) assert.equal(isSubagentNumber(subagentNumberFromOption(value)), true, value)
})
