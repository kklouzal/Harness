import { useEffect, useLayoutEffect, useRef, useState, type MouseEvent, type ReactNode } from 'react'
import { Dialog } from './AppPrimitives.tsx'
import { AttachToMessage } from './attachableFile.ts'
import { MediaViewerContext, type ShownMedia } from './mediaThumbnail.ts'

/** Shows the media its thumbnails open, large and over the page. It closes when `view`, what the page shows, changes. */
export function MediaViewerProvider({ view, children }: { view: string; children: ReactNode }) {
  const [shown, setShown] = useState<ShownMedia | null>(null)
  useEffect(() => setShown(null), [view])
  return <MediaViewerContext value={setShown}>
    {children}
    {shown && <MediaViewer close={() => setShown(null)} media={shown} />}
  </MediaViewerContext>
}

function MediaViewer({ media, close }: { media: ShownMedia; close: () => void }) {
  const [failed, setFailed] = useState(false)
  // An image first fits the window; one with more pixels than that can be shown at its actual size, which then scrolls.
  const [reduced, setReduced] = useState(false)
  const [actual, setActual] = useState(false)
  const stage = useRef<HTMLDivElement>(null)
  const image = useRef<HTMLImageElement>(null)
  // The part of the image to show at actual size, as shares of its width and height: where it was clicked, or its middle.
  const point = useRef({ x: 0.5, y: 0.5 })
  useEffect(() => {
    const element = image.current
    if (!element || actual) return
    // Also runs when the image has loaded, which gives it its size.
    const observer = new ResizeObserver(() => setReduced(element.naturalWidth > element.clientWidth + 1))
    observer.observe(element)
    return () => observer.disconnect()
  }, [actual])
  useLayoutEffect(() => {
    const element = stage.current
    if (!element || !actual) return
    element.scrollLeft = point.current.x * element.scrollWidth - element.clientWidth / 2
    element.scrollTop = point.current.y * element.scrollHeight - element.clientHeight / 2
  }, [actual])
  // A double click on the thumbnail opens the viewer with its first click; the second lands in it and does nothing.
  const zoom = (event: MouseEvent<HTMLImageElement>) => {
    if (event.detail > 1) return
    const box = event.currentTarget.getBoundingClientRect()
    point.current = { x: (event.clientX - box.left) / box.width, y: (event.clientY - box.top) / box.height }
    setActual(!actual)
  }
  return <Dialog className="media-viewer" onClose={close} size="large" title={media.name}
    footer={<>
      {(reduced || actual) && !failed && <button aria-pressed={actual} onClick={() => {
        point.current = { x: 0.5, y: 0.5 }
        setActual(!actual)
      }} type="button">Actual size</button>}
      {media.file && media.attaching && <AttachToMessage attaching={media.attaching} file={media.file} />}
      <a className="button-link" href={media.source} rel="noopener noreferrer" target="_blank">Open in new tab</a>
      <a className="button-link" download={media.fileName ?? true} href={media.download}>Download</a>
    </>}>
    {/* The room beside a picture closes the viewer, as the backdrop does; a video leaves none. At actual size the keyboard can scroll it. */}
    <div className="media-viewer-stage" data-actual={actual || undefined} ref={stage}
      {...(actual ? { tabIndex: 0, role: 'region', 'aria-label': 'Picture at actual size' } : {})}
      onClick={(event) => { if (event.target === event.currentTarget && event.detail < 2) close() }}>
      {failed ? <p role="status">Your browser could not display this file. You can download it.</p>
        : media.kind === 'image'
          ? <img alt={media.name} data-reduced={reduced || undefined} onClick={reduced || actual ? zoom : undefined}
            onError={() => setFailed(true)} ref={image} src={media.source} />
          : <video aria-label={media.name} autoPlay controls data-autofocus onError={() => setFailed(true)} playsInline src={media.source} />}
    </div>
  </Dialog>
}
