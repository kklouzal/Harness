import { memo, useContext, useEffect, useLayoutEffect, useRef, useState } from 'react'
import type { LiveToolCallStart } from './appState.ts'
import { ArrivingPlainText } from './arrivingText.ts'
import { LiveToolCallContext, useRecordedCallText, useWrittenCall } from './liveToolCalls.ts'
import { KeyboardScrollable } from './messageBody.ts'
import type { WrittenText } from './writtenArguments.ts'

/**
 * Whether a group of tool calls is open: as the page's setting says, until the person changes it. What they chose for calls that
 * were still being written holds for the recorded group that takes their place.
 */
export function useToolGroupDisclosure(expandTools: boolean, calls: readonly { runId: string; providerCallId: string | null }[]) {
  const live = useContext(LiveToolCallContext)
  const [open, setOpen] = useState(() => live?.isOpen(calls) ?? expandTools)
  const setting = useRef(expandTools)
  useEffect(() => {
    if (setting.current === expandTools) return
    setting.current = expandTools
    setOpen(expandTools)
  }, [expandTools])
  return [open, setOpen] as const
}

/** The calls a provider is writing now: which tool, and its arguments as they come. The recorded calls take their place. */
export const LiveToolCallGroup = memo(function LiveToolCallGroup({ toolCalls, expandTools }: { toolCalls: LiveToolCallStart[]; expandTools: boolean }) {
  const live = useContext(LiveToolCallContext)
  const [open, setOpen] = useToolGroupDisclosure(expandTools, toolCalls)
  useEffect(() => live?.setOpen(toolCalls, open === expandTools ? null : open), [expandTools, live, open, toolCalls])
  const latest = toolCalls.at(-1)!
  return (
    <article className="tool-group tool-group-composing" aria-label={toolCalls.length === 1 ? `${latest.name} call being written` : `${toolCalls.length} tool calls being written`}>
      <details open={open} onToggle={(event) => setOpen(event.currentTarget.open)}>
        <summary><LiveToolCallLine count={toolCalls.length} toolCall={latest} /></summary>
        {open && <div className="tool-group-children">
          {toolCalls.map((toolCall) => <LiveToolCallBubble key={`${toolCall.runId}:${toolCall.call ?? toolCall.providerCallId}`} toolCall={toolCall} />)}
        </div>}
      </details>
    </article>
  )
})

/** From here on a call's size says something: a command is read, a file is counted. */
const COUNTED_CHARACTERS = 200

const size = (written: WrittenText | null) => written && written.characters >= COUNTED_CHARACTERS
  ? <span className="tool-call-size"> · {written.characters.toLocaleString()} characters</span> : null

/** The newest call in one line, which keeps its height while it grows. */
function LiveToolCallLine({ count, toolCall }: { count: number; toolCall: LiveToolCallStart }) {
  const written = useWrittenCall(toolCall.runId, toolCall.call)
  return <span className="tool-call-line">
    <span>{count > 1 ? `Writing ${count} tool calls · ` : 'Writing '}{toolCall.name}{written?.headline ? ` · ${written.headline}` : '…'}</span>
    {size(written)}
  </span>
}

/** Built like the recorded call's row (ToolBubble), line for line, so that one takes its place without a jump. */
function LiveToolCallBubble({ toolCall }: { toolCall: LiveToolCallStart }) {
  const written = useWrittenCall(toolCall.runId, toolCall.call)
  return (
    <article className="tool-bubble tool-call-started" aria-label={`${toolCall.name} call being written`}>
      <details open>
        <summary>{toolCall.name} · {toolCall.recorded ? 'written' : 'being written'}</summary>
        <p className="tool-phase-note">{toolCall.recorded ? 'Handed to Harness.' : 'The model is writing this call…'}</p>
        <WrittenArguments written={written} />
        <p className="written-count">{(written?.characters ?? 0).toLocaleString()} characters</p>
      </details>
    </article>
  )
}

/** What the model wrote of a recorded call that has not finished: shown at once, without a read. */
export function RecordedCallText({ runId, providerCallId, running }: { runId: string; providerCallId: string; running: boolean }) {
  return <WrittenArguments written={useRecordedCallText(runId, providerCallId, running)} />
}

/** Grows at its end and stays there, unless the person scrolled up in it. Closed lines are blocks of their own, so more text lays out only the last one. */
function WrittenArguments({ written }: { written: WrittenText | null }) {
  const end = useRef<HTMLSpanElement>(null)
  const atEnd = useRef(true)
  const shown = written !== null && (written.open !== '' || written.chunks.length > 0)
  // A recorded row that takes the place of a live one, or a group that is opened, begins with text that was there before.
  const [stood] = useState(shown)
  useLayoutEffect(() => {
    const box = end.current?.parentElement
    if (box && atEnd.current) box.scrollTop = box.scrollHeight
  }, [written])
  if (!shown) return null
  return <KeyboardScrollable as="pre" className="written-arguments" contentKey={written.characters} label="Arguments of the call"
    onScroll={(event: { currentTarget: HTMLElement }) => {
      const box = event.currentTarget
      atEnd.current = box.scrollHeight - box.scrollTop - box.clientHeight < 24
    }}>
    {written.chunks.map((chunk, index) => <WrittenChunk key={chunk.id} omitted={index === 0 ? written.omitted : 0} text={chunk.text} />)}
    {/* Anew for each closed chunk, as what stays open then was there before. */}
    <span ref={end}><ArrivingPlainText as="span" key={written.chunks.at(-1)?.id ?? -1} standing={stood || written.chunks.length > 0} text={written.open} /></span>
  </KeyboardScrollable>
}

const WrittenChunk = memo(function WrittenChunk({ text, omitted }: { text: string; omitted: number }) {
  return <>
    <span className="written-chunk">{text === '' ? '\n' : text}</span>
    {omitted > 0 && <span className="written-gap">… {omitted.toLocaleString()} characters not shown …</span>}
  </>
})
