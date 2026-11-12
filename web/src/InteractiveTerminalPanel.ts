import { createElement, useEffect, useId, useRef, useState } from 'react'
import type { Terminal } from '@xterm/xterm'
import type { InteractiveSession as SnapshotInteractiveSession } from './appTypes.ts'
import {
  interactiveTerminalEventIsComplete,
  interactiveTerminalEventsPath,
  isInteractiveTerminalEvent,
  type InteractiveTerminalEvent,
} from './interactiveTerminal.ts'
import { openReconnectingEventSource } from './reconnectingEventSource.ts'
import { sessionEventSource, streamRefusal } from './sessionEventStream.ts'
import {
  terminalBinaryBytes, terminalTabLeavesFocus, terminalTextBytes, type TerminalStatus, terminalStreamGone,
} from './codingTerminal.ts'

export function InteractiveTerminalPanel({
  conversationId,
  session,
}: {
  conversationId: string
  session: SnapshotInteractiveSession
}) {
  const [open, setOpen] = useState(false)
  const [connectionState, setConnectionState] = useState<TerminalStatus>('connecting')
  const surfaceId = useId()
  const label = connectionState === 'live'
    ? 'Live · model controlled'
    : connectionState === 'ended'
      ? 'Terminal ended'
      : connectionState === 'unavailable'
        ? 'Terminal output unavailable'
        : connectionState === 'reconnecting'
          ? 'Reconnecting terminal output…'
          : 'Connecting terminal output…'
  // The enclosing card names the terminal; the button name is its visible text.
  return createElement('section', { className: 'interactive-terminal-panel' },
    createElement('button', {
      'aria-controls': open ? surfaceId : undefined,
      'aria-expanded': open,
      className: 'interactive-terminal-toggle',
      onClick: () => setOpen((current) => !current),
      type: 'button',
    }, open ? 'Hide live terminal' : 'Show live terminal'),
    open && createElement('div', { className: 'interactive-terminal-view', id: surfaceId },
      createElement('p', {
        'aria-live': 'polite',
        className: `interactive-terminal-state ${connectionState}`,
      }, label),
      createElement(TerminalSurface, {
        columns: session.columns,
        eventsPath: (cursor: number) => interactiveTerminalEventsPath(conversationId, session.runId, session.sessionId, cursor),
        onStatus: (status: TerminalStatus) => setConnectionState(status),
        regionLabel: 'Read-only live terminal output',
        rows: session.rows,
        sessionId: session.sessionId,
      })),
  )
}

/** Keyboard input and PTY sizing of an interactive surface (project terminals). */
export type TerminalInput = {
  send: (bytes: Uint8Array) => void
  resize: (columns: number, rows: number) => void
}

export type TerminalSurfaceProps = {
  sessionId: string
  columns: number
  rows: number
  /** The SSE path of the session's frames from an output cursor. */
  eventsPath: (cursor: number) => string
  /** Window-retained output: a frame may start past the cursor because older output was dropped. */
  windowed?: boolean
  /**
   * Present for a terminal the user types into: xterm takes keyboard input, and the PTY follows
   * the container's size. Absent, the surface is the read-only observer at the session's size.
   */
  input?: TerminalInput
  regionLabel: string
  onStatus: (status: TerminalStatus, final: InteractiveTerminalEvent | null) => void
}

const FIT_DEBOUNCE_MILLISECONDS = 120

/** xterm draws on a canvas, so its colours come from the theme's tokens (styles.css) rather than from CSS rules. */
function terminalTheme() {
  const tokens = getComputedStyle(document.documentElement)
  const token = (name: string) => tokens.getPropertyValue(name).trim()
  return {
    background: token('--color-terminal-bg'),
    foreground: token('--color-terminal-text'),
    cursor: token('--color-terminal-cursor'),
    selectionBackground: token('--color-terminal-selection'),
  }
}
const DROPPED_OUTPUT_NOTICE = '\r\n\x1b[2m[earlier output is no longer retained]\x1b[0m\r\n'

/**
 * One xterm bound to a session's event stream (InteractiveTerminalEvents frames), reconnecting
 * from its cursor. The read-only observer of a run's PTY and the project terminal share it.
 */
export function TerminalSurface({ sessionId, columns, rows, eventsPath, windowed = false, input, regionLabel, onStatus }: TerminalSurfaceProps) {
  const containerRef = useRef<HTMLDivElement>(null)
  const terminalRef = useRef<Terminal | null>(null)
  const dimensionsRef = useRef({ columns, rows })
  const callbacks = useRef({ eventsPath, input, onStatus })
  callbacks.current = { eventsPath, input, onStatus }
  const interactive = input !== undefined

  useEffect(() => {
    dimensionsRef.current = { columns, rows }
    // An interactive surface owns its size (the container decides); the observer follows the PTY.
    if (!interactive) terminalRef.current?.resize(columns, rows)
  }, [columns, rows, interactive])

  useEffect(() => {
    let disposed = false
    let cursor = 0
    let stopEvents = () => {}
    let stopFit = () => {}
    let stopTheme = () => {}
    let terminal: Terminal | null = null
    const report = (status: TerminalStatus, final: InteractiveTerminalEvent | null = null) => {
      if (!disposed) callbacks.current.onStatus(status, final)
    }
    report('connecting')

    const start = async () => {
      try {
        const [{ Terminal: XtermTerminal }, fitModule] = await Promise.all([
          import('@xterm/xterm'),
          interactive ? import('@xterm/addon-fit') : Promise.resolve(null),
          import('@xterm/xterm/css/xterm.css'),
        ])
        if (disposed || !containerRef.current) return

        terminal = new XtermTerminal({
          allowProposedApi: false,
          allowTransparency: false,
          cols: dimensionsRef.current.columns,
          convertEol: false,
          cursorBlink: interactive,
          disableStdin: !interactive,
          fontFamily: 'ui-monospace, SFMono-Regular, Menlo, Monaco, Consolas, monospace',
          fontSize: 11,
          rows: dimensionsRef.current.rows,
          screenReaderMode: true,
          scrollback: 5_000,
          theme: terminalTheme(),
        })
        terminal.open(containerRef.current)
        terminalRef.current = terminal
        // The page's theme (theme.ts) can change while the terminal is open.
        const themed = terminal
        const themeObserver = new MutationObserver(() => { themed.options.theme = terminalTheme() })
        themeObserver.observe(document.documentElement, { attributeFilter: ['data-theme'] })
        stopTheme = () => themeObserver.disconnect()

        if (interactive) {
          const current = terminal
          let lastEscapeAt: number | null = null
          current.attachCustomKeyEventHandler((event) => {
            if (event.type !== 'keydown') return true
            if (event.key === 'Escape') { lastEscapeAt = Date.now(); return true }
            if (event.key === 'Tab' && terminalTabLeavesFocus(lastEscapeAt, Date.now())) {
              lastEscapeAt = null
              return false
            }
            lastEscapeAt = null
            return true
          })
          current.onData((data) => callbacks.current.input?.send(terminalTextBytes(data)))
          current.onBinary((data) => callbacks.current.input?.send(terminalBinaryBytes(data)))
          if (fitModule) {
            const fit = new fitModule.FitAddon()
            current.loadAddon(fit)
            let timer: ReturnType<typeof setTimeout> | null = null
            const apply = () => {
              timer = null
              // A hidden surface (another terminal is selected) keeps its size until shown again.
              const container = containerRef.current
              if (!container || container.clientWidth === 0 || container.clientHeight === 0) return
              const proposed = fit.proposeDimensions()
              if (!proposed || !Number.isFinite(proposed.cols) || !Number.isFinite(proposed.rows)) return
              const next = { columns: Math.min(500, Math.max(2, proposed.cols)), rows: Math.min(500, Math.max(1, proposed.rows)) }
              if (next.columns === current.cols && next.rows === current.rows) return
              current.resize(next.columns, next.rows)
              callbacks.current.input?.resize(next.columns, next.rows)
            }
            const observer = typeof ResizeObserver === 'function'
              ? new ResizeObserver(() => {
                if (timer !== null) clearTimeout(timer)
                timer = setTimeout(apply, FIT_DEBOUNCE_MILLISECONDS)
              })
              : null
            observer?.observe(containerRef.current)
            apply()
            stopFit = () => {
              observer?.disconnect()
              if (timer !== null) clearTimeout(timer)
            }
          }
        }

        const consume = (rawEvent: Event) => {
          if (disposed) return
          let parsed: unknown
          try {
            parsed = JSON.parse((rawEvent as MessageEvent).data)
          } catch {
            parsed = null
          }
          if (!isInteractiveTerminalEvent(parsed, sessionId, cursor, windowed)) {
            report('unavailable')
            stopEvents()
            return
          }
          if (parsed.startOffset > cursor) terminal?.write(DROPPED_OUTPUT_NOTICE)
          if (parsed.output.length > 0) terminal?.write(parsed.output)
          cursor = parsed.nextOffset
          if (interactiveTerminalEventIsComplete(parsed)) {
            report('ended', parsed)
            stopEvents()
          }
        }

        let refusals = 0
        stopEvents = openReconnectingEventSource(
          sessionEventSource(() => callbacks.current.eventsPath(cursor)),
          (events) => {
            events.addEventListener('terminal-output', consume)
            events.addEventListener('terminal-state', consume)
          },
          () => { refusals = 0; report('live') },
          // The server no longer has this terminal (its Pod stopped, the session was removed) or the cursor: the view
          // says so instead of reconnecting for ever. A "not found" right after a server restart can be the server not
          // yet holding its sessions again, so it is believed only when repeated (terminalStreamGone).
          (event) => {
            const refusal = streamRefusal(event)
            refusals = refusal === null ? 0 : refusals + 1
            if (refusal === null || !terminalStreamGone(refusal, refusals)) { report('reconnecting'); return }
            report('unavailable')
            return false
          },
        )
      } catch {
        stopEvents()
        stopFit()
        stopTheme()
        if (terminalRef.current === terminal) terminalRef.current = null
        terminal?.dispose()
        terminal = null
        report('unavailable')
      }
    }

    void start()
    return () => {
      disposed = true
      stopEvents()
      stopFit()
      stopTheme()
      terminalRef.current = null
      terminal?.dispose()
    }
  }, [sessionId, windowed, interactive])

  return createElement('div', {
    'aria-label': regionLabel,
    className: `interactive-terminal-scroll${interactive ? ' interactive' : ''}`,
    // Clicking anywhere in the region focuses the terminal for typing.
    onClick: interactive ? () => terminalRef.current?.focus() : undefined,
    role: 'region',
  }, createElement('div', {
    className: 'interactive-terminal-surface',
    ref: containerRef,
  }))
}
