import { useEffect, useRef, useState } from 'react'
import { attachableFileOf, bringsAttachableFile, type AttachableFile } from './attachableFile.ts'
import { Icon } from './icons.tsx'
import { useStableCallback } from './workspaceControls.ts'

const FOLDER_DROP_REFUSAL = 'Folders cannot be attached. Drop the files themselves, or a zip file.'
const EMPTY_DROP_REFUSAL = 'Nothing was attached: the dropped item is not a file this browser can read.'

/** What a drop brought: its files, or why none of them can be attached. A folder arrives as a file that cannot be read,
 * so one refuses the whole drop, as one unusable file refuses a chosen batch. Read it during the event. */
function droppedFiles(transfer: DataTransfer): { files: File[] } | { refusal: string } {
  if (Array.from(transfer.items).some((item) => item.kind === 'file' && item.webkitGetAsEntry?.()?.isDirectory)) return { refusal: FOLDER_DROP_REFUSAL }
  const files = Array.from(transfer.files)
  return files.length > 0 ? { files } : { refusal: EMPTY_DROP_REFUSAL }
}

/** The element a drag is over; Firefox can name a text node. */
const elementUnder = (event: DragEvent) => event.target instanceof Element ? event.target : event.target instanceof Node ? event.target.parentElement : null

/** Takes files dropped anywhere on the pane it is rendered in (its parent element, a flex column), from outside or from
 * what the chat shows, and shows during the drag that they can be dropped, or why not. Outside the pane a dropped file is
 * ignored: the browser would open it in place of Harness. */
export function ConversationFileDrop({ blocked, onFiles, onShownFile, onRefused }: {
  /** Why this pane takes no files now, or null. It can change during a drag. */
  blocked: string | null
  /** Stable, as the other two are: another function would start the drag's state over. */
  onFiles: (files: File[]) => void
  /** A file that Harness has already (attachableFile.ts). */
  onShownFile: (file: AttachableFile) => void
  onRefused: (reason: string) => void
}) {
  const anchor = useRef<HTMLDivElement>(null)
  // The height of the pane's visible part while the hint covers it, or null.
  const [height, setHeight] = useState<number | null>(null)
  const isBlocked = useStableCallback(() => blocked !== null)

  useEffect(() => {
    const pane = anchor.current?.parentElement
    if (!pane) return
    // An image or link dragged from this page can also offer a file; it is not one the user brings, also when the drag
    // leaves the page and comes back. What the chat can attach says so itself.
    let ownDrag = false
    // An element is entered before the one the drag came from is left, so leaving this one means leaving the page.
    let entered: EventTarget | null = null
    const ended = () => {
      ownDrag = false
      setHeight(null)
    }
    // A pointer moves on the page only once no drag is on: that ends one whose `dragend` or `dragleave` never came (its
    // element was removed, or the browser sent none). Adding the same listener again changes nothing.
    const endOnMove = () => window.addEventListener('pointermove', ended, { capture: true, once: true })
    const start = () => {
      ownDrag = true
      endOnMove()
    }
    const bringsFiles = (event: DragEvent) => event.dataTransfer !== null
      && (bringsAttachableFile(event.dataTransfer) || !ownDrag && event.dataTransfer.types.includes('Files'))
    // A dialog over the pane is not the pane, though it can be inside its element.
    const onPane = (event: DragEvent) => {
      const element = elementUnder(event)
      return pane.contains(element) && !element!.closest('dialog')
    }
    const over = (event: DragEvent) => {
      entered = event.target
      if (!bringsFiles(event)) return
      if (onPane(event)) {
        event.preventDefault()
        event.dataTransfer!.dropEffect = isBlocked() ? 'none' : 'copy'
        endOnMove()
        setHeight(pane.clientHeight)
        return
      }
      setHeight(null)
      // Another drop target has taken it (Feedback's screenshot), or a file input takes it itself.
      if (event.defaultPrevented || elementUnder(event)?.closest('input[type="file"]')) return
      event.preventDefault()
      event.dataTransfer!.dropEffect = 'none'
    }
    const leave = (event: DragEvent) => { if (event.target === entered) setHeight(null) }
    const drop = (event: DragEvent) => {
      const files = bringsFiles(event)
      ended()
      if (!files || event.defaultPrevented) return
      if (!onPane(event)) {
        if (!elementUnder(event)?.closest('input[type="file"]')) event.preventDefault()
        return
      }
      event.preventDefault()
      if (isBlocked()) return
      if (bringsAttachableFile(event.dataTransfer!)) {
        const file = attachableFileOf(event.dataTransfer!)
        if (file) onShownFile(file)
        return
      }
      const dropped = droppedFiles(event.dataTransfer!)
      if ('refusal' in dropped) onRefused(dropped.refusal)
      else onFiles(dropped.files)
    }
    window.addEventListener('dragstart', start)
    window.addEventListener('dragend', ended)
    window.addEventListener('dragenter', over)
    window.addEventListener('dragover', over)
    window.addEventListener('dragleave', leave)
    window.addEventListener('drop', drop)
    return () => {
      ended()
      window.removeEventListener('pointermove', ended, true)
      window.removeEventListener('dragstart', start)
      window.removeEventListener('dragend', ended)
      window.removeEventListener('dragenter', over)
      window.removeEventListener('dragover', over)
      window.removeEventListener('dragleave', leave)
      window.removeEventListener('drop', drop)
    }
  }, [isBlocked, onFiles, onRefused, onShownFile])

  return (
    <div aria-hidden="true" className="file-drop-anchor" ref={anchor}>
      {height !== null && <div className="file-drop" data-blocked={blocked !== null || undefined} style={{ height }}>
        <p><Icon name={blocked ? 'close' : 'paperclip'} />{blocked ?? 'Drop files to attach them to your message'}</p>
      </div>}
    </div>
  )
}
