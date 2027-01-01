import assert from 'node:assert/strict'
import test from 'node:test'
import { ArgumentsReader, KEPT_CHARACTERS, type WrittenText } from './writtenArguments.ts'

const shown = ({ chunks, open }: WrittenText) => [...chunks.map(chunk => chunk.text), open].join('\n')

/** Reads `json` in pieces of `size` characters. */
function read(json: string, size = json.length): ArgumentsReader {
  const reader = new ArgumentsReader()
  for (let at = 0; at < json.length; at += size) reader.append(at, json.slice(at, at + size))
  return reader
}

test('arguments read the same however they are cut into pieces', () => {
  const json = JSON.stringify({ path: 'src/app.ts', content: 'const a = "x"\n\tb \\ é 漢 😀\n', overwrite: true, depth: -1.5e3,
    edits: [{ old: 'a\n"b"', new: [] }, null], empty: '', none: {} }).replace('é', '\\' + 'u00e9')
  const whole = read(json).text
  assert.equal(shown(whole), 'path: src/app.ts\ncontent: const a = "x"\n\tb \\ é 漢 😀\n\noverwrite: true\ndepth: -1500\n' +
    'edits: [{"old":"a\n"b"","new":[]},null]\nempty: \nnone: {}')
  assert.equal(whole.headline, 'src/app.ts')
  assert.equal(whole.characters, json.length)
  for (const size of [1, 2, 3, 7, 16]) assert.deepEqual(read(json, size).text, whole, `pieces of ${size}`)
})

test('the call is named by its most telling argument as soon as that is written', () => {
  const reader = new ArgumentsReader()
  assert.equal(reader.text.headline, '')
  reader.append(0, '{"timeout":30,"note":"first')
  assert.equal(reader.text.headline, 'first')
  reader.append(27, ' words","path":"/tmp","command":"ls \\n  -l')
  assert.equal(reader.text.headline, 'ls -l')
  reader.append(69, 'a","query":"later"}')
  assert.equal(reader.text.headline, 'ls -la')
})

test('text that is not a JSON object is shown as it was written', () => {
  assert.equal(shown(read('ls -la', 2).text), 'ls -la')
  assert.equal(shown(read('["a"]', 1).text), '["a"]')
  assert.equal(shown(read('{"a":"b"} and more', 3).text), 'a: b and more')
  assert.equal(shown(read('{a:1}', 1).text), 'a:1}')
})

test('a piece sent twice is read once, and a gap is told', () => {
  const reader = new ArgumentsReader()
  reader.append(0, '{"content":"line one\\nline')
  reader.append(12, 'line one\\nline two')
  assert.equal(shown(reader.text), 'content: line one\nline two')
  reader.append(5_000, 'near the end"}')
  assert.equal(shown(reader.text), 'content: line one\nline two\nnear the end')
  assert.equal(reader.text.omitted, 5_000 - 30)
})

test('a long file keeps its beginning and its end, and what is kept does not change', () => {
  const lines = Array.from({ length: 20_000 }, (_, index) => `line ${index}`)
  const json = JSON.stringify({ path: 'long.txt', content: lines.join('\n') })
  const reader = new ArgumentsReader()
  const seen = new Map<number, string>()
  for (let at = 0; at < json.length; at += 1_000) {
    reader.append(at, json.slice(at, at + 1_000))
    for (const { id, text } of reader.text.chunks) {
      assert.equal(seen.get(id) ?? text, text)
      seen.set(id, text)
    }
    assert.ok(shown(reader.text).length < KEPT_CHARACTERS + 10_000)
  }
  const text = shown(reader.text)
  assert.ok(text.startsWith('path: long.txt\ncontent: line 0\nline 1\n'))
  assert.ok(text.endsWith('line 19998\nline 19999'))
  assert.ok(reader.text.omitted > 100_000)
})

test('one endless line is divided without breaking a character', () => {
  const text = read(JSON.stringify({ data: '😀'.repeat(20_000) }), 777).text
  assert.ok(text.chunks.length > 3)
  for (const chunk of text.chunks) assert.ok(chunk.text.isWellFormed())
})
