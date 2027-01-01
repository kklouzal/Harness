/**
 * The arguments of a tool call as the model writes them (partial JSON), read piece by piece into text a person can follow:
 * each argument by its name, strings with their line breaks. Every character is read once and only the end of the text
 * changes, so a long file costs the same per piece as a short command. Of a long text the beginning and the end are kept.
 */

/** Closed text: it never changes again, and a line break follows it. */
export type WrittenChunk = { readonly id: number; readonly text: string }
export type WrittenText = {
  /** What names the call: its command, path, query … as far as it is written; empty until there is one. */
  readonly headline: string
  /** How many characters of arguments were written. */
  readonly characters: number
  readonly chunks: readonly WrittenChunk[]
  /** Characters left out after the first chunk. */
  readonly omitted: number
  /** The text still being written, after the chunks. */
  readonly open: string
}

export const CHUNK_CHARACTERS = 2_048
/** Kept beside the first chunk and the open text. */
export const KEPT_CHARACTERS = 32_768
const HEADLINE_CHARACTERS = 200

// The argument that names a call best, best first. Any other text argument names it when it has none of these.
const HEADLINE_KEYS = ['command', 'query', 'url', 'pattern', 'path', 'prompt', 'title', 'name', 'action']
const UNNAMED_KEY = HEADLINE_KEYS.length

const ESCAPES: Readonly<Record<string, string>> = { n: '\n', t: '\t', r: '\r', b: '\b', f: '\f' }

type State = 'start' | 'members' | 'key' | 'colon' | 'value' | 'string' | 'scalar' | 'nested' | 'done' | 'raw'

export class ArgumentsReader {
  private state: State = 'start'
  private position = 0
  /** A started escape sequence whose end has not come yet. */
  private escape = ''
  private key = ''
  private hasMember = false
  private depth = 0
  private nestedString = false
  /** Whether the string being read names the call. */
  private naming = false
  private headline = ''
  private headlineRank = UNNAMED_KEY + 1
  private chunks: readonly WrittenChunk[] = []
  private nextChunk = 0
  private closedCharacters = 0
  private omitted = 0
  private open = ''

  /** Takes the characters from `offset` on. Those it already has are skipped; missing ones were left out by the server. */
  append(offset: number, text: string): void {
    if (offset < this.position) text = text.slice(this.position - offset)
    else if (offset > this.position) this.skip(offset - this.position)
    this.position = Math.max(this.position, offset) + text.length
    this.read(text)
    this.close()
  }

  get text(): WrittenText {
    return { headline: this.headline.replace(/\s+/g, ' ').trim(), characters: this.position, chunks: this.chunks, omitted: this.omitted, open: this.open }
  }

  /** What was being written goes on after the gap, most likely the same long string. */
  private skip(count: number): void {
    this.escape = ''
    if (this.open !== '') this.push(this.open)
    this.open = ''
    this.omitted += count
    this.leaveOut(this.chunks.length - 1)
  }

  private read(text: string): void {
    let at = 0
    while (at < text.length) {
      const next = text[at]!
      switch (this.state) {
        case 'start':
        case 'members':
        case 'colon':
        case 'value':
          at += /\s/.test(next) ? 1 : this.structure(next)
          break
        case 'key':
        case 'string':
          at = this.string(text, at)
          break
        case 'scalar':
          if (next === ',' || next === '}') this.state = 'members'
          else { this.open += next; at++ }
          break
        case 'nested':
          if (this.nestedString) { at = this.string(text, at); break }
          this.open += next
          at++
          if (next === '"') this.nestedString = true
          else if (next === '{' || next === '[') this.depth++
          else if ((next === '}' || next === ']') && --this.depth === 0) this.state = 'members'
          break
        case 'done':
        case 'raw':
          // Not the object it should be: what the model wrote, as it wrote it.
          if (this.state === 'done' && text.slice(at).trim() === '') return
          this.state = 'raw'
          this.open += text.slice(at)
          return
      }
    }
  }

  /** One character between strings; how many characters it used. */
  private structure(next: string): number {
    if (this.state === 'start' && next === '{') this.state = 'members'
    else if (this.state === 'members' && next === ',') return 1
    else if (this.state === 'members' && next === '}') this.state = 'done'
    else if (this.state === 'members' && next === '"') { this.state = 'key'; this.key = '' }
    else if (this.state === 'colon' && next === ':') {
      this.state = 'value'
      this.open += `${this.hasMember ? '\n' : ''}${this.key}: `
      this.hasMember = true
    } else if (this.state === 'value' && next === '"') {
      this.state = 'string'
      const known = HEADLINE_KEYS.indexOf(this.key)
      const rank = known < 0 ? UNNAMED_KEY : known
      this.naming = rank < this.headlineRank
      if (this.naming) { this.headlineRank = rank; this.headline = '' }
    } else if (this.state === 'value' && (next === '{' || next === '[')) {
      this.state = 'nested'
      this.depth = 1
      this.open += next
    } else {
      this.state = this.state === 'value' ? 'scalar' : 'raw'
      return 0
    }
    return 1
  }

  /** Reads a string from `at` to its end or the piece's; the position after what it read. */
  private string(text: string, at: number): number {
    const plain = /[^"\\]*/y
    while (at < text.length) {
      if (this.escape !== '') {
        this.escape += text[at++]!
        const kind = this.escape[1]!
        if (kind === 'u' && this.escape.length < 6) continue
        this.write(kind === 'u' ? this.unicode() : ESCAPES[kind] ?? kind)
        this.escape = ''
        continue
      }
      plain.lastIndex = at
      const run = plain.exec(text)![0]
      if (run !== '') { this.write(run); at += run.length }
      if (at >= text.length) break
      const next = text[at++]!
      if (next === '\\') { this.escape = next; continue }
      // The string's end.
      if (this.state === 'key') this.state = 'colon'
      else if (this.state === 'nested') { this.open += next; this.nestedString = false }
      else this.state = 'members'
      break
    }
    return at
  }

  private unicode(): string {
    const code = Number.parseInt(this.escape.slice(2), 16)
    return Number.isNaN(code) ? this.escape : String.fromCharCode(code)
  }

  private write(text: string): void {
    if (this.state === 'key') { this.key += text; return }
    this.open += text
    if (this.state === 'string' && this.naming && this.headline.length < HEADLINE_CHARACTERS)
      this.headline += text.slice(0, HEADLINE_CHARACTERS - this.headline.length)
  }

  /** Moves whole lines out of the open text. A line without an end is divided, where it wraps anyway. */
  private close(): void {
    while (this.open.length > CHUNK_CHARACTERS) {
      const line = this.open.lastIndexOf('\n', 2 * CHUNK_CHARACTERS)
      if (line >= 0) {
        this.push(this.open.slice(0, line))
        this.open = this.open.slice(line + 1)
      } else if (this.open.length > 2 * CHUNK_CHARACTERS) {
        // Not between the two halves of one character.
        const last = this.open.charCodeAt(2 * CHUNK_CHARACTERS - 1)
        const end = 2 * CHUNK_CHARACTERS - (last >= 0xd800 && last <= 0xdbff ? 1 : 0)
        this.push(this.open.slice(0, end))
        this.open = this.open.slice(end)
      } else break
    }
  }

  private push(text: string): void {
    this.chunks = [...this.chunks, { id: this.nextChunk++, text }]
    this.closedCharacters += text.length
    const limit = KEPT_CHARACTERS + this.chunks[0]!.text.length
    let excess = 0
    for (let kept = this.closedCharacters; kept > limit && excess < this.chunks.length - 2; excess++) kept -= this.chunks[excess + 1]!.text.length
    this.leaveOut(excess)
  }

  /** Leaves out so many chunks after the first. */
  private leaveOut(count: number): void {
    if (count <= 0) return
    for (const chunk of this.chunks.slice(1, count + 1)) {
      this.omitted += chunk.text.length
      this.closedCharacters -= chunk.text.length
    }
    this.chunks = [this.chunks[0]!, ...this.chunks.slice(count + 1)]
  }
}
