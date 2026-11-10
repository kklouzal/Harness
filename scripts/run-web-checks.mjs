#!/usr/bin/env node
// Runs the web gate: unit tests, the production build and every `test:*` browser smoke in package.json, with a bounded
// number running at once. The smokes are independent processes (each previews on port 0), so they need no ordering.
// The smokes that preview the default production build (those importing scripts/web-build-fixture.mjs) share one build:
// it is made here once, read-only, and named to them in HARNESS_WEB_PREBUILT; they start once it exists, and the other
// checks start meanwhile. Checks start longest first, by their durations in the previous run (new ones first), so a
// long smoke does not start last. Each check's full output goes to its own log; the summary lists every check with its
// exit status and duration, and the process exits non-zero if any check (or the shared build) failed.
//
// Usage: node scripts/run-web-checks.mjs [--jobs N] [--logs DIR] [--only REGEX]
import { spawn } from 'node:child_process'
import fs from 'node:fs'
import os from 'node:os'
import path from 'node:path'
import { fileURLToPath } from 'node:url'
import { buildWebApp, PREBUILT_VARIABLE } from './web-build-fixture.mjs'

const root = fileURLToPath(new URL('../', import.meta.url))
const web = path.join(root, 'web')
const argv = process.argv.slice(2)
const option = name => { const i = argv.indexOf(name); return i >= 0 ? argv[i + 1] : undefined }
// Each smoke is one Node process running Chromium (and a Vite build or dev server); about one CPU each at its peak.
const jobs = Number(option('--jobs') ?? Math.max(1, Math.floor(os.availableParallelism() / 2)))
if (!Number.isInteger(jobs) || jobs < 1) throw new Error('--jobs must be a positive integer')
const logs = path.resolve(option('--logs') ?? fs.mkdtempSync(path.join(os.tmpdir(), 'harness-web-checks-')))
const only = option('--only') ? new RegExp(option('--only')) : null
fs.mkdirSync(logs, { recursive: true })
const logPath = name => path.join(logs, name.replace(/[^\w.-]/g, '_') + '.log')

const scripts = JSON.parse(fs.readFileSync(path.join(web, 'package.json'), 'utf8')).scripts
const names = ['test', 'build', ...Object.keys(scripts).filter(name => name.startsWith('test:'))]
  .filter(name => scripts[name] && (!only || only.test(name)))
// A check uses the shared build when its script (`node <file>`) imports the fixture that reads HARNESS_WEB_PREBUILT.
const usesSharedBuild = name => {
  const file = /^node\s+(\S+\.mjs)$/.exec(scripts[name].trim())?.[1]
  return file !== undefined && fs.readFileSync(path.resolve(web, file), 'utf8').includes('/web-build-fixture.mjs')
}

// Durations from the previous run order the queue; a missing or unreadable record only loses the ordering.
const durationsPath = path.join(web, 'node_modules', '.cache', 'harness-web-checks', 'durations.json')
let previous = {}
try { previous = JSON.parse(fs.readFileSync(durationsPath, 'utf8')) } catch {}
const queue = names.map(name => ({ name, shared: usesSharedBuild(name), expected: Number(previous[name]) || Infinity }))
  .sort((a, b) => b.expected - a.expected)

const results = []
const report = result => {
  results.push(result)
  process.stdout.write(`${result.code === 0 ? 'ok  ' : 'FAIL'} ${result.name} (${result.seconds.toFixed(1)}s)\n`)
}

// The shared build, made read-only so that no smoke can change what another previews.
const setWritable = (target, writable) => {
  if (fs.statSync(target).isDirectory()) {
    if (writable) fs.chmodSync(target, 0o755)
    for (const entry of fs.readdirSync(target)) setWritable(path.join(target, entry), writable)
    if (!writable) fs.chmodSync(target, 0o555)
  } else fs.chmodSync(target, writable ? 0o644 : 0o444)
}
const sharedName = 'shared web build'
let shared = null, prebuiltSettled = false
const prebuilt = (async () => {
  if (!queue.some(check => check.shared)) return null
  const started = performance.now()
  shared = fs.mkdtempSync(path.join(os.tmpdir(), 'harness-web-prebuilt-'))
  try {
    await buildWebApp(shared)
    setWritable(shared, false)
    report({ name: sharedName, code: 0, seconds: (performance.now() - started) / 1000 })
    return shared
  } catch (error) {
    // The smokes then build for themselves, as they do when run alone, and report their own results.
    fs.writeFileSync(logPath(sharedName), String(error?.stack ?? error))
    report({ name: sharedName, code: 1, seconds: (performance.now() - started) / 1000 })
    return null
  }
})().finally(() => { prebuiltSettled = true })

const run = (name, sharedOutput) => new Promise(resolve => {
  const started = performance.now()
  const log = fs.openSync(logPath(name), 'w')
  const env = { ...process.env }
  delete env[PREBUILT_VARIABLE]
  if (sharedOutput) env[PREBUILT_VARIABLE] = sharedOutput
  const child = spawn('npm', ['run', '--silent', name], { cwd: web, env, stdio: ['ignore', log, log] })
  child.on('error', error => { fs.writeSync(log, String(error)); child.emit('close', 127) })
  child.on('close', code => {
    fs.closeSync(log)
    report({ name, code: code ?? 1, seconds: (performance.now() - started) / 1000 })
    resolve()
  })
})

const started = performance.now()
// Each worker takes the longest queued check that can start: one using the shared build waits until it is made.
const next = async () => {
  for (;;) {
    const index = queue.findIndex(check => !check.shared || prebuiltSettled)
    if (index >= 0) return queue.splice(index, 1)[0]
    if (!queue.length) return null
    await prebuilt
  }
}
try {
  await Promise.all(Array.from({ length: Math.min(jobs, queue.length) }, async () => {
    for (let check; (check = await next());) await run(check.name, check.shared ? await prebuilt : null)
  }))
} finally {
  await prebuilt
  if (shared) { setWritable(shared, true); fs.rmSync(shared, { recursive: true, force: true }) }
}
try {
  fs.mkdirSync(path.dirname(durationsPath), { recursive: true })
  const durations = { ...previous, ...Object.fromEntries(results.filter(result => result.name !== sharedName).map(result => [result.name, result.seconds])) }
  fs.writeFileSync(durationsPath, JSON.stringify(durations, null, 1))
} catch (error) { console.log(`durations not recorded: ${error.message}`) }
const failed = results.filter(result => result.code !== 0)
console.log(`${results.length} checks, ${failed.length} failed, ${((performance.now() - started) / 1000).toFixed(1)}s with ${jobs} jobs; logs in ${logs}`)
for (const result of failed) console.log(`failed: ${result.name} (exit ${result.code}) -> ${logPath(result.name)}`)
process.exitCode = failed.length ? 1 : 0
