import type { MaintenanceFailure } from './appTypes.ts'
import { isRecord, isUuid } from './jsonValues.ts'
import { compareTimestamps } from './timestampOrder.ts'

const text = (value: unknown, maximum: number): value is string =>
  typeof value === 'string' && value.length > 0 && value.length <= maximum
const timestamp = (value: unknown): value is string =>
  typeof value === 'string' && Number.isFinite(Date.parse(value))

export function isMaintenanceFailures(value: unknown): value is MaintenanceFailure[] {
  if (!Array.isArray(value) || value.length > 2) return false
  const keys = new Set<string>()
  for (const row of value) {
    if (!isRecord(row) || !text(row.executionScopeId, 128) ||
        ('failureId' in row && !isUuid(row.failureId)) ||
        !['conversation', 'toolPair'].includes(row.kind as string) ||
        !['failed', 'resolved'].includes(row.state as string) ||
        !['measurement', 'preparation', 'summarization', 'persistence'].includes(row.phase as string) ||
        !(row.providerId === null || text(row.providerId, 128)) ||
        !(row.providerName === null || text(row.providerName, 500)) ||
        !(row.providerModel === null || text(row.providerModel, 500)) ||
        !text(row.diagnostic, 2048) || !timestamp(row.firstFailedAt) || !timestamp(row.lastFailedAt) ||
        compareTimestamps(row.lastFailedAt, row.firstFailedAt) < 0 ||
        typeof row.failureCount !== 'number' || !Number.isSafeInteger(row.failureCount) || row.failureCount < 1 ||
        !(row.resolvedAt === null || timestamp(row.resolvedAt)) ||
        (row.state === 'failed' ? row.resolvedAt !== null : row.resolvedAt === null || compareTimestamps(row.resolvedAt as string, row.lastFailedAt) < 0))
      return false
    const key = `${row.executionScopeId}:${row.kind}`
    if (keys.has(key)) return false
    keys.add(key)
  }
  return true
}

export function maintenanceDismissPath(conversationId: string, failure: MaintenanceFailure): string {
  const path = `/api/conversations/${encodeURIComponent(conversationId)}/maintenance-failures/${encodeURIComponent(failure.executionScopeId)}/${failure.kind}`
  return failure.failureId === undefined ? path : `${path}?expectedFailureId=${encodeURIComponent(failure.failureId)}`
}
