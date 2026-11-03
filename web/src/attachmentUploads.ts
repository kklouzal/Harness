import type { Attachment } from './appTypes.ts'
import { decodeStagedAttachments } from './appState.ts'
import { ApiError } from './appApi.ts'
import { isRecord } from './jsonValues.ts'

export const MAX_UPLOAD_FILES = 6
export const MAX_UPLOAD_FILE_BYTES = 25 * 1024 * 1024
export const MAX_UPLOAD_BATCH_BYTES = 150 * 1024 * 1024
/** The largest deployment ceiling. Validates server responses, which can report files staged under
 * any selection; what may be uploaded now comes from the model catalog (mediaLimits.ts). */
const MAX_STAGED_FILE_BYTES = 256 * 1024 * 1024

/** Upload resource identity, scoped to the captured conversation. The supplied
 * URI is also the existing DELETE resource; metadata is read from its list. */
export function uploadedAttachmentId(location: string | null, conversationId: string): string | null {
  const match = location && /^\/api\/conversations\/([0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12})\/attachments\/([0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12})$/i.exec(location)
  return match && match[1]!.toLowerCase() === conversationId.toLowerCase() ? match[2]!.toLowerCase() : null
}

export function decodeUploadedAttachment(value: unknown, expectedId: string): Attachment {
  const attachment = decodeStagedAttachments([value])[0]
  if (!attachment || attachment.id !== expectedId || attachment.byteLength > MAX_STAGED_FILE_BYTES
      || !Number.isFinite(Date.parse(attachment.createdAt)))
    throw new Error('The uploaded file response did not identify the acknowledged attachment.')
  return attachment
}

export function decodeUploadInventory(value: unknown): Attachment[] {
  const attachments = decodeStagedAttachments(value)
  if (attachments.some(attachment => !/^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i.test(attachment.id)
      || attachment.byteLength > MAX_STAGED_FILE_BYTES || !Number.isFinite(Date.parse(attachment.createdAt))))
    throw new Error('The staged-file list contains invalid upload metadata.')
  return attachments
}

/** The server has proved the full publication identity/content, while resource
 * retirement still failed. Keep that 503 warning even after exact-row recovery. */
export function confirmedAttachmentPublicationId(error: unknown): string | null {
  if (!(error instanceof ApiError) || error.status !== 503 || !isRecord(error.details)) return null
  const details = error.details
  return details.publicationConfirmed === true && details.publicationUnconfirmed === false
    && typeof details.attachmentId === 'string'
    && /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i.test(details.attachmentId)
    && typeof details.workspacePath === 'string' && details.workspacePath.length > 0
    ? details.attachmentId.toLowerCase() : null
}

/** The refusal's text when nothing was stored: a file too large for the server or a proxy (413, with
 * code `file_too_large` or `media_over_ceiling` from the server), or no room in memory for it now
 * (`media_busy`). Null for any other failure. */
export function uploadDefiniteRefusal(error: unknown): string | null {
  return error instanceof ApiError && (error.status === 413 || error.code === 'media_busy') ? error.message : null
}

/** A diagnostic label, never an upload identity or a modified File name. */
export function uploadFileLabel(name: string): string {
  if (name.length <= 255) return name
  let end = 255
  const last = name.charCodeAt(end - 1)
  if (last >= 0xd800 && last <= 0xdbff) end--
  return name.slice(0, end) + '…'
}
