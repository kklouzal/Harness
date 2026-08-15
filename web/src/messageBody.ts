import { createElement, type ReactNode } from 'react'
import ReactMarkdown, { defaultUrlTransform } from 'react-markdown'

export type MessageBodyKind = 'assistant' | 'plain'

function safeUrl(url: string): string {
  return defaultUrlTransform(url)
}

export function MessageBody({ content, kind }: { content: string; kind: MessageBodyKind }): ReactNode {
  if (kind === 'plain') {
    return createElement('p', { className: 'plain-message-body' }, content)
  }

  return createElement(
    'div',
    { className: 'assistant-message-body' },
    createElement(ReactMarkdown, {
      urlTransform: safeUrl,
      components: {
        a: ({ children, href, node: _node, ...props }) => createElement('a', {
          ...props,
          ...(href ? { href } : {}),
          target: '_blank',
          rel: 'noopener noreferrer',
        }, children),
        img: ({ alt }) => alt || 'Image',
      },
    }, content),
  )
}
