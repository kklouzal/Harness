// The Usage view's pure logic: the report contract, the range and bucket a query asks
// for, folding the sparse series by the provider and kind filters, chart scales, and how tokens, money and rates read.
// `null` in the contract means "unknown", never zero; the helpers here keep that distinction.

export type UsageKind = 'user' | 'system'
export type UsageBucket = 'hour' | 'day' | 'week'
export type UsageOutcome = 'succeeded' | 'failed' | 'cancelled'

export type UsageTotals = {
  calls: number
  failedCalls: number
  cancelledCalls: number
  /** Includes cached and cache-write tokens (OpenAI semantics); a sum over calls whose counts were known. */
  inputTokens: number
  cachedInputTokens: number
  cacheWriteInputTokens: number
  outputTokens: number
  /** Calls with unknown token counts, which the sums leave out. */
  uncountedCalls: number
  /** Sum over priced calls; 0 when none was priced. */
  costUsd: number
  unpricedCalls: number
}

/** Per-call values aggregated; count ≥ 1. */
export type UsageStat = { min: number; max: number; mean: number; count: number }

type Rates = { prefillTps: UsageStat | null; decodeTps: UsageStat | null; ttftMs: UsageStat | null }

export type UsageProviderRow = UsageTotals & Rates & { providerId: string; providerName: string; providerType: string; model: string }
export type UsagePurposeRow = UsageTotals & { purpose: string; kind: UsageKind }
export type UsageSeriesRow = UsageTotals & Rates & { bucketStart: string; providerId: string; kind: UsageKind }

export type UsageCall = {
  completedAt: string
  durationMs: number
  purpose: string
  kind: UsageKind
  providerId: string
  providerName: string
  model: string
  outcome: UsageOutcome
  inputTokens: number | null
  cachedInputTokens: number | null
  cacheWriteInputTokens: number | null
  outputTokens: number | null
  queueMs: number | null
  ttftMs: number | null
  prefillMs: number | null
  decodeMs: number | null
  prefillTps: number | null
  decodeTps: number | null
  costUsd: number | null
}

export type ProviderPrices = { inputPerMillion: number; cachedInputPerMillion: number; cacheWriteInputPerMillion: number; outputPerMillion: number }

export type ProviderPricingRow = {
  providerId: string
  providerName: string
  providerType: string
  model: string
  shared: boolean
  canEdit: boolean
  pricing: ProviderPrices | null
}

export type UsageSubject = { kind: 'self' | 'user' | 'harness'; userId: string | null; displayName: string | null }

export type UsageReport = {
  from: string
  to: string
  bucket: UsageBucket
  timeZone: string
  rawRetentionDays: number
  subject: UsageSubject
  totals: UsageTotals
  byProvider: UsageProviderRow[]
  byPurpose: UsagePurposeRow[]
  series: UsageSeriesRow[]
  recentCalls: UsageCall[]
  /** Only on GET /api/usage. */
  pricing?: ProviderPricingRow[]
}

export type UsageUserRow = UsageTotals & { userId: string; displayName: string; systemCalls: number; lastCallAt: string | null }

/** Whose usage a report shows: the caller's own, one account's (Administrator) or the whole Harness (Administrator). */
export type UsageScope = { kind: 'self' } | { kind: 'user'; userId: string } | { kind: 'harness' }

// Purposes and their labels (the contract's table). An unknown purpose is shown by its name.
const purposeLabels: Readonly<Record<string, string>> = {
  chat: 'Chat',
  subagent: 'Subagents',
  cron: 'Cron jobs',
  side_question: 'Side questions',
  compaction: 'Compaction',
  tool_compaction: 'Tool output compaction',
  goal_ledger: 'Goal tracking',
  goal_summary: 'Goal summaries',
  skill_learning: 'Skill learning',
  dreaming: 'Dreaming',
  memory_consolidation: 'Memory consolidation',
  memory_curator: 'Memory curator',
  active_memory: 'Active memory',
  active_memory_calibration: 'Active memory calibration',
  feedback_curation: 'Feedback curation',
}

export const purposeLabel = (purpose: string): string => purposeLabels[purpose] ?? purpose

// ---- Ranges and queries ----

export const rangePresets = [
  { id: '24h', label: '24 hours', ms: 24 * 3_600_000 },
  { id: '7d', label: '7 days', ms: 7 * 86_400_000 },
  { id: '30d', label: '30 days', ms: 30 * 86_400_000 },
  { id: '90d', label: '90 days', ms: 90 * 86_400_000 },
  { id: '1y', label: '1 year', ms: 365 * 86_400_000 },
] as const

export type RangePresetId = typeof rangePresets[number]['id']
export type UsageRangeChoice = { kind: 'preset'; preset: RangePresetId } | { kind: 'custom'; fromDate: string; toDate: string }
export type UsageRange = { from: Date; to: Date }

const HOUR_MS = 3_600_000
const DAY_MS = 86_400_000
/** The contract's span limits: hour buckets up to 7 days, day buckets up to 400, and no range longer than 400 days. */
export const MAX_SPAN_DAYS = 400

export const bucketMs: Readonly<Record<UsageBucket, number>> = { hour: HOUR_MS, day: DAY_MS, week: 7 * DAY_MS }

/** A local calendar date ("2026-12-07") as the instant its day starts in this browser's time zone, or null. */
function localDayStart(value: string): Date | null {
  const match = /^(\d{4})-(\d{2})-(\d{2})$/.exec(value)
  if (!match) return null
  const [year, month, day] = [Number(match[1]), Number(match[2]), Number(match[3])]
  const date = new Date(year, month - 1, day)
  return date.getFullYear() === year && date.getMonth() === month - 1 && date.getDate() === day ? date : null
}

/** The instants a range choice covers at `now`: a preset ends now; a custom range covers whole local days, both ends
 * included. An impossible custom range is an error message instead. */
export function resolveRange(choice: UsageRangeChoice, now: Date): UsageRange | { error: string } {
  if (choice.kind === 'preset') {
    const preset = rangePresets.find((item) => item.id === choice.preset)!
    return { from: new Date(now.getTime() - preset.ms), to: now }
  }
  const from = localDayStart(choice.fromDate)
  const last = localDayStart(choice.toDate)
  if (!from || !last) return { error: 'Choose a start and an end date.' }
  if (last < from) return { error: 'The end date is before the start date.' }
  const to = new Date(last.getFullYear(), last.getMonth(), last.getDate() + 1)
  if (to.getTime() - from.getTime() > MAX_SPAN_DAYS * DAY_MS) return { error: `A range can cover at most ${MAX_SPAN_DAYS} days.` }
  return { from, to }
}

/** The bucket a span is drawn with: hours up to 3 days, days up to 120 days, weeks beyond. Each is within the
 * contract's limits (hours ≤ 7 days, days ≤ 400 days), and none draws more than about 120 columns except a long
 * week span. */
export function chooseBucket(spanMs: number): UsageBucket {
  if (spanMs <= 3 * DAY_MS) return 'hour'
  if (spanMs <= 120 * DAY_MS) return 'day'
  return 'week'
}

/** The query string for a report: from, to, bucket and time zone (and the account, for one user's report). */
export function usageReportQuery(range: UsageRange, bucket: UsageBucket, timeZone: string, scope: UsageScope): string {
  const query = new URLSearchParams({ from: range.from.toISOString(), to: range.to.toISOString(), bucket, tz: timeZone })
  if (scope.kind === 'user') query.set('user', scope.userId)
  return query.toString()
}

export function usageReportPath(scope: UsageScope): string {
  return scope.kind === 'self' ? '/api/usage' : '/api/admin/usage'
}

export function usageUsersPath(range: UsageRange): string {
  return `/api/admin/usage/users?${new URLSearchParams({ from: range.from.toISOString(), to: range.to.toISOString() })}`
}

export const providerPricingPath = (providerId: string): string => `/api/providers/${encodeURIComponent(providerId)}/pricing`

// ---- Totals and their derived numbers ----

export const emptyTotals = (): UsageTotals => ({
  calls: 0, failedCalls: 0, cancelledCalls: 0, inputTokens: 0, cachedInputTokens: 0, cacheWriteInputTokens: 0, outputTokens: 0,
  uncountedCalls: 0, costUsd: 0, unpricedCalls: 0,
})

const totalKeys = Object.keys(emptyTotals()) as (keyof UsageTotals)[]

function addTotals(into: UsageTotals, from: UsageTotals): void {
  for (const key of totalKeys) into[key] += from[key]
}

/** Hourly sums are zero even when no call supplied the measurement. A real zero
 * remains a measurement, including when only some calls contributed to it. */
export const hasTokenCounts = (row: UsageTotals): boolean => row.uncountedCalls < row.calls
export const hasPricedCalls = (row: UsageTotals): boolean => row.unpricedCalls < row.calls

/** Input plus output: every token a call moved. */
export const totalTokens = (totals: UsageTotals): number => totals.inputTokens + totals.outputTokens

/** Input that was neither read from nor written to a prompt cache. */
export const uncachedInputTokens = (totals: Pick<UsageTotals, 'inputTokens' | 'cachedInputTokens' | 'cacheWriteInputTokens'>): number =>
  totals.inputTokens - totals.cachedInputTokens - totals.cacheWriteInputTokens

/** The share of input read from a prompt cache, or null with no input. */
export const cachedShare = (totals: Pick<UsageTotals, 'inputTokens' | 'cachedInputTokens'>): number | null =>
  totals.inputTokens > 0 ? totals.cachedInputTokens / totals.inputTokens : null

/** Calls that neither failed nor were cancelled. */
export const succeededCalls = (totals: UsageTotals): number => totals.calls - totals.failedCalls - totals.cancelledCalls

/** Two aggregates of the same measure as one: extremes of both, the mean weighted by count. */
export function mergeStats(left: UsageStat | null, right: UsageStat | null): UsageStat | null {
  if (!left) return right
  if (!right) return left
  const count = left.count + right.count
  return {
    min: Math.min(left.min, right.min),
    max: Math.max(left.max, right.max),
    mean: (left.mean * left.count + right.mean * right.count) / count,
    count,
  }
}

// ---- Filtering and folding the series ----

export type KindFilter = 'all' | UsageKind
export type UsageFilter = { providerId: string | null; kind: KindFilter }

const matches = (row: { providerId: string; kind: UsageKind }, filter: UsageFilter): boolean =>
  (filter.providerId === null || row.providerId === filter.providerId) && (filter.kind === 'all' || row.kind === filter.kind)

export type UsagePoint = UsageTotals & Rates & { start: number }

function foldRows(rows: readonly UsageSeriesRow[]): UsageTotals & Rates {
  const folded: UsageTotals & Rates = { ...emptyTotals(), prefillTps: null, decodeTps: null, ttftMs: null }
  for (const row of rows) {
    addTotals(folded, row)
    folded.prefillTps = mergeStats(folded.prefillTps, row.prefillTps)
    folded.decodeTps = mergeStats(folded.decodeTps, row.decodeTps)
    folded.ttftMs = mergeStats(folded.ttftMs, row.ttftMs)
  }
  return folded
}

/** The series rows the filter keeps, one point per bucket in time order. Buckets without calls are absent (the series is
 * sparse); a chart leaves them empty. */
export function foldSeries(series: readonly UsageSeriesRow[], filter: UsageFilter): UsagePoint[] {
  const byBucket = new Map<number, UsageSeriesRow[]>()
  for (const row of series) {
    if (!matches(row, filter)) continue
    const start = Date.parse(row.bucketStart)
    const rows = byBucket.get(start)
    if (rows) rows.push(row)
    else byBucket.set(start, [row])
  }
  return [...byBucket.entries()].sort(([left], [right]) => left - right).map(([start, rows]) => ({ start, ...foldRows(rows) }))
}

/** The totals and rates of what the filter keeps. The series covers every call in the range, so with no filter these
 * equal the report's totals. */
export function filteredTotals(series: readonly UsageSeriesRow[], filter: UsageFilter): UsageTotals & Rates {
  return foldRows(series.filter((row) => matches(row, filter)))
}

export type ProviderSummary = UsageTotals & Rates & { providerId: string; providerName: string; providerType: string; models: string[] }

/** One row per provider for what the kind filter keeps (from the series, which carries the kind), named from the
 * report's provider rows; busiest first. */
export function providerSummaries(report: Pick<UsageReport, 'series' | 'byProvider'>, kind: KindFilter): ProviderSummary[] {
  const rowsByProvider = new Map<string, UsageSeriesRow[]>()
  for (const row of report.series) {
    if (kind !== 'all' && row.kind !== kind) continue
    const rows = rowsByProvider.get(row.providerId)
    if (rows) rows.push(row)
    else rowsByProvider.set(row.providerId, [row])
  }
  return [...rowsByProvider.entries()].map(([providerId, rows]) => {
    const described = report.byProvider.filter((row) => row.providerId === providerId)
    return {
      providerId,
      providerName: described[0]?.providerName ?? 'Removed provider',
      providerType: described[0]?.providerType ?? '',
      models: [...new Set(described.map((row) => row.model).filter((model) => model.length > 0))],
      ...foldRows(rows),
    }
  }).sort((left, right) => totalTokens(right) - totalTokens(left) || left.providerName.localeCompare(right.providerName))
}

/** The providers a report names, for the provider filter, by name. */
export function reportProviders(report: Pick<UsageReport, 'byProvider'>): { id: string; name: string }[] {
  const names = new Map<string, string>()
  for (const row of report.byProvider) if (!names.has(row.providerId)) names.set(row.providerId, row.providerName)
  return [...names.entries()].map(([id, name]) => ({ id, name })).sort((left, right) => left.name.localeCompare(right.name))
}

/** The purpose rows the kind filter keeps, busiest first. */
export function purposeRows(rows: readonly UsagePurposeRow[], kind: KindFilter): UsagePurposeRow[] {
  return rows.filter((row) => kind === 'all' || row.kind === kind)
    .sort((left, right) => totalTokens(right) - totalTokens(left) || right.calls - left.calls)
}

export function filterCalls(calls: readonly UsageCall[], filter: UsageFilter): UsageCall[] {
  return calls.filter((call) => matches(call, filter))
}

/** Whether a range reaches back further than the raw per-call rows are kept, so recent calls cannot cover all of it. */
export function rangeOutlivesRawRows(range: Pick<UsageReport, 'from' | 'rawRetentionDays'>, now: Date): boolean {
  return Date.parse(range.from) < now.getTime() - range.rawRetentionDays * DAY_MS
}

// ---- Chart series ----

export type StackSegment = { key: string; value: number }

/** The token stack of one point, bottom to top: uncached input, cached input, cache writes, output. */
export function tokenStack(totals: UsageTotals): StackSegment[] {
  return [
    { key: 'uncached', value: uncachedInputTokens(totals) },
    { key: 'cached', value: totals.cachedInputTokens },
    { key: 'cacheWrite', value: totals.cacheWriteInputTokens },
    { key: 'output', value: totals.outputTokens },
  ]
}

/** The call stack of one point, bottom to top: succeeded, failed, cancelled. */
export function callStack(totals: UsageTotals): StackSegment[] {
  return [
    { key: 'succeeded', value: succeededCalls(totals) },
    { key: 'failed', value: totals.failedCalls },
    { key: 'cancelled', value: totals.cancelledCalls },
  ]
}

/** Each segment's [bottom, top] in a stack; a negative value (which the contract rules out) takes no height. */
export function stackExtents(segments: readonly StackSegment[]): { key: string; value: number; bottom: number; top: number }[] {
  let base = 0
  return segments.map((segment) => {
    const bottom = base
    base += Math.max(0, segment.value)
    return { ...segment, bottom, top: base }
  })
}

/** Round axis ticks from 0 to at least `max`: steps of 1, 2, 2.5 or 5 times a power of ten, about `count` of them. */
export function niceTicks(max: number, count = 4): number[] {
  if (!(max > 0) || !Number.isFinite(max)) return [0, 1]
  const rough = max / count
  const power = 10 ** Math.floor(Math.log10(rough))
  const step = [1, 2, 2.5, 5, 10].map((factor) => factor * power).find((candidate) => candidate >= rough)!
  const ticks: number[] = []
  for (let value = 0; value < max + step * 1e-9; value += step) ticks.push(Number(value.toPrecision(12)))
  if (ticks.at(-1)! < max) ticks.push(Number((ticks.at(-1)! + step).toPrecision(12)))
  return ticks
}

/** Points in runs of adjacent buckets (a run breaks where a bucket had no calls), so a line is not drawn across a gap. */
export function contiguousRuns<T extends { start: number }>(points: readonly T[], bucket: UsageBucket): T[][] {
  const runs: T[][] = []
  // Day and week buckets follow local days, which a daylight-saving change makes an hour longer or shorter.
  const limit = bucketMs[bucket] * 1.5
  for (const point of points) {
    const run = runs.at(-1)
    if (run && point.start - run.at(-1)!.start <= limit) run.push(point)
    else runs.push([point])
  }
  return runs
}

// ---- Admin user table ----

export type UserSortKey = 'name' | 'tokens' | 'input' | 'cached' | 'output' | 'calls' | 'failed' | 'system' | 'cost' | 'last'

const userSortValue = (row: UsageUserRow, key: Exclude<UserSortKey, 'name'>): number => {
  switch (key) {
    case 'tokens': return totalTokens(row)
    case 'input': return row.inputTokens
    case 'cached': return row.cachedInputTokens
    case 'output': return row.outputTokens
    case 'calls': return row.calls
    case 'failed': return row.failedCalls
    case 'system': return row.systemCalls
    case 'cost': return row.costUsd
    case 'last': return row.lastCallAt ? Date.parse(row.lastCallAt) : Number.NEGATIVE_INFINITY
  }
}

/** The users table in a chosen order; ties fall back to the name so the order is stable. */
export function sortUsers(rows: readonly UsageUserRow[], key: UserSortKey, descending: boolean): UsageUserRow[] {
  const byName = (left: UsageUserRow, right: UsageUserRow) => left.displayName.localeCompare(right.displayName) || left.userId.localeCompare(right.userId)
  const direction = descending ? -1 : 1
  return [...rows].sort((left, right) => {
    if (key === 'name') return byName(left, right) * direction
    const a = userSortValue(left, key), b = userSortValue(right, key)
    // Two missing dates share the -Infinity sentinel. Subtracting them would lose the tie-breaker.
    return a === b ? byName(left, right) : (a < b ? -1 : 1) * direction
  })
}

// ---- Pricing ----

export const MAX_PRICE_PER_MILLION = 1_000_000

export type PricingDraft = { inputPerMillion: string; cachedInputPerMillion: string; cacheWriteInputPerMillion: string; outputPerMillion: string }

export const pricingFields = [
  { key: 'inputPerMillion', label: 'Input' },
  { key: 'cachedInputPerMillion', label: 'Cached input' },
  { key: 'cacheWriteInputPerMillion', label: 'Cache write' },
  { key: 'outputPerMillion', label: 'Output' },
] as const

export function pricingDraft(pricing: ProviderPrices | null): PricingDraft {
  const text = (value: number | undefined) => value === undefined ? '' : String(value)
  return {
    inputPerMillion: text(pricing?.inputPerMillion),
    cachedInputPerMillion: text(pricing?.cachedInputPerMillion),
    cacheWriteInputPerMillion: text(pricing?.cacheWriteInputPerMillion),
    outputPerMillion: text(pricing?.outputPerMillion),
  }
}

/** The prices a draft states, or the first problem: every price is required, in USD per million tokens, from 0 to
 * 1,000,000. */
export function parsePricingDraft(draft: PricingDraft): { pricing: ProviderPrices } | { error: string } {
  const pricing = {} as ProviderPrices
  for (const field of pricingFields) {
    const text = draft[field.key].trim()
    const value = text === '' ? Number.NaN : Number(text)
    if (!Number.isFinite(value)) return { error: `Enter the ${field.label.toLowerCase()} price.` }
    if (value < 0 || value > MAX_PRICE_PER_MILLION)
      return { error: `The ${field.label.toLowerCase()} price must be between 0 and ${MAX_PRICE_PER_MILLION.toLocaleString('en-US')}.` }
    pricing[field.key] = value
  }
  return { pricing }
}

// ---- Formatting ----

/** A token count in full under 10,000, compact above it (12.9K, 4.2M, 1.3B). */
export function formatTokens(value: number, locale?: string): string {
  if (Math.abs(value) < 10_000) return Math.round(value).toLocaleString(locale)
  return new Intl.NumberFormat(locale, { notation: 'compact', maximumFractionDigits: 1 }).format(value)
}

/** A count of anything in full ("1,284"). */
export const formatCount = (value: number, locale?: string): string => Math.round(value).toLocaleString(locale)

/** USD: cents under $1,000 ("$12.34"), whole dollars above, and "<$0.01" for a cost that rounds to nothing. */
export function formatUsd(value: number, locale?: string): string {
  if (value > 0 && value < 0.005) return `<${new Intl.NumberFormat(locale, { style: 'currency', currency: 'USD' }).format(0.01)}`
  const digits = Math.abs(value) >= 1000 ? 0 : 2
  return new Intl.NumberFormat(locale, { style: 'currency', currency: 'USD', minimumFractionDigits: digits, maximumFractionDigits: digits }).format(value)
}

/** A price per million tokens, with as many decimals as it was entered with (up to 4). */
export const formatPrice = (value: number, locale?: string): string =>
  new Intl.NumberFormat(locale, { style: 'currency', currency: 'USD', minimumFractionDigits: 2, maximumFractionDigits: 4 }).format(value)

/** Tokens per second: one decimal under 100, whole numbers above. */
export function formatRate(value: number, locale?: string): string {
  return value.toLocaleString(locale, { maximumFractionDigits: Math.abs(value) < 100 ? 1 : 0 })
}

/** A duration: milliseconds under a second, seconds under a minute, then minutes and seconds. */
export function formatDuration(ms: number, locale?: string): string {
  // Rounded before the unit is chosen, so a value just under a whole unit reads "1 s" or "2 min 0 s", never "1,000 ms" or "1 min 60 s".
  const milliseconds = Math.round(ms)
  if (milliseconds < 1000) return `${milliseconds.toLocaleString(locale)} ms`
  if (milliseconds < 59_950) return `${(milliseconds / 1000).toLocaleString(locale, { maximumFractionDigits: 1 })} s`
  const seconds = Math.round(milliseconds / 1000)
  return `${Math.floor(seconds / 60)} min ${seconds % 60} s`
}

export const formatShare = (share: number | null, locale?: string): string =>
  share === null ? '—' : share.toLocaleString(locale, { style: 'percent', maximumFractionDigits: share < 0.1 && share > 0 ? 1 : 0 })

/** How a range reads in time-axis labels: hours on short ranges, days on longer ones, months on the longest. */
export function axisDateFormat(spanMs: number, timeZone: string, locale?: string): Intl.DateTimeFormat {
  if (spanMs <= 2 * DAY_MS) return new Intl.DateTimeFormat(locale, { hour: 'numeric', minute: '2-digit', timeZone })
  if (spanMs <= 200 * DAY_MS) return new Intl.DateTimeFormat(locale, { month: 'short', day: 'numeric', timeZone })
  return new Intl.DateTimeFormat(locale, { month: 'short', year: 'numeric', timeZone })
}

/** How one bucket is named in a tooltip or table: its start, to the hour for hour buckets; weeks say so. */
export function bucketLabel(start: number, bucket: UsageBucket, timeZone: string, locale?: string): string {
  const date = new Date(start)
  if (bucket === 'hour') return new Intl.DateTimeFormat(locale, { dateStyle: 'medium', timeStyle: 'short', timeZone }).format(date)
  const day = new Intl.DateTimeFormat(locale, { dateStyle: 'medium', timeZone }).format(date)
  return bucket === 'week' ? `Week of ${day}` : day
}

/** Time-axis ticks inside [from, to] on whole local units (hours, days or month starts), at most `maxTicks` of them. */
export function timeTicks(from: number, to: number, maxTicks: number): number[] {
  const span = to - from
  if (!(span > 0) || maxTicks < 1) return []
  const candidates: { step: number; unit: 'hour' | 'day' | 'month' }[] = [
    ...[1, 2, 3, 6, 12].map((step) => ({ step, unit: 'hour' as const })),
    ...[1, 2, 7].map((step) => ({ step, unit: 'day' as const })),
    ...[1, 2, 3, 6, 12].map((step) => ({ step, unit: 'month' as const })),
  ]
  const approximate = { hour: HOUR_MS, day: DAY_MS, month: 30.4 * DAY_MS }
  const choice = candidates.find((candidate) => span / (approximate[candidate.unit] * candidate.step) <= maxTicks) ?? candidates.at(-1)!
  const start = new Date(from)
  let cursor = choice.unit === 'hour'
    ? new Date(start.getFullYear(), start.getMonth(), start.getDate(), start.getHours())
    : choice.unit === 'day'
      ? new Date(start.getFullYear(), start.getMonth(), start.getDate())
      : new Date(start.getFullYear(), start.getMonth(), 1)
  const next = (date: Date): Date => choice.unit === 'hour'
    ? new Date(date.getTime() + HOUR_MS)
    : choice.unit === 'day'
      ? new Date(date.getFullYear(), date.getMonth(), date.getDate() + 1)
      : new Date(date.getFullYear(), date.getMonth() + 1, 1)
  const aligned = (date: Date): boolean => choice.unit === 'hour'
    ? date.getHours() % choice.step === 0
    : choice.unit === 'day'
      ? choice.step === 7 ? date.getDay() === 1 : (date.getDate() - 1) % choice.step === 0
      : date.getMonth() % choice.step === 0
  const ticks: number[] = []
  // Bounded: at most a year of hours is never walked, since the unit grows with the span.
  for (let guard = 0; cursor.getTime() <= to && guard < 10_000; guard++, cursor = next(cursor)) {
    if (cursor.getTime() >= from && aligned(cursor)) ticks.push(cursor.getTime())
  }
  return ticks.length > maxTicks ? ticks.filter((_, index) => index % Math.ceil(ticks.length / maxTicks) === 0) : ticks
}
