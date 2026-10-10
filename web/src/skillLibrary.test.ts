import assert from 'node:assert/strict'
import test from 'node:test'
import { readFileSync } from 'node:fs'
import {
  SKILL_LIBRARY_PATH, libraryListPath, librarySkillPath, decodeSkillPage,
  decodeSkillDetail, decodeSkillMode, decodeMiningStatus, canActivateSkill, emptySkillPageMessage,
} from './skillLibrary.ts'
import { workspaceViewIds, workspaceViews, renderWorkspaceView, type WorkspaceViewRenderers } from './viewArchitecture.ts'

const id = '11111111-1111-4111-8111-111111111111'
const other = '22222222-2222-4222-8222-222222222222'
const skill = { id, title: 'Reusable archive procedure', status: 'shadow' as const, revision: 2,
  retirementReason: null, originAgentId: other, originAgentName: 'Original worker' }
const detail = { id, revision: 2, status: 'shadow' as const, body: 'Check the archive using the selected path.',
  validation: 'evidence_reviewed', originAgentId: other, originAgentName: 'Original worker' }

test('top navigation owns one agent-independent Skill Library view', () => {
  assert.equal(workspaceViews['skill-library'].label, 'Skill Library')
  assert.equal(workspaceViewIds.filter(view => view === 'skill-library').length, 1)
  const selected = Object.fromEntries(workspaceViewIds.map(view => [view, () => view])) as WorkspaceViewRenderers<string>
  assert.equal(renderWorkspaceView('skill-library', selected), 'skill-library')
  const app = readFileSync(new URL('./App.tsx', import.meta.url), 'utf8')
  assert.match(app, /'skill-library': \(\) => <SkillLibraryView onContextChange=\{acknowledgeContextControlChange\} \/>/)
  assert.doesNotMatch(app, /SkillsPanel|<SkillLibraryView[^>]*agentId=/)
  const view = readFileSync(new URL('./SkillLibraryView.tsx', import.meta.url), 'utf8')
  // The library is a top-level workspace, not a toggle-loaded disclosure panel.
  assert.doesNotMatch(view, /api\/agents|selectedAgent|onToggle/)
  assert.match(view, /return <WorkspaceFrame labelledBy="skill-library-title"/)
  assert.match(view, /current\.current\?\.abort\(\)/)
})

test('library paths need no agent and use bounded identities', () => {
  assert.equal(SKILL_LIBRARY_PATH, '/api/skills')
  assert.equal(libraryListPath(), '/api/skills')
  assert.equal(libraryListPath(id), `/api/skills?after=${id}`)
  assert.equal(librarySkillPath(id), `/api/skills/${id}`)
  assert.equal(librarySkillPath(id, 'activate'), `/api/skills/${id}/activate`)
  assert.equal(librarySkillPath(id, 'retire'), `/api/skills/${id}/retire`)
  for (const invalid of ['', '../settings', '/other', 'not-a-uuid']) {
    assert.throws(() => libraryListPath(invalid))
    assert.throws(() => librarySkillPath(invalid))
  }
})

test('shared pages preserve origin provenance without using it as a filter', () => {
  const page = { skills: [skill, { ...skill, id: other, originAgentId: null, originAgentName: null }], hasMore: false, nextCursor: null }
  assert.equal(decodeSkillPage(page, null), page)
  assert.equal(decodeSkillDetail(detail, id), detail)
  assert.deepEqual(decodeSkillPage({ skills: [], hasMore: false, nextCursor: null }, id).skills, [])
})

test('paging rejects repeated cursors, duplicate rows and inconsistent continuation metadata', () => {
  assert.equal(decodeSkillPage({ skills: [skill], hasMore: true, nextCursor: id }, null).nextCursor, id)
  for (const input of [
    { skills: [skill], hasMore: true, nextCursor: other },
    { skills: [], hasMore: true, nextCursor: id },
    { skills: [skill], hasMore: false, nextCursor: id },
    { skills: [skill, skill], hasMore: false, nextCursor: null },
    { skills: Array.from({ length: 51 }, () => skill), hasMore: false, nextCursor: null },
  ]) assert.throws(() => decodeSkillPage(input, null))
  assert.throws(() => decodeSkillPage({ skills: [skill], hasMore: true, nextCursor: id }, id))
})

test('read details reject changed identity, invalid state and oversized UTF-8 bodies', () => {
  for (const input of [null, {}, { ...detail, id: other }, { ...detail, revision: 0 },
    { ...detail, status: 'unknown' }, { ...detail, body: '😀'.repeat(2049) },
    { ...detail, originAgentId: false }]) assert.throws(() => decodeSkillDetail(input, id))
  assert.equal(decodeSkillDetail({ ...detail, body: '😀'.repeat(2048) }, id).body.length, 4096)
})

test('global mode does not silently activate a shadow procedure', () => {
  for (const mode of ['disabled', 'shadow', 'active'] as const) assert.equal(decodeSkillMode({ mode }), mode)
  for (const value of [{ mode: 'ACTIVE' }, {}, null, { mode: false }]) assert.throws(() => decodeSkillMode(value))
  assert.equal(canActivateSkill('active', detail), true)
  assert.equal(canActivateSkill('shadow', detail), false)
  assert.equal(canActivateSkill('disabled', detail), false)
  assert.equal(canActivateSkill(null, detail), false)
  assert.equal(canActivateSkill('active', null), false)
  assert.equal(canActivateSkill('active', { ...detail, status: 'retired' }), false)
  assert.equal(canActivateSkill('active', { ...detail, status: 'active' }), false)
})


test('global mining counters remain bounded numeric data with unavailable usage distinct from zero', () => {
  const current = { pending: 3, completed: 4, failed: 1, stale: 2, calls: 9,
    promptTokens: null, completionTokens: 0, unknownUsageCalls: 1, lastFailure: null }
  assert.equal(decodeMiningStatus(current), current)
  for (const field of ['pending', 'completed', 'failed', 'stale', 'calls', 'promptTokens', 'completionTokens', 'unknownUsageCalls']) {
    for (const invalid of [-1, Number.MAX_SAFE_INTEGER + 1, '3', Infinity, undefined])
      assert.throws(() => decodeMiningStatus({ ...current, [field]: invalid }))
  }
  assert.throws(() => decodeMiningStatus({ ...current, lastFailure: {} }))
})


test('every page row advances in canonical UUID order, including a final page', () => {
  for (const hasMore of [false, true]) {
    for (const rows of [[skill], [{ ...skill, id: other }, skill], [skill, { ...skill, id: other }]]) {
      // A row at/before the cursor is invalid even when the response claims this is the end.
      assert.throws(() => decodeSkillPage({ skills: rows, hasMore, nextCursor: hasMore ? rows.at(-1)!.id : null }, id))
    }
    assert.throws(() => decodeSkillPage({ skills: [{ ...skill, id: other }, skill], hasMore,
      nextCursor: hasMore ? id : null }, null))
  }
  const final = { skills: [{ ...skill, id: other }], hasMore: false, nextCursor: null }
  assert.equal(decodeSkillPage(final, id), final)
})

test('UUID spelling cannot conceal duplicates or repeated cursors', () => {
  const lower = 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa'
  const upper = lower.toUpperCase()
  assert.throws(() => decodeSkillPage({ skills: [{ ...skill, id: lower }, { ...skill, id: upper }], hasMore: false, nextCursor: null }, null))
  assert.throws(() => decodeSkillPage({ skills: [{ ...skill, id: upper }], hasMore: false, nextCursor: null }, lower))
  const valid = { skills: [{ ...skill, id: upper }], hasMore: false, nextCursor: null }
  assert.equal(decodeSkillPage(valid, other), valid)
  assert.throws(() => decodeSkillPage({ skills: [], hasMore: false, nextCursor: null }, 'not-a-uuid'))
})

test('exhausting a later page does not declare the whole library empty', () => {
  assert.equal(emptySkillPageMessage(null), 'No learned skills in your library yet.')
  assert.equal(emptySkillPageMessage(id), 'No skills remain on this page. Return to the first page or refresh the library.')
})

test('confirmed deletion plus failed refresh does not fabricate an authoritative empty library', () => {
  for (const cursor of [null, id])
    assert.equal(emptySkillPageMessage(cursor, true), 'No skills are shown. Refresh the library to verify the remaining entries.')
  const view = readFileSync(new URL('./SkillLibraryView.tsx', import.meta.url), 'utf8')
  assert.match(view, /setRefreshNeeded\(true\)[\s\S]*setSkills\(items => items\.filter/)
  assert.match(view, /setAfter\(cursor\); setDetail\(null\); setRefreshNeeded\(false\)/)
  assert.match(view, /emptySkillPageMessage\(after, refreshNeeded\)/)
})
