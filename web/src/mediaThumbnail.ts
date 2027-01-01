import { createContext, createElement, useContext, type Ref } from 'react'
import { MessageAttachingContext, useAttachableDrag, type AttachableFile, type MessageAttaching } from './attachableFile.ts'

/** A picture or video a conversation shows small, and the viewer (MediaViewer.tsx) large. */
export type ViewableMedia = {
  kind: 'image' | 'video'
  /** The file's name, or what it is when it has none. */
  name: string
  source: string
  download: string
  /** The name `download` is saved under, where its response names none. */
  fileName?: string
  /** What the message box can take of it. */
  file?: AttachableFile
}

/** The viewer is outside the chat, so it gets the chat's way to attach what it shows. */
export type ShownMedia = ViewableMedia & { attaching: MessageAttaching | null }

/** Shows media in the page's viewer. */
export const MediaViewerContext = createContext<(media: ShownMedia) => void>(() => { throw new Error('Media needs a MediaViewerProvider.') })

/** The small picture, or the video's first frame, as the button that opens it in the viewer. */
export function MediaThumbnail({ media, onError, ref }: { media: ViewableMedia; onError: () => void; ref?: Ref<HTMLButtonElement> }) {
  const view = useContext(MediaViewerContext)
  const attaching = useContext(MessageAttachingContext)
  const drag = useAttachableDrag(media.file)
  const { kind, name, source } = media
  return createElement('button', { 'aria-haspopup': 'dialog', className: 'media-thumbnail', onClick: () => view({ ...media, attaching }), ref,
    title: (kind === 'image' ? 'Enlarge' : 'Play') + ('draggable' in drag ? '. You can also drag it into the message box.' : ''), type: 'button', ...drag },
  kind === 'image'
    ? createElement('img', { alt: name, className: 'attachment-image', loading: 'lazy', onError, src: source })
    : createElement('video', { 'aria-label': name, className: 'attachment-video', onError, playsInline: true, preload: 'metadata', src: source }),
  // A play mark; the CSP allows no image from a style sheet.
  kind === 'video' && createElement('svg', { 'aria-hidden': true, className: 'media-play', focusable: false, viewBox: '0 0 24 24' },
    createElement('path', { d: 'M9 6.5v11l9-5.5z' })))
}
