import { wikiLinkPath } from './wikiNavigation.ts'
import { createElement, memo, useEffect, useLayoutEffect, useRef, useState, type MouseEvent, type ReactNode } from 'react'
import ReactMarkdown, { defaultUrlTransform, type Components, type Options } from 'react-markdown'
import remarkGfm from 'remark-gfm'
import { CopyButton } from './CopyButton.ts'
import { useArrivingText } from './arrivingText.ts'

type MessageBodyKind = 'assistant' | 'message' | 'wiki' | 'plain'
type MessageBodyProps = { content: string; kind: MessageBodyKind; onWikiNavigate?: (path: string) => void }

// ReactMarkdown parses its source on every render. Stable plugin/component inputs plus
// memo() mean a parent re-render (for example each streamed delta) re-parses only bodies
// whose props changed. Pass a stable onWikiNavigate to keep wiki bodies memoized too.
const remarkPlugins: NonNullable<Options['remarkPlugins']> = [remarkGfm]

const externalLink = (href: string | undefined, props: object, children: ReactNode) =>
  createElement('a', { ...props, ...(href ? { href } : {}), target: '_blank', rel: 'noopener noreferrer' }, children)

/** Footnote links (GFM) lead to the note and back inside the same text. The page's own fragment is its route, and several
 * messages can each have a note 1, so the target is found and focused here instead of being navigated to. */
const FOOTNOTE_LINK = '#user-content-fn'
const footnoteLink = (href: string, props: object, children: ReactNode) => createElement('a', { ...props, href,
  onClick: (event: MouseEvent<HTMLAnchorElement>) => {
    event.preventDefault()
    // The renderer writes a note's label with the same escapes into the link and the id.
    const id = href.slice(1)
    const target = [...event.currentTarget.closest('.assistant-message-body')?.querySelectorAll<HTMLElement>('[id]') ?? []].find((element) => element.id === id)
    if (!target) return
    if (target.tabIndex < 0) target.tabIndex = -1
    target.focus()
  } }, children)

const link = (href: string | undefined, props: object, children: ReactNode) =>
  href?.startsWith(FOOTNOTE_LINK) ? footnoteLink(href, props, children) : externalLink(href, props, children)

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

/** A code block with a Copy action for its text. */
function CodeBlock({ children, contentKey, props }: { children?: ReactNode; contentKey: unknown; props: Record<string, unknown> }): ReactNode {
  const ref = useRef<HTMLDivElement>(null)
  return createElement('div', { className: 'code-block', ref },
    createElement(KeyboardScrollable, { ...props, as: 'pre', label: 'Code block', contentKey }, children),
    createElement(CopyButton, { className: 'code-copy', label: 'Copy code', text: () => ref.current?.querySelector('pre')?.textContent ?? '' }))
}

// The page has one h1 (the product) and h2 view titles. Markdown headings in a chat message are part of that
// message, so they sit below them in the outline: `#` is an h3, `##` an h4, and so on down to h6. The written level
// stays in `data-level`, which the styles size by. Chat passes `kind: 'message'`; a document shown on its own (a wiki
// page, a dialog's plan) keeps its headings.
const heading = (level: 1 | 2 | 3 | 4 | 5 | 6): NonNullable<Components['h1']> => ({ children, node: _node, ...props }) =>
  createElement(`h${Math.min(6, level + 2)}`, { ...props, 'data-level': level }, children)

const demotedHeadings: Components = { h1: heading(1), h2: heading(2), h3: heading(3), h4: heading(4), h5: heading(5), h6: heading(6) }

const sharedComponents: Components = {
  img: ({ alt }) => alt || 'Image',
  pre: ({ children, node, ...props }) => createElement(CodeBlock, { contentKey: node?.position?.end.offset, props }, children),
  table: ({ children, node, ...props }) => createElement(
    KeyboardScrollable,
    { as: 'div', className: 'assistant-message-table-scroll', label: 'Table', contentKey: node?.position?.end.offset },
    createElement('table', props, children),
  ),
}

const assistantComponents: Components = {
  ...sharedComponents,
  a: ({ children, href, node: _node, ...props }) => link(href, props, children),
}

const messageComponents: Components = { ...assistantComponents, ...demotedHeadings }

const wikiComponents = (onWikiNavigate: ((path: string) => void) | undefined): Components => ({
  ...sharedComponents,
  a: ({ children, href, node: _node, ...props }) => {
    const path = wikiLinkPath(href)
    if (path === null) return link(href, props, children)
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
      components: wiki ? wikiComponents(onWikiNavigate) : kind === 'message' ? messageComponents : assistantComponents,
    }, content),
  )
}

export const MessageBody = memo(MessageBodyContent)

/** What the streamed tail's last parse found: its source, the type and start offset of each top-level block,
 * and whether any node is a (link or footnote) definition, which applies to references anywhere in the text. */
export type StreamedTailParse = { source: string; types: readonly string[]; starts: readonly number[]; definitions: boolean }
/** Complete top-level blocks of a streamed text, already rendered and never re-parsed. */
export type StreamedBlocks = { readonly texts: readonly string[]; readonly prefix: string }
export const NO_STREAMED_BLOCKS: StreamedBlocks = { texts: [], prefix: '' }

type MarkdownNode = { type: string; position?: { start: { offset?: number | undefined } } | undefined; children?: MarkdownNode[] }
const containsDefinition = (node: MarkdownNode): boolean =>
  node.type === 'definition' || node.type === 'footnoteDefinition' || (node.children?.some(containsDefinition) ?? false)

/** A remark plugin that reports each parse of the tail (it runs inside the render that parses it). */
export const captureStreamedTail = (report: (parse: StreamedTailParse) => void) => () =>
  (tree: MarkdownNode, file: { value: unknown }) => {
    const starts = (tree.children ?? []).map((child) => child.position?.start.offset)
    const complete = starts.every((offset): offset is number => typeof offset === 'number')
    report({ source: String(file.value), definitions: containsDefinition(tree), starts: complete ? starts : [],
      types: complete ? (tree.children ?? []).map((child) => child.type) : [] })
  }

/** The blocks that still lead `content`; any other change (a reset) starts over. */
export function streamedBlocksFor(blocks: StreamedBlocks, content: string): StreamedBlocks {
  return content.startsWith(blocks.prefix) ? blocks : NO_STREAMED_BLOCKS
}

/** Block types that no later line can extend once another block follows them: a heading, a thematic break and
 * code (a fence that a later block follows is closed; indented code ended at a less indented line). */
const closedByAnyNextBlock = new Set(['heading', 'thematicBreak', 'code'])

/** Whether the text before `offset` ends with a blank line (the next block's own indentation allowed). */
function blankLineBefore(source: string, offset: number): boolean {
  let index = offset - 1
  while (index >= 0 && (source[index] === ' ' || source[index] === '\t')) index--
  if (source[index] !== '\n') return false
  index--
  while (index >= 0 && (source[index] === ' ' || source[index] === '\t' || source[index] === '\r')) index--
  return source[index] === '\n'
}

/**
 * Moves the complete top-level blocks of the tail's last parse into `blocks`, or returns null when the text
 * holds a definition and must be rendered whole. CommonMark parses blocks line by line, and a top-level
 * block that a later block followed is closed for good (only link and footnote definitions reach across
 * blocks) once nothing can still extend it: it then renders the same alone, and the rest the same as a
 * document starting there. A heading, a thematic break and code are closed by any next block. A paragraph,
 * quote, table or html block is closed for good only by a blank line: until then the next block's unfinished
 * first line can still turn out to continue it (`#x`, "```js`", `<divx`, `***x`), and a block right after a
 * paragraph parses unlike one at a document start (`- -`). The last block can still grow or change type (a
 * paragraph's next line, a fence's close, `5` becoming the list item `5.`), and a list item it becomes joins
 * a list just before it, so a list before the last block stays in the tail too. The streaming tests check
 * this against whole-text rendering at every prefix.
 */
export function promoteStreamedBlocks(blocks: StreamedBlocks, content: string, parse: StreamedTailParse): StreamedBlocks | null {
  if (parse.definitions) return null
  let kept = parse.starts.length - 1
  if (kept > 0 && parse.types[kept - 1] === 'list') kept -= 1
  for (let index = 0; index < kept; index++) {
    if (closedByAnyNextBlock.has(parse.types[index] ?? '') || blankLineBefore(parse.source, parse.starts[index + 1] ?? 0)) continue
    kept = index
    break
  }
  if (kept < 1 || !content.startsWith(blocks.prefix + parse.source)) return blocks
  const texts = [...blocks.texts]
  for (let index = 0; index < kept; index++)
    texts.push(parse.source.slice(index === 0 ? 0 : parse.starts[index], parse.starts[index + 1]))
  return { texts, prefix: blocks.prefix + parse.source.slice(0, parse.starts[kept]) }
}

const markdown = (content: string) => createElement(ReactMarkdown,
  { remarkPlugins, urlTransform: defaultUrlTransform, components: messageComponents }, content)
const StreamedBlock = memo(function StreamedBlock({ text }: { text: string }) { return markdown(text) })

/**
 * A streamed assistant response, rendered as MessageBody renders it whole. Markdown parses its whole source on
 * every render, so re-rendering the response for each delta costs time that grows with its length: a long
 * response keeps the main thread busy and delays input. Here complete top-level blocks are rendered once
 * (promoteStreamedBlocks) and each delta re-parses only the last block. A text with a definition is
 * rendered whole, as are wiki and durable messages (MessageBody). New letters fade in (arrivingText.ts).
 */
export const StreamingAssistantBody = memo(function StreamingAssistantBody({ content }: { content: string }) {
  const [blocks, setBlocks] = useState(NO_STREAMED_BLOCKS)
  const [whole, setWhole] = useState(false)
  const parsed = useRef<StreamedTailParse | null>(null)
  const [capture] = useState<NonNullable<Options['remarkPlugins']>>(() => [...remarkPlugins, captureStreamedTail((parse) => { parsed.current = parse })])
  const current = whole ? NO_STREAMED_BLOCKS : streamedBlocksFor(blocks, content)
  // Before paint: a definition re-renders the text whole, and complete blocks leave the re-parsed tail.
  useLayoutEffect(() => {
    const parse = parsed.current
    parsed.current = null
    if (whole || parse === null) return
    const next = promoteStreamedBlocks(current, content, parse)
    if (next === null) setWhole(true)
    else if (next !== blocks) setBlocks(next)
  })
  const element = useRef<HTMLDivElement>(null)
  useArrivingText(element)
  if (whole) return createElement('div', { className: 'assistant-message-body', ref: element }, markdown(content))
  // Markdown separates top-level elements with a line break; the pieces keep that markup.
  const tail = content.slice(current.prefix.length)
  const children: ReactNode[] = []
  current.texts.forEach((text, index) => { if (index > 0) children.push('\n'); children.push(createElement(StreamedBlock, { key: index, text })) })
  if (children.length > 0 && /[^ \t\r\n]/.test(tail)) children.push('\n')
  children.push(createElement(ReactMarkdown, { key: 'tail', remarkPlugins: capture, urlTransform: defaultUrlTransform, components: messageComponents }, tail))
  return createElement('div', { className: 'assistant-message-body', ref: element }, children)
})
