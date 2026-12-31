import { useContext, useEffect, useRef, useState } from 'react'
import { api } from './appApi.ts'
import type { ToolExecution } from './appTypes.ts'
import { BackgroundCommandContext, backgroundMovePath, mayMoveToBackground } from './backgroundCommand.ts'
import { isRecord } from './jsonValues.ts'

// Most commands end before the first one, and are never asked about. A command whose environment still starts can move later.
const ASK_AFTER_MS = [2_000, 8_000, 30_000] as const

/** "Run in background" on a running call that can move there, and Cancel once it runs there. Outside the collapsible tool rows, so a collapsed
 * group still offers both. */
export function BackgroundCommand({ tool }: { tool: ToolExecution }) {
  const actions = useContext(BackgroundCommandContext)
  const conversationId = actions?.conversationId ?? null
  const running = mayMoveToBackground(tool)
  const inBackground = tool.background?.completedAt === null
  const [available, setAvailable] = useState(false)
  const [moving, setMoving] = useState(false)
  const [error, setError] = useState<string | null>(null)
  const line = useRef<HTMLDivElement>(null)

  useEffect(() => {
    if (!running || conversationId === null) return
    const controller = new AbortController()
    let timer = 0
    // Only the server knows whether this call can move, and from when on. Without a yes there is no button.
    const ask = (attempt: number) => {
      timer = window.setTimeout(() => {
        api<unknown>(backgroundMovePath(conversationId, tool.id), { signal: controller.signal })
          .then((value) => isRecord(value) && value.available === true, () => false)
          .then((offered) => {
            if (controller.signal.aborted) return
            setAvailable(offered)
            if (!offered) ask(attempt + 1)
          })
      }, ASK_AFTER_MS[Math.min(attempt, ASK_AFTER_MS.length - 1)])
    }
    ask(0)
    return () => { window.clearTimeout(timer); controller.abort() }
  }, [conversationId, running, tool.id])

  if (!actions || conversationId === null || !(running && available) && !inBackground) return null

  async function move() {
    if (moving || conversationId === null) return
    setMoving(true)
    setError(null)
    try {
      await api<unknown>(backgroundMovePath(conversationId, tool.id), { method: 'POST' })
      // The button goes away with the row's update; keep the keyboard here.
      line.current?.focus()
    } catch (reason) {
      setError(reason instanceof Error ? reason.message : 'It could not be moved to the background.')
      setMoving(false)
    }
  }

  const command = tool.command ?? tool.providerToolName ?? 'command'
  const notice = actions.notice?.jobId === tool.id ? actions.notice : null
  return <div className="background-command" ref={line} role="group" aria-label={`Command ${command}`} tabIndex={-1}>
    <span>{!inBackground ? 'Running' : tool.background?.status === 'queued' ? 'Waiting to start in the background' : 'Running in the background'}</span>
    <code title={command}>{command}</code>
    {inBackground
      ? <button className="secondary-button" disabled={actions.cancellingJobId !== null} onClick={() => actions.cancel(tool.id)} type="button">
        {actions.cancellingJobId === tool.id ? 'Cancelling…' : 'Cancel'}</button>
      : <button className="secondary-button" disabled={moving} onClick={() => void move()} type="button"
        title="It keeps running. The agent goes on without waiting and gets the result when it ends.">
        {moving ? 'Moving…' : 'Run in background'}</button>}
    {error && <p role="alert">{error}</p>}
    {notice?.error && <p role="alert">{notice.error}</p>}
  </div>
}
