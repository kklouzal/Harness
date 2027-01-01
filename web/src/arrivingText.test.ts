import assert from 'node:assert/strict'
import test from 'node:test'
import { movedLetters, startedBy, unsettled, withArrival, type Arrival } from './arrivingText.ts'

test('letters start one after the other and never far behind their arrival', () => {
  for (const [size, interval] of [[1, 5], [4, 20], [24, 16], [4, 5], [90, 100], [400, 40]] as const) {
    let arrivals: Arrival[] = [], length = 0, started = 0
    const came: number[] = []
    for (let now = 0; now < 2_000; now++) {
      if (now % interval === 0) {
        arrivals = withArrival(unsettled(arrivals, now), length, length + size, now)
        for (let letter = 0; letter < size; letter++) came.push(now)
        length += size
      }
      const next = startedBy(arrivals, now, length)
      assert.ok(next >= started, 'a letter that started stays started')
      started = next
      for (let letter = started; letter < length; letter++) assert.ok(now - came[letter]! <= 120, `${size} every ${interval} ms: letter ${letter} waits ${now - came[letter]!} ms`)
    }
    assert.equal(startedBy(arrivals, 2_000 + 120, length), length)
    assert.deepEqual(unsettled(arrivals, 2_000 + 120 + 100), [])
  }
})

test('a small piece comes in letter by letter, not as a block', () => {
  const arrivals = withArrival([], 10, 14, 1_000)
  assert.deepEqual([1_000, 1_012, 1_024, 1_036].map((now) => startedBy(arrivals, now, 14)), [11, 12, 13, 14])
  assert.equal(startedBy(arrivals, 999, 14), 10)
})

test('letters keep their place when Markdown takes its signs away, and only what stands behind them is new', () => {
  const follow = (before: string, after: string) => {
    const { at, end } = movedLetters(before, after)
    return { letters: [...before].map((letter, index) => after[at(index)] === letter ? letter : '').join(''), fresh: after.slice(end) }
  }
  assert.deepEqual(follow('Here is **bold', 'Here is bold text'), { letters: 'Here is bold', fresh: ' text' })
  assert.deepEqual(follow('See [a link](https', 'See a link and more').fresh, ' and more')
  assert.deepEqual(follow('| a | b |', 'ab').fresh, '')
  assert.deepEqual(follow('one', 'one two'), { letters: 'one', fresh: ' two' })
  assert.deepEqual(follow('', 'new'), { letters: '', fresh: 'new' })
  // Places never go back, so that no letter of the old text is taken for a later one.
  const { at } = movedLetters('x **y** z', 'x y z w')
  for (let index = 1; index < 9; index++) assert.ok(at(index) >= at(index - 1))
})
