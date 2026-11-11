import { MAX_TERMINAL_INPUT_BYTES } from './codingApi.ts'

/**
 * Keystrokes and pastes waiting for the terminal input endpoint. One request is in flight at a
 * time, so bytes reach the PTY in typing order; whatever arrives meanwhile is sent as one batch
 * of at most {@link MAX_TERMINAL_INPUT_BYTES}. A paste that would grow the backlog past
 * {@link MAX_TERMINAL_PENDING_BYTES} is refused whole rather than truncated.
 */
export const MAX_TERMINAL_PENDING_BYTES = 4 * MAX_TERMINAL_INPUT_BYTES

export class TerminalInputQueue {
  private chunks: Uint8Array[] = []
  private size = 0

  get pendingBytes(): number { return this.size }

  /** Queues the bytes; false (nothing queued) when the backlog would exceed its bound. */
  push(bytes: Uint8Array): boolean {
    if (bytes.length === 0) return true
    if (this.size + bytes.length > MAX_TERMINAL_PENDING_BYTES) return false
    this.chunks.push(bytes)
    this.size += bytes.length
    return true
  }

  /** The next request body: up to the input bound, in order, or null when empty. */
  take(): Uint8Array | null {
    if (this.size === 0) return null
    const length = Math.min(this.size, MAX_TERMINAL_INPUT_BYTES)
    const batch = new Uint8Array(length)
    let filled = 0
    while (filled < length) {
      const head = this.chunks[0]!
      const used = Math.min(head.length, length - filled)
      batch.set(head.subarray(0, used), filled)
      filled += used
      if (used === head.length) this.chunks.shift()
      else this.chunks[0] = head.subarray(used)
    }
    this.size -= length
    return batch
  }

  clear(): void {
    this.chunks = []
    this.size = 0
  }
}

const encoder = new TextEncoder()

/** xterm's `onData` text (UTF-16) as the UTF-8 bytes a PTY expects. */
export const terminalTextBytes = (data: string): Uint8Array => encoder.encode(data)

/** xterm's `onBinary` data (one byte per character, e.g. legacy mouse reports). */
export const terminalBinaryBytes = (data: string): Uint8Array => Uint8Array.from(data, character => character.charCodeAt(0) & 0xff)

/**
 * Keyboard focus can leave the terminal: Escape, then Tab or Shift+Tab within this window,
 * moves focus instead of sending the Tab (Escape itself still reaches the shell).
 */
export const TERMINAL_FOCUS_ESCAPE_MILLISECONDS = 1000

export function terminalTabLeavesFocus(lastEscapeAt: number | null, now: number): boolean {
  return lastEscapeAt !== null && now - lastEscapeAt >= 0 && now - lastEscapeAt <= TERMINAL_FOCUS_ESCAPE_MILLISECONDS
}

/** Consecutive "not found" answers of a terminal's stream before the terminal is taken as gone. */
export const TERMINAL_GONE_AFTER_REFUSALS = 5

/**
 * Whether a refused terminal stream means the terminal is gone. A lost cursor or an invalid request (409, 400) cannot
 * change; "not found" (404, 410) can be a server that has just restarted and does not hold its sessions again yet, so
 * it counts only after {@link TERMINAL_GONE_AFTER_REFUSALS} refusals in a row (the reconnect backoff spreads them over
 * up to about half a minute; any other failure or an open stream starts the count again).
 */
export const terminalStreamGone = (status: number, consecutiveRefusals: number): boolean =>
  status === 400 || status === 409 || consecutiveRefusals >= TERMINAL_GONE_AFTER_REFUSALS

export type TerminalStatus = 'connecting' | 'live' | 'reconnecting' | 'ended' | 'unavailable'

/** The status line of a project terminal. */
export function terminalStatusText(status: TerminalStatus, readOnly: boolean, exit: { status: string; exitCode: number | null } | null): string {
  const access = readOnly ? 'read-only worktree (started in Plan mode)' : 'worktree writable'
  switch (status) {
    case 'live': return `Connected · ${access}`
    case 'connecting': return 'Connecting…'
    case 'reconnecting': return 'Reconnecting…'
    case 'unavailable': return 'Terminal output is unavailable here. Close this terminal and open a new one.'
    case 'ended':
      if (!exit) return 'Terminal ended'
      if (exit.status === 'succeeded' || exit.status === 'failed')
        return `Shell exited${exit.exitCode === null ? '' : ` with code ${exit.exitCode}`}`
      if (exit.status === 'timed_out') return 'Closed: terminals last at most one hour'
      if (exit.status === 'terminated') return 'Terminal closed'
      return 'Terminal ended unexpectedly'
  }
}
