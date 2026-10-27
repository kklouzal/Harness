import assert from 'node:assert/strict'
import test from 'node:test'
import { mcpPromptCompletionRequest, quoteMcpArgumentValue, readMcpPromptDraft, withMcpArgumentValue } from './mcpPromptArguments.ts'
import { decodeCommandListing } from './slashCommands.ts'

const serverId = '10000000-0000-4000-8000-000000000201'
const argument = (name: string, required = false) => ({ name, title: null, description: null, required })
const listing = decodeCommandListing({ diagnostics: [], commands: [
  { name: 'status', description: 'Status', argumentHint: null, source: 'builtin', kind: 'control', aliases: [], path: null, mcp: null },
  { name: 'github-review', description: 'github: Review a pull request', argumentHint: 'repo=<…> [title=<…>] [focus=<…>]', source: 'mcp', kind: 'turn',
    aliases: [], path: null, mcp: { serverId, serverName: 'github', prompt: 'review_pr', completions: true,
      arguments: [argument('repo', true), argument('title'), argument('focus')] } },
  { name: 'github-plain', description: 'github: No completions', argumentHint: null, source: 'mcp', kind: 'turn', aliases: [], path: null,
    mcp: { serverId, serverName: 'github', prompt: 'plain', completions: false, arguments: [argument('topic', true)] } },
] })
/** The draft with `|` marking the caret. */
const at = (marked: string) => {
  const caret = marked.indexOf('|')
  return readMcpPromptDraft(marked.slice(0, caret) + marked.slice(caret + 1), caret, listing)
}
const slot = (marked: string) => {
  const found = at(marked)?.slot
  return found ? { argument: found.argument.name, value: found.value, range: [found.start, found.end] } : null
}

test('only listed MCP prompt commands with arguments text are prompt drafts', () => {
  assert.equal(at('/status |'), null)
  assert.equal(at('/github-review|'), null, 'without whitespace the slash menu completes the name')
  assert.equal(at('hello /github-review |'), null)
  assert.equal(at('/unknown |'), null)
  assert.equal(readMcpPromptDraft('/github-review x', 16, null), null, 'no listing, no prompt')
  assert.equal(at('/GitHub-Review |')?.prompt.prompt, 'review_pr', 'names are case-insensitive')
})

test('the caret slot follows named values and positional order', () => {
  // A new token at the end fills the first argument not named.
  assert.deepEqual(slot('/github-review |'), { argument: 'repo', value: '', range: [15, 15] })
  assert.deepEqual(slot('/github-review ac|'), { argument: 'repo', value: 'ac', range: [15, 17] })
  assert.deepEqual(slot('/github-review acme/web |'), { argument: 'title', value: '', range: [24, 24] })
  assert.deepEqual(slot('/github-review focus=err|'), { argument: 'focus', value: 'err', range: [21, 24] })
  // Named arguments anywhere take themselves out of positional order.
  assert.deepEqual(slot('/github-review | repo=acme/web'), { argument: 'title', value: '', range: [15, 15] })
  assert.deepEqual(slot('/github-review repo=acme/web |'), { argument: 'title', value: '', range: [29, 29] })
  // In the key of key=value there is no value to complete; an undeclared key is a positional value.
  assert.equal(slot('/github-review fo|cus=x'), null)
  assert.deepEqual(slot('/github-review other=x|'), { argument: 'repo', value: 'other=x', range: [15, 22] })
  // The caret in the command name is no argument.
  assert.equal(slot('/github-re|view x'), null)
})

test('quoted values exclude their quotes and an open quote runs to the end', () => {
  assert.deepEqual(slot('/github-review focus="error han|'), { argument: 'focus', value: 'error han', range: [21, 31] })
  assert.deepEqual(slot('/github-review focus="error handling"|'), { argument: 'focus', value: 'error handling', range: [21, 37] })
  assert.deepEqual(slot("/github-review 'acme/web|' x"), { argument: 'repo', value: 'acme/web', range: [15, 25] })
  // A quote inside a word is an ordinary character.
  assert.deepEqual(slot("/github-review don't|"), { argument: 'repo', value: "don't", range: [15, 20] })
})

test('the last unfilled argument takes the remaining positional text', () => {
  assert.deepEqual(slot('/github-review acme/web Fix crash in the par|'), { argument: 'focus', value: 'crash in the par', range: [28, 44] })
  const draft = at('/github-review acme/web Fix crash in the parser|')!
  assert.deepEqual(draft.values, { repo: 'acme/web', title: 'Fix', focus: 'crash in the parser' })
  // A named token inside the rest limits the replaced range to the caret's own token (repo is named, so
  // acme/web is the title and the rest is the focus).
  assert.deepEqual(slot('/github-review acme/web Fix crash repo=x pars|'), { argument: 'focus', value: 'pars', range: [41, 45] })
})

test('completion requests carry the prompt, the argument and the other entered values', () => {
  assert.deepEqual(mcpPromptCompletionRequest(at('/github-review repo=acme/web focus="err|')!),
    { serverId, ref: { type: 'prompt', name: 'review_pr' }, argument: 'focus', value: 'err', context: { repo: 'acme/web' } })
  assert.deepEqual(mcpPromptCompletionRequest(at('/github-review ac|')!),
    { serverId, ref: { type: 'prompt', name: 'review_pr' }, argument: 'repo', value: 'ac', context: null })
  // A server without completions, or no slot, asks nothing.
  assert.equal(mcpPromptCompletionRequest(at('/github-plain to|')!), null)
  assert.equal(mcpPromptCompletionRequest(at('/github-review fo|cus=x')!), null)
})

test('a chosen value replaces the slot, quoted when it needs to be', () => {
  assert.deepEqual(['acme/web', 'error handling', '', 'say "hi" now', '"x', 'repo=x'].map(quoteMcpArgumentValue),
    ['acme/web', '"error handling"', '""', `'say "hi" now'`, `'"x'`, '"repo=x"'])
  const draft = '/github-review ac focus=x'
  const found = readMcpPromptDraft(draft, 17, listing)!.slot!
  assert.deepEqual(withMcpArgumentValue(draft, found, 'acme/web'), { draft: '/github-review acme/web focus=x', caret: 23 })
  // At the end a space follows, ready for the next argument.
  const end = '/github-review focus="err'
  assert.deepEqual(withMcpArgumentValue(end, readMcpPromptDraft(end, end.length, listing)!.slot!, 'error handling'),
    { draft: '/github-review focus="error handling" ', caret: 38 })
})
