/// <reference types="vitest/config" />
import { defineConfig, searchForWorkspaceRoot } from 'vite';
import react from '@vitejs/plugin-react';
import tailwindcss from '@tailwindcss/vite';
import { fileURLToPath } from 'node:url';

export default defineConfig({
  plugins: [react(), tailwindcss()],
  resolve: {
    // `@/` is the shadcn convention; generated components import through it.
    alias: { '@': fileURLToPath(new URL('./src', import.meta.url)) },
  },
  build: {
    // The .NET host serves this from wwwroot; Dockerfile copies dist/ there.
    outDir: 'dist',
    emptyOutDir: true,
    sourcemap: false,
    license: { fileName: 'third-party-licenses.txt' },
  },
  test: {
    // jsdom rather than a real browser: these tests assert what the component renders,
    // not how a browser paints it. A headless browser would be the right tool for
    // "is this actually visible", and is a different, slower kind of test.
    environment: 'jsdom',
    globals: true,
    setupFiles: ['./src/test/setup.ts'],
    // Above the 5 s that one findBy or waitFor may take (src/test/setup.ts), so a test with a slow wait on a loaded host
    // fails at that wait, with its message, and not at the test's own budget.
    testTimeout: 20000,
    // Generated code is not ours to cover.
    coverage: { exclude: ['src/generated/**', '**/*.config.ts'] },
  },
  server: {
    port: 5180,
    fs: {
      // The default, plus the server directories tests read: terms.test.ts holds lib/terms.ts
      // to SparseEncoder.cs, and api.test.ts holds the upload batch size to DexiconOptions.cs.
      // Both live outside this package.
      allow: [
        searchForWorkspaceRoot(process.cwd()),
        '../../src/Dexicon.Core/Search',
        '../../src/Dexicon.Core/Configuration',
      ],
    },
    // `npm run dev` talks to the locally-running API (scripts/dev.ps1).
    proxy: {
      '/api': 'http://127.0.0.1:8477',
      '/healthz': 'http://127.0.0.1:8477',
      '/mcp': 'http://127.0.0.1:8477',
    },
  },
});
