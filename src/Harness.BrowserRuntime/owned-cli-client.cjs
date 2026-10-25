'use strict';

// The official @playwright/cli entry invokes this same exported async program.
// Native ownership awaits it and reserves exits 200/201 for a terminal program
// receipt. Early process.exit(), rejection, signals and ordinary exits have no
// receipt. Output is unchanged; the native broker drains it independently.
const { program } = require('playwright-core/lib/tools/cli-client/program');
const { version } = require('./node_modules/@playwright/cli/package.json');

async function main() {
  try {
    await program({ embedderVersion: version });
    const status = process.exitCode ?? 0;
    if (status === 0) process.exitCode = 200;
    else if (status === 1) process.exitCode = 201;
    // An unrecognized terminal status is not silently normalized to success.
  } catch (error) {
    const message = error instanceof Error ? error.stack || error.message : String(error);
    process.stderr.write(String(message).slice(0, 1000).toWellFormed() + '\n');
    process.exitCode = 1;
  }
}

void main();
