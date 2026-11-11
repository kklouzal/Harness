// What the composer may upload, from the provider model catalog (docs/api.md, Media limits for the
// composer). This is advice before upload. The server decides by the file's content, and the model's
// limit is checked again when it views the file, since the selection can change after staging.
import { compactByteCount } from './byteCount.ts'
import type { Attachment } from './appTypes.ts'
import { MAX_UPLOAD_BATCH_BYTES, MAX_UPLOAD_FILES, MAX_UPLOAD_FILE_BYTES } from './attachmentUploads.ts'
import type { CatalogMediaLimits, ModelMediaLimits, ProviderModelCatalog } from './providerSelection.ts'

export type ComposerMediaLimits = CatalogMediaLimits & { known: boolean }

/** While the catalog is not available the long-standing limits apply. They are never above what
 * the server accepts, and the refusal says the real limits are not known yet. */
export const UNKNOWN_MEDIA_LIMITS: ComposerMediaLimits = {
  ceilingBytes: MAX_UPLOAD_FILE_BYTES, fileBytes: MAX_UPLOAD_FILE_BYTES, maxFiles: MAX_UPLOAD_FILES, turnBytes: MAX_UPLOAD_BATCH_BYTES,
  mediaTypes: [], known: false,
}

export const composerMediaLimits = (catalog: ProviderModelCatalog | null): ComposerMediaLimits =>
  catalog?.media ? { ...catalog.media, known: true } : UNKNOWN_MEDIA_LIMITS

// The types a browser may report for one that `mediaTypes` names, and the type to assume when it
// reports none or only a generic one, as the server's own declared-type classification does.
const typeAliases: Record<string, string> = { 'audio/x-wav': 'audio/wav', 'audio/wave': 'audio/wav', 'audio/vnd.wave': 'audio/wav', 'image/jpg': 'image/jpeg' }
const extensionTypes: Record<string, string> = {
  png: 'image/png', jpg: 'image/jpeg', jpeg: 'image/jpeg', webp: 'image/webp',
  mp4: 'video/mp4', m4v: 'video/mp4', webm: 'video/webm', mkv: 'video/x-matroska', wav: 'audio/wav',
}

function fileMediaType(file: { name: string; type: string }): string | null {
  const declared = file.type.split(';', 1)[0]!.trim().toLowerCase()
  if (declared && declared !== 'application/octet-stream') return typeAliases[declared] ?? declared
  const dot = file.name.lastIndexOf('.')
  return dot >= 0 ? extensionTypes[file.name.slice(dot + 1).toLowerCase()] ?? null : null
}

export function isModelMedia(file: { name: string; type: string }, limits: Pick<ComposerMediaLimits, 'mediaTypes'>): boolean {
  const type = fileMediaType(file)
  return type !== null && limits.mediaTypes.includes(type)
}

const mib = (bytes: number): string => {
  const value = bytes / (1024 * 1024)
  return Number.isInteger(value) ? `${value} MiB` : compactByteCount(bytes)
}

/** Why this selection cannot be uploaded at all, or null. Above the selected model's limit is not
 * a refusal: such a file is compressed when the model views it, if the result is still usable. */
export function uploadRefusal(
  files: ReadonlyArray<{ name: string; type: string; size: number }>,
  staged: ReadonlyArray<{ byteLength: number }>,
  limits: ComposerMediaLimits,
  /** Files held by this conversation's queued messages. The server counts every file not yet sent with a message
   * against the same limit, so they take room until their message is sent. */
  queuedFiles = 0,
): string | null {
  if (staged.length + files.length > limits.maxFiles) return `A turn can include at most ${limits.maxFiles} files.`
  if (queuedFiles > 0 && queuedFiles + staged.length + files.length > limits.maxFiles) {
    const room = Math.max(0, limits.maxFiles - queuedFiles - staged.length)
    return `Queued messages hold ${queuedFiles} file${queuedFiles === 1 ? '' : 's'} that count toward the ${limits.maxFiles}-file limit until they are sent, so ${
      room === 0 ? 'no more files fit' : `only ${room} more file${room === 1 ? ' fits' : 's fit'}`} now. Attach the rest after the queued messages are sent.`
  }
  for (const file of files) {
    if (!limits.known) {
      if (file.size > limits.fileBytes) return `Each file must be no larger than ${mib(limits.fileBytes)} until the selected model’s limits have loaded.`
    } else if (isModelMedia(file, limits)) {
      if (file.size > limits.ceilingBytes) return `${file.name} is larger than the ${mib(limits.ceilingBytes)} limit for images, video and WAV audio.`
    } else if (file.size > limits.fileBytes) {
      return `${file.name} is larger than ${mib(limits.fileBytes)}. Only images, video and WAV audio that a model can view may be larger.`
    }
  }
  const total = staged.reduce((sum, row) => sum + row.byteLength, 0) + files.reduce((sum, file) => sum + file.size, 0)
  if (total > limits.turnBytes) return `Files in one turn can total at most ${mib(limits.turnBytes)}.`
  return null
}

export const composerLimitsText = (limits: ComposerMediaLimits): string => limits.known && limits.ceilingBytes !== limits.fileBytes
  ? `Up to ${limits.maxFiles} files, ${mib(limits.turnBytes)} total: ${mib(limits.ceilingBytes)} each for images, video and WAV audio, ${mib(limits.fileBytes)} for anything else.`
  : `Up to ${limits.maxFiles} files, ${mib(limits.fileBytes)} each, ${mib(limits.turnBytes)} total.`

const modalities = [
  { prefix: 'image/', noun: 'images', modality: 'image', limit: 'imageBytes' },
  { prefix: 'video/', noun: 'video', modality: 'video', limit: 'videoBytes' },
  { prefix: 'audio/', noun: 'audio', modality: 'audio', limit: 'audioBytes' },
] as const

/** What happens if the selected model views this staged file, or null when nothing notable. Only
 * types in `mediaTypes` ever reach a model as media; compression does not apply to anything else. */
export function stagedMediaNotice(
  attachment: Pick<Attachment, 'fileName' | 'mediaType' | 'byteLength'>,
  model: { mediaLimits: ModelMediaLimits | null; inputModalities: string[] | null } | null,
  limits: Pick<ComposerMediaLimits, 'mediaTypes'>,
): string | null {
  if (!model || !attachment.mediaType || !limits.mediaTypes.includes(attachment.mediaType)) return null
  const modality = modalities.find((item) => attachment.mediaType!.startsWith(item.prefix))
  if (!modality) return null
  if (model.inputModalities && !model.inputModalities.includes(modality.modality))
    return `${attachment.fileName}: this model cannot view ${modality.noun}. It stays available as a file.`
  const limit = model.mediaLimits?.[modality.limit]
  if (limit === undefined) return null
  // The limit can be more than a request carries: the 25 MiB default has a smaller encoded allowance.
  const sendable = model.mediaLimits!.sendableBytes
  if (attachment.byteLength <= limit && attachment.byteLength > sendable)
    return `${attachment.fileName} is within this model’s limit, but one request carries about ${mib(sendable)} of it. It will be compressed when the model views it, if the result is still usable; otherwise that view fails. The original stays as it is.`
  if (attachment.byteLength <= limit) return null
  return `${attachment.fileName} is over this model’s ${mib(limit)} limit for ${modality.noun}. It will be compressed when the model views it, if the result is still usable; otherwise that view fails. The original stays as it is.`
}
