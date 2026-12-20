import { useCallback, useEffect, useId, useMemo, useRef, useState, type KeyboardEvent } from 'react'
import { api, failureText, jsonRequest } from './appApi.ts'
import {
  codingPaths, decodeCodingTerminal, decodeCodingTerminals, MAX_CODING_TERMINALS, terminalInputBody,
  type CodingMode, type CodingTerminal, type CodingTerminalEntry,
} from './codingApi.ts'
import { MAX_TERMINAL_PENDING_BYTES, TerminalInputQueue, terminalStatusText, type TerminalStatus } from './codingTerminal.ts'
import type { InteractiveTerminalEvent } from './interactiveTerminal.ts'
import { TerminalSurface, type TerminalInput } from './InteractiveTerminalPanel.ts'
import { PaneError } from './CodingBar.tsx'
import { decodeExecutionEnvironment, quarantineNotice } from './codingModel.ts'
import { rememberFocus } from './focusRestore.ts'
import { Icon } from './icons.tsx'

/**
 * Says when the account's execution environment is quarantined and what an Administrator must do. Read once when the
 * pane is shown and again when `after` changes (a request the environment refused); nothing is polled.
 */
export function ExecutionQuarantineNotice({ after = 0 }: { after?: number }) {
  const [notice, setNotice] = useState<string | null>(null)
  useEffect(() => {
    const controller = new AbortController()
    api<unknown>('/api/runtime', { signal: controller.signal })
      .then(value => setNotice(quarantineNotice(decodeExecutionEnvironment(value))))
      // The notice is an explanation of refusals the pane already shows: without the status there is nothing to add.
      .catch(() => undefined)
    return () => controller.abort()
  }, [after])
  return notice === null ? null : <p className="coding-notice danger compact" role="alert">{notice}</p>
}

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
  const [readError, setReadError] = useState<string | null>(null)
  const [attempt, setAttempt] = useState(0)
  const [reading, setReading] = useState(false)
  /** Counts refused opens: the quarantine notice reads the environment again after each. */
  const [refusals, setRefusals] = useState(0)
  const membership = terminals.map(entry => [entry.id, entry.cleanupError])

  // Invalidate a read that overlaps a mutation. Only re-read for an interrupted
  // or failed list, a changed membership, or a requested retry.
  const lastRead = useRef<string | null>(null)
  const listKey = JSON.stringify([conversationId, membership, attempt])
  useEffect(() => {
    if (lastRead.current === listKey) return
    lastRead.current = null
    if (busy !== null) return
    setReading(true)
    const controller = new AbortController()
    api<unknown>(codingPaths.terminals(conversationId), { signal: controller.signal })
      .then(value => {
        if (controller.signal.aborted) return
        setViews(decodeCodingTerminals(value))
        lastRead.current = listKey
        setReadError(null)
      })
      .catch(failure => { if (!controller.signal.aborted) setReadError(failureText(failure, 'The terminals could not be read.')) })
      .finally(() => { if (!controller.signal.aborted) setReading(false) })
    return () => controller.abort()
  }, [conversationId, listKey, busy])

  // Shown: open terminals in opening order, then ended ones already closed, kept for their output.
  const shown = useMemo(() => [...(views ?? []),
    ...ended.filter(item => !(views ?? []).some(view => view.id === item.terminal.id)).map(item => item.terminal)], [views, ended])
  const current = shown.find(view => view.id === selected) ?? shown[shown.length - 1] ?? null
  const endedCurrent = current ? ended.find(item => item.terminal.id === current.id) ?? null : null
  const openCount = (views ?? []).length
  const atLimit = openCount >= MAX_CODING_TERMINALS
  const baseId = useId()
  const toolbar = useRef<HTMLDivElement>(null)
  const restoreAfterAction = () => rememberFocus(() =>
    toolbar.current?.querySelector<HTMLButtonElement>('button:enabled:not([tabindex="-1"])'))
  const tabRefs = useRef(new Map<string, HTMLButtonElement>())
  // The tabs follow the tab pattern: one Tab stop on the shown terminal, arrows, Home and End move and show.
  const onTabKey = (event: KeyboardEvent<HTMLButtonElement>) => {
    const index = shown.findIndex(view => view.id === current?.id)
    const next = event.key === 'ArrowRight' ? (index + 1) % shown.length : event.key === 'ArrowLeft' ? (index + shown.length - 1) % shown.length
      : event.key === 'Home' ? 0 : event.key === 'End' ? shown.length - 1 : null
    if (next === null || shown.length === 0) return
    event.preventDefault()
    setSelected(shown[next]!.id)
    tabRefs.current.get(shown[next]!.id)?.focus()
  }

  const open = async () => {
    const restore = restoreAfterAction()
    setBusy('opening')
    setError(null)
    try {
      const view = decodeCodingTerminal(await api<unknown>(codingPaths.terminals(conversationId),
        jsonRequest({ columns: 120, rows: 30 })))
      setViews(items => [...(items ?? []).filter(item => item.id !== view.id), view])
      setSelected(view.id)
    } catch (failure) {
      reportStorageFailure(failure)
      setRefusals(value => value + 1)
      setError(failureText(failure, 'The terminal could not be opened.'))
    } finally {
      setBusy(null)
      restore()
    }
  }

  const close = async (terminal: CodingTerminal) => {
    const restore = restoreAfterAction()
    setError(null)
    if (endedCurrent && endedCurrent.terminal.id === terminal.id && !(views ?? []).some(view => view.id === terminal.id)) {
      setEnded(items => items.filter(item => item.terminal.id !== terminal.id))
      restore()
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
      restore()
    }
  }

  const onEnded = useCallback((terminal: CodingTerminal, final: InteractiveTerminalEvent | null) =>
    setEnded(items => items.some(item => item.terminal.id === terminal.id) ? items : [...items, { terminal, final }]), [])

  return <div className="coding-pane-content coding-terminal-pane">
    <div className="coding-pane-toolbar coding-terminal-toolbar" ref={toolbar}>
      {shown.length > 0 && <div aria-label="Terminals" className="coding-terminal-tabs" role="tablist">
        {shown.map((terminal, index) => <button aria-controls={`${baseId}-panel-${terminal.id}`} aria-selected={terminal.id === current?.id}
          id={`${baseId}-tab-${terminal.id}`} key={terminal.id} onClick={() => setSelected(terminal.id)} onKeyDown={onTabKey}
          ref={element => { if (element) tabRefs.current.set(terminal.id, element); else tabRefs.current.delete(terminal.id) }}
          role="tab" tabIndex={terminal.id === current?.id ? 0 : -1} type="button">
          <Icon name="terminal" /><span>Terminal {index + 1}</span>
          {terminal.readOnly && <span className="coding-terminal-badge">Read-only</span>}
          {ended.some(item => item.terminal.id === terminal.id) && <span className="coding-terminal-badge">Ended</span>}
        </button>)}
      </div>}
      <button aria-describedby={atLimit && !offline ? `${baseId}-limit` : undefined} className="secondary-button"
        disabled={busy !== null || atLimit || views === null || offline} onClick={() => { void open() }}
        title={offline ? 'The worktree is on the offline share.' : atLimit ? `A conversation has at most ${MAX_CODING_TERMINALS} open terminals` : undefined}
        type="button">
        <Icon name="plus" />{busy === 'opening' ? 'Opening…' : 'New terminal'}
      </button>
      {current && <button aria-describedby={`${baseId}-tab-${current.id}`} className="secondary-button" disabled={busy !== null}
        key={current.id} onClick={() => { void close(current) }} type="button">
        <Icon name="close" />{busy === 'closing' ? 'Closing…' : endedCurrent && !(views ?? []).some(view => view.id === current.id) ? 'Dismiss' : 'Close'}
      </button>}
    </div>
    {atLimit && !offline && <p className="muted coding-terminal-hint" id={`${baseId}-limit`} role="status">
      Limit of {MAX_CODING_TERMINALS} open terminals reached. Close one to start another.
    </p>}
    <ExecutionQuarantineNotice after={refusals} />
    {error && <p className="coding-notice danger compact" role="alert">{error}</p>}
    {!readError && (error || current && current.state !== 'open') && <button className="secondary-button"
      disabled={reading || busy !== null} onClick={() => { setError(null); setAttempt(value => value + 1) }} type="button">
      {reading ? 'Refreshing…' : 'Refresh terminals'}</button>}
    {readError && <PaneError message={readError} retry={() => { setReadError(null); setAttempt(value => value + 1) }} />}
    {views === null && !readError && <p className="muted pane-status" role="status">Reading terminals…</p>}
    {views !== null && shown.length === 0 && <div className="coding-terminal-empty">
      <p>No terminal is open. A terminal runs Bash in this conversation's worktree with the agent's command environment.</p>
      {mode === 'plan' && <p className="muted">Plan mode: new terminals have a read-only worktree.</p>}
    </div>}
    {/* Every shown terminal stays mounted, so switching keeps each one's screen and stream. */}
    {shown.map(terminal => <TerminalView conversationId={conversationId} hidden={terminal.id !== current?.id} key={terminal.id}
      onEnded={onEnded} panel={{ id: `${baseId}-panel-${terminal.id}`, 'aria-labelledby': `${baseId}-tab-${terminal.id}`, role: 'tabpanel' }}
      terminal={terminal} />)}
    <p className="muted coding-terminal-hint">
      The sandbox applies, but deny rules do not check your input. Terminals close after 15 minutes without input
      while no page shows them, after one hour, or when the server restarts. Press Esc then Tab to move focus out of the terminal.
    </p>
  </div>
}

function TerminalView({ conversationId, terminal, hidden, onEnded, panel }: {
  conversationId: string
  terminal: CodingTerminal
  hidden: boolean
  /** The tab panel's identity: the view is the panel of its terminal's tab. */
  panel: { id: string; 'aria-labelledby': string; role: 'tabpanel' }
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
    return <div {...panel} className="pane-error" hidden={hidden}><p role={terminal.state === 'starting' ? 'status' : 'alert'}>{terminal.cleanupError
      ?? (terminal.state === 'starting' ? 'The terminal is starting…' : 'The terminal is not running.')}</p></div>
  const session = terminal.session
  return <div {...panel} className="coding-terminal-view interactive-terminal-view" hidden={hidden}>
    <p aria-live="polite" className={`interactive-terminal-state ${status}`}>
      {terminalStatusText(status, terminal.readOnly, final ? { status: final.status, exitCode: final.exitCode } : null)}
    </p>
    {inputError && <p className="coding-terminal-input-error" role="alert">{inputError}</p>}
    <TerminalSurface columns={session.columns}
      eventsPath={cursor => codingPaths.terminalEvents(conversationId, terminal.id, cursor)}
      input={input} onStatus={onStatus}
      regionLabel={status === 'ended' ? 'Ended terminal output' : `Terminal${terminal.readOnly ? ' (read-only worktree)' : ''}; type to send input`}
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
