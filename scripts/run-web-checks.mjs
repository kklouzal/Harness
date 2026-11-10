#!/usr/bin/env node
// Runs the web gate: unit tests, the production build and every `test:*` browser smoke in package.json, with a bounded
// number running at once. The smokes are independent processes (each builds into its own mkdtemp directory and
// previews on port 0), so they need no ordering. Each check's full output goes to its own log; the summary lists every
// check with its exit status and duration, and the process exits non-zero if any check failed.
//
// Usage: node scripts/run-web-checks.mjs [--jobs N] [--logs DIR] [--only REGEX]
import { spawn } from 'node:child_process'
import fs from 'node:fs'
import os from 'node:os'
import path from 'node:path'
import { fileURLToPath } from 'node:url'

const root = fileURLToPath(new URL('../', import.meta.url))
const web = path.join(root, 'web')
const argv = process.argv.slice(2)
const option = name => { const i = argv.indexOf(name); return i >= 0 ? argv[i + 1] : undefined }
// Each smoke is one Node process running a Vite build and then Chromium; about one CPU each at its peak.
const jobs = Number(option('--jobs') ?? Math.max(1, Math.floor(os.availableParallelism() / 2)))
if (!Number.isInteger(jobs) || jobs < 1) throw new Error('--jobs must be a positive integer')
const logs = path.resolve(option('--logs') ?? fs.mkdtempSync(path.join(os.tmpdir(), 'harness-web-checks-')))
const only = option('--only') ? new RegExp(option('--only')) : null
fs.mkdirSync(logs, { recursive: true })

const scripts = JSON.parse(fs.readFileSync(path.join(web, 'package.json'), 'utf8')).scripts
const names = ['test', 'build', ...Object.keys(scripts).filter(name => name.startsWith('test:'))]
  .filter(name => scripts[name] && (!only || only.test(name)))

const results = []
const run = name => new Promise(resolve => {
  const started = performance.now()
  const log = fs.openSync(path.join(logs, name.replace(/[^\w.-]/g, '_') + '.log'), 'w')
  const child = spawn('npm', ['run', '--silent', name], { cwd: web, stdio: ['ignore', log, log] })
  child.on('error', error => { fs.writeSync(log, String(error)); child.emit('close', 127) })
  child.on('close', code => {
    fs.closeSync(log)
    const result = { name, code: code ?? 1, seconds: (performance.now() - started) / 1000 }
    results.push(result)
    process.stdout.write(`${result.code === 0 ? 'ok  ' : 'FAIL'} ${name} (${result.seconds.toFixed(1)}s)\n`)
    resolve()
  })
})

const started = performance.now()
const queue = [...names]
await Promise.all(Array.from({ length: Math.min(jobs, queue.length) }, async () => {
  while (queue.length) await run(queue.shift())
}))
const failed = results.filter(result => result.code !== 0)
console.log(`${results.length} checks, ${failed.length} failed, ${((performance.now() - started) / 1000).toFixed(1)}s with ${jobs} jobs; logs in ${logs}`)
for (const result of failed) console.log(`failed: ${result.name} (exit ${result.code}) -> ${path.join(logs, result.name.replace(/[^\w.-]/g, '_') + '.log')}`)
process.exitCode = failed.length ? 1 : 0
