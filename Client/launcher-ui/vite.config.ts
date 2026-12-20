import { defineConfig } from 'vite'
import react from '@vitejs/plugin-react'

// Dev server port is fixed: the Tauri config and the sidecar CORS list both expect 5179.
export default defineConfig({
  plugins: [react()],
  clearScreen: false,
  server: {
    port: 5179,
    strictPort: true,
    watch: { ignored: ['**/src-tauri/**'] },
  },
  build: {
    target: 'es2022',
    chunkSizeWarningLimit: 1024,
    // Never inline assets as data: URIs: the Tauri CSP (default-src 'self', no font-src) blocks data: fonts.
    assetsInlineLimit: 0,
  },
})
