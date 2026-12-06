// The production web build that the browser smokes preview: web/index.html built with Vite's defaults and no config
// file. The gate runner (scripts/run-web-checks.mjs) builds it once with buildWebApp, makes it read-only and names the
// directory in HARNESS_WEB_PREBUILT; a smoke run alone builds its own copy into a temporary directory. A smoke that
// needs other build options (a config file, extra inputs, no minification) builds for itself and does not use this.
import fs from 'node:fs/promises'
import os from 'node:os'
import path from 'node:path'
import { createRequire } from 'node:module'
import { fileURLToPath, pathToFileURL } from 'node:url'

const root = fileURLToPath(new URL('../', import.meta.url)).replace(/\/$/, '')
const require = createRequire(root + '/web/package.json')

export const PREBUILT_VARIABLE = 'HARNESS_WEB_PREBUILT'

/** Builds the app into `outDir`, which must exist and be empty. */
export async function buildWebApp(outDir) {
  const { build } = await import(pathToFileURL(require.resolve('vite')).href)
  await build({ configFile: false, root: root + '/web', logLevel: 'error', build: { outDir, emptyOutDir: false } })
}

/**
 * The directory a smoke previews (`output`): the runner's shared build when HARNESS_WEB_PREBUILT names one, else a new
 * temporary directory that `build()` fills. `dispose()` removes only a directory this process created. A smoke never
 * writes into `output`: the shared one is read-only.
 */
export async function webAppBuild(prefix) {
  const shared = process.env[PREBUILT_VARIABLE]
  if (shared) {
    await fs.access(path.join(shared, 'index.html'))
    return { output: shared, build: async () => {}, dispose: async () => {} }
  }
  const output = await fs.mkdtemp(path.join(os.tmpdir(), prefix))
  return { output, build: () => buildWebApp(output), dispose: () => fs.rm(output, { recursive: true, force: true }) }
}
