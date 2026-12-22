import assert from 'node:assert/strict'
import test from 'node:test'
import { createElement, type ReactElement } from 'react'
import { renderToStaticMarkup } from 'react-dom/server'
import { MessageBody } from './messageBody.ts'

test('assistant content renders representative CommonMark semantics', () => {
  const html = renderToStaticMarkup(createElement(MessageBody, {
    kind: 'assistant',
    content: '# Heading\n\n- **bold** item with `code`\n\n```js\nalert(1)\n```',
  }))
  assert.match(html, /<h1>Heading<\/h1>/)
  assert.match(html, /<ul>/)
  assert.match(html, /<strong>bold<\/strong>/)
  assert.match(html, /<code>code<\/code>/)
  assert.match(html, /<pre><code class="language-js">alert\(1\)\n<\/code><\/pre>/)
})

test('streaming assistant presentation normalizes outer blank lines like durable output', () => {
  const html = renderToStaticMarkup(createElement(MessageBody, {
    kind: 'assistant',
    content: '\n\nWorking through the tools.\n\n',
  }))
  assert.equal(
    html,
    '<div class="assistant-message-body"><p>Working through the tools.</p></div>',
  )
})

test('assistant content renders a GFM pipe table as responsive semantic markup', () => {
  const html = renderToStaticMarkup(createElement(MessageBody, {
    kind: 'assistant',
    content: '| Brain | Us today | ... |\n| --- | --- | --- |\n| Memory | Context | Continuity |',
  }))
  assert.match(html, /<div class="assistant-message-table-scroll"><table>/)
  assert.match(html, /<thead><tr><th>Brain<\/th><th>Us today<\/th><th>\.\.\.<\/th><\/tr><\/thead>/)
  assert.match(html, /<tbody><tr><td>Memory<\/td><td>Context<\/td><td>Continuity<\/td><\/tr><\/tbody>/)
  assert.doesNotMatch(html, /\| Brain \| Us today \|/)
})

test('assistant content renders broader GFM semantics', () => {
  const html = renderToStaticMarkup(createElement(MessageBody, {
    kind: 'assistant',
    content: '~~removed~~\n\n- [x] done\n- [ ] pending\n\nhttps://example.com/path',
  }))
  assert.match(html, /<del>removed<\/del>/)
  assert.match(html, /<ul class="contains-task-list">/)
  assert.match(html, /<li class="task-list-item"><input type="checkbox" disabled="" checked=""\/> done<\/li>/)
  assert.match(html, /<li class="task-list-item"><input type="checkbox" disabled=""\/> pending<\/li>/)
  assert.match(html, /<a href="https:\/\/example\.com\/path" target="_blank" rel="noopener noreferrer">https:\/\/example\.com\/path<\/a>/)
})

test('footnote links stay in the page: they lead to the note and back in the same text', () => {
  for (const kind of ['assistant', 'message', 'wiki'] as const) {
    const html = renderToStaticMarkup(createElement(MessageBody, { kind, content: 'A claim[^1].\n\n[^1]: The note.' }))
    const links = [...html.matchAll(/<a [^>]*>/g)].map((match) => match[0])
    assert.deepEqual(links.map((anchor) => /href="([^"]*)"/.exec(anchor)?.[1]), ['#user-content-fn-1', '#user-content-fnref-1'])
    for (const anchor of links) assert.doesNotMatch(anchor, /target=/)
    assert.match(html, /<li id="user-content-fn-1">/)
    // A click finds the note by comparing the link's fragment with the ids as written.
    const accented = renderToStaticMarkup(createElement(MessageBody, { kind, content: 'A claim[^é].\n\n[^é]: The note.' }))
    assert.equal(accented.includes(`<li id="${/href="#(user-content-fn-[^"]*)"/.exec(accented)?.[1]}">`), true)
  }
})

test('assistant HTML is not executed and unsafe links have no href', () => {
  const html = renderToStaticMarkup(createElement(MessageBody, {
    kind: 'assistant',
    content: '<script>alert(1)</script>\n\n[unsafe](javascript:alert(1))\n\n[safe](https://example.com)',
  }))
  assert.doesNotMatch(html, /<script>/)
  assert.match(html, /&lt;script&gt;alert\(1\)&lt;\/script&gt;/)
  assert.match(html, /<a target="_blank" rel="noopener noreferrer">unsafe<\/a>/)
  assert.doesNotMatch(html, /javascript:|data:/)
  assert.match(html, /href="https:\/\/example.com"/)
})

test('assistant images render as inert fallback text without image resources', () => {
  for (const { markdown, forbidden } of [
    {
      markdown: 'Before ![tracking](https://attacker.example/pixel) after',
      forbidden: ['https://attacker.example/pixel'],
    },
    {
      markdown: 'Before ![embedded](data:image/svg+xml;base64,PHN2Zy8+) after',
      forbidden: ['data:image/svg+xml', 'PHN2Zy8+'],
    },
  ]) {
    const html = renderToStaticMarkup(createElement(MessageBody, { kind: 'assistant', content: markdown }))
    assert.doesNotMatch(html, /<img\b/i)
    assert.doesNotMatch(html, /<link\b[^>]*\bas="image"/i)
    for (const value of forbidden) assert.doesNotMatch(html, new RegExp(value.replace(/[.*+?^${}()|[\]\\]/g, '\\$&'), 'i'))
    assert.match(html, /Before (tracking|embedded) after/)
  }
})

test('wiki content uses the same sanitized Markdown contract as assistant messages', () => {
  const html = renderToStaticMarkup(createElement(MessageBody, {
    kind: 'wiki',
    content: '# Runbook\n\n<script>alert(1)</script>\n\n[unsafe](javascript:alert(1))\n\n![pixel](https://attacker.example/pixel)',
  }))
  assert.match(html, /^<div class="assistant-message-body wiki-markdown-body">/)
  assert.match(html, /<h1>Runbook<\/h1>/)
  assert.doesNotMatch(html, /<script>|javascript:|<img\b|attacker\.example/)
  assert.match(html, /&lt;script&gt;alert\(1\)&lt;\/script&gt;/)
})

test('plain user and reasoning content remains literal and whitespace-preserving', () => {
  for (const content of ['# User\n- literal', '**streaming** `partial`']) {
    const html = renderToStaticMarkup(createElement(MessageBody, { kind: 'plain', content }))
    assert.match(html, /^<p class="plain-message-body">/)
    assert.doesNotMatch(html, /<h1>|<strong>|<code>/)
    if (content.includes('\n')) assert.match(html, /\n/)
  }
})

test('wiki links navigate in place only inside wiki bodies', () => {
  const content = '[Topic](wiki:topics/alpha) and [site](https://example.com)'
  const wiki = renderToStaticMarkup(createElement(MessageBody, { kind: 'wiki', content, onWikiNavigate: () => undefined }))
  assert.match(wiki, /<button type="button" class="wiki-internal-link" title="topics\/alpha">Topic<\/button>/)
  assert.match(wiki, /<a href="https:\/\/example.com" target="_blank" rel="noopener noreferrer">site<\/a>/)
  const unnavigable = renderToStaticMarkup(createElement(MessageBody, { kind: 'wiki', content }))
  assert.match(unnavigable, /<button type="button" class="wiki-internal-link" disabled="" title="topics\/alpha">/)
  const assistant = renderToStaticMarkup(createElement(MessageBody, { kind: 'assistant', content }))
  assert.match(assistant, /<a target="_blank" rel="noopener noreferrer">Topic<\/a>/)
  assert.doesNotMatch(assistant, /<button|wiki:/)
})

test('a parent re-render does not re-parse unchanged Markdown bodies', () => {
  // memo() skips unchanged props; the Markdown element's own inputs are referentially
  // stable, so a re-rendered body does not rebuild its plugin/component configuration.
  const memoized = MessageBody as unknown as { $$typeof: symbol; type: (props: object) => ReactElement; compare: unknown }
  assert.equal(memoized.$$typeof, Symbol.for('react.memo'))
  assert.equal(memoized.compare, null)
  const markdownProps = (props: object) => (memoized.type(props).props as { children: ReactElement }).children.props as Record<string, unknown>
  const first = markdownProps({ kind: 'assistant', content: 'one' })
  const second = markdownProps({ kind: 'assistant', content: 'two' })
  for (const key of ['remarkPlugins', 'components', 'urlTransform']) assert.equal(first[key], second[key], key)
})

test('a code block carries a Copy action beside its text', () => {
  const html = renderToStaticMarkup(createElement(MessageBody, { kind: 'assistant', content: 'Run:\n\n```sh\nnpm test\n```\n\nand `inline` code.' }))
  assert.match(html, /<div class="code-block"><pre><code class="language-sh">npm test\n<\/code><\/pre><button aria-label="Copy code" class="copy-button code-copy" data-copy-state="idle" title="Copy code" type="button"><span aria-live="polite">Copy<\/span><\/button><\/div>/)
  // Inline code has none.
  assert.equal(html.match(/copy-button/g)?.length, 1)
})

test('a chat message keeps its headings below the page outline; the written level stays for styling', () => {
  const html = renderToStaticMarkup(createElement(MessageBody, { kind: 'message', content: '# Plan\n\n## Steps\n\n###### Deep\n\n[link](https://example.com)' }))
  assert.match(html, /<h3 data-level="1">Plan<\/h3>/)
  assert.match(html, /<h4 data-level="2">Steps<\/h4>/)
  assert.match(html, /<h6 data-level="6">Deep<\/h6>/)
  assert.doesNotMatch(html, /<h1|<h2/)
  // Otherwise it renders as assistant Markdown does.
  assert.match(html, /<a href="https:\/\/example.com" target="_blank" rel="noopener noreferrer">link<\/a>/)
})
