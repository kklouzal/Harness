import { createElement, useEffect, useId, useRef, useState } from 'react'
import type { Terminal } from '@xterm/xterm'
import type { InteractiveSession as SnapshotInteractiveSession } from './appTypes.ts'
import {
  interactiveTerminalEventIsComplete,
  interactiveTerminalEventsPath,
  isInteractiveTerminalEvent,
} from './interactiveTerminal.ts'
import { openReconnectingEventSource } from './reconnectingEventSource.ts'

type ConnectionState = 'connecting' | 'live' | 'reconnecting' | 'ended' | 'unavailable'

export function InteractiveTerminalPanel({
  conversationId,
  session,
}: {
  conversationId: string
  session: SnapshotInteractiveSession
}) {
  const [open, setOpen] = useState(false)
  const surfaceId = useId()
  // The enclosing card names the terminal; the button name is its visible text.
  return createElement('section', { className: 'interactive-terminal-panel' },
    createElement('button', {
      'aria-controls': open ? surfaceId : undefined,
      'aria-expanded': open,
      className: 'interactive-terminal-toggle',
      onClick: () => setOpen((current) => !current),
      type: 'button',
    }, open ? 'Hide live terminal' : 'Show live terminal'),
    open && createElement(InteractiveTerminalSurface, { conversationId, id: surfaceId, session }),
  )
}

function InteractiveTerminalSurface({
  conversationId,
  id,
  session,
}: {
  conversationId: string
  id: string
  session: SnapshotInteractiveSession
}) {
  const containerRef = useRef<HTMLDivElement>(null)
  const terminalRef = useRef<Terminal | null>(null)
  const dimensionsRef = useRef({ columns: session.columns, rows: session.rows })
  const [connectionState, setConnectionState] = useState<ConnectionState>('connecting')

  useEffect(() => {
    dimensionsRef.current = { columns: session.columns, rows: session.rows }
    terminalRef.current?.resize(session.columns, session.rows)
  }, [session.columns, session.rows])

  useEffect(() => {
    let disposed = false
    let cursor = 0
    let stopEvents = () => {}
    let terminal: Terminal | null = null

    const start = async () => {
      try {
        const [{ Terminal: XtermTerminal }] = await Promise.all([
          import('@xterm/xterm'),
          import('@xterm/xterm/css/xterm.css'),
        ])
        if (disposed || !containerRef.current) return

        terminal = new XtermTerminal({
          allowProposedApi: false,
          allowTransparency: false,
          cols: dimensionsRef.current.columns,
          convertEol: false,
          cursorBlink: false,
          disableStdin: true,
          fontFamily: 'ui-monospace, SFMono-Regular, Menlo, Monaco, Consolas, monospace',
          fontSize: 11,
          rows: dimensionsRef.current.rows,
          screenReaderMode: true,
          scrollback: 5_000,
          theme: {
            background: '#09110f',
            foreground: '#dce7e4',
            cursor: '#5eead4',
            selectionBackground: '#244a43',
          },
        })
        terminal.open(containerRef.current)
        terminalRef.current = terminal

        const consume = (rawEvent: Event) => {
          if (disposed) return
          let parsed: unknown
          try {
            parsed = JSON.parse((rawEvent as MessageEvent).data)
          } catch {
            parsed = null
          }
          if (!isInteractiveTerminalEvent(parsed, session.sessionId, cursor)) {
            setConnectionState('unavailable')
            stopEvents()
            return
          }
          if (parsed.output.length > 0) terminal?.write(parsed.output)
          cursor = parsed.nextOffset
          if (interactiveTerminalEventIsComplete(parsed)) {
            setConnectionState('ended')
            stopEvents()
          }
        }

        stopEvents = openReconnectingEventSource(
          () => new EventSource(interactiveTerminalEventsPath(
            conversationId,
            session.runId,
            session.sessionId,
            cursor,
          )),
          (events) => {
            events.addEventListener('terminal-output', consume)
            events.addEventListener('terminal-state', consume)
          },
          () => setConnectionState('live'),
          () => setConnectionState('reconnecting'),
        )
      } catch {
        stopEvents()
        if (terminalRef.current === terminal) terminalRef.current = null
        terminal?.dispose()
        terminal = null
        if (!disposed) setConnectionState('unavailable')
      }
    }

    void start()
    return () => {
      disposed = true
      stopEvents()
      terminalRef.current = null
      terminal?.dispose()
    }
  }, [conversationId, session.runId, session.sessionId])

  const label = connectionState === 'live'
    ? 'Live · model controlled'
    : connectionState === 'ended'
      ? 'Terminal ended'
      : connectionState === 'unavailable'
        ? 'Terminal output unavailable'
        : connectionState === 'reconnecting'
          ? 'Reconnecting terminal output…'
          : 'Connecting terminal output…'

  return createElement('div', { className: 'interactive-terminal-view', id },
    createElement('p', {
      'aria-live': 'polite',
      className: `interactive-terminal-state ${connectionState}`,
    }, label),
    createElement('div', {
      'aria-label': 'Read-only live terminal output',
      className: 'interactive-terminal-scroll',
      role: 'region',
    }, createElement('div', {
      className: 'interactive-terminal-surface',
      ref: containerRef,
    })),
  )
}
