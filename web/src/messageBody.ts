import { wikiLinkPath } from './wikiNavigation.ts'
import { createElement, memo, useEffect, useRef, useState, type ReactNode } from 'react'
import ReactMarkdown, { defaultUrlTransform, type Components } from 'react-markdown'
import remarkGfm from 'remark-gfm'

type MessageBodyKind = 'assistant' | 'wiki' | 'plain'
type MessageBodyProps = { content: string; kind: MessageBodyKind; onWikiNavigate?: (path: string) => void }

// ReactMarkdown parses its source on every render. Stable plugin/component inputs plus
// memo() mean a parent re-render (for example each streamed delta) re-parses only bodies
// whose props changed. Pass a stable onWikiNavigate to keep wiki bodies memoized too.
const remarkPlugins = [remarkGfm]

const externalLink = (href: string | undefined, props: object, children: ReactNode) =>
  createElement('a', { ...props, ...(href ? { href } : {}), target: '_blank', rel: 'noopener noreferrer' }, children)

const overflows = (element: HTMLElement) =>
  element.scrollWidth > element.clientWidth || element.scrollHeight > element.clientHeight

/** A block that becomes a named, keyboard-focusable region only while its content
 * overflows (WCAG 2.1.1 scrollable regions). Overflow is read on resize via
 * ResizeObserver and, when `contentKey` changes (a streamed block can widen without its
 * box resizing), in the next animation frame, so commits never force a layout.
 * A block inside a closed <details> is not rendered: it is never read here (Chromium
 * would force style and layout of that hidden subtree for each read, a whole-document
 * pass per block when older history mounts many collapsed tool rows). Opening the
 * details renders it, and the ResizeObserver's observation then measures it. */
export function KeyboardScrollable({ as, label, className, contentKey, children, ...props }: {
  as: 'pre' | 'div'; label: string; className?: string | undefined; contentKey?: unknown; children?: ReactNode
} & Record<string, unknown>): ReactNode {
  const ref = useRef<HTMLElement>(null)
  const [scrollable, setScrollable] = useState(false)
  useEffect(() => {
    const element = ref.current
    if (!element) return
    const observer = new ResizeObserver(() => setScrollable(overflows(element)))
    observer.observe(element)
    return () => observer.disconnect()
  }, [])
  useEffect(() => {
    const element = ref.current
    if (!element || element.closest('details:not([open])')) return
    // One read in the next frame's own layout, coalesced across streamed commits.
    const frame = requestAnimationFrame(() => setScrollable(overflows(element)))
    return () => cancelAnimationFrame(frame)
  }, [contentKey])
  return createElement(as, {
    ...props, ref, ...(className ? { className } : {}),
    ...(scrollable ? { tabIndex: 0, role: 'region', 'aria-label': label } : {}),
  }, children)
}

const sharedComponents: Components = {
  img: ({ alt }) => alt || 'Image',
  pre: ({ children, node, ...props }) => createElement(KeyboardScrollable,
    { ...props, as: 'pre', label: 'Code block', contentKey: node?.position?.end.offset }, children),
  table: ({ children, node, ...props }) => createElement(
    KeyboardScrollable,
    { as: 'div', className: 'assistant-message-table-scroll', label: 'Table', contentKey: node?.position?.end.offset },
    createElement('table', props, children),
  ),
}

const assistantComponents: Components = {
  ...sharedComponents,
  a: ({ children, href, node: _node, ...props }) => externalLink(href, props, children),
}

const wikiComponents = (onWikiNavigate: ((path: string) => void) | undefined): Components => ({
  ...sharedComponents,
  a: ({ children, href, node: _node, ...props }) => {
    const path = wikiLinkPath(href)
    if (path === null) return externalLink(href, props, children)
    return createElement('button', {
      type: 'button', className: 'wiki-internal-link', disabled: !onWikiNavigate,
      onClick: () => onWikiNavigate?.(path), title: path,
    }, children)
  },
})

const wikiUrlTransform = (url: string) => wikiLinkPath(url) !== null ? url : defaultUrlTransform(url)

function MessageBodyContent({ content, kind, onWikiNavigate }: MessageBodyProps): ReactNode {
  if (kind === 'plain') {
    return createElement('p', { className: 'plain-message-body' }, content)
  }
  const wiki = kind === 'wiki'
  return createElement(
    'div',
    { className: wiki ? 'assistant-message-body wiki-markdown-body' : 'assistant-message-body' },
    createElement(ReactMarkdown, {
      remarkPlugins,
      urlTransform: wiki ? wikiUrlTransform : defaultUrlTransform,
      components: wiki ? wikiComponents(onWikiNavigate) : assistantComponents,
    }, content),
  )
}

export const MessageBody = memo(MessageBodyContent)
