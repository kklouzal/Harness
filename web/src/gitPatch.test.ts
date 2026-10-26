import assert from 'node:assert/strict'
import test from 'node:test'
import { parseGitPatch, splitPath, unquote } from './gitPatch.ts'

// Captured from git 2.43: `git diff-tree -r --no-color --find-renames --stat=160,120 -p <tree> <tree>`.
const patch = [
  ' b.bin                           | Bin 5 -> 5 bytes',
  ' "dir with space/q \\303\\251.txt" |   1 +',
  ' f.txt                           |   3 ++-',
  ' old.txt => new.txt              |   0',
  ' gone.txt                        |   1 -',
  ' 5 files changed, 2 insertions(+), 2 deletions(-)',
  '',
  'diff --git a/b.bin b/b.bin',
  'index 88768ef..3e3315e 100644',
  'Binary files a/b.bin and b/b.bin differ',
  'diff --git "a/dir with space/q \\303\\251.txt" "b/dir with space/q \\303\\251.txt"',
  'new file mode 100644',
  'index 0000000..b680253',
  '--- /dev/null',
  '+++ "b/dir with space/q \\303\\251.txt"\t',
  '@@ -0,0 +1 @@',
  '+z',
  'diff --git a/f.txt b/f.txt',
  'index de98044..a7bc997 100644',
  '--- a/f.txt',
  '+++ b/f.txt',
  '@@ -1,3 +1,3 @@',
  ' a',
  '-b',
  '+B',
  ' c',
  'diff --git a/old.txt b/new.txt',
  'similarity index 100%',
  'rename from old.txt',
  'rename to new.txt',
  'diff --git a/gone.txt b/gone.txt',
  'deleted file mode 100644',
  'index 587be6b..0000000',
  '--- a/gone.txt',
  '+++ /dev/null',
  '@@ -1 +0,0 @@',
  '-x',
  '',
].join('\n')

test('a multi-file git patch splits into typed file sections', () => {
  const parsed = parseGitPatch(patch, false)
  assert.deepEqual(parsed.files.map(file => [file.path, file.status, file.binary]), [
    ['b.bin', 'modified', true],
    ['dir with space/q é.txt', 'added', false],
    ['f.txt', 'modified', false],
    ['new.txt', 'renamed', false],
    ['gone.txt', 'deleted', false],
  ])
  assert.equal(parsed.files[3]?.oldPath, 'old.txt')
  assert.deepEqual(parsed.files.map(file => [file.diff.added, file.diff.removed]), [[0, 0], [1, 0], [1, 1], [0, 0], [0, 1]])
  // Line numbers follow the hunk headers, including git's omitted count of 1.
  const added = parsed.files[1]!.diff.lines
  assert.deepEqual(added.map(line => [line.kind, line.oldLine, line.newLine]), [['hunk', null, null], ['add', null, 1]])
  const removed = parsed.files[4]!.diff.lines
  assert.deepEqual(removed.map(line => [line.kind, line.oldLine, line.newLine]), [['hunk', null, null], ['remove', 1, null]])
})

test('the stat header lists every file, including ones a cut patch lost', () => {
  const cut = patch.slice(0, patch.indexOf('diff --git a/f.txt') + 60)
  const parsed = parseGitPatch(cut, true)
  assert.equal(parsed.files.length, 3)
  assert.equal(parsed.files.at(-1)?.diff.truncated, true)
  assert.equal(parsed.files[0]?.diff.truncated, false)
  assert.deepEqual(parsed.statPaths.map(entry => entry.path), ['b.bin', 'dir with space/q é.txt', 'f.txt', 'new.txt', 'gone.txt'])
})

test('abbreviated and brace-renamed stat names are not loadable paths', () => {
  const parsed = parseGitPatch(' .../deep/name.ts | 2 +-\n src/{a => b}/c.ts | 0\n 2 files changed\n', true)
  assert.deepEqual(parsed.statPaths, [{ label: '.../deep/name.ts', path: null }, { label: 'src/{a => b}/c.ts', path: null }])
  assert.deepEqual(parsed.files, [])
})

test('C-quoted names decode escapes and UTF-8 octets', () => {
  assert.equal(unquote('"tab\\there \\"q\\" caf\\303\\251"'), 'tab\there "q" café')
  assert.equal(unquote('plain name'), 'plain name')
  assert.deepEqual(splitPath('src/app/main.ts'), { directory: 'src/app/', name: 'main.ts' })
  assert.deepEqual(splitPath('README.md'), { directory: '', name: 'README.md' })
})

test('unquoted names with spaces split symmetrically', () => {
  const parsed = parseGitPatch('diff --git a/my file.txt b/my file.txt\nindex 1..2 100644\nBinary files a/my file.txt and b/my file.txt differ\n', false)
  assert.equal(parsed.files[0]?.path, 'my file.txt')
})
