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

/** The latest provider call's counts, timings and rates in that order; empty when it has none. */
export function providerMetricsLabel(metrics: ProviderMetrics): string {
  const counts: string[] = []
  if (metrics.inputTokens !== null)
    counts.push(`input ${metrics.inputTokens.toLocaleString()} tokens`)
  if (metrics.cachedInputTokens !== null)
    counts.push(`cached ${metrics.cachedInputTokens.toLocaleString()} tokens`)
  if (metrics.outputTokens !== null)
    counts.push(`output ${metrics.outputTokens.toLocaleString()} tokens`)
  const timings: string[] = []
  // Observed from request dispatch to the first meaningful output; the provider's own TTFT is not shown.
  if (metrics.clientTimeToFirstTokenMilliseconds != null)
    timings.push(`TTFT ${duration(metrics.clientTimeToFirstTokenMilliseconds)}`)
  if (metrics.inputPreparationMilliseconds != null)
    timings.push(`preparation ${duration(metrics.inputPreparationMilliseconds)}`)
  if (metrics.queueTimeMilliseconds !== null)
    timings.push(`queue ${duration(metrics.queueTimeMilliseconds)}`)
  if (metrics.inputProcessingMilliseconds !== null)
    timings.push(`input ${duration(metrics.inputProcessingMilliseconds)}`)
  if (metrics.generationMilliseconds !== null)
    timings.push(`generation ${duration(metrics.generationMilliseconds)}`)
  if (metrics.meanInterTokenLatencyMilliseconds !== null)
    timings.push(`mean ITL ${duration(metrics.meanInterTokenLatencyMilliseconds)}`)
  const rates: string[] = []
  if (metrics.inputTokensPerSecond !== null)
    rates.push(`input ${tokensPerSecondLabel(metrics.inputTokensPerSecond)}`)
  if (metrics.outputTokensPerSecond !== null)
    rates.push(`output ${tokensPerSecondLabel(metrics.outputTokensPerSecond)}`)
  if (metrics.overallOutputTokensPerSecond !== null)
    rates.push(`overall ${tokensPerSecondLabel(metrics.overallOutputTokensPerSecond)}`)
  if (metrics.derivedInputTokensPerSecond != null)
    rates.push(`input phase average ${tokensPerSecondLabel(metrics.derivedInputTokensPerSecond)}`)
  if (metrics.derivedOutputTokensPerSecond != null)
    rates.push(`output phase average ${tokensPerSecondLabel(metrics.derivedOutputTokensPerSecond)}`)
  return [...counts, ...timings, ...rates].join(' · ')
}

/** What the working agent is doing, as far as the page knows it: the figure's scenes (workingFigure.ts). */
export type WorkingScene = 'waiting' | 'reading' | 'thinking' | 'writing' | 'tool' | 'team'

/**
 * What the live tail's box beside "Assistant working…" says and which scene its figure plays. Null hides the box: nothing is at
 * work, or something in the transcript says it with motion of its own (the answer being written, a compaction, the provider's wait).
 */
export function workingActivity(activity: {
  activeRun: { id: string; status: 'queued' | 'running' | 'succeeded' | 'failed' | 'cancelled' } | null
  shownElsewhere: boolean
  thinking: boolean
  /** Tool calls the provider is still writing, and those at work. */
  callsWritten: number
  toolsRunning: number
  /** Nothing runs here, but subagents do, and their reports will resume it. */
  waitsForSubagents: boolean
  providerProgress: ProviderProgress | null
}): { scene: WorkingScene; text: string } | null {
  const { activeRun, shownElsewhere, thinking, callsWritten, toolsRunning, waitsForSubagents, providerProgress } = activity
  if (shownElsewhere) return null
  if (!activeRun) return waitsForSubagents ? { scene: 'team', text: 'Goes on when they report' } : null
  if (activeRun.status === 'queued') return { scene: 'waiting', text: 'Waiting to start…' }
  if (callsWritten > 0) return { scene: 'writing', text: callsWritten === 1 ? 'Writing a tool call…' : `Writing ${callsWritten} tool calls…` }
  if (toolsRunning > 0) return { scene: 'tool', text: toolsRunning === 1 ? 'Running a tool…' : `Running ${toolsRunning} tools…` }
  if (thinking) return { scene: 'thinking', text: 'Thinking…' }
  return providerProgress?.runId === activeRun.id ? { scene: 'reading', text: providerProgressLabel(providerProgress) }
    : { scene: 'waiting', text: 'Waiting for provider output…' }
}
