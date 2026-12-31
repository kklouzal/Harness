'use strict';

// Image build step: writes cli.config.json, the pinned CLI's default configuration.
//
// A windowless Chromium still preloads its address bar's suggestion pages in a renderer of their own (about 35 MB
// for each open browser). Turning those features off needs --disable-features, and Chromium honours only the last
// such switch, so the list Playwright passes itself has to be repeated in full. It is taken from the pinned
// Playwright, by letting it start a stand-in that records its arguments instead of a browser.
//
// timeouts.settle: after a click, a script or a submit the CLI waits this long for requests the action causes, waits for
// those (up to 5 s), and then waits this long again. Its default of 500 ms was half or more of most actions. The agent
// mostly looks at the page in its next response, a second or more later, and then sees the same with either value. A call
// asked for in the same response comes right after it, so Harness holds that one back for the difference
// (PlaywrightPageTool.SettledAfterAction): change the two together.
const assert = require('node:assert/strict');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const { chromium } = require('playwright-core');

const unusedFeatures = ['WebUIOmniboxPopup', 'WebUIOmniboxAimPopup'];
const option = '--disable-features=';

async function main() {
  const directory = fs.mkdtempSync(path.join(os.tmpdir(), 'cli-config-'));
  try {
    const recorder = path.join(directory, 'browser');
    const recorded = path.join(directory, 'arguments');
    fs.writeFileSync(recorder, `#!/bin/sh\nprintf '%s\\n' "$@" > '${recorded}'\nexit 1\n`, { mode: 0o755 });
    await assert.rejects(chromium.launch({ executablePath: recorder, headless: true }));
    const lists = fs.readFileSync(recorded, 'utf8').split('\n').filter(argument => argument.startsWith(option));
    assert.equal(lists.length, 1, 'Playwright no longer passes exactly one --disable-features list; review this file');
    const args = [[lists[0], ...unusedFeatures].join(',')];
    fs.writeFileSync(path.join(__dirname, 'cli.config.json'), JSON.stringify({ browser: { launchOptions: { args } }, timeouts: { settle: 200 } }, null, 2) + '\n');
  } finally {
    fs.rmSync(directory, { recursive: true });
  }
}

main().catch(error => { console.error(error); process.exitCode = 1; });
