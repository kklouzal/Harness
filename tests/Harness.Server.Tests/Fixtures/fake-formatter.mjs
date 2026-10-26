// Deterministic formatter fixture: removes trailing spaces from every line.
// Stdin mode (no file argument) writes the result to stdout; with a file argument it rewrites
// that file in place. --fail exits 2 with a message on stderr; --sleep never finishes.
import { readFileSync, writeFileSync } from 'node:fs'

const args = process.argv.slice(2)
if (args.includes('--fail')) { process.stderr.write('fake formatter: syntax error at 1:1\n'); process.exit(2) }
if (args.includes('--sleep')) setInterval(() => {}, 1000)
else {
  const file = args.find(arg => !arg.startsWith('--'))
  const format = text => text.split('\n').map(line => line.replace(/[ \t]+$/, '')).join('\n')
  if (file) writeFileSync(file, format(readFileSync(file, 'utf8')))
  else process.stdout.write(format(readFileSync(0, 'utf8')))
}
