import { useCallback, useEffect, useMemo, useRef, useState } from 'react'
import { api, jsonRequest } from './appApi.ts'
import {
  codingPaths, decodeCodingTerminal, decodeCodingTerminals, MAX_CODING_TERMINALS, terminalInputBody,
  type CodingMode, type CodingTerminal, type CodingTerminalEntry,
} from './codingApi.ts'
import { failureText } from './codingHooks.ts'
import { MAX_TERMINAL_PENDING_BYTES, TerminalInputQueue, terminalStatusText, type TerminalStatus } from './codingTerminal.ts'
import type { InteractiveTerminalEvent } from './interactiveTerminal.ts'
import { TerminalSurface, type TerminalInput } from './InteractiveTerminalPanel.ts'
import { Icon } from './icons.tsx'

type TerminalPaneProps = {
  conversationId: string
  mode: CodingMode
  /** The snapshot's open terminals: the set changes when one opens or closes anywhere. */
  terminals: readonly CodingTerminalEntry[]
  /** The project's share is offline: a new terminal would be refused. */
  offline: boolean
  /** Marks the project offline when a request was refused for its storage. */
  reportStorageFailure: (failure: unknown) => boolean
}

type Ended = { terminal: CodingTerminal; final: InteractiveTerminalEvent | null }

/**
 * The Terminal pane of the coding inspector (docs/coding.md#project-terminals): up to two Bash
 * sessions in the conversation's worktree, typed into here and reattached by output offset after
 * a reload. A terminal whose shell ended stays shown, with its output, until dismissed.
 */
export function TerminalPane({ conversationId, mode, terminals, offline, reportStorageFailure }: TerminalPaneProps) {
  const [views, setViews] = useState<CodingTerminal[] | null>(null)
  const [ended, setEnded] = useState<Ended[]>([])
  const [selected, setSelected] = useState<string | null>(null)
  const [busy, setBusy] = useState<'opening' | 'closing' | null>(null)
  const [error, setError] = useState<string | null>(null)
  const [attempt, setAttempt] = useState(0)
  const membership = terminals.map(entry => entry.id).join(',')

  useEffect(() => {
    const controller = new AbortController()
    api<unknown>(codingPaths.terminals(conversationId), { signal: controller.signal })
      .then(value => { setViews(decodeCodingTerminals(value)); setError(null) })
      .catch(failure => { if (!controller.signal.aborted) setError(failureText(failure, 'The terminals could not be read.')) })
    return () => controller.abort()
  }, [conversationId, membership, attempt])

  // Shown: open terminals in opening order, then ended ones already closed, kept for their output.
  const shown = useMemo(() => [...(views ?? []),
    ...ended.filter(item => !(views ?? []).some(view => view.id === item.terminal.id)).map(item => item.terminal)], [views, ended])
  const current = shown.find(view => view.id === selected) ?? shown[shown.length - 1] ?? null
  const endedCurrent = current ? ended.find(item => item.terminal.id === current.id) ?? null : null
  const openCount = (views ?? []).length
  const atLimit = openCount >= MAX_CODING_TERMINALS

  const open = async () => {
    setBusy('opening')
    setError(null)
    try {
      const view = decodeCodingTerminal(await api<unknown>(codingPaths.terminals(conversationId),
        jsonRequest({ columns: 120, rows: 30 })))
      setViews(items => [...(items ?? []).filter(item => item.id !== view.id), view])
      setSelected(view.id)
    } catch (failure) {
      reportStorageFailure(failure)
      setError(failureText(failure, 'The terminal could not be opened.'))
    } finally {
      setBusy(null)
    }
  }

  const close = async (terminal: CodingTerminal) => {
    setError(null)
    if (endedCurrent && endedCurrent.terminal.id === terminal.id && !(views ?? []).some(view => view.id === terminal.id)) {
      setEnded(items => items.filter(item => item.terminal.id !== terminal.id))
      return
    }
    setBusy('closing')
    try {
      await api<unknown>(codingPaths.terminal(conversationId, terminal.id), { method: 'DELETE' })
      setViews(items => (items ?? []).filter(item => item.id !== terminal.id))
      setEnded(items => items.filter(item => item.terminal.id !== terminal.id))
    } catch (failure) {
      setError(failureText(failure, 'The terminal could not be closed.'))
    } finally {
      setBusy(null)
    }
  }

  const onEnded = useCallback((terminal: CodingTerminal, final: InteractiveTerminalEvent | null) =>
    setEnded(items => items.some(item => item.terminal.id === terminal.id) ? items : [...items, { terminal, final }]), [])

  return <div className="coding-pane-content coding-terminal-pane">
    <div className="coding-pane-toolbar coding-terminal-toolbar">
      {shown.length > 0 && <div aria-label="Terminals" className="coding-terminal-tabs" role="tablist">
        {shown.map((terminal, index) => <button aria-selected={terminal.id === current?.id} key={terminal.id}
          onClick={() => setSelected(terminal.id)} role="tab" type="button">
          <Icon name="terminal" /><span>Terminal {index + 1}</span>
          {terminal.readOnly && <span className="coding-terminal-badge">Read-only</span>}
          {ended.some(item => item.terminal.id === terminal.id) && <span className="coding-terminal-badge">Ended</span>}
        </button>)}
      </div>}
      <button className="secondary-button" disabled={busy !== null || atLimit || views === null || offline} onClick={() => { void open() }}
        title={offline ? 'The worktree is on the offline share.' : atLimit ? `A conversation has at most ${MAX_CODING_TERMINALS} open terminals` : undefined}
        type="button">
        <Icon name="plus" />{busy === 'opening' ? 'Opening…' : 'New terminal'}
      </button>
      {current && <button className="secondary-button" disabled={busy !== null} onClick={() => { void close(current) }} type="button">
        <Icon name="close" />{endedCurrent && !(views ?? []).some(view => view.id === current.id) ? 'Dismiss' : 'Close'}
      </button>}
    </div>
    {error && <div className="pane-error" role="alert"><p>{error}</p>
      <button className="secondary-button" onClick={() => { setError(null); setAttempt(value => value + 1) }} type="button">Retry</button></div>}
    {views === null && !error && <p className="muted pane-status" role="status">Reading terminals…</p>}
    {views !== null && shown.length === 0 && <div className="coding-terminal-empty">
      <p>No terminal is open. A terminal runs Bash in this conversation's worktree with the agent's command environment.</p>
      {mode === 'plan' && <p className="muted">Plan mode: new terminals have a read-only worktree.</p>}
    </div>}
    {/* Every shown terminal stays mounted, so switching keeps each one's screen and stream. */}
    {shown.map(terminal => <TerminalView conversationId={conversationId} hidden={terminal.id !== current?.id} key={terminal.id}
      onEnded={onEnded} terminal={terminal} />)}
    <p className="muted coding-terminal-hint">
      Your input is not checked by deny rules; the sandbox still applies. A terminal closes after 15 minutes without input
      while no page shows it, after one hour, and on a server restart. Esc then Tab moves focus out of the terminal.
    </p>
  </div>
}

function TerminalView({ conversationId, terminal, hidden, onEnded }: {
  conversationId: string
  terminal: CodingTerminal
  hidden: boolean
  onEnded: (terminal: CodingTerminal, final: InteractiveTerminalEvent | null) => void
}) {
  const [status, setStatus] = useState<TerminalStatus>('connecting')
  const [final, setFinal] = useState<InteractiveTerminalEvent | null>(null)
  const { input, error: inputError } = useTerminalInput(conversationId, terminal.id, status !== 'ended')
  const onStatus = useCallback((next: TerminalStatus, event: InteractiveTerminalEvent | null) => {
    setStatus(next)
    if (next === 'ended') {
      setFinal(event)
      onEnded(terminal, event)
    }
  }, [onEnded, terminal])

  if (terminal.state !== 'open' || !terminal.session)
    return <div className="pane-error" hidden={hidden} role="alert"><p>{terminal.cleanupError
      ?? (terminal.state === 'starting' ? 'The terminal is starting…' : 'The terminal is not running.')}</p></div>
  const session = terminal.session
  return <div className="coding-terminal-view interactive-terminal-view" hidden={hidden}>
    <p aria-live="polite" className={`interactive-terminal-state ${status}`}>
      {terminalStatusText(status, terminal.readOnly, final ? { status: final.status, exitCode: final.exitCode } : null)}
    </p>
    {inputError && <p className="coding-terminal-input-error" role="alert">{inputError}</p>}
    <TerminalSurface columns={session.columns}
      eventsPath={cursor => codingPaths.terminalEvents(conversationId, terminal.id, cursor)}
      input={input} onStatus={onStatus}
      regionLabel={`Terminal${terminal.readOnly ? ' (read-only worktree)' : ''}; type to send input`}
      rows={session.rows} sessionId={session.sessionId} windowed />
  </div>
}

/**
 * Sends keystrokes in order with one request in flight (later input is batched), and the latest
 * size once the previous resize was answered. A paste past the backlog bound is refused whole.
 */
function useTerminalInput(conversationId: string, terminalId: string, active: boolean): { input: TerminalInput; error: string | null } {
  const [error, setError] = useState<string | null>(null)
  const state = useRef({ queue: new TerminalInputQueue(), sending: false, size: null as { columns: number; rows: number } | null,
    sentSize: null as string | null, resizing: false, stopped: false })

  useEffect(() => {
    const current = state.current
    current.stopped = !active
    return () => { current.stopped = true; current.queue.clear() }
  }, [active])

  const input = useMemo<TerminalInput>(() => {
    const current = state.current
    const flush = async () => {
      if (current.sending || current.stopped) return
      current.sending = true
      try {
        for (let batch = current.queue.take(); batch && !current.stopped; batch = current.queue.take()) {
          await api<unknown>(codingPaths.terminalInput(conversationId, terminalId), jsonRequest(terminalInputBody(batch)))
        }
        setError(null)
      } catch (failure) {
        current.queue.clear()
        setError(failureText(failure, 'Input could not be sent to the terminal.'))
      } finally {
        current.sending = false
      }
    }
    const resize = async () => {
      if (current.resizing || current.stopped) return
      current.resizing = true
      try {
        while (current.size && `${current.size.columns}x${current.size.rows}` !== current.sentSize && !current.stopped) {
          const next = current.size
          await api<unknown>(codingPaths.terminalResize(conversationId, terminalId), jsonRequest(next))
          current.sentSize = `${next.columns}x${next.rows}`
        }
      } catch (failure) {
        setError(failureText(failure, 'The terminal could not be resized.'))
      } finally {
        current.resizing = false
      }
    }
    return {
      send: bytes => {
        if (!current.queue.push(bytes)) {
          setError(`That paste is larger than the ${MAX_TERMINAL_PENDING_BYTES / 1024} KiB the terminal accepts at once; nothing was sent.`)
          return
        }
        void flush()
      },
      resize: (columns, rows) => {
        current.size = { columns, rows }
        void resize()
      },
    }
  }, [conversationId, terminalId])
  return { input, error }
}
