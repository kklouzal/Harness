import { createContext, createElement, Fragment, useContext, useEffect, useState, type DragEvent } from 'react'

// Attaching a file that a conversation shows to the next message, by dragging it into the chat or with a button. The server
// has the file and makes the copy (docs/media.md "Attach a file again"), so the browser only names it.

/** A file of a message, or what a tool call made or viewed. */
export type AttachableFile = { attachmentId: string } | { toolExecutionId: string }

export type MessageAttaching = {
  /** Attaches the file to the message that is being written; resolves to why not, or null. */
  attach: (file: AttachableFile) => Promise<string | null>
  /** What the button says when it is done. */
  done: string
}

/** Null where there is no message to attach to, as in a cron job's history. */
export const MessageAttachingContext = createContext<MessageAttaching | null>(null)

const DRAG_TYPE = 'application/x-harness-file'

export const bringsAttachableFile = (transfer: DataTransfer) => transfer.types.includes(DRAG_TYPE)

/** The dragged file, during its drop. */
export function attachableFileOf(transfer: DataTransfer): AttachableFile | null {
  try {
    const { attachmentId, toolExecutionId } = JSON.parse(transfer.getData(DRAG_TYPE)) as Record<string, unknown>
    return typeof attachmentId === 'string' ? { attachmentId } : typeof toolExecutionId === 'string' ? { toolExecutionId } : null
  } catch {
    return null
  }
}

/** The props of an element that stands for the file and can be dragged into the chat. */
export function useAttachableDrag(file: AttachableFile | undefined) {
  const attaching = useContext(MessageAttachingContext)
  if (!attaching || !file) return {}
  return { draggable: true, onDragStart: (event: DragEvent) => event.dataTransfer.setData(DRAG_TYPE, JSON.stringify(file)) }
}

/** The same without dragging, for the keyboard and for touch. `name` tells several files in one place apart. */
export function AttachToMessage({ file, name, attaching, className }: {
  file: AttachableFile
  name?: string
  /** For a place outside the chat's context (the viewer). */
  attaching?: MessageAttaching | null
  className?: string
}) {
  const context = useContext(MessageAttachingContext)
  const { attach, done } = attaching ?? context ?? {}
  const [state, setState] = useState<'ready' | 'busy' | 'done' | { problem: string }>('ready')
  useEffect(() => {
    if (state !== 'done') return
    const timer = setTimeout(() => setState('ready'), 4_000)
    return () => clearTimeout(timer)
  }, [state])
  if (!attach) return null
  const run = async () => {
    if (state === 'busy') return
    setState('busy')
    const problem = await attach(file)
    setState(problem === null ? 'done' : { problem })
  }
  return createElement(Fragment, null,
    createElement('button', { 'aria-disabled': state === 'busy' || undefined, 'aria-label': name && state === 'ready' ? `Attach ${name} to your message` : undefined,
      className, onClick: () => void run(), title: 'Attach it to your message. You can also drag it there.', type: 'button' },
    state === 'busy' ? 'Attaching…' : state === 'done' ? done : name ? 'Attach' : 'Attach to message'),
    createElement('span', { className: 'visually-hidden', role: 'status' }, state === 'done' ? 'Attached to your message' : ''),
    typeof state === 'object' && createElement('small', { className: 'attach-problem', role: 'alert' }, state.problem))
}
