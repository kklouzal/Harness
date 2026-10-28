import assert from 'node:assert/strict'
import test from 'node:test'
import { createElement } from 'react'
import { renderToStaticMarkup } from 'react-dom/server'
import ReactMarkdown from 'react-markdown'
import remarkGfm from 'remark-gfm'
import {
  MessageBody, NO_STREAMED_BLOCKS, StreamingAssistantBody, captureStreamedTail, promoteStreamedBlocks, streamedBlocksFor,
  type StreamedBlocks, type StreamedTailParse,
} from './messageBody.ts'

// The oracle is the durable renderer: MessageBody parses the whole text at once.
const whole = (content: string) => renderToStaticMarkup(createElement(MessageBody, { content, kind: 'assistant' }))
const inner = (html: string) => html.replace(/^<div class="assistant-message-body">/, '').replace(/<\/div>$/, '')
const parseTail = (tail: string): StreamedTailParse => {
  let parse: StreamedTailParse | null = null
  renderToStaticMarkup(createElement(ReactMarkdown, { remarkPlugins: [remarkGfm, captureStreamedTail((value) => { parse = value })] }, tail))
  assert.ok(parse)
  return parse
}

// A complete block's markup depends only on its text (whole() is deterministic), so it is rendered once.
const pieceCache = new Map<string, string>()
const piece = (text: string) => { let html = pieceCache.get(text); if (html === undefined) pieceCache.set(text, html = inner(whole(text))); return html }

/**
 * The prefixes a stream is checked at. A complete block can only change when the last block starts and takes
 * its type (`5` becoming the list item `5.` and joining the list before it, a fence opening, a quote marker), so
 * every prefix within `window` characters of a line start is checked, and every `stride`th prefix elsewhere.
 */
function checkedLengths(document: string, from: number, to: number, window = 10, stride = 4): number[] {
  const lengths: number[] = []
  let lineStart = document.lastIndexOf('\n', from - 1) + 1
  for (let length = from; length <= to; length++) {
    if (document[length - 1] === '\n') lineStart = length
    if (length - lineStart <= window || length % stride === 0 || length === to) lengths.push(length)
  }
  return lengths
}

/** One streamed render as StreamingAssistantBody performs it, its layout-effect promotions included. */
function stream(blocks: StreamedBlocks, content: string): { blocks: StreamedBlocks | null; html: string } {
  let current = streamedBlocksFor(blocks, content)
  for (;;) {
    const next = promoteStreamedBlocks(current, content, parseTail(content.slice(current.prefix.length)))
    if (next === null) return { blocks: null, html: whole(content) }
    if (next === current) break
    assert.ok(next.prefix.length > current.prefix.length, 'each promotion moves the tail forward')
    current = next
  }
  // As the component joins them: one line break between top-level pieces, none around an empty tail.
  const tail = content.slice(current.prefix.length)
  const pieces = [...current.texts.map(piece), ...(!/[^ \t\r\n]/.test(tail) && current.texts.length > 0 ? [] : [inner(whole(tail))])]
  const html = '<div class="assistant-message-body">' + pieces.join('\n') + '</div>'
  return { blocks: current, html }
}

const documents: Record<string, string> = {
  prose: '# Plan\n\nFirst paragraph with **bold**, `code` and a https://example.com/autolink.\nIts lazy second line.\n\nSecond paragraph \u{1F600} café.\n\n---\n\nSetext heading\n==============\n\nClosing words.',
  tightAndLooseLists: '- one\n- two\n\n- three after a blank line (the list becomes loose)\n\nAfter the list.\n\n3. three\n4. four\n\n   Continuation paragraph of four.\n\n5. five\n\n* [ ] task\n* [x] done\n\nEnd.',
  listMerges: '- a\n\n- b\n\n-\n\n1) one\n\n2) two\n\n3\n\n4) four\n\n+ plus\n\n* star\n\npara\n-\n\npara\n- item\n\n10. ten\n\n11. eleven',
  nestedLists: '1. outer\n   - inner a\n\n   - inner b\n\n     inner b continued\n2. outer two\n\nText.',
  fences: 'Before.\n\n```ts\nconst a = 1\n\n\nconst b = 2\n```\n\nBetween.\n\n~~~\n```\nnot a close\n~~~\n\n````md\n```js\ninner\n```\n````\n\nAfter.\n\n```\nunclosed fence\n\nstill code',
  indentedCode: 'Paragraph.\n\n    indented code\n\n    more indented code\n\nBack to text.\n    lazy, not code',
  quotes: '> quoted\n\n> second quote\n> > nested\n\n>lazy\ncontinuation\n\nPlain.',
  tables: '| a | b |\n| --- | --- |\n| 1 | 2 |\n| 3 | 4 |\n\nAfter table.\n\n| x |\n|---|\n',
  html: '<div>\n\n*inside*\n\n</div>\n\n<!-- a comment\n\nspanning lines -->\n\nText after html.',
  definitions: 'See [the docs][docs] and a footnote[^1].\n\nMore text.\n\n[docs]: https://example.com/docs\n\n[^1]: The note.',
  spaces: 'Para.\n\n\u00a0\n\n\t\n\nNext \u00a0 para.',
  hardBreaks: 'Line one  \nline two\\\nline three\n\n*emphasis\nacross lines*\n\nEnd',
}

test('a streamed response renders exactly as the whole text near every line start', () => {
  for (const [name, document] of Object.entries(documents)) {
    let blocks: StreamedBlocks | null = NO_STREAMED_BLOCKS
    for (const length of checkedLengths(document, 1, document.length)) {
      const content = document.slice(0, length)
      const step = blocks === null ? { blocks: null, html: whole(content) } : stream(blocks, content)
      assert.equal(step.html, whole(content), `${name} at ${length}: ${JSON.stringify(content)}`)
      blocks = step.blocks
    }
  }
})

test('every pair of document kinds streams exactly where one ends and the next begins', () => {
  // Adjacent kinds meet at block boundaries (a list before a paragraph that becomes a list item, a quote before
  // a fence, ...): each pair is checked at every prefix from the blank line through the second kind's first
  // 12 characters (it starts at 42). Definitions render whole and are covered above.
  const kinds = Object.entries(documents).filter(([name]) => name !== 'definitions').map(([, text]) => text)
  for (const first of kinds) for (const second of kinds) {
    const document = first.slice(-40) + '\n\n' + second.slice(0, 60)
    let blocks: StreamedBlocks | null = NO_STREAMED_BLOCKS
    for (let length = 40; length <= Math.min(document.length, 54); length++) {
      const content = document.slice(0, length)
      const step = blocks === null ? { blocks: null, html: whole(content) } : stream(blocks, content)
      assert.equal(step.html, whole(content), JSON.stringify(content))
      blocks = step.blocks
    }
  }
})

test('complete blocks leave the tail; a definition renders the text whole', () => {
  const content = 'One.\n\nTwo.\n\nThree is still streaming'
  const { blocks } = stream(NO_STREAMED_BLOCKS, content)
  assert.deepEqual(blocks?.texts, ['One.\n\n', 'Two.\n\n'])
  assert.equal(content.slice(blocks!.prefix.length), 'Three is still streaming')
  assert.equal(stream(blocks!, content + '\n\n[x]: https://example.com').blocks, null)
})

test('a reset that no longer extends the blocks starts over', () => {
  const { blocks } = stream(NO_STREAMED_BLOCKS, 'One.\n\nTwo.\n\nThree')
  assert.equal(streamedBlocksFor(blocks!, 'Different start'), NO_STREAMED_BLOCKS)
  assert.equal(stream(blocks!, 'Different start\n\nnext').html, whole('Different start\n\nnext'))
})

test('the streaming body renders the same markup as MessageBody', () => {
  for (const document of Object.values(documents))
    assert.equal(renderToStaticMarkup(createElement(StreamingAssistantBody, { content: document })), whole(document))
})
