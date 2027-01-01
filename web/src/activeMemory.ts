// Active memory settings, report and binding availability (docs/design/active-memory.md sections 2 and 10).
// GET/PUT /api/agents/{id}/active-memory and its override/revert routes return one view, decoded here.
import { isOneOf, isRecord } from './jsonValues.ts'
import { formatDate } from './dateTime.ts'

export type GateThresholds = { minScore: number; minMargin: number; semanticBypass: number }
export type ActiveMemoryThresholds = { strict: GateThresholds; summarize: GateThresholds }

const PROFILE_SOURCES = ['none', 'built_in', 'calibration', 'override', 'revert', 'reset'] as const
export type ProfileSource = typeof PROFILE_SOURCES[number]
const CALIBRATION_STATUSES = ['running', 'applied', 'unchanged', 'insufficient', 'failed'] as const
export type CalibrationStatus = typeof CALIBRATION_STATUSES[number]

export type ThresholdVersion = {
  version: number
  source: ProfileSource
  pinned: boolean
  thresholds: ActiveMemoryThresholds
  createdAt: string
}

export type ActiveMemoryProfile = {
  key: string
  calibrated: boolean
  source: ProfileSource
  version: number | null
  pinned: boolean
  thresholds: ActiveMemoryThresholds | null
  history: ThresholdVersion[]
}

/** A weekly calibration's report, reduced to the fields it carried with the expected types. */
export type CalibrationReport = {
  sampleSize: number | null
  judged: number | null
  positives: number | null
  estimatedPrecision: { strict: number | null; summarize: number | null } | null
  firedRate: { strict: number | null; summarize: number | null } | null
  changes: { mode: string; field: string; from: number | null; to: number | null }[]
  reason: string | null
}

export type CalibrationRun = {
  id: string
  status: CalibrationStatus
  startedAt: string
  completedAt: string | null
  report: CalibrationReport
}

export type ActiveMemorySettingsValues = { enabled: boolean; summarize: boolean; pastConversations: boolean }

export type ActiveMemoryView = ActiveMemorySettingsValues & {
  /** Null without a usable embedding provider: there is no profile and active memory cannot run. */
  profile: ActiveMemoryProfile | null
  usage: { since: string; evaluated: number; injected: number; outcomes: Record<string, number> }
  calibrations: CalibrationRun[]
  /** Channel bindings of this agent with active memory on. Absent from older servers, like nextCalibrationAt. */
  bindingsEnabled?: number
  /** When the weekly calibration is next due; null while it runs or while active memory is on nowhere for the agent, its voice devices included. */
  nextCalibrationAt?: string | null
  /** When the owner asked for a calibration that has not started yet ("Calibrate now"), else null. Absent from older servers. */
  calibrationRequestedAt?: string | null
}

const invalid = () => new Error('The active memory response is invalid.')
const count = (value: unknown): value is number => Number.isSafeInteger(value) && (value as number) >= 0
const timestamp = (value: unknown): value is string => typeof value === 'string' && Number.isFinite(Date.parse(value))
const finite = (value: unknown): number | null => typeof value === 'number' && Number.isFinite(value) ? value : null

/** The server's range (ActiveMemoryGateThresholds.IsValid). */
function gateThresholdsValid(value: GateThresholds): boolean {
  const { minScore, minMargin, semanticBypass } = value
  return [minScore, minMargin, semanticBypass].every(Number.isFinite)
    && minScore >= -1 && minScore <= 1 && minMargin >= 0 && minMargin <= 2 && semanticBypass >= -1 && semanticBypass <= 1.01
}

function decodeGate(value: unknown): GateThresholds {
  if (!isRecord(value)) throw invalid()
  const gate = { minScore: finite(value.minScore), minMargin: finite(value.minMargin), semanticBypass: finite(value.semanticBypass) }
  if (gate.minScore === null || gate.minMargin === null || gate.semanticBypass === null) throw invalid()
  return gate as GateThresholds
}

function decodeThresholds(value: unknown): ActiveMemoryThresholds {
  if (!isRecord(value)) throw invalid()
  return { strict: decodeGate(value.strict), summarize: decodeGate(value.summarize) }
}

const pair = (value: unknown) => isRecord(value) ? { strict: finite(value.strict), summarize: finite(value.summarize) } : null

/** The report is written by the weekly job and may lack any field; malformed fields are left out, never guessed. */
export function decodeCalibrationReport(value: unknown): CalibrationReport {
  const report = isRecord(value) ? value : {}
  const changes = Array.isArray(report.changes) ? report.changes.flatMap((change) =>
    isRecord(change) && typeof change.mode === 'string' && typeof change.field === 'string'
      ? [{ mode: change.mode, field: change.field, from: finite(change.from), to: finite(change.to) }] : []) : []
  return {
    sampleSize: count(report.sampleSize) ? report.sampleSize : null,
    judged: count(report.judged) ? report.judged : null,
    positives: count(report.positives) ? report.positives : null,
    estimatedPrecision: pair(report.estimatedPrecision),
    firedRate: pair(report.firedRate),
    changes,
    reason: typeof report.reason === 'string' && report.reason.length > 0 ? report.reason : null,
  }
}

export function decodeActiveMemoryView(value: unknown): ActiveMemoryView {
  if (!isRecord(value) || typeof value.enabled !== 'boolean' || typeof value.summarize !== 'boolean'
    || typeof value.pastConversations !== 'boolean' || !isRecord(value.usage) || !Array.isArray(value.calibrations)) throw invalid()
  let profile: ActiveMemoryProfile | null = null
  if (value.profile !== null) {
    const p = value.profile
    if (!isRecord(p) || typeof p.key !== 'string' || typeof p.calibrated !== 'boolean' || !isOneOf(PROFILE_SOURCES, p.source)
      || !(p.version === null || count(p.version)) || typeof p.pinned !== 'boolean' || !Array.isArray(p.history)) throw invalid()
    profile = {
      key: p.key, calibrated: p.calibrated, source: p.source, version: p.version as number | null, pinned: p.pinned,
      thresholds: p.thresholds === null ? null : decodeThresholds(p.thresholds),
      history: p.history.map((entry) => {
        if (!isRecord(entry) || !count(entry.version) || !isOneOf(PROFILE_SOURCES, entry.source)
          || typeof entry.pinned !== 'boolean' || !timestamp(entry.createdAt)) throw invalid()
        return { version: entry.version, source: entry.source, pinned: entry.pinned, thresholds: decodeThresholds(entry.thresholds),
          createdAt: entry.createdAt }
      }),
    }
  }
  const usage = value.usage
  if (!timestamp(usage.since) || !count(usage.evaluated) || !count(usage.injected) || !isRecord(usage.outcomes)) throw invalid()
  const outcomes: Record<string, number> = {}
  for (const [outcome, n] of Object.entries(usage.outcomes)) {
    if (!count(n)) throw invalid()
    outcomes[outcome] = n
  }
  const calibrations = value.calibrations.map((run): CalibrationRun => {
    if (!isRecord(run) || typeof run.id !== 'string' || !isOneOf(CALIBRATION_STATUSES, run.status) || !timestamp(run.startedAt)
      || !(run.completedAt === null || timestamp(run.completedAt))) throw invalid()
    return { id: run.id, status: run.status, startedAt: run.startedAt, completedAt: run.completedAt as string | null,
      report: decodeCalibrationReport(run.report) }
  })
  if (!(value.bindingsEnabled === undefined || count(value.bindingsEnabled))
    || !(value.nextCalibrationAt === undefined || value.nextCalibrationAt === null || timestamp(value.nextCalibrationAt))
    || !(value.calibrationRequestedAt === undefined || value.calibrationRequestedAt === null || timestamp(value.calibrationRequestedAt))) throw invalid()
  return { enabled: value.enabled, summarize: value.summarize, pastConversations: value.pastConversations, profile,
    usage: { since: usage.since, evaluated: usage.evaluated, injected: usage.injected, outcomes }, calibrations,
    ...(value.bindingsEnabled === undefined ? {} : { bindingsEnabled: value.bindingsEnabled }),
    ...(value.nextCalibrationAt === undefined ? {} : { nextCalibrationAt: value.nextCalibrationAt as string | null }),
    ...(value.calibrationRequestedAt === undefined ? {} : { calibrationRequestedAt: value.calibrationRequestedAt as string | null }) }
}

/** One threshold change of a calibration in the page's own words ("Without summary: minimum score 0.85 → 0.90"). */
export function calibrationChangeText(change: { mode: string; field: string; from: number | null; to: number | null }): string {
  const mode = THRESHOLD_MODES.find((item) => item.mode === change.mode)?.label ?? change.mode
  const field = THRESHOLD_FIELDS.find((item) => item.field === change.field)?.label.toLowerCase() ?? change.field
  return `${mode}: ${field} ${formatThreshold(change.from)} → ${formatThreshold(change.to)}`
}

/** Whether "Calibrate now" can be pressed: the server supports it, the models have a profile, and nothing is requested or running. */
export function canRequestCalibration(view: Pick<ActiveMemoryView, 'profile' | 'calibrations' | 'calibrationRequestedAt'>): boolean {
  return view.calibrationRequestedAt === null && view.profile !== null && view.calibrations[0]?.status !== 'running'
}

/** Whether a calibration is on its way (requested or running), so the section re-reads itself until the result is there. */
export function calibrationInProgress(view: Pick<ActiveMemoryView, 'calibrations' | 'calibrationRequestedAt'>): boolean {
  return Boolean(view.calibrationRequestedAt) || view.calibrations[0]?.status === 'running'
}

/** When the weekly calibration runs next, in words; null when the server does not say. */
export function nextCalibrationText(view: Pick<ActiveMemoryView, 'enabled' | 'bindingsEnabled' | 'nextCalibrationAt' | 'calibrations' | 'calibrationRequestedAt'>, now: number): string | null {
  if (view.nextCalibrationAt === undefined) return null
  if (view.calibrations[0]?.status === 'running') return 'A calibration is running now. Its result appears below when it finishes.'
  if (view.calibrationRequestedAt) return 'Calibration requested. It starts as soon as the compaction model is idle and the embedding and reranking providers are not down, usually within a minute; its result appears below.'
  if (view.nextCalibrationAt === null)
    return 'Calibration runs weekly while active memory is on for this agent, one of its channel bindings or one of its voice devices. It is off everywhere, so none is scheduled.'
  const due = Date.parse(view.nextCalibrationAt)
  return due <= now + 3_600_000
    ? 'The next calibration is due: it starts within the hour, once the compaction model is idle.'
    : `Next calibration: ${formatDate(due)}, when the compaction model is idle.`
}

// ---- Try a message (POST …/active-memory/preview): a dry run with the saved settings; nothing is recorded.

export type ActiveMemoryPreview = {
  outcome: string
  note: string | null
  mode: 'summarize' | 'strict'
  reranked: boolean
  /** Why the gate decided as it did: passed, score, margin, anchor, no_candidates. */
  reason: string | null
  /** The stage that was unavailable, or the summary fallback taken. */
  stage: string | null
  topScore: number | null
  background: number | null
  margin: number | null
  thresholds: GateThresholds | null
  candidates: { source: string; wiki: boolean; score: number | null; sharesWord: boolean; passed: boolean }[]
  milliseconds: number
}

export function decodeActiveMemoryPreview(value: unknown): ActiveMemoryPreview {
  const text = (item: unknown): item is string | null => item === null || typeof item === 'string'
  const number = (item: unknown): item is number | null => item === null || typeof item === 'number' && Number.isFinite(item)
  if (!isRecord(value) || typeof value.outcome !== 'string' || !text(value.note) || !(value.mode === 'summarize' || value.mode === 'strict')
    || typeof value.reranked !== 'boolean' || !text(value.reason) || !text(value.stage) || !number(value.topScore)
    || !number(value.background) || !number(value.margin) || !Array.isArray(value.candidates) || value.candidates.length > 32
    || !count(value.milliseconds)) throw invalid()
  const candidates = value.candidates.map((candidate) => {
    if (!isRecord(candidate) || typeof candidate.source !== 'string' || typeof candidate.wiki !== 'boolean' || !number(candidate.score)
      || typeof candidate.sharesWord !== 'boolean' || typeof candidate.passed !== 'boolean') throw invalid()
    return { source: candidate.source, wiki: candidate.wiki, score: candidate.score, sharesWord: candidate.sharesWord, passed: candidate.passed }
  })
  return { outcome: value.outcome, note: value.note, mode: value.mode, reranked: value.reranked, reason: value.reason, stage: value.stage,
    topScore: value.topScore, background: value.background, margin: value.margin,
    thresholds: value.thresholds === null ? null : decodeGate(value.thresholds), candidates, milliseconds: value.milliseconds }
}

const unavailableStages: Record<string, string> = {
  embedding: 'The embedding provider did not answer in time, so nothing could be searched.',
  error: 'Something failed while looking in memory. A live message would get no note either; the server log names the failure.',
  search: 'The memory search did not finish in time.',
  rerank: 'The reranker failed and the embedding-only models have no thresholds.',
  summary_unavailable: 'The compaction model did not write a note in time, and the best match alone does not pass the stricter no-summary thresholds.',
}

/** Why a dry run added a note or did not, as one sentence. */
export function previewExplanation(preview: ActiveMemoryPreview): string {
  const two = (value: number | null) => formatThreshold(value)
  switch (preview.outcome) {
    case 'injected': return preview.stage === 'summary_rejected' || preview.stage === 'summary_unavailable'
      ? 'A note would be added: the compaction model’s summary was not usable, so the single best match is used as it is.'
      : 'A note would be added.'
    case 'trivial': return 'No note: the message is too short or only an acknowledgement, so memory is not searched.'
    case 'uncalibrated': return 'No note: these models have no thresholds yet.'
    case 'no_candidates': return 'No note: nothing in memory matched.'
    case 'model_none': return 'No note: matches passed the thresholds, but the compaction model judged none of them relevant to the message.'
    case 'rejected': return 'No note: the compaction model’s note was rejected (not drawn from the matches), and the best match alone does not pass the stricter no-summary thresholds.'
    case 'unavailable': return `No note: ${unavailableStages[preview.stage ?? ''] ?? 'a provider was unavailable.'}`
    case 'gated': {
      const t = preview.thresholds
      if (preview.reason === 'score') return `No note: the best match scores ${two(preview.topScore)}, below the minimum score${t ? ` of ${two(t.minScore)}` : ''}.`
      if (preview.reason === 'margin') return `No note: the best match (${two(preview.topScore)}) does not stand out from the rest (${two(preview.background)}); the margin is ${two(preview.margin)}${t ? `, below the minimum of ${two(t.minMargin)}` : ''}.`
      if (preview.reason === 'anchor') return `No note: the best match shares no word with the message and is not close enough in meaning to pass without one${t ? ` (semantic bypass ${two(t.semanticBypass)})` : ''}.`
      return 'No note: no match passed the thresholds.'
    }
    default: return `No note (${preview.outcome.replaceAll('_', ' ')}).`
  }
}

export const profileSourceLabels: Record<ProfileSource, string> = {
  none: 'No thresholds yet',
  built_in: 'Built-in calibration',
  calibration: 'Weekly calibration',
  override: 'Manual override',
  revert: 'Reverted',
  reset: 'Override removed',
}

export const calibrationStatusLabels: Record<CalibrationStatus, string> = {
  running: 'Running',
  applied: 'Applied',
  unchanged: 'Unchanged',
  insufficient: 'Too few samples',
  failed: 'Failed',
}

// The weekly job's report reasons (ActiveMemoryCalibrationWorker). "applied" and "unchanged" repeat the run's status.
const calibrationReasons: Record<string, string | null> = {
  applied: null,
  unchanged: null,
  too_few_samples: 'Too few recent messages or relevant matches to refit the thresholds.',
  unavailable: 'No usable compaction or embedding provider, so nothing could be judged. Set them under Connections → Default providers, then calibrate again.',
  override_pinned: 'A manual override is pinned, so nothing was changed; the changes are what calibration would have made.',
  search_unavailable: 'The embedding or reranking server did not answer for too many messages; it is retried after a day.',
  no_verdicts: 'The compaction model gave no usable judgement; it is retried after a day.',
  stopped: 'The server stopped during calibration.',
  error: 'Calibration failed; it is retried after a day.',
}

/** A report's reason as a sentence; null where the status already says it. An unknown reason keeps its server text. */
export function calibrationReasonText(reason: string | null): string | null {
  if (reason === null) return null
  return Object.hasOwn(calibrationReasons, reason) ? calibrationReasons[reason]! : reason
}

const outcomeLabels: Record<string, string> = {
  injected: 'Note added',
  trivial: 'Message too short',
  no_candidates: 'Nothing retrieved',
  gated: 'Below threshold',
  repeated: 'Already noted',
  model_none: 'Model found nothing relevant',
  rejected: 'Note rejected',
  unavailable: 'Unavailable',
  uncalibrated: 'No thresholds',
}

/** Outcomes with counts, most frequent first; an outcome this client does not know keeps its server name. */
export function outcomeRows(outcomes: Record<string, number>): { outcome: string; label: string; count: number }[] {
  return Object.entries(outcomes).filter(([, n]) => n > 0)
    .map(([outcome, n]) => ({ outcome, label: outcomeLabels[outcome] ?? outcome, count: n }))
    .sort((a, b) => b.count - a.count || a.outcome.localeCompare(b.outcome))
}

/** A 0..1 fraction as a whole percentage, or an em dash when absent. */
export const percent = (value: number | null): string => value === null ? '—' : `${Math.round(value * 100)}%`

/** How often active memory added a note among evaluated messages. */
export const firedRate = (usage: { evaluated: number; injected: number }): number | null =>
  usage.evaluated === 0 ? null : usage.injected / usage.evaluated

export const formatThreshold = (value: number | null): string => value === null ? '—' : value.toFixed(2)

export const THRESHOLD_FIELDS = [
  { field: 'minScore', label: 'Minimum score' },
  { field: 'minMargin', label: 'Minimum margin' },
  { field: 'semanticBypass', label: 'Semantic bypass' },
] as const satisfies readonly { field: keyof GateThresholds; label: string }[]

export const THRESHOLD_MODES = [
  { mode: 'strict', label: 'Without summary' },
  { mode: 'summarize', label: 'With summary' },
] as const satisfies readonly { mode: keyof ActiveMemoryThresholds; label: string }[]

export type ThresholdDraft = Record<keyof ActiveMemoryThresholds, Record<keyof GateThresholds, string>>

export function thresholdDraft(thresholds: ActiveMemoryThresholds | null): ThresholdDraft {
  const text = (value: number | undefined) => value === undefined ? '' : String(value)
  return {
    strict: { minScore: text(thresholds?.strict.minScore), minMargin: text(thresholds?.strict.minMargin), semanticBypass: text(thresholds?.strict.semanticBypass) },
    summarize: { minScore: text(thresholds?.summarize.minScore), minMargin: text(thresholds?.summarize.minMargin), semanticBypass: text(thresholds?.summarize.semanticBypass) },
  }
}

/** The override request's thresholds, or the reason the draft cannot be saved. */
export function parseThresholdDraft(draft: ThresholdDraft): { thresholds: ActiveMemoryThresholds } | { error: string } {
  const gate = (mode: keyof ActiveMemoryThresholds): GateThresholds | null => {
    const values = THRESHOLD_FIELDS.map(({ field }) => draft[mode][field].trim())
    if (values.some((text) => text === '')) return null
    const [minScore, minMargin, semanticBypass] = values.map(Number) as [number, number, number]
    const parsed = { minScore, minMargin, semanticBypass }
    return gateThresholdsValid(parsed) ? parsed : null
  }
  const strict = gate('strict'), summarize = gate('summarize')
  if (!strict || !summarize)
    return { error: 'Enter all six numbers: minimum score from −1 to 1, minimum margin from 0 to 2, semantic bypass from −1 to 1.01 (above 1: never bypass).' }
  return { thresholds: { strict, summarize } }
}

export type BindingSummarize = 'agent' | 'on' | 'off'
export const BINDING_SUMMARIZE_VALUES = ['agent', 'on', 'off'] as const satisfies readonly BindingSummarize[]

/** The tool active memory needs on a binding (MemoryTools.SearchName). */
const MEMORY_SEARCH_TOOL = 'memory_search'

/**
 * Whether a binding can have active memory (ActiveMemorySettings.Available): on a multi-user binding only while it allows
 * memory lookups, and never with its memory_search tool switched off. `reason` is the one line the editor shows beside
 * the greyed controls.
 */
export function bindingActiveMemoryAvailability(binding: { multiUser: boolean; allowMemoryLookups: boolean; disabledTools: readonly string[] }):
  { available: true; reason: null } | { available: false; reason: string } {
  if (binding.multiUser && !binding.allowMemoryLookups)
    return { available: false, reason: 'Unavailable in a multi-user channel unless memory lookups are allowed: notes would show what the agent remembers to everyone here.' }
  if (binding.disabledTools.includes(MEMORY_SEARCH_TOOL))
    return { available: false, reason: 'Unavailable while the memory_search tool is switched off for this binding.' }
  return { available: true, reason: null }
}

/** What a binding save sends: an unavailable binding always saves active memory off; summarize is kept as drafted. */
export function bindingActiveMemoryFields(draft: {
  multiUser: boolean; allowMemoryLookups: boolean; disabledTools: readonly string[]; activeMemory: boolean; activeMemorySummarize: BindingSummarize
}): { activeMemory: boolean; activeMemorySummarize: BindingSummarize } {
  return {
    activeMemory: draft.activeMemory && bindingActiveMemoryAvailability(draft).available,
    activeMemorySummarize: draft.activeMemorySummarize,
  }
}

/** The binding summary line. */
export function bindingActiveMemorySummary(binding: {
  multiUser: boolean; allowMemoryLookups: boolean; disabledTools: readonly string[]; activeMemory: boolean; activeMemorySummarize: BindingSummarize
}): string {
  if (!bindingActiveMemoryAvailability(binding).available) return 'off · unavailable on this binding'
  if (!binding.activeMemory) return 'off'
  return `on · summarize ${binding.activeMemorySummarize === 'agent' ? 'as the agent sets' : binding.activeMemorySummarize}`
}
