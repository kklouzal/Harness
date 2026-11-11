import { isRecord } from './jsonValues.ts'

// The agent editor's read-only view of the workspace-root instruction files (GET /api/agents/{id}/instruction-files):
// the file a run of an ordinary conversation is given now and the one a subagent member is given, read by the server
// exactly as a run reads them.
export type InstructionFile = {
  name: string
  conversations: boolean
  members: boolean
  /** The delivered text; null when `problem` says why the file is not delivered. */
  content: string | null
  problem: string | null
  sizeBytes: number | null
  omittedBytes: number | null
  modifiedAt: string | null
}
export type InstructionFilesView = { available: boolean; workspacePath: string; deliveryLimitBytes: number; files: InstructionFile[] }

export const instructionFilesPath = (agentId: string) => `/api/agents/${encodeURIComponent(agentId)}/instruction-files`

const names = new Set(['AGENTS.md', 'CLAUDE.md', 'SUBAGENTS.md'])
const invalid = () => new Error('The instruction files came back in a form this page does not understand. Reload the page.')
const count = (value: unknown): value is number => typeof value === 'number' && Number.isSafeInteger(value) && value >= 0

export function decodeInstructionFiles(value: unknown): InstructionFilesView {
  if (!isRecord(value) || typeof value.available !== 'boolean' || typeof value.workspacePath !== 'string' ||
      !value.workspacePath.startsWith('/') || value.workspacePath.length > 512 || !count(value.deliveryLimitBytes) ||
      value.deliveryLimitBytes === 0 || !Array.isArray(value.files) || value.files.length > 2 ||
      !value.available && value.files.length > 0) throw invalid()
  const limit = value.deliveryLimitBytes
  const files = value.files.map((item): InstructionFile => {
    if (!isRecord(item) || typeof item.name !== 'string' || !names.has(item.name) || typeof item.conversations !== 'boolean' ||
        typeof item.members !== 'boolean' || !item.conversations && !item.members ||
        item.name === 'SUBAGENTS.md' && item.conversations) throw invalid()
    const base = { name: item.name, conversations: item.conversations, members: item.members }
    if (typeof item.problem === 'string') {
      if (!item.problem || item.problem.length > 512 || item.content != null) throw invalid()
      return { ...base, content: null, problem: item.problem, sizeBytes: null, omittedBytes: null, modifiedAt: null }
    }
    // A UTF-16 length never exceeds the UTF-8 byte count, so the delivery bound also bounds the text here.
    if (item.problem != null || typeof item.content !== 'string' || item.content.length > limit || !count(item.sizeBytes) ||
        !count(item.omittedBytes) || item.omittedBytes > item.sizeBytes ||
        !(item.modifiedAt == null || typeof item.modifiedAt === 'string' && Number.isFinite(Date.parse(item.modifiedAt)))) throw invalid()
    return { ...base, content: item.content, problem: null, sizeBytes: item.sizeBytes, omittedBytes: item.omittedBytes,
      modifiedAt: item.modifiedAt ?? null }
  })
  const [first, second] = files
  if (first && second && (first.name === second.name || first.members || second.conversations)) throw invalid()
  return { available: value.available, workspacePath: value.workspacePath, deliveryLimitBytes: limit, files }
}

/** Who is given the file. */
export const instructionAudience = (file: InstructionFile): string =>
  file.conversations && file.members ? 'Conversations and subagent members'
    : file.conversations ? 'Conversations (subagent members get SUBAGENTS.md instead)'
      : 'Subagent members only'

const bytes = (value: number) => `${value.toLocaleString('en-US')} ${value === 1 ? 'byte' : 'bytes'}`

/** The file's size and how much of it a run is given. Empty for a file that is not delivered. */
export function instructionSizeText(file: InstructionFile): string {
  if (file.sizeBytes === null || file.omittedBytes === null) return ''
  if (file.sizeBytes === 0) return 'Empty file'
  return file.omittedBytes === 0
    ? `${bytes(file.sizeBytes)}, delivered whole`
    : `${bytes(file.sizeBytes)}: the first ${bytes(file.sizeBytes - file.omittedBytes)} are delivered; the agent is told ${bytes(file.omittedBytes)} were left out and can read them with file_read`
}
