import { wikiLinkPath } from './wikiNavigation.ts'
import { createElement, type ReactNode } from 'react'
import ReactMarkdown, { defaultUrlTransform } from 'react-markdown'
import remarkGfm from 'remark-gfm'

type MessageBodyKind = 'assistant' | 'wiki' | 'plain'

function safeUrl(url: string): string {
  return defaultUrlTransform(url)
}

export function MessageBody({ content, kind, onWikiNavigate }: {
  content: string; kind: MessageBodyKind; onWikiNavigate?: (path: string) => void
}): ReactNode {
  if (kind === 'plain') {
    return createElement('p', { className: 'plain-message-body' }, content)
  }

  return createElement(
    'div',
    { className: kind === 'wiki' ? 'assistant-message-body wiki-markdown-body' : 'assistant-message-body' },
    createElement(ReactMarkdown, {
      remarkPlugins: [remarkGfm],
      urlTransform: (url) => kind === 'wiki' && wikiLinkPath(url) !== null ? url : safeUrl(url),
      components: {
        a: ({ children, href, node: _node, ...props }) => {
          const path = kind === 'wiki' ? wikiLinkPath(href) : null
          if (path !== null) return createElement('button', {
            type: 'button', className: 'wiki-internal-link', disabled: !onWikiNavigate,
            onClick: () => onWikiNavigate?.(path), title: path,
          }, children)
          return createElement('a', { ...props, ...(href ? { href } : {}),
            target: '_blank', rel: 'noopener noreferrer' }, children)
        },
        img: ({ alt }) => alt || 'Image',
        table: ({ children, node: _node, ...props }) => createElement(
          'div',
          { className: 'assistant-message-table-scroll' },
          createElement('table', props, children),
        ),
      },
    }, content),
  )
}
