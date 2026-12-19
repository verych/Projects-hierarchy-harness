import { defineConfig } from 'vite';
import react from '@vitejs/plugin-react';

// The production bundle is copied into the WPF app (wwwroot) and served from https://app.harness.local.
export default defineConfig({
  plugins: [react()],
  base: './',
  build: {
    outDir: '../Harness.App/wwwroot',
    emptyOutDir: true,
    sourcemap: false,
    chunkSizeWarningLimit: 1500,
  },
  server: { port: 5173, strictPort: true },
});
