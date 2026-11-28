import { isRecord } from './jsonValues.ts'
export type ProviderMetrics = {
  inputTokens: number | null
  cachedInputTokens: number | null
  outputTokens: number | null
  timeToFirstTokenMilliseconds: number | null
  queueTimeMilliseconds: number | null
  inputProcessingMilliseconds: number | null
  generationMilliseconds: number | null
  meanInterTokenLatencyMilliseconds: number | null
  inputTokensPerSecond: number | null
  outputTokensPerSecond: number | null
  overallOutputTokensPerSecond: number | null
  clientTimeToFirstTokenMilliseconds?: number | null
  derivedInputTokensPerSecond?: number | null
  derivedOutputTokensPerSecond?: number | null
  inputPreparationMilliseconds?: number | null
}

export type ProviderProgress = {
  conversationId: string
  runId: string
  sequence: number
  reset: false
  phase: 'input_processing'
  totalInputTokens: number
  cachedInputTokens: number
  processedInputTokens: number
  elapsedMilliseconds: number
}

type ProviderProgressReset = {
  conversationId: string
  runId: string
  sequence: number
  reset: true
}

type ProviderProgressEvent = ProviderProgress | ProviderProgressReset

const metricKeys: readonly (keyof ProviderMetrics)[] = [
  'inputTokens',
  'cachedInputTokens',
  'outputTokens',
  'timeToFirstTokenMilliseconds',
  'queueTimeMilliseconds',
  'inputProcessingMilliseconds',
  'generationMilliseconds',
  'meanInterTokenLatencyMilliseconds',
  'inputTokensPerSecond',
  'outputTokensPerSecond',
  'overallOutputTokensPerSecond',
]

const optionalMetricKeys: readonly (keyof ProviderMetrics)[] = [
  'clientTimeToFirstTokenMilliseconds',
  'derivedInputTokensPerSecond',
  'derivedOutputTokensPerSecond',
  'inputPreparationMilliseconds',
]

const isNullableNonnegativeInteger = (value: unknown): value is number | null =>
  value === null || (typeof value === 'number' && Number.isSafeInteger(value) && value >= 0)
const isNullableNonnegativeNumber = (value: unknown): value is number | null =>
  value === null || (typeof value === 'number' && Number.isFinite(value) && value >= 0)

export function isProviderMetrics(value: unknown): value is ProviderMetrics {
  if (!isRecord(value) || !metricKeys.every((key) => key in value)) return false
  if (!isNullableNonnegativeInteger(value.inputTokens) ||
      !isNullableNonnegativeInteger(value.cachedInputTokens) ||
      !isNullableNonnegativeInteger(value.outputTokens) ||
      !metricKeys.slice(3).every((key) => isNullableNonnegativeNumber(value[key])) ||
      optionalMetricKeys.some((key) => key in value && !isNullableNonnegativeNumber(value[key])) ||
      (metricKeys.every((key) => value[key] === null) &&
        optionalMetricKeys.every((key) => value[key] == null))) return false
  if (value.cachedInputTokens !== null &&
      (typeof value.inputTokens !== 'number' || value.cachedInputTokens > value.inputTokens)) return false
  if (value.derivedInputTokensPerSecond != null &&
      (typeof value.inputTokens !== 'number' || typeof value.cachedInputTokens !== 'number' ||
        typeof value.inputProcessingMilliseconds !== 'number' || value.inputProcessingMilliseconds <= 0 ||
        value.derivedInputTokensPerSecond !==
          (value.inputTokens - value.cachedInputTokens) * 1000 / value.inputProcessingMilliseconds)) return false
  return value.derivedOutputTokensPerSecond == null ||
    (typeof value.outputTokens === 'number' && typeof value.generationMilliseconds === 'number' &&
      value.generationMilliseconds > 0 &&
      value.derivedOutputTokensPerSecond === value.outputTokens * 1000 / value.generationMilliseconds)
}

export function isProviderProgress(
  value: unknown,
  conversationId: string,
): value is ProviderProgressEvent {
  const sequence = isRecord(value) && typeof value.sequence === 'number'
    ? value.sequence
    : Number.NaN
  if (!isRecord(value) || value.conversationId !== conversationId ||
      typeof value.runId !== 'string' || value.runId.length === 0 ||
      !Number.isSafeInteger(sequence) || sequence < 0 ||
      typeof value.reset !== 'boolean') return false
  if (value.reset) return true
  return sequence > 0 &&
    value.phase === 'input_processing' &&
    Number.isSafeInteger(value.totalInputTokens) && (value.totalInputTokens as number) >= 0 &&
    Number.isSafeInteger(value.cachedInputTokens) && (value.cachedInputTokens as number) >= 0 &&
    Number.isSafeInteger(value.processedInputTokens) && (value.processedInputTokens as number) >= 0 &&
    (value.cachedInputTokens as number) <= (value.processedInputTokens as number) &&
    (value.processedInputTokens as number) <= (value.totalInputTokens as number) &&
    typeof value.elapsedMilliseconds === 'number' && Number.isFinite(value.elapsedMilliseconds) &&
    value.elapsedMilliseconds >= 0
}

function duration(milliseconds: number): string {
  if (milliseconds < 1000) return `${Math.round(milliseconds).toLocaleString()} ms`
  return `${(milliseconds / 1000).toLocaleString(undefined, { maximumFractionDigits: 1 })} s`
}

export function tokensPerSecondLabel(tokensPerSecond: number): string {
  return `${tokensPerSecond.toLocaleString(undefined, { maximumFractionDigits: 1 })} tok/s`
}

export function providerProgressLabel(progress: ProviderProgress): string {
  const parts = [
    `Processing input · ${progress.processedInputTokens.toLocaleString()} / ${progress.totalInputTokens.toLocaleString()} tokens`,
  ]
  if (progress.cachedInputTokens > 0)
    parts.push(`${progress.cachedInputTokens.toLocaleString()} cached`)
  if (progress.elapsedMilliseconds > 0) parts.push(duration(progress.elapsedMilliseconds))
  return parts.join(' · ')
}

/** The latest provider call's counts on the first line and its timings and rates on the second; empty when it has none. */
export function providerMetricsLabel(metrics: ProviderMetrics): string {
  const counts: string[] = []
  if (metrics.inputTokens !== null)
    counts.push(`input ${metrics.inputTokens.toLocaleString()} tokens`)
  if (metrics.cachedInputTokens !== null)
    counts.push(`cached ${metrics.cachedInputTokens.toLocaleString()} tokens`)
  if (metrics.outputTokens !== null)
    counts.push(`output ${metrics.outputTokens.toLocaleString()} tokens`)
  const parts: string[] = []
  if (metrics.timeToFirstTokenMilliseconds !== null)
    parts.push(`TTFT ${duration(metrics.timeToFirstTokenMilliseconds)}`)
  if (metrics.clientTimeToFirstTokenMilliseconds != null)
    parts.push(`observed TTFT ${duration(metrics.clientTimeToFirstTokenMilliseconds)}`)
  if (metrics.inputPreparationMilliseconds != null)
    parts.push(`preparation ${duration(metrics.inputPreparationMilliseconds)}`)
  if (metrics.queueTimeMilliseconds !== null)
    parts.push(`queue ${duration(metrics.queueTimeMilliseconds)}`)
  if (metrics.inputProcessingMilliseconds !== null)
    parts.push(`input ${duration(metrics.inputProcessingMilliseconds)}`)
  if (metrics.generationMilliseconds !== null)
    parts.push(`generation ${duration(metrics.generationMilliseconds)}`)
  if (metrics.meanInterTokenLatencyMilliseconds !== null)
    parts.push(`mean ITL ${duration(metrics.meanInterTokenLatencyMilliseconds)}`)
  if (metrics.inputTokensPerSecond !== null)
    parts.push(`input ${tokensPerSecondLabel(metrics.inputTokensPerSecond)}`)
  if (metrics.outputTokensPerSecond !== null)
    parts.push(`output ${tokensPerSecondLabel(metrics.outputTokensPerSecond)}`)
  if (metrics.overallOutputTokensPerSecond !== null)
    parts.push(`overall ${tokensPerSecondLabel(metrics.overallOutputTokensPerSecond)}`)
  if (metrics.derivedInputTokensPerSecond != null)
    parts.push(`input phase average ${tokensPerSecondLabel(metrics.derivedInputTokensPerSecond)}`)
  if (metrics.derivedOutputTokensPerSecond != null)
    parts.push(`output phase average ${tokensPerSecondLabel(metrics.derivedOutputTokensPerSecond)}`)
  return [counts, parts].filter((line) => line.length > 0).map((line) => line.join(' · ')).join('\n')
}

/**
 * The live tail's "Assistant working" text while a run is active and nothing more specific is shown (no streamed
 * text, started tool call, executing tool or pending compaction); goal analysis shows even then. Null hides it.
 */
export function providerActivityText(activity: {
  activeRun: { id: string; status: 'queued' | 'running' | 'succeeded' | 'failed' | 'cancelled' } | null
  goalAnalysisActive: boolean
  otherActivityVisible: boolean
  providerProgress: ProviderProgress | null
}): string | null {
  const { activeRun, goalAnalysisActive, otherActivityVisible, providerProgress } = activity
  if (!activeRun || (!goalAnalysisActive && otherActivityVisible)) return null
  if (activeRun.status === 'queued') return 'Waiting to start…'
  if (goalAnalysisActive) return 'Processing goal ledger…'
  return providerProgress?.runId === activeRun.id ? providerProgressLabel(providerProgress) : 'Waiting for provider output…'
}
