// Deterministic language-server fixture for the language-runtime tests. It speaks LSP over
// stdio and derives everything from document text: a line "ERROR: text" (or "WARN: text")
// produces an error (warning) diagnostic covering "text"; "def NAME" declares a function symbol.
// Behaviour flags (argv): --pull (diagnosticProvider instead of push), --no-version (push
// without versions), --utf32 (negotiate utf-32 positions), --crash-on-open, --oversized,
// --malformed-header, --bad-json, --slow-init=MS, --never-publish, --hang-shutdown,
// --marker=PATH (append one line per start, for restart counting), --allocate=MB (hold that
// much resident memory), --exit-after=MS (exit that long after initialized), --null-version
// (publish "version": null), --watch-parent (exit unless initialize names no parent processId), --reencode-uris (publish URIs re-encoded with encodeURI), --many=N
// (N extra error diagnostics per document), --publish-on-close (publish a closed document's last diagnostics once more).
import { appendFileSync } from 'node:fs'
import { randomFillSync } from 'node:crypto'

const flags = new Set(process.argv.slice(2).filter(arg => !arg.includes('=')))
const option = name => process.argv.slice(2).find(arg => arg.startsWith(`--${name}=`))?.split('=').slice(1).join('=')
const documents = new Map()
let nextRequest = 1000
let settings = null
const encoding = flags.has('--utf32') ? 'utf-32' : 'utf-16'
// Random contents touch every page, so the memory is resident (and not deduplicated); the
// global keeps it reachable after module evaluation.
const held = globalThis.harnessHeldMemory = Array.from({ length: Number(option('allocate') ?? 0) }, () => randomFillSync(Buffer.allocUnsafeSlow(1048576)))
if (option('marker')) appendFileSync(option('marker'), `start ${process.pid}\n`)

function send(message) {
  const body = Buffer.from(JSON.stringify(message), 'utf8')
  if (flags.has('--malformed-header')) process.stdout.write(`Content-Length: ${body.length}\nX: y\r\n\r\n`)
  else process.stdout.write(`Content-Length: ${body.length}\r\n\r\n`)
  process.stdout.write(body)
}

// JavaScript string indexes are UTF-16 code units; utf-32 counts code points.
const column = (line, index) => encoding === 'utf-32' ? [...line.slice(0, index)].length : index

function diagnostics(uri) {
  const text = documents.get(uri)?.text ?? ''
  const items = []
  text.split('\n').forEach((line, index) => {
    for (const [marker, severity] of [['ERROR: ', 1], ['WARN: ', 2]]) {
      const at = line.indexOf(marker)
      if (at < 0) continue
      const message = line.slice(at + marker.length).trimEnd()
      const start = column(line, at + marker.length)
      const end = column(line, at + marker.length + message.length)
      items.push({ range: { start: { line: index, character: start }, end: { line: index, character: end } },
        severity, source: 'fake', code: severity === 1 ? 'E1' : 'W1', message })
    }
  })
  for (let index = 0; index < Number(option('many') ?? 0); index++)
    items.push({ range: { start: { line: 0, character: 0 }, end: { line: 0, character: 1 } }, severity: 1, source: 'fake', message: `many ${index}` })
  if (settings?.loud) items.push({ range: { start: { line: 0, character: 0 }, end: { line: 0, character: 1 } },
    severity: 4, source: 'fake', message: 'loud setting active' })
  return items
}

function publish(uri) {
  if (flags.has('--pull') || flags.has('--never-publish')) return
  const published = flags.has('--reencode-uris') ? 'file://' + encodeURI(decodeURIComponent(uri.slice(7))) : uri
  const params = { uri: published, diagnostics: diagnostics(uri) }
  if (flags.has('--null-version')) params.version = null
  else if (!flags.has('--no-version')) params.version = documents.get(uri).version
  send({ jsonrpc: '2.0', method: 'textDocument/publishDiagnostics', params })
}

function wordAt(uri, position) {
  const line = (documents.get(uri)?.text ?? '').split('\n')[position.line] ?? ''
  let start = position.character
  let end = position.character
  while (start > 0 && /\w/.test(line[start - 1])) start--
  while (end < line.length && /\w/.test(line[end])) end++
  return line.slice(start, end)
}

function occurrences(word) {
  const found = []
  for (const [uri, document] of documents)
    document.text.split('\n').forEach((line, index) => {
      for (const match of line.matchAll(new RegExp(`\\b${word}\\b`, 'g')))
        found.push({ uri, range: { start: { line: index, character: match.index }, end: { line: index, character: match.index + word.length } } })
    })
  return found
}

function handle(message) {
  const { id, method, params } = message
  if (method === undefined) return // A response to one of our requests.
  const reply = result => send({ jsonrpc: '2.0', id, result })
  switch (method) {
    case 'initialize': {
      // Like vscode-languageserver's parent watchdog, which fails inside the signal-scoped sandbox.
      if (flags.has('--watch-parent') && params.processId !== null) process.exit(1)
      const answer = () => reply({
        capabilities: {
          positionEncoding: encoding,
          textDocumentSync: { openClose: true, change: 1, save: { includeText: false } },
          definitionProvider: true, referencesProvider: true, documentSymbolProvider: true, hoverProvider: true,
          workspaceSymbolProvider: true, renameProvider: { prepareProvider: true },
          ...(flags.has('--pull') ? { diagnosticProvider: { interFileDependencies: false, workspaceDiagnostics: false } } : {})
        },
        serverInfo: { name: 'fake-lsp', version: '1' }
      })
      if (option('slow-init')) setTimeout(answer, Number(option('slow-init')))
      else answer()
      return
    }
    case 'initialized':
      if (option('exit-after')) setTimeout(() => process.exit(4), Number(option('exit-after')))
      send({ jsonrpc: '2.0', id: nextRequest++, method: 'workspace/configuration', params: { items: [{ section: 'fake' }] } })
      return
    case 'workspace/didChangeConfiguration':
      settings = params?.settings?.fake ?? settings
      return
    case 'textDocument/didOpen':
      if (flags.has('--crash-on-open')) process.exit(3)
      if (flags.has('--oversized')) { process.stdout.write(`Content-Length: 999999999\r\n\r\n`); return }
      if (flags.has('--bad-json')) { process.stdout.write(`Content-Length: 5\r\n\r\n{nope`); return }
      documents.set(params.textDocument.uri, { text: params.textDocument.text, version: params.textDocument.version })
      publish(params.textDocument.uri)
      return
    case 'textDocument/didChange':
      documents.set(params.textDocument.uri, { text: params.contentChanges.at(-1).text, version: params.textDocument.version })
      publish(params.textDocument.uri)
      return
    case 'textDocument/didSave':
      return
    case 'textDocument/didClose':
      if (flags.has('--publish-on-close')) publish(params.textDocument.uri)
      documents.delete(params.textDocument.uri)
      return
    case 'textDocument/diagnostic':
      reply({ kind: 'full', items: diagnostics(params.textDocument.uri) })
      return
    case 'textDocument/definition': {
      const word = wordAt(params.textDocument.uri, params.position)
      reply(occurrences(word).filter(item => (documents.get(item.uri).text.split('\n')[item.range.start.line] ?? '').includes(`def ${word}`)))
      return
    }
    case 'textDocument/references':
      reply(occurrences(wordAt(params.textDocument.uri, params.position)))
      return
    case 'textDocument/hover':
      reply({ contents: { kind: 'plaintext', value: `hover: ${wordAt(params.textDocument.uri, params.position)}` } })
      return
    case 'textDocument/documentSymbol': {
      const symbols = []
      ;(documents.get(params.textDocument.uri)?.text ?? '').split('\n').forEach((line, index) => {
        const match = /def (\w+)/.exec(line)
        if (match) {
          const range = { start: { line: index, character: match.index + 4 }, end: { line: index, character: match.index + 4 + match[1].length } }
          symbols.push({ name: match[1], kind: 12, range, selectionRange: range })
        }
      })
      reply(symbols)
      return
    }
    case 'workspace/symbol':
      reply([...documents.keys()].flatMap(uri => occurrences(params.query).filter(item => item.uri === uri).slice(0, 1)
        .map(item => ({ name: params.query, kind: 12, location: item }))))
      return
    case 'textDocument/prepareRename': {
      const word = wordAt(params.textDocument.uri, params.position)
      reply(word ? { placeholder: word, range: occurrences(word)[0].range } : null)
      return
    }
    case 'textDocument/rename': {
      const changes = {}
      for (const item of occurrences(wordAt(params.textDocument.uri, params.position)))
        (changes[item.uri] ??= []).push({ range: item.range, newText: params.newName })
      reply({ changes })
      return
    }
    case 'shutdown':
      if (flags.has('--hang-shutdown')) return
      reply(null)
      return
    case 'exit':
      process.exit(0)
    default:
      if (id !== undefined) send({ jsonrpc: '2.0', id, error: { code: -32601, message: `unknown ${method}` } })
  }
}

let buffer = Buffer.alloc(0)
process.stdin.on('data', chunk => {
  buffer = Buffer.concat([buffer, chunk])
  while (true) {
    const end = buffer.indexOf('\r\n\r\n')
    if (end < 0) return
    const length = Number(/Content-Length: (\d+)/i.exec(buffer.subarray(0, end).toString('ascii'))[1])
    if (buffer.length < end + 4 + length) return
    const body = buffer.subarray(end + 4, end + 4 + length).toString('utf8')
    buffer = buffer.subarray(end + 4 + length)
    const message = JSON.parse(body)
    if (message.id !== undefined && message.method === undefined && Array.isArray(message.result))
      settings = message.result[0] ?? settings
    handle(message)
  }
})
process.stdin.on('end', () => process.exit(0))
