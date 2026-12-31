import { readFileSync } from 'node:fs'
import { fileURLToPath } from 'node:url'
import { defineConfig, type Plugin } from 'vite'
import react from '@vitejs/plugin-react'

/** These and everything they import, directly or not. */
const withImports = (names: Iterable<string>, imports: (name: string) => Iterable<string>, found = new Set<string>()): Set<string> => {
  for (const name of names) if (!found.has(name)) withImports(imports(name), imports, found.add(name))
  return found
}

/** What the entry loads, and what the application (src/application.tsx, which it imports at once) then loads for itself. */
let entryModules: Set<string> | undefined
let applicationModules: Set<string> | undefined

/**
 * index.html as the build serves it. The entry is small and imports the application (src/application.tsx) at once; the
 * page preloads that code itself, so it does not wait for the entry to ask. And public/theme-boot.js, which holds up the
 * first paint, gets a hashed name among the assets, so that a browser that has it does not ask for it again.
 */
const pageHead = (): Plugin => ({
  name: 'harness-page-head',
  apply: 'build',
  buildStart() {
    this.emitFile({ type: 'asset', name: 'theme-boot.js', source: readFileSync(new URL('public/theme-boot.js', import.meta.url)) })
  },
  transformIndexHtml: {
    order: 'post',
    handler(html, { bundle, chunk: entry }) {
      const themeBoot = Object.values(bundle!).find((file) => file.type === 'asset' && file.names.includes('theme-boot.js'))
      if (!themeBoot || !html.includes('"/theme-boot.js"')) throw new Error('index.html no longer loads theme-boot.js: see pageHead.')
      const chunk = (name: string) => bundle![name] as { imports: string[]; dynamicImports: string[] }
      const entryChunks = withImports([entry!.fileName], (name) => chunk(name).imports)
      const application = [...entryChunks].flatMap((name) => chunk(name).dynamicImports)
      if (application.length !== 1) throw new Error('The entry imports more or less than the application on demand: see pageHead.')
      return {
        html: html.replace('"/theme-boot.js"', `"/${themeBoot.fileName}"`),
        tags: [...withImports(application, (name) => chunk(name).imports)].filter((file) => !entryChunks.has(file))
          .map((file) => ({ tag: 'link', attrs: { rel: 'modulepreload', crossorigin: true, href: `/${file}` }, injectTo: 'head' as const })),
      }
    },
  },
})

export default defineConfig({
  plugins: [react(), pageHead()],
  build: {
    // The CSP (deploy/nginx-security-headers.conf) admits only same-origin images and fonts,
    // so no asset may be inlined as a data: URI.
    assetsInlineLimit: 0,
    rolldownOptions: {
      output: {
        codeSplitting: {
          // One file for the application and one for the libraries it always loads. What it loads when that is used (a view,
          // the terminal, the screenshot library) keeps its own, and what the entry needs stays with the entry.
          groups: [{
            debugName: 'application',
            includeDependenciesRecursively: false,
            name: (id, context) => {
              const imports = (name: string) => context.getModuleInfo(name)?.importedIds ?? []
              entryModules ??= withImports([fileURLToPath(new URL('src/main.tsx', import.meta.url))], imports)
              applicationModules ??= withImports([fileURLToPath(new URL('src/application.tsx', import.meta.url))], imports)
              return entryModules.has(id) || !applicationModules.has(id) ? null : id.includes('/node_modules/') ? 'vendor' : 'application'
            },
          }],
        },
        strictExecutionOrder: true,
      },
    },
  },
  server: {
    proxy: {
      // The server admits API requests only with the web proxy key (ApiAccess:ProxyKey), so
      // the dev proxy adds it like NGINX does; without HARNESS_PROXY_KEY the server rejects them.
      '/api': {
        target: 'http://localhost:5080',
        headers: process.env.HARNESS_PROXY_KEY ? { 'X-Harness-Proxy-Key': process.env.HARNESS_PROXY_KEY } : {},
      },
    },
  },
})
