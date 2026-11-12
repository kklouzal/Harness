import type { Message } from './appTypes.ts'

/**
 * Whether two decodes of a durable message render identically as a transcript
 * message: identity, role, content, timestamp and every attachment field. The
 * usage label (from runs) is compared separately by the caller.
 */
export function renderedMessageEqual(left: Message, right: Message): boolean {
  if (left === right) return true
  if (left.id !== right.id || left.role !== right.role || left.content !== right.content
      || left.createdAt !== right.createdAt) return false
  if (JSON.stringify(left.skills ?? []) !== JSON.stringify(right.skills ?? [])) return false
  const leftAttachments = left.attachments ?? [], rightAttachments = right.attachments ?? []
  if (leftAttachments.length !== rightAttachments.length) return false
  return leftAttachments.every((attachment, index) =>
    JSON.stringify(attachment) === JSON.stringify(rightAttachments[index]))
}
