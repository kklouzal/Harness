// Actual curl over owned loopback HTTPS; no public downloads or credentials.
import assert from 'node:assert/strict'
import { execFile } from 'node:child_process'
import { createHash } from 'node:crypto'
import fs from 'node:fs/promises'
import https from 'node:https'
import os from 'node:os'
import path from 'node:path'
import { promisify } from 'node:util'
import { fileURLToPath } from 'node:url'

const execute = promisify(execFile)
const script = fileURLToPath(new URL('./fetch-pinned-archive', import.meta.url))
const directory = await fs.mkdtemp(path.join(os.tmpdir(), 'harness-pinned-archive-'))
const body = Buffer.from('Pinned archive fixture: exact bytes, no executable content.\n'.repeat(96))
const second = Buffer.from(body.map(value => value ^ 1))
const digest = value => createHash('sha256').update(value).digest('hex')
const sha = digest(body)
const requests = []
const counts = new Map()
const passed = []
let server
try {
  const key = path.join(directory, 'fixture.key'), certificate = path.join(directory, 'fixture.crt')
  await execute('openssl', ['req', '-x509', '-newkey', 'ed25519', '-nodes', '-days', '1',
    '-subj', '/CN=localhost', '-addext', 'subjectAltName=IP:127.0.0.1,DNS:localhost',
    '-keyout', key, '-out', certificate], { timeout: 10000 })
  server = https.createServer({ key: await fs.readFile(key), cert: await fs.readFile(certificate) }, (request, response) => {
    const endpoint = new URL(request.url, 'https://localhost').pathname
    const count = (counts.get(endpoint) ?? 0) + 1
    counts.set(endpoint, count)
    const range = request.headers.range ?? null
    requests.push({ endpoint, range })
    if (endpoint === '/missing') { response.writeHead(404); response.end(); return }
    if (endpoint === '/busy' && count === 1) { response.writeHead(504); response.end(); return }
    let payload = endpoint === '/other' ? second : body
    if (endpoint === '/wrong') payload = Buffer.from(payload.map(value => value ^ 2))
    if (endpoint === '/large' || endpoint === '/chunked-large') payload = Buffer.concat([payload, Buffer.alloc(4096)])
    const start = endpoint === '/no-range' ? 0 : Number(/^bytes=(\d+)-$/.exec(range ?? '')?.[1] ?? 0)
    if (start > payload.length) { response.writeHead(416); response.end(); return }
    const headers = { 'Content-Length': payload.length - start, 'Accept-Ranges': 'bytes', Connection: 'close' }
    if (endpoint === '/chunked-large' || endpoint === '/chunked-exact') delete headers['Content-Length']
    if (start > 0) headers['Content-Range'] = `bytes ${start}-${payload.length - 1}/${payload.length}`
    response.writeHead(start > 0 ? 206 : 200, headers)
    if (endpoint === '/partial' && count === 1) response.end(payload.subarray(0, 512))
    else if (endpoint === '/always-partial') response.end(payload.subarray(start, start + 1))
    else response.end(payload.subarray(start))
  })
  await new Promise((resolve, reject) => { server.once('error', reject); server.listen(0, '127.0.0.1', resolve) })
  const base = `https://127.0.0.1:${server.address().port}`
  const env = { ...process.env, CURL_CA_BUNDLE: certificate, NO_PROXY: '127.0.0.1,localhost' }
  const run = async (endpoint, cache, expected = body, url = base + endpoint, extraEnvironment = {}) => {
    try {
      const result = await execute('/bin/sh', [script, url, String(expected.length), digest(expected), cache, '3'],
        { env: { ...env, ...extraEnvironment }, timeout: 15000, maxBuffer: 65536 })
      return { code: 0, ...result }
    } catch (error) {
      if (typeof error.code !== 'number') throw error
      return { code: error.code, stdout: error.stdout, stderr: error.stderr }
    }
  }
  const cache = name => path.join(directory, name, 'archive')
  const pin = (target, complete) => fs.writeFile(target + '.pin', `v1:${sha}:${body.length}:${complete ? 'complete' : 'partial'}\n`)
  const seed = async (target, value, complete = value.length === body.length) => {
    await fs.mkdir(path.dirname(target), { recursive: true }); await fs.writeFile(target, value); await pin(target, complete)
  }

  const partial = cache('partial')
  assert.equal((await run('/partial', partial)).code, 0)
  assert.deepEqual(await fs.readFile(partial), body)
  assert.equal(counts.get('/partial'), 2)
  assert.equal(requests.filter(item => item.endpoint === '/partial')[1].range, 'bytes=512-')
  passed.push('interrupted HTTPS transfer resumes and verifies exact bytes/digest')

  const busy = cache('busy')
  assert.equal((await run('/busy', busy)).code, 0)
  assert.deepEqual(await fs.readFile(busy), body)
  assert.equal(counts.get('/busy'), 2)
  passed.push('a transient server error (504) is retried, then verified')

  const beforeWarm = requests.length
  assert.equal((await run('/partial', partial)).code, 0)
  assert.equal(requests.length, beforeWarm)
  passed.push('verified warm cache performs no network request')

  const stopped = cache('stopped')
  assert.notEqual((await run('/always-partial', stopped)).code, 0)
  assert.equal(counts.get('/always-partial'), 5)
  assert.equal((await fs.stat(stopped)).size, 5)
  assert.equal((await run('/good', stopped)).code, 0)
  assert.equal(requests.findLast(item => item.endpoint === '/good').range, 'bytes=5-')
  assert.deepEqual(await fs.readFile(stopped), body)
  passed.push('three-attempt exhaustion retains only a bounded resumable partial')

  const unsupported = cache('no-range')
  await seed(unsupported, body.subarray(0, 256))
  assert.equal((await run('/no-range', unsupported)).code, 0)
  assert.equal(counts.get('/no-range'), 2)
  assert.deepEqual(await fs.readFile(unsupported), body)
  passed.push('unsupported Range falls back to one full still-pinned transfer')

  const corrupt = cache('corrupt')
  assert.equal((await run('/wrong', corrupt)).code, 65)
  assert.equal(counts.get('/wrong'), 1)
  await assert.rejects(fs.stat(corrupt), { code: 'ENOENT' })
  passed.push('downloaded digest failure never retries or accepts corrupt bytes')

  const poisoned = cache('poisoned')
  await seed(poisoned, second)
  const beforePoison = requests.length
  assert.equal((await run('/good', poisoned)).code, 65)
  assert.equal(requests.length, beforePoison)
  await assert.rejects(fs.stat(poisoned), { code: 'ENOENT' })
  passed.push('complete corrupt cache fails closed before network or unpacking')

  const cleanupDenied = cache('cleanup-denied'), fakeCommands = path.join(directory, 'commands')
  await seed(cleanupDenied, second)
  await fs.mkdir(fakeCommands)
  await fs.writeFile(path.join(fakeCommands, 'rm'), '#!/bin/sh\nprintf "%s\\n" "controlled cleanup rejection" >&2\nexit 1\n', { mode: 0o755 })
  const compound = await run('/good', cleanupDenied, body, base + '/good', { PATH: fakeCommands + ':' + env.PATH })
  assert.equal(compound.code, 74)
  assert.match(compound.stderr, /failed its pinned size or digest/)
  assert.match(compound.stderr, /controlled cleanup rejection/)
  assert.deepEqual(await fs.readFile(cleanupDenied), second)
  assert.equal(requests.length, beforePoison)
  passed.push('integrity rejection and cleanup failure both remain in the owning outcome')

  assert.equal((await run('/other', partial, second)).code, 0)
  assert.deepEqual(await fs.readFile(partial), second)
  assert.equal(requests.findLast(item => item.endpoint === '/other').range, null)
  passed.push('changed pin discards previous version instead of resuming its bytes')

  assert.equal((await run('/missing', cache('missing'))).code, 22)
  assert.equal(counts.get('/missing'), 1)
  assert.equal((await run('/large', cache('large'))).code, 63)
  assert.equal(counts.get('/large'), 1)
  assert.equal((await run('/chunked-large', cache('chunked-large'))).code, 63)
  assert.equal(counts.get('/chunked-large'), 1)
  await assert.rejects(fs.stat(cache('chunked-large')), { code: 'ENOENT' })
  assert.equal((await run('/chunked-exact', cache('chunked-exact'))).code, 0)
  passed.push('HTTP rejection and declared or chunked oversized bodies fail without retry')

  const unconfirmed = cache('unconfirmed')
  await seed(unconfirmed, body, false)
  const beforeUnconfirmed = requests.length
  assert.equal((await run('/good', unconfirmed)).code, 0)
  assert.equal(requests.length, beforeUnconfirmed + 1)
  passed.push('exact bytes without a completed-transfer receipt cannot become warm-cache success')

  const link = cache('link'), outside = path.join(directory, 'untouched')
  await fs.mkdir(path.dirname(link), { recursive: true }); await fs.writeFile(outside, 'preserve')
  await fs.symlink(outside, link)
  const beforeRejected = requests.length
  assert.equal((await run('/good', link)).code, 65)
  assert.equal((await fs.readFile(outside, 'utf8')), 'preserve')
  assert.equal((await run('/good', cache('http'), body, base.replace('https:', 'http:') + '/good')).code, 65)
  assert.equal(requests.length, beforeRejected)
  passed.push('symlink cache and insecure URLs are rejected before external work')

  const fixtureCurlConfigDirectory = path.join(directory, 'curl-config')
  await fs.mkdir(fixtureCurlConfigDirectory)
  await fs.writeFile(path.join(fixtureCurlConfigDirectory, '.curlrc'), 'insecure\n')
  const beforeUntrusted = requests.length
  assert.equal((await run('/good', cache('untrusted'), body, base + '/good', {
    CURL_HOME: fixtureCurlConfigDirectory, CURL_CA_BUNDLE: undefined,
    SSL_CERT_FILE: undefined, SSL_CERT_DIR: undefined,
  })).code, 60)
  assert.equal(requests.length, beforeUntrusted)
  passed.push('untrusted TLS is rejected even when a hidden curlrc requests insecure mode')
  console.log(JSON.stringify({ passed, failures: [], transport: 'actual curl, certificate-verified loopback HTTPS',
    attempts: requests.length, noExternalRequests: true }, null, 2))
} finally {
  if (server) {
    const closed = new Promise((resolve, reject) => server.close(error => error ? reject(error) : resolve()))
    server.closeAllConnections()
    await closed
  }
  await fs.rm(directory, { recursive: true, force: true })
}
