// Deterministic project-check fixture: node fake-check.mjs MODE [ARG] [FILES...]. It prints
// GCC-style findings ("path:line:col: severity: message [code]") and probes its sandbox.
// Modes: files (one warning per file, the message names HOME), probe (tries to write into the
// working directory and into HOME, counts runs in a HOME file, reports each outcome), many N
// (N distinct findings), flood MB (MB mebibytes of findings), sleep MS (one finding, the wait, another),
// span (prints its start and end time, waiting ARG ms between), fail (stderr only, exit 3), fail-on-stdout
// (like tsc with a bad configuration: the reason on standard output, exit 2),
// allocate MB (holds that much resident memory for 10 s), cdb DIR (like clang-tidy -p DIR: one warning per
// compile command of each file, printed with the entry's own file spelling, relative to its directory,
// plus one for each -I directory's common.fake).
import { existsSync, readFileSync, writeFileSync } from 'node:fs'
import { randomFillSync } from 'node:crypto'
import path from 'node:path'

const [mode, argument, ...rest] = process.argv.slice(2)
const out = text => process.stdout.write(text + '\n')
const sleep = ms => new Promise(resolve => setTimeout(resolve, ms))

switch (mode) {
  case 'files':
    for (const file of [argument, ...rest].filter(Boolean)) out(`${file}:1:1: warning: checked with HOME ${process.env.HOME} [fake-file]`)
    break
  case 'probe': {
    try {
      writeFileSync(path.join(process.cwd(), 'written-by-check'), 'x')
      out('written-by-check:1:1: error: the check wrote into the worktree [worktree-write]')
    } catch (error) {
      out(`probe.fake:1:1: info: worktree write refused: ${error.code} [worktree-refused]`)
    }
    const counter = path.join(process.env.HOME, 'runs')
    const runs = (existsSync(counter) ? Number(readFileSync(counter, 'utf8')) : 0) + 1
    writeFileSync(counter, String(runs))
    out(`probe.fake:2:1: info: run ${runs} with TMPDIR ${process.env.TMPDIR} proxy ${process.env.HTTPS_PROXY} [scratch-runs]`)
    break
  }
  case 'many':
    for (let index = 0; index < Number(argument); index++) out(`many.fake:${index + 1}:1: warning: finding ${index} [many]`)
    break
  case 'flood': {
    const line = 'flood.fake:1:1: warning: ' + 'x'.repeat(200) + ' [flood]\n'
    const total = Number(argument) * 1048576
    let written = 0
    let index = 0
    while (written < total) {
      const chunk = line.replace('1:1', `${++index}:1`)
      if (!process.stdout.write(chunk)) await new Promise(resolve => process.stdout.once('drain', resolve))
      written += chunk.length
    }
    break
  }
  case 'sleep':
    out('early.fake:1:1: warning: printed before the wait [early]')
    await sleep(Number(argument))
    out('slow.fake:1:1: warning: finished [slow]')
    break
  case 'span': {
    const started = Date.now()
    await sleep(Number(argument))
    out(`span.fake:1:1: info: span ${started} ${Date.now()} [span]`)
    break
  }
  case 'fail':
    process.stderr.write('fake check could not run\n')
    process.exit(3)
    break
  case 'fail-on-stdout':
    out('error: no input files')
    process.exitCode = 2
    break
  case 'allocate': {
    globalThis.held = Array.from({ length: Number(argument) }, () => randomFillSync(Buffer.allocUnsafeSlow(1048576)))
    await sleep(10_000)
    out('allocate.fake:1:1: warning: done [allocate]')
    break
  }
  case 'cdb': {
    const entries = JSON.parse(readFileSync(path.join(argument, 'compile_commands.json'), 'utf8'))
    for (const file of rest) {
      const compiled = entries.filter(entry => path.resolve(entry.directory, entry.file) === path.resolve(file))
      if (compiled.length === 0) process.stderr.write(`Skipping ${file}. Compile command not found.\n`)
      for (const entry of compiled) {
        out(`${entry.file}:1:1: warning: compiled in ${path.relative(process.cwd(), entry.directory) || '.'} [fake-cdb]`)
        const args = entry.arguments ?? entry.command.split(' ')
        for (const include of args.filter(arg => arg.startsWith('-I'))) out(`${include.slice(2)}/common.fake:2:1: warning: included [fake-header]`)
      }
    }
    break
  }
  default:
    process.stderr.write(`unknown mode ${mode}\n`)
    process.exit(2)
}
