import assert from 'node:assert/strict'
import test from 'node:test'
import { readFileSync } from 'node:fs'
import { decodeSkillOutcomes, describeSkillOutcome, describeSkillReport,
  SKILL_LIBRARY_PATH, libraryListPath, librarySkillPath, decodeSkillPage,
  decodeSkillDetail, decodeSkillMode, decodeMiningStatus, canActivateSkill, emptySkillPageMessage,
  describeMiningFailure, describeMiningRetry, describeSkillRetention, miningIsMoving, skillStatusMeaning, skillTextSegments,
  skillIsGone, skillNeighbour, SKILL_GONE_NOTICE, MINING_STALE_MEANING,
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
  // The rendered view is agent-independent: scripts/test-app-shell.mjs opens it with no agents.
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
  assert.equal(libraryListPath(null, { status: 'shadow', query: '' }), '/api/skills?status=shadow')
  assert.equal(libraryListPath(id, { status: 'retired', query: '  100% & more  ' }), `/api/skills?after=${id}&status=retired&query=100%25+%26+more`)
  assert.equal(libraryListPath(null, { status: null, query: '   ' }), '/api/skills')
  assert.throws(() => libraryListPath(null, { status: null, query: 'a'.repeat(161) }))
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
    { ...detail, status: 'unknown' }, { ...detail, body: '😀'.repeat(16_385) },
    { ...detail, originAgentId: false }]) assert.throws(() => decodeSkillDetail(input, id))
  assert.equal(decodeSkillDetail({ ...detail, body: '😀'.repeat(16_384) }, id).body.length, 32_768)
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


test('a page lists by title, so it may not repeat a skill or return its own cursor', () => {
  // Title order is the server's; identities need not ascend.
  const descending = { skills: [{ ...skill, id: other }, skill], hasMore: false, nextCursor: null }
  assert.equal(decodeSkillPage(descending, null), descending)
  for (const hasMore of [false, true]) {
    assert.throws(() => decodeSkillPage({ skills: [skill], hasMore, nextCursor: hasMore ? id : null }, id))
    assert.throws(() => decodeSkillPage({ skills: [{ ...skill, id: other }, skill], hasMore, nextCursor: hasMore ? id : null }, id))
    assert.throws(() => decodeSkillPage({ skills: [skill, { ...skill, id: other }, skill], hasMore, nextCursor: hasMore ? id : null }, null))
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

test('summaries, lifecycle times and library counts are optional but never malformed', () => {
  const rich = { ...skill, summary: 'Check archive members.', lastUsedAt: null, revisedAt: '2026-11-01T10:00:00Z', expiresAt: '2027-03-01T10:00:00Z' }
  const page = { skills: [rich], hasMore: false, nextCursor: null, counts: { active: 2, shadow: 1, retired: 0 } }
  assert.equal(decodeSkillPage(page, null), page)
  assert.equal(decodeSkillPage({ ...page, skills: [{ ...rich, lastUsedAt: '2026-11-02T10:00:00Z' }] }, null).skills[0]!.lastUsedAt, '2026-11-02T10:00:00Z')
  for (const patch of [{ summary: 3 }, { lastUsedAt: 'yesterday' }, { revisedAt: null }, { expiresAt: 12 }])
    assert.throws(() => decodeSkillPage({ ...page, skills: [{ ...rich, ...patch }] }, null))
  for (const counts of [null, {}, { active: 1, shadow: 1 }, { active: -1, shadow: 0, retired: 0 }, { active: '1', shadow: 0, retired: 0 }])
    assert.throws(() => decodeSkillPage({ ...page, counts }, null))
})

test('a skill document is shown by its parts only when every part is well formed', () => {
  const document = { title: 'T', summary: 'S', useWhen: 'U', requires: [], procedure: ['Run `tar -tf a.tar`.'], avoid: [], verify: ['Compare.'], capabilityRequirements: [] }
  assert.deepEqual(decodeSkillDetail({ ...detail, document }, id).document, document)
  assert.equal(decodeSkillDetail({ ...detail, document: null }, id).body, detail.body)
  for (const patch of [{ summary: 1 }, { procedure: 'one' }, { verify: [1] }, { avoid: Array.from({ length: 401 }, () => 'x') }, { requires: undefined }])
    assert.throws(() => decodeSkillDetail({ ...detail, document: { ...document, ...patch } }, id))
  assert.throws(() => decodeSkillDetail({ ...detail, document: 'text' }, id))
})

test('skill text shows code spans as code and leaves everything else literal', () => {
  assert.deepEqual(skillTextSegments('Run `rm *.tmp` then *check* `ls`.'), [
    { text: 'Run ', code: false }, { text: 'rm *.tmp', code: true }, { text: ' then *check* ', code: false }, { text: 'ls', code: true }, { text: '.', code: false }])
  assert.deepEqual(skillTextSegments('No code, a lone ` tick'), [{ text: 'No code, a lone ` tick', code: false }])
  assert.deepEqual(skillTextSegments('`only`'), [{ text: 'only', code: true }])
  assert.deepEqual(skillTextSegments('a `b\nc` d'), [{ text: 'a `b\nc` d', code: false }])
  assert.deepEqual(skillTextSegments(''), [])
})

test('a status says what agents receive under the current mode', () => {
  assert.match(skillStatusMeaning('active', 'active'), /can receive/)
  for (const mode of ['disabled', 'shadow'] as const) assert.match(skillStatusMeaning('active', mode), /no agent receives skills/)
  assert.match(skillStatusMeaning('shadow', 'active'), /until it recurs in another conversation or you activate it/)
  assert.match(skillStatusMeaning('shadow', 'shadow'), /until you activate it/)
  assert.match(skillStatusMeaning('retired', 'active'), /no longer/)
})

test('retention says when a skill is removed and what renews it', () => {
  const now = Date.parse('2026-11-10T00:00:00Z')
  const format = (time: number) => new Date(time).toISOString().slice(0, 10)
  assert.equal(describeSkillRetention({ status: 'active' }, now, format), null)
  assert.deepEqual(describeSkillRetention({ status: 'active', expiresAt: '2027-03-01T00:00:00Z' }, now, format),
    { text: 'Removed automatically after 2027-03-01 unless an agent uses it first', soon: false })
  assert.deepEqual(describeSkillRetention({ status: 'shadow', expiresAt: '2026-11-20T00:00:00Z' }, now, format),
    { text: 'Removed automatically after 2026-11-20 unless you activate it first', soon: true })
  assert.deepEqual(describeSkillRetention({ status: 'retired', expiresAt: '2026-11-24T00:00:01Z' }, now, format),
    { text: 'Removed automatically after 2026-11-24', soon: false })
  assert.deepEqual(describeSkillRetention({ status: 'retired', expiresAt: '2026-11-09T00:00:00Z' }, now, format),
    { text: 'Due for automatic removal', soon: true })
})

test('mining failures are described in words, with the missing provider told apart from an outage', () => {
  assert.match(describeMiningFailure('provider_unavailable')!.summary, /No usable skill-learning provider is selected/)
  assert.deepEqual(describeMiningFailure('provider_unavailable; stage=review; reason=transient_status'),
    { summary: 'The learning provider was temporarily unavailable.', stage: 'reviewing the procedure' })
  assert.equal(describeMiningFailure('provider_timeout')!.stage, null)
  assert.equal(describeMiningFailure('invalid_response:provider_protocol')!.summary, 'The learning provider returned a response that did not match the required format.')
  assert.equal(describeMiningFailure('capacity_unavailable; stage=discovery; reason=prompt_bytes')!.stage, 'finding routines')
  assert.equal(describeMiningFailure('attempts_exhausted')!.summary, 'Learning stopped after three attempts on the same conversation.')
  assert.equal(describeMiningFailure('Controlled capacity hold'), null)
  const status = { pending: 0, completed: 0, failed: 0, stale: 0, calls: 0, promptTokens: null, completionTokens: null, unknownUsageCalls: 0 }
  assert.equal(decodeMiningStatus({ ...status, learningProviderReady: false }).learningProviderReady, false)
  assert.equal(decodeMiningStatus(status).learningProviderReady, undefined)
  assert.throws(() => decodeMiningStatus({ ...status, learningProviderReady: 'no' }))
})

test('queued past conversations keep mining followed, and only while learning can run', () => {
  const idle = { pending: 0, completed: 4, failed: 0, stale: 0, calls: 9, promptTokens: 1, completionTokens: 1, unknownUsageCalls: 0 }
  assert.equal(decodeMiningStatus({ ...idle, waiting: 3 }).waiting, 3)
  assert.equal(decodeMiningStatus(idle).waiting, undefined)
  assert.throws(() => decodeMiningStatus({ ...idle, waiting: -1 }))
  assert.equal(miningIsMoving(idle, 'shadow'), false)
  assert.equal(miningIsMoving({ ...idle, pending: 1 }, 'active'), true)
  // Nothing is in progress between two windows of a long history pass; the queue alone keeps it followed.
  assert.equal(miningIsMoving({ ...idle, waiting: 3 }, 'shadow'), true)
  assert.equal(miningIsMoving({ ...idle, waiting: 3 }, 'disabled'), false)
  assert.equal(miningIsMoving({ ...idle, waiting: 3, learningProviderReady: false }, 'shadow'), false)
  assert.equal(miningIsMoving(null, 'active'), false)
})

test('a retry says how many failures were queued and what to do about the rest', () => {
  assert.equal(describeMiningRetry(2, 2), '2 of 2 failed queued for another attempt.')
  assert.equal(describeMiningRetry(1, 4), '1 of 4 failed queued for another attempt. The rest wait their turn; use Retry failed again when these finish.')
  assert.match(describeMiningRetry(0, 3), /^Nothing could be retried just now/)
  // The count shown can lag the server's; the message never claims more failures than were queued.
  assert.equal(describeMiningRetry(3, 1), '3 of 3 failed queued for another attempt.')
})

test('exhausting a later page does not declare the whole library empty', () => {
  assert.equal(emptySkillPageMessage(null), 'No learned skills in your library yet.')
  assert.equal(emptySkillPageMessage(id), 'No skills remain on this page. Return to the first page or refresh the library.')
  assert.equal(emptySkillPageMessage(null, false, true), 'No skills match this search or filter.')
  assert.equal(emptySkillPageMessage(id, false, true), 'No skills remain on this page. Return to the first page or refresh the library.')
  assert.equal(emptySkillPageMessage(null, false, false, 'user'), 'You have not written any skills yet.')
})

test('confirmed deletion plus failed refresh does not fabricate an authoritative empty library', () => {
  for (const cursor of [null, id])
    assert.equal(emptySkillPageMessage(cursor, true), 'No skills are shown. Refresh the library to verify the remaining entries.')
  const view = readFileSync(new URL('./SkillLibraryView.tsx', import.meta.url), 'utf8')
  assert.match(view, /setRefreshNeeded\(true\)[\s\S]*setSkills\(items => items\.filter/)
  assert.match(view, /setAfter\(cursor\); setFilter\(pageFilter\); setDetail\(null\); setRefreshNeeded\(false\)/)
  assert.match(view, /emptySkillPageMessage\(after, refreshNeeded, filtered, tab\)/)
})

test('a skill removed elsewhere is told apart from other failures, and the list is said to be read again', () => {
  assert.equal(skillIsGone(Object.assign(new Error('Skill not found.'), { status: 404 })), true)
  assert.equal(skillIsGone(Object.assign(new Error('Reviewed revision changed.'), { status: 409 })), false)
  assert.equal(skillIsGone(new Error('Failed to fetch')), false)
  assert.equal(skillIsGone(null), false)
  assert.match(SKILL_GONE_NOTICE, /no longer in the library; the list has been read again/)
})

test('when a row leaves the page the keyboard focus has a neighbouring skill to go to', () => {
  const rows = [{ id }, { id: other }, { id: '33333333-3333-4333-8333-333333333333' }]
  assert.equal(skillNeighbour(rows, id), other)
  assert.equal(skillNeighbour(rows, other), rows[2]!.id)
  // The last row has no next one, so the one before it.
  assert.equal(skillNeighbour(rows, rows[2]!.id), other)
  assert.equal(skillNeighbour([{ id }], id), null)
  assert.equal(skillNeighbour(rows, '44444444-4444-4444-8444-444444444444'), null)
})

test('out of date is explained without blaming a mode change, which restarts a window instead', () => {
  assert.match(MINING_STALE_MEANING, /changed, was reset or was removed/)
  assert.match(MINING_STALE_MEANING, /read again by itself/)
  assert.doesNotMatch(MINING_STALE_MEANING, /mode/)
})

test('skill outcomes decode and read as sentences', () => {
  const outcomes = decodeSkillOutcomes({
    skills: [{ id: 's1', verdict: null, uses: 4, clean: 2, learnable: 1, ignored: 1, corrected: 1, missed: 2, recurrences: 0,
      pendingRecurrences: 1, pitfallHits: 0, benefit: { with: { runs: 3, toolCalls: 6, errors: 0.3 }, without: { runs: 2, toolCalls: 11, errors: 2 } } }],
    report: { days: 30, missesByCause: { vocabulary: 2 }, usesByTrigger: { task: 3, just_in_time: 1 }, usesByTriage: { clean: 2, ignored: 1 },
      lifecycle: { promoted: 1, merged: 1 }, recurrences: { pending: 1 }, usageReviews: {}, providerCallsAdded: 0 },
  })
  assert.equal(describeSkillOutcome(outcomes.skills.get('s1')),
    'used 4 times: followed 3, corrected after 1 · missed 2 times · 1 possible recurrence to confirm · with it 6 calls and 0.3 errors per use, without it 11 and 2')
  assert.equal(describeSkillOutcome(undefined), null)
  const report = describeSkillReport(outcomes.report)
  assert.match(report[0], /3 task match, 1 just in time/)
  assert.match(report[2], /2 task worded differently/)
  assert.match(report[3], /1 activated, 1 retired as duplicates/)
  assert.equal(report[4], 'Model calls added by this tracking: 0.')
  assert.throws(() => decodeSkillOutcomes({ skills: [{ id: 1 }], report: {} }), /Invalid Skill Library outcomes/)
})
