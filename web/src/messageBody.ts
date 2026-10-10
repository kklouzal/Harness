import { wikiLinkPath } from './wikiNavigation.ts'
import { createElement, memo, type ReactNode } from 'react'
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

const sharedComponents: Components = {
  img: ({ alt }) => alt || 'Image',
  table: ({ children, node: _node, ...props }) => createElement(
    'div',
    { className: 'assistant-message-table-scroll' },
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
