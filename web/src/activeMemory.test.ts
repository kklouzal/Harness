import assert from 'node:assert/strict'
import test from 'node:test'
import {
  bindingActiveMemoryAvailability,
  bindingActiveMemoryFields,
  bindingActiveMemorySummary,
  calibrationReasonText,
  decodeActiveMemoryView,
  decodeCalibrationReport,
  firedRate,
  formatThreshold,
  outcomeRows,
  parseThresholdDraft,
  percent,
  thresholdDraft,
} from './activeMemory.ts'

const thresholds = { strict: { minScore: 0.9, minMargin: 0.3, semanticBypass: 0.8 }, summarize: { minScore: 0.6, minMargin: 0.15, semanticBypass: 0.75 } }
const view = {
  enabled: true, summarize: true, pastConversations: false,
  profile: { key: 'embedding:e#abc|reranker:r', calibrated: true, source: 'calibration', version: 2, pinned: false, thresholds,
    history: [
      { version: 2, source: 'calibration', pinned: false, thresholds, createdAt: '2026-11-08T00:00:00Z' },
      { version: 1, source: 'override', pinned: true, thresholds, createdAt: '2026-11-01T00:00:00Z' },
    ] },
  usage: { since: '2026-11-02T00:00:00Z', evaluated: 40, injected: 10, outcomes: { injected: 10, gated: 25, no_candidates: 5 } },
  calibrations: [{ id: 'c1', status: 'applied', startedAt: '2026-11-08T00:00:00Z', completedAt: '2026-11-08T00:10:00Z',
    report: { sampleSize: 100, judged: 98, positives: 30, estimatedPrecision: { strict: 0.93, summarize: 0.81 },
      firedRate: { strict: 0.12, summarize: 0.3 }, changes: [{ mode: 'strict', field: 'minScore', from: 0.88, to: 0.9 }], reason: 'fitted' } }],
}

test('the active memory view decodes every field and rejects a malformed skeleton', () => {
  const decoded = decodeActiveMemoryView(view)
  assert.deepEqual([decoded.enabled, decoded.summarize, decoded.pastConversations], [true, true, false])
  assert.equal(decoded.profile?.history.length, 2)
  assert.deepEqual(decoded.profile?.thresholds, thresholds)
  assert.equal(decoded.calibrations[0]?.report.estimatedPrecision?.strict, 0.93)
  assert.equal(decodeActiveMemoryView({ ...view, profile: null }).profile, null)
  assert.equal(decodeActiveMemoryView({ ...view, profile: { ...view.profile, source: 'none', version: null, thresholds: null, history: [] } }).profile?.thresholds, null)
  for (const broken of [
    { ...view, enabled: 'yes' },
    { ...view, summarize: undefined },
    { ...view, profile: { ...view.profile, source: 'manual' } },
    { ...view, profile: { ...view.profile, thresholds: { strict: thresholds.strict } } },
    { ...view, profile: { ...view.profile, history: [{ ...view.profile.history[0], createdAt: 'never' }] } },
    { ...view, usage: { ...view.usage, injected: -1 } },
    { ...view, usage: { ...view.usage, outcomes: { gated: 1.5 } } },
    { ...view, calibrations: [{ ...view.calibrations[0], status: 'done' }] },
  ]) assert.throws(() => decodeActiveMemoryView(broken), /active memory response is invalid/)
})

test('a calibration report keeps only well-typed fields and never guesses the rest', () => {
  assert.deepEqual(decodeCalibrationReport({}), { sampleSize: null, judged: null, positives: null, estimatedPrecision: null, firedRate: null, changes: [], reason: null })
  assert.deepEqual(decodeCalibrationReport(null).changes, [])
  const partial = decodeCalibrationReport({ sampleSize: '100', judged: 5, estimatedPrecision: { strict: 'high', summarize: 0.8 },
    changes: [{ mode: 'strict', field: 'minScore', from: null, to: 0.5 }, { mode: 1 }, 'x'], reason: '' })
  assert.equal(partial.sampleSize, null)
  assert.equal(partial.judged, 5)
  assert.deepEqual(partial.estimatedPrecision, { strict: null, summarize: 0.8 })
  assert.deepEqual(partial.changes, [{ mode: 'strict', field: 'minScore', from: null, to: 0.5 }])
  assert.equal(partial.reason, null)
})

test('a calibration reason reads as a sentence, never as the weekly job\'s code', () => {
  assert.match(calibrationReasonText('too_few_samples') ?? '', /^Too few recent messages/)
  assert.match(calibrationReasonText('override_pinned') ?? '', /manual override is pinned/)
  assert.match(calibrationReasonText('stopped') ?? '', /server stopped/)
  assert.match(calibrationReasonText('error') ?? '', /retried after a day/)
  // The run's status already says these.
  assert.equal(calibrationReasonText('applied'), null)
  assert.equal(calibrationReasonText('unchanged'), null)
  assert.equal(calibrationReasonText(null), null)
  // A reason a newer server adds keeps its text; an inherited property name is not a known reason.
  assert.equal(calibrationReasonText('new_reason'), 'new_reason')
  assert.equal(calibrationReasonText('toString'), 'toString')
})

test('report formatting: outcomes by count, fired rate and thresholds', () => {
  assert.deepEqual(outcomeRows({ injected: 10, gated: 25, no_candidates: 5, repeated: 0, future_outcome: 5 }).map((row) => [row.label, row.count]),
    [['Below threshold', 25], ['Note added', 10], ['future_outcome', 5], ['Nothing retrieved', 5]])
  assert.equal(firedRate({ evaluated: 0, injected: 0 }), null)
  assert.equal(percent(firedRate({ evaluated: 40, injected: 10 })), '25%')
  assert.equal(percent(null), '—')
  assert.equal(formatThreshold(0.9), '0.90')
  assert.equal(formatThreshold(null), '—')
})

test('the override draft starts from the current thresholds and saves only six numbers in the server range', () => {
  const draft = thresholdDraft(thresholds)
  assert.equal(draft.summarize.minMargin, '0.15')
  assert.deepEqual(parseThresholdDraft(draft), { thresholds })
  assert.deepEqual(thresholdDraft(null).strict, { minScore: '', minMargin: '', semanticBypass: '' })
  assert.ok('error' in parseThresholdDraft(thresholdDraft(null)))
  for (const [mode, field, value] of [['strict', 'minScore', '1.5'], ['strict', 'minMargin', '-0.1'], ['summarize', 'minMargin', '2.5'],
    ['summarize', 'semanticBypass', '-2'], ['strict', 'minScore', 'abc'], ['summarize', 'minScore', ' ']] as const)
    assert.ok('error' in parseThresholdDraft({ ...draft, [mode]: { ...draft[mode], [field]: value } }), `${mode}.${field}=${value}`)
  assert.equal((parseThresholdDraft({ ...draft, strict: { ...draft.strict, minMargin: '2', minScore: '-1' } }) as { thresholds: typeof thresholds }).thresholds.strict.minMargin, 2)
})

test('a binding has active memory only when it keeps memory_search and, if multi-user, allows memory lookups', () => {
  assert.equal(bindingActiveMemoryAvailability({ multiUser: false, allowMemoryLookups: false, disabledTools: ['exec'] }).available, true)
  assert.match(bindingActiveMemoryAvailability({ multiUser: true, allowMemoryLookups: false, disabledTools: [] }).reason ?? '', /multi-user/)
  assert.equal(bindingActiveMemoryAvailability({ multiUser: true, allowMemoryLookups: true, disabledTools: [] }).available, true)
  assert.match(bindingActiveMemoryAvailability({ multiUser: true, allowMemoryLookups: true, disabledTools: ['memory_search'] }).reason ?? '', /memory_search/)
  assert.match(bindingActiveMemoryAvailability({ multiUser: false, allowMemoryLookups: false, disabledTools: ['memory_search'] }).reason ?? '', /memory_search/)
  const draft = { multiUser: false, allowMemoryLookups: false, disabledTools: [] as string[], activeMemory: true, activeMemorySummarize: 'on' as const }
  assert.deepEqual(bindingActiveMemoryFields(draft), { activeMemory: true, activeMemorySummarize: 'on' })
  assert.deepEqual(bindingActiveMemoryFields({ ...draft, multiUser: true }), { activeMemory: false, activeMemorySummarize: 'on' })
  assert.deepEqual(bindingActiveMemoryFields({ ...draft, multiUser: true, allowMemoryLookups: true }), { activeMemory: true, activeMemorySummarize: 'on' })
  assert.deepEqual(bindingActiveMemoryFields({ ...draft, disabledTools: ['memory_search'] }), { activeMemory: false, activeMemorySummarize: 'on' })
  assert.equal(bindingActiveMemorySummary(draft), 'on · summarize on')
  assert.equal(bindingActiveMemorySummary({ ...draft, multiUser: true, allowMemoryLookups: true }), 'on · summarize on')
  assert.equal(bindingActiveMemorySummary({ ...draft, activeMemorySummarize: 'agent' }), 'on · summarize as the agent sets')
  assert.equal(bindingActiveMemorySummary({ ...draft, activeMemory: false }), 'off')
  assert.equal(bindingActiveMemorySummary({ ...draft, activeMemory: false, multiUser: true }), 'off · unavailable on this binding')
})
