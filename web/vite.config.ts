import { defineConfig } from 'vite'
import react from '@vitejs/plugin-react'

export default defineConfig({
  plugins: [react()],
  build: {
    // The CSP (deploy/nginx-security-headers.conf) admits only same-origin images and fonts,
    // so no asset may be inlined as a data: URI.
    assetsInlineLimit: 0,
    rolldownOptions: {
      output: {
        codeSplitting: {
          groups: [
            {
              name: 'vendor',
              test: /node_modules/,
              // Only dependencies of the initial (static) graph. Without this tag the
              // group merged the dynamically imported @xterm/xterm (~340 KB) with
              // markdown's statically imported structured-clone helper, so the
              // terminal library was modulepreloaded on every first load.
              tags: ['$initial'],
              minSize: 100_000,
              maxSize: 350_000,
              priority: 10,
            },
          ],
        },
        strictExecutionOrder: true,
      },
    },
  },
  server: {
    proxy: {
      '/api': 'http://localhost:5080',
    },
  },
})
