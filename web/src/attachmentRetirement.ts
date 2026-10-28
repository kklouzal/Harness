import { ApiError } from './appApi.ts'
import { isRecord } from './jsonValues.ts'

const cleanupCodes = new Set(['copy_changed', 'copy_not_regular', 'workspace_unavailable',
  'cleanup_unavailable', 'active_attachment', 'capture_unconfirmed', 'copies_present'])

/** A 503 can certify canonical retirement without certifying physical deletion.
 * Unknown/malformed/different-ID receipts never remove a still-staged UI item.
 */
export function stagedAttachmentRetirementConfirmed(error: unknown, attachmentId: string): boolean {
  if (!(error instanceof ApiError) || error.status !== 503 || !isRecord(error.details)) return false
  const value = error.details
  if (!Object.hasOwn(value, 'attachmentId') || value.attachmentId !== attachmentId
      || !Object.hasOwn(value, 'stagedRetired') || value.stagedRetired !== true
      || !Object.hasOwn(value, 'cleanupPending') || value.cleanupPending !== true) return false
  if (Object.hasOwn(value, 'retirementUnconfirmed')) return value.retirementUnconfirmed === false
  return Object.hasOwn(value, 'errorCode') && typeof value.errorCode === 'string' && cleanupCodes.has(value.errorCode)
}
