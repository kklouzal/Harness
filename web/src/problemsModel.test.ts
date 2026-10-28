import assert from 'node:assert/strict'
import test from 'node:test'
import type { ProblemCheck, ProblemFile, ProblemsAnalysis } from './codingApi.ts'
import {
  appendProblemPage, problemCheckName, problemCheckNotes, problemPosition, problemsFreshness, problemTotalsText, relativeAge,
} from './problemsModel.ts'

const problem = (id: string, line = 1) => ({ id, severity: 'error' as const, line, column: 1, message: 'm', source: null, code: null, pack: 'python', check: 'ruff' })
const file = (path: string, ...ids: string[]): ProblemFile => ({ path, problems: ids.map(item => problem(item)) })

test('a further problems page continues the file split at the boundary and repeats nothing', () => {
  const shown = [file('a.py', '1'), file('b.py', '2', '3')]
  const merged = appendProblemPage(shown, [file('b.py', '3', '4'), file('c.py', '5')])
  assert.deepEqual(merged.map(item => [item.path, item.problems.map(entry => entry.id)]), [['a.py', ['1']], ['b.py', ['2', '3', '4']], ['c.py', ['5']]])
  assert.deepEqual(shown[1]!.problems.map(entry => entry.id), ['2', '3'], 'the shown list is not mutated')
  assert.deepEqual(appendProblemPage(shown, [file('b.py', '2')]).map(item => item.problems.length), [1, 2], 'an already shown problem is dropped')
  assert.deepEqual(appendProblemPage([], [file('a.py', '1')]).map(item => item.path), ['a.py'])
})

const analysis = (overrides: Partial<ProblemsAnalysis> = {}): ProblemsAnalysis => ({ state: 'current', commit: 'c'.repeat(40),
  uncommittedChanges: false, analyzedAt: '2026-10-26T10:00:00Z', filesChangedSince: false, revision: 1, files: 1,
  totals: { error: 0, warning: 0, information: 0, hint: 0 }, ...overrides })
const check = (overrides: Partial<ProblemCheck> = {}): ProblemCheck => ({ pack: 'python', check: 'ruff', status: 'ok', message: null,
  attemptedAt: '2026-10-26T10:00:00Z', durationMs: 1, analyzedAt: '2026-10-26T10:00:00Z', current: true, coverage: 'root', analyzedFiles: 3,
  truncated: false, totals: { error: 0, warning: 0, information: 0, hint: 0 }, ...overrides })

test('problems presentation: freshness, totals, positions, ages and check notes', () => {
  assert.deepEqual(problemsFreshness(analysis(), [check()]), { tone: 'positive', text: 'Current' })
  assert.equal(problemsFreshness(analysis({ state: 'stale', filesChangedSince: true }), [check()]).text, 'Stale — files changed since')
  assert.equal(problemsFreshness(analysis({ state: 'stale' }), [check(), check({ check: 'mypy', current: false })]).text, 'Stale — 1 check is not current')
  assert.equal(problemsFreshness(analysis({ state: 'stale' }), [check({ current: false }), check({ check: 'mypy', current: false })]).text,
    'Stale — 2 checks are not current')
  assert.equal(problemTotalsText({ error: 3, warning: 1, information: 0, hint: 2 }), '3 errors · 1 warning · 2 hints')
  assert.equal(problemTotalsText({ error: 0, warning: 0, information: 1, hint: 0 }), '1 information')
  assert.equal(problemTotalsText({ error: 1234, warning: 0, information: 0, hint: 0 }), '1,234 errors')
  assert.equal(problemTotalsText({ error: 0, warning: 0, information: 0, hint: 0 }), '')
  assert.deepEqual([problemPosition(12, 5), problemPosition(12, 0), problemPosition(0, 0)], ['12:5', '12', null])
  const now = Date.parse('2026-10-26T12:00:00Z')
  assert.deepEqual(['2026-10-26T11:59:30Z', '2026-10-26T11:55:00Z', '2026-10-26T09:00:00Z', '2026-10-24T11:00:00Z', '2026-10-26T12:05:00Z']
    .map(at => relativeAge(at, now)), ['just now', '5 minutes ago', '3 hours ago', '2 days ago', 'just now'])
  assert.equal(problemCheckName({ pack: 'python', check: 'language-server' }), 'python · language servers')
  assert.equal(problemCheckName({ pack: 'c-cpp', check: 'clang-tidy' }), 'c-cpp · clang-tidy')
  assert.deepEqual(problemCheckNotes(check()), ['3 files'])
  assert.deepEqual(problemCheckNotes(check({ coverage: 'open_files', analyzedFiles: 1, truncated: true, current: false })),
    ['open files only', '1 file', 'results cut at the limit', 'older results'])
  assert.deepEqual(problemCheckNotes(check({ status: 'failed', coverage: null, analyzedFiles: null, analyzedAt: null, current: false })), ['no results yet'])
})
