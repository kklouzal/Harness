import { utf8ByteLength, type ContentRowDecoder } from './contentLoader.ts'

/** A tool row's output, carried inline or read on demand. */
export type ToolOutput = { stdout: string; stderr: string }

/** Either shape of a listed tool row's output (see ToolExecution in appTypes.ts). */
type ToolOutputFields = {
  stdout?: string | undefined
  stderr?: string | undefined
  stdoutBytes?: number | undefined
  stderrBytes?: number | undefined
}

/** Stored tool output is at most 64 KiB per stream (tool_executions_stdout/stderr_check). */
export const MAX_TOOL_OUTPUT_BYTES = 65_536

/** The tool-output read path for `ids` (comma-separated UUIDs; no escaping needed). */
export const toolOutputPath = (conversationId: string, ids: readonly string[]) =>
  `/api/conversations/${encodeURIComponent(conversationId)}/tool-executions/output?ids=${ids.map(encodeURIComponent).join(',')}`

/** `{ id, stdout, stderr }`. */
export const decodeToolOutputRow: ContentRowDecoder<ToolOutput> = (row) =>
  typeof row.id === 'string' && typeof row.stdout === 'string' && typeof row.stderr === 'string'
    ? { id: row.id, value: { stdout: row.stdout, stderr: row.stderr } }
    : null

/**
 * UTF-8 sizes of a row's output in either shape: the server's octet lengths when listed
 * without output, otherwise measured from the text (inline output is small: only
 * non-succeeded and recently completed rows carry it). Equal for a row and its listed form.
 */
export function toolOutputBytes(tool: ToolOutputFields): { stdoutBytes: number; stderrBytes: number } {
  return tool.stdout === undefined
    ? { stdoutBytes: tool.stdoutBytes ?? 0, stderrBytes: tool.stderrBytes ?? 0 }
    : { stdoutBytes: utf8ByteLength(tool.stdout), stderrBytes: utf8ByteLength(tool.stderr ?? '') }
}

/**
 * `update` with the known output of `known` when the update was read without output and
 * describes the same output: same status and equal UTF-8 sizes (a succeeded row's output
 * does not change, so this only guards against a rewrite such as the legacy-output
 * migration). Otherwise `update` as is, and its output is read on demand.
 */
export function withKnownToolOutput<T extends ToolOutputFields & { status: string }>(known: T | undefined, update: T): T {
  if (update.stdout !== undefined || known?.stdout === undefined || known.status !== update.status) return update
  const sizes = toolOutputBytes(known)
  if (sizes.stdoutBytes !== update.stdoutBytes || sizes.stderrBytes !== update.stderrBytes) return update
  return { ...update, stdout: known.stdout, stderr: known.stderr ?? '', stdoutBytes: undefined, stderrBytes: undefined }
}
