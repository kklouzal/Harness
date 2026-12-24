import { createContext, createElement, useContext, type Ref } from 'react'

/** A picture or video a conversation shows small, and the viewer (MediaViewer.tsx) large. */
export type ViewableMedia = {
  kind: 'image' | 'video'
  /** The file's name, or what it is when it has none. */
  name: string
  source: string
  download: string
  /** The name `download` is saved under, where its response names none. */
  fileName?: string
}

/** Shows media in the page's viewer. */
export const MediaViewerContext = createContext<(media: ViewableMedia) => void>(() => { throw new Error('Media needs a MediaViewerProvider.') })

/** The small picture, or the video's first frame, as the button that opens it in the viewer. */
export function MediaThumbnail({ media, onError, ref }: { media: ViewableMedia; onError: () => void; ref?: Ref<HTMLButtonElement> }) {
  const view = useContext(MediaViewerContext)
  const { kind, name, source } = media
  return createElement('button', { 'aria-haspopup': 'dialog', className: 'media-thumbnail', onClick: () => view(media), ref,
    title: kind === 'image' ? 'Enlarge' : 'Play', type: 'button' },
  kind === 'image'
    ? createElement('img', { alt: name, className: 'attachment-image', loading: 'lazy', onError, src: source })
    : createElement('video', { 'aria-label': name, className: 'attachment-video', onError, playsInline: true, preload: 'metadata', src: source }),
  // A play mark; the CSP allows no image from a style sheet.
  kind === 'video' && createElement('svg', { 'aria-hidden': true, className: 'media-play', focusable: false, viewBox: '0 0 24 24' },
    createElement('path', { d: 'M9 6.5v11l9-5.5z' })))
}
