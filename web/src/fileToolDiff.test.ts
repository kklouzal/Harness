import assert from 'node:assert/strict'
import test from 'node:test'
import { fileToolDiff } from './fileToolDiff.ts'

const result = (diff: unknown) => JSON.stringify({ outcome: 'success', code: 'edited', match: 'exact', diff })

test('file_edit diffs number context, removed and added rows from their hunk headers', () => {
  const diff = fileToolDiff('file_edit', result({
    unified: '@@ -7,3 +7,4 @@\n line 7\n-line 8\n+line eight\n+line 8.5\n line 9\n', added: 2, removed: 1, truncated: false,
  }))
  assert.deepEqual(diff, {
    added: 2, removed: 1, truncated: false,
    lines: [
      { kind: 'hunk', oldLine: null, newLine: null, text: '@@ -7,3 +7,4 @@' },
      { kind: 'context', oldLine: 7, newLine: 7, text: ' line 7' },
      { kind: 'remove', oldLine: 8, newLine: null, text: '-line 8' },
      { kind: 'add', oldLine: null, newLine: 8, text: '+line eight' },
      { kind: 'add', oldLine: null, newLine: 9, text: '+line 8.5' },
      { kind: 'context', oldLine: 9, newLine: 10, text: ' line 9' },
    ],
  })
})

test('empty sides, missing-newline markers and the truncation marker stay visible as notes', () => {
  const diff = fileToolDiff('file_create', result({
    unified: '@@ -0,0 +1,1 @@\n+só 😀\n\\ No newline at end of file\n[diff truncated after 3 lines; +9 -0 lines in total]\n',
    added: 9, removed: 0, truncated: true,
  }))
  assert.equal(diff?.truncated, true)
  assert.deepEqual(diff?.lines.map((line) => [line.kind, line.newLine, line.text]), [
    ['hunk', null, '@@ -0,0 +1,1 @@'],
    ['add', 1, '+só 😀'],
    ['note', null, '\\ No newline at end of file'],
    ['note', null, '[diff truncated after 3 lines; +9 -0 lines in total]'],
  ])
})

test('other tools, results without a diff and malformed JSON render no diff', () => {
  assert.equal(fileToolDiff('exec', result({ unified: '', added: 0, removed: 0, truncated: false })), null)
  assert.equal(fileToolDiff(null, result({ unified: '', added: 0, removed: 0, truncated: false })), null)
  assert.equal(fileToolDiff('file_edit', JSON.stringify({ outcome: 'conflict', diff: null })), null)
  assert.equal(fileToolDiff('file_edit', '{"diff": {"unified": 1}}'), null)
  assert.equal(fileToolDiff('file_edit', 'not json'), null)
  assert.equal(fileToolDiff('file_edit', '[1]'), null)
})
