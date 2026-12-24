/// <reference types="vitest/config" />
import { execSync } from 'node:child_process'
import { defineConfig, type BuildOptions, type Plugin } from 'vite'
import react from '@vitejs/plugin-react'
import { createWsProxyTrace } from './scripts/proxy-trace.mjs'

function gitSha(): string {
  try {
    return execSync('git rev-parse HEAD', { encoding: 'utf8' }).trim() || 'unknown'
  } catch {
    return 'unknown'
  }
}

// When running under Aspire, the server URL is injected via environment variable.
// Falls back to the fixed standalone dev backend on localhost:17202.
const serverUrl =
  process.env['services__antiphon-server__http__0'] ??
  process.env['services__server__http__0'] ??
  'http://localhost:17202'

// Shared between the dev server (`server`) and the built-bundle server (`preview`) so port 17203
// behaves the same way under either mode client/scripts/serve.mjs picks (CARD-0216): same allowed
// hosts, same /api and /hubs proxy. strictPort is deliberate — a busy 17203 must fail loudly
// rather than Vite silently drifting onto a port that belongs to the session-runner (17204) or the
// Aspire dashboard (17205).
const sharedServerConfig = {
  port: parseInt(process.env['VITE_PORT'] ?? '17203'),
  strictPort: true,
  // Allow access via the per-machine reverse proxies (antiphon.laptop.codeperf.net /
  // antiphon.desktop.codeperf.net) and the machine-agnostic antiphon.localhost.codeperf.net,
  // in addition to localhost. The leading dot matches the domain and all its subdomains.
  allowedHosts: ['.laptop.codeperf.net', '.desktop.codeperf.net', '.localhost.codeperf.net'],
  proxy: {
    // ws:true is NOT only for /hubs. The phone-home control plane (CARD-0604) reaches the
    // server as GET /api/session-runners/{runnerId}/connect, a WebSocket upgrade under /api,
    // and antiphon.<machine>.codeperf.net fronts 17203 rather than 17202 — so a remote runner's
    // upgrade arrives here first. Without ws:true this proxy forwards the request with the
    // hop-by-hop Upgrade headers dropped, Kestrel sees a plain GET and refuses it with
    // "WebSocket upgrade is required" (409 phone_home_websocket_required) while POST
    // /api/session-runners/register keeps succeeding — the runner then registers forever and
    // never becomes available. Found by CARD-0604 CP-6a against the live server2 runner.
    '/api': {
      target: serverUrl,
      changeOrigin: true,
      ws: true,
      configure: createWsProxyTrace({ label: '/api' }),
    },
    '/hubs': {
      target: serverUrl,
      changeOrigin: true,
      ws: true,
    },
    // GitHub #113: the BYOA guides as Markdown for agents (`/byoa/reviews.md`). Only `.md` paths: `/byoa/reviews` and
    // `/byoa/keys` are pages of this client.
    '^/byoa/[^/]+\\.md$': {
      target: serverUrl,
      changeOrigin: true,
    },
  },
}

// vite preview's `preview.headers` would apply to EVERY response including index.html, which is
// not content-hashed and must stay revalidatable — so the long-lived cache header goes on
// /assets/* only, via preview middleware, never on preview.headers.
function immutableAssetsCache(): Plugin {
  return {
    name: 'antiphon-immutable-assets-cache',
    configurePreviewServer(server) {
      server.middlewares.use((req, res, next) => {
        if (req.url?.startsWith('/assets/')) {
          res.setHeader('Cache-Control', 'public, max-age=31536000, immutable')
        }
        next()
      })
    },
  }
}

// The watcher (`vite build --watch`, client/scripts/serve.mjs) rebuilds in place so a rebuild
// never wipes dist/ out from under a mid-load page or a later lazy-loaded chunk. This only
// changes emptyOutDir when the env var is present; a plain `npm run build` is unaffected and gets
// Vite's normal default behaviour.
//
// The watcher also polls (CARD-0379). Git writes a changed file by unlinking it and creating a new
// one; Rolldown's native per-file watch stays on the dead inode, so after the first Git checkout,
// merge or reset of a file it could stop rebuilding for that file. Polling compares stat results and
// sees every replacement. Vite 8 forwards only build.watch.chokidar.usePolling and .interval to
// Rolldown (and overwrites build.watch.watcher), though its types describe build.watch as Rolldown's
// options, which have no `chokidar`; hence the cast.
// 3000 ms, not 1000: on the Linux host the idle watcher over this client cost 3.9% of one core at
// 1000 ms against 0.15% native (2026-12-24), and the desktop also runs release qualifications.
// client/scripts/watch-git-check.mjs is the check.
const buildConfig: Pick<BuildOptions, 'emptyOutDir' | 'watch'> = {}
if (process.env['ANTIPHON_VITE_KEEP_OUTDIR']) {
  buildConfig.emptyOutDir = false
  buildConfig.watch = { chokidar: { usePolling: true, interval: 3000 } } as unknown as BuildOptions['watch']
}

export default defineConfig({
  plugins: [react(), immutableAssetsCache()],
  define: {
    __ANTIPHON_SHA__: JSON.stringify(gitSha()),
  },
  server: sharedServerConfig,
  preview: sharedServerConfig,
  build: {
    ...buildConfig,
    // Vite 8 / Rolldown: `manualChunks` object form is gone and the function form is
    // deprecated. `codeSplitting.groups` is the replacement that pins vendor packages
    // so a feature-code change does not invalidate the react/mantine/tanstack cache.
    rolldownOptions: {
      output: {
        codeSplitting: {
          groups: [
            {
              name: 'vendor-react',
              test: /[\\/]node_modules[\\/](?:react|react-dom|scheduler|react-router)(?:[\\/]|$)/,
            },
            {
              name: 'vendor-mantine',
              test: /[\\/]node_modules[\\/]@mantine[\\/]/,
            },
            {
              name: 'vendor-tanstack',
              test: /[\\/]node_modules[\\/]@tanstack[\\/]/,
            },
          ],
        },
      },
    },
  },
  test: {
    globals: true,
    environment: 'jsdom',
    setupFiles: './src/test/setup.ts',
    css: true,
    deps: {
      optimizer: {
        client: {
          enabled: true,
          // Share Vite's pre-bundles across isolated jsdom workers. Keep MSW's
          // Node entry external so it uses the real Node network modules.
          include: [
            '@mantine/core',
            '@mantine/hooks',
            '@mantine/notifications',
            '@tanstack/react-query',
            '@testing-library/jest-dom/vitest',
            '@testing-library/react',
            '@testing-library/user-event',
          ],
        },
      },
    },
    // The ONE test budget for the whole suite (CARD-0069). The 5s default had no real headroom:
    // measured on the 2026-08-19 baseline, the slowest interaction tests take 1.9–2.9s alone and
    // 2–4.6s inside a full parallel run on an otherwise-idle 8-thread machine (CardEditModal's
    // worst case hit 4 584ms — 92% of 5 000), so any concurrent build/agent load tips unrelated
    // files over the line and the suite grows a rotating flake cast. Before this was global, 14
    // files carried their own `vi.setConfig({ testTimeout: 20_000 })` — same number, scattered.
    // A timeout here is a hang detector, not a performance budget: do NOT re-add per-file
    // overrides, and do not raise this to absorb a genuinely slow test — make the test cheaper
    // (see docs/superpowers/plans/2026-08-19-card-0069-client-flake-cast-plan.md).
    testTimeout: 20_000,
  },
})
