import type { ProviderRuntime } from './appTypes.ts'
import { formatDateTime } from './dateTime.ts'

type ShellHealth = 'checking' | 'ready' | 'unavailable'

export function compactModelName(model: string | null | undefined): string {
  if (!model) return 'checking'
  const parts = model.split(/[\\/]/).filter(Boolean)
  return parts.at(-1) ?? model
}

/** Health is re-read while the page is visible: soon while either part is unavailable or unchecked
 * (a restarted server or database recovers without a reload), rarely once both are ready. */
export const HEALTH_RETRY_MS = 10_000
export const HEALTH_READY_MS = 60_000
export const healthPollDelay = (api: ShellHealth, database: ShellHealth): number =>
  api === 'ready' && database === 'ready' ? HEALTH_READY_MS : HEALTH_RETRY_MS

/** `GET /api/health/live` and `/api/health/ready` (Program.cs): anything else, or a failed read, is unavailable. */
export const liveHealth = (value: unknown): ShellHealth =>
  typeof value === 'object' && value !== null && (value as { status?: unknown }).status === 'live' ? 'ready' : 'unavailable'
export const readyHealth = (value: unknown): ShellHealth => typeof value === 'object' && value !== null
  && (value as { status?: unknown }).status === 'ready' && (value as { database?: unknown }).database === 'ready' ? 'ready' : 'unavailable'

export function shellHealthLabel(api: ShellHealth, database: ShellHealth): string {
  if (api === 'unavailable' || database === 'unavailable') return 'System issue'
  if (api === 'checking' || database === 'checking') return 'Checking system'
  return 'System ready'
}

type RuntimeRow = { label: string; value: string }

const runtimeAbsence: Record<Exclude<ProviderRuntime['status'], 'available'>, string> = {
  unsupported: 'not reported by this server',
  unavailable: 'statistics unavailable',
  invalid: 'statistics rejected',
}

/** System-status rows for TensorFold's live server view (advisory; not the agent's status). */
export function providerRuntimeRows(
  runtime: ProviderRuntime,
  formatMoment: (iso: string) => string = formatDateTime,
): RuntimeRow[] {
  if (runtime.status !== 'available') return [{ label: 'Provider server', value: runtimeAbsence[runtime.status] }]
  const server = [runtime.serverVersion ?? 'version unknown', runtime.backend]
  if (runtime.startedAt) server.push(`started ${formatMoment(runtime.startedAt)}`)
  const rows: RuntimeRow[] = [{ label: 'Provider server', value: server.filter(Boolean).join(' · ') }]
  const load: string[] = []
  if (runtime.requestsRunning !== null)
    load.push(runtime.lanes === null ? `${runtime.requestsRunning} running`
      : `${runtime.requestsRunning}/${runtime.lanes} lanes busy`)
  if (runtime.requestsWaiting !== null) load.push(`${runtime.requestsWaiting} waiting`)
  if (runtime.heldForMemory) load.push('held for memory')
  load.push(`as of ${formatMoment(runtime.observedAt)}`)
  rows.push({ label: 'Provider load', value: load.join(' · ') })
  const memory: string[] = []
  if (runtime.kvUsageRatio !== null) memory.push(`${Math.round(runtime.kvUsageRatio * 100)}% used`)
  if (runtime.kvFreeTokensEstimate !== null) memory.push(`~${runtime.kvFreeTokensEstimate.toLocaleString()} tokens free`)
  if (memory.length > 0) rows.push({ label: 'KV memory', value: memory.join(' · ') })
  const cache: string[] = []
  if (runtime.prefixCacheEntries !== null)
    cache.push(runtime.prefixCacheCapacity === null ? `${runtime.prefixCacheEntries} entries`
      : `${runtime.prefixCacheEntries} / ${runtime.prefixCacheCapacity} entries`)
  if (runtime.prefixCacheTokens !== null) cache.push(`${runtime.prefixCacheTokens.toLocaleString()} tokens`)
  if (cache.length > 0) rows.push({ label: 'Prefix cache', value: cache.join(' · ') })
  const loadKnown = runtime.requestsInFlight !== null || runtime.requestsRunning !== null
    || runtime.requestsWaiting !== null || runtime.heldForMemory !== null
  rows.push({
    label: 'Background work',
    value: runtime.backgroundDeferral !== null ? `deferred · ${runtime.backgroundDeferral}`
      : loadKnown ? 'admitted' : 'not load-gated',
  })
  return rows
}
