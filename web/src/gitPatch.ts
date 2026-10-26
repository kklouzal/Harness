import { parseUnifiedHunks, type FileDiff } from './fileToolDiff.ts'

/** How one file changed between the two trees of a patch. */
export type PatchFileStatus = 'added' | 'deleted' | 'modified' | 'renamed' | 'copied' | 'mode'

/** One file section of a git patch, ready for FileDiffView. */
export type PatchFile = {
  /** The new path, or the old one for a deletion. */
  path: string
  /** The old path when it differs (renames and copies). */
  oldPath: string | null
  status: PatchFileStatus
  binary: boolean
  diff: FileDiff
}

export type ParsedPatch = {
  files: PatchFile[]
  /** File names the `--stat` header lists, in order (complete even when the patch text was cut). */
  statPaths: StatPath[]
}

/** One `--stat` row. `path` is null when git shortened the name ("…/name") or reported a brace rename. */
export type StatPath = { label: string; path: string | null }

/**
 * Splits the bounded output of `git diff-tree -r --find-renames --stat -p` (CodingEndpoints'
 * diff routes) into files. Paths are git's C-quoted form decoded to UTF-8. When `truncated`,
 * the last section was cut by the server's byte bound and is marked truncated; files after it
 * are absent from `files` but still named by the stat header.
 */
export function parseGitPatch(text: string, truncated: boolean): ParsedPatch {
  const rows = text.split('\n')
  if (rows.at(-1) === '') rows.pop()
  const statPaths: StatPath[] = []
  let index = 0
  // The --stat block: " name | 3 ++-" rows, then a summary row and a blank line.
  for (; index < rows.length && !rows[index]!.startsWith('diff --git '); index++) {
    const row = rows[index]!
    const bar = row.lastIndexOf(' | ')
    if (bar > 0) {
      const label = row.slice(0, bar).trim()
      statPaths.push({ label, path: statPath(label) })
    }
  }
  const files: PatchFile[] = []
  while (index < rows.length) {
    const header = rows[index]!
    let end = index + 1
    while (end < rows.length && !rows[end]!.startsWith('diff --git ')) end++
    files.push(parseSection(header, rows.slice(index + 1, end)))
    index = end
  }
  if (truncated && files.length > 0) {
    const last = files.at(-1)!
    files[files.length - 1] = { ...last, diff: { ...last.diff, truncated: true } }
  }
  return { files, statPaths }
}

function parseSection(header: string, body: string[]): PatchFile {
  const names = splitHeaderPaths(header.slice('diff --git '.length))
  let oldPath = names?.[0] ?? null
  let newPath = names?.[1] ?? null
  let status: PatchFileStatus = 'modified'
  let binary = false
  let hunkStart = body.length
  for (let row = 0; row < body.length; row++) {
    const line = body[row]!
    if (line.startsWith('@@')) { hunkStart = row; break }
    if (line.startsWith('new file mode')) status = 'added'
    else if (line.startsWith('deleted file mode')) status = 'deleted'
    else if (line.startsWith('rename from ')) { status = 'renamed'; oldPath = unquote(line.slice('rename from '.length)) }
    else if (line.startsWith('rename to ')) newPath = unquote(line.slice('rename to '.length))
    else if (line.startsWith('copy from ')) { status = 'copied'; oldPath = unquote(line.slice('copy from '.length)) }
    else if (line.startsWith('copy to ')) newPath = unquote(line.slice('copy to '.length))
    else if (line.startsWith('old mode ') && status === 'modified') status = 'mode'
    else if (line.startsWith('Binary files ') || line === 'GIT binary patch') binary = true
    else if (line.startsWith('--- ') && line !== '--- /dev/null') oldPath = stripPrefix(unquote(trimTab(line.slice(4))), 'a/')
    else if (line.startsWith('+++ ') && line !== '+++ /dev/null') newPath = stripPrefix(unquote(trimTab(line.slice(4))), 'b/')
  }
  if (status === 'mode' && hunkStart < body.length) status = 'modified'
  const lines = parseUnifiedHunks(body.slice(hunkStart).join('\n'))
  const added = lines.filter(line => line.kind === 'add').length
  const removed = lines.filter(line => line.kind === 'remove').length
  const path = status === 'deleted' ? oldPath ?? newPath ?? header : newPath ?? oldPath ?? header
  return {
    path,
    oldPath: (status === 'renamed' || status === 'copied') && oldPath !== path ? oldPath : null,
    status,
    binary,
    diff: { lines, added, removed, truncated: false },
  }
}

const trimTab = (value: string) => value.endsWith('\t') ? value.slice(0, -1) : value
const stripPrefix = (value: string, prefix: string) => value.startsWith(prefix) ? value.slice(prefix.length) : value

/** `a/x b/y`, either side possibly C-quoted. Unquoted names with spaces split at " b/" (git's own ambiguity). */
function splitHeaderPaths(text: string): [string, string] | null {
  if (text.startsWith('"')) {
    const end = quotedEnd(text, 0)
    if (end < 0) return null
    const rest = text.slice(end + 1).trimStart()
    return [stripPrefix(unquote(text.slice(0, end + 1)), 'a/'), stripPrefix(unquote(rest), 'b/')]
  }
  const quoted = text.indexOf(' "b/')
  if (quoted >= 0) return [stripPrefix(text.slice(0, quoted), 'a/'), stripPrefix(unquote(text.slice(quoted + 1)), 'b/')]
  // Symmetric unquoted names: "a/<p> b/<p>" splits at its middle.
  const middle = (text.length - 1) / 2
  if (Number.isInteger(middle) && text[middle] === ' ' && text.slice(2, middle) === text.slice(middle + 3))
    return [text.slice(2, middle), text.slice(middle + 3)]
  const split = text.indexOf(' b/')
  if (split < 0) return null
  return [stripPrefix(text.slice(0, split), 'a/'), text.slice(split + 3)]
}

function quotedEnd(text: string, start: number): number {
  for (let index = start + 1; index < text.length; index++) {
    if (text[index] === '\\') index++
    else if (text[index] === '"') return index
  }
  return -1
}

const escapes: Record<string, number> = { a: 7, b: 8, t: 9, n: 10, v: 11, f: 12, r: 13, '"': 34, '\\': 92 }

/** Decodes git's C-quoted path ("dir/caf\303\251.txt") to UTF-8 text; unquoted text is returned as is. */
export function unquote(value: string): string {
  if (!(value.length >= 2 && value.startsWith('"') && value.endsWith('"'))) return value
  const bytes: number[] = []
  const body = value.slice(1, -1)
  for (let index = 0; index < body.length; index++) {
    const character = body[index]!
    if (character !== '\\') {
      bytes.push(...new TextEncoder().encode(character))
      continue
    }
    const next = body[index + 1] ?? ''
    const octal = /^[0-7]{3}/.exec(body.slice(index + 1, index + 4))
    if (octal) { bytes.push(parseInt(octal[0], 8)); index += 3 }
    else if (next in escapes) { bytes.push(escapes[next]!); index += 1 }
    else bytes.push(92)
  }
  return new TextDecoder().decode(new Uint8Array(bytes))
}

/** A `--stat` label as a loadable path, or null when git abbreviated it or wrote a brace rename. */
function statPath(label: string): string | null {
  const name = unquote(label)
  if (name.startsWith('...') || name.includes('{')) return null
  const arrow = name.indexOf(' => ')
  return arrow >= 0 ? name.slice(arrow + 4) : name
}

/** The directory and file-name parts of a repository path, for compact display. */
export function splitPath(path: string): { directory: string; name: string } {
  const slash = path.lastIndexOf('/')
  return slash < 0 ? { directory: '', name: path } : { directory: path.slice(0, slash + 1), name: path.slice(slash + 1) }
}
