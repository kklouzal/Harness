import { defineConfig } from 'vite'
import react from '@vitejs/plugin-react'

export default defineConfig({
  plugins: [react()],
  build: {
    rolldownOptions: {
      output: {
        codeSplitting: {
          groups: [
            {
              name: 'vendor',
              test: /node_modules/,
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
