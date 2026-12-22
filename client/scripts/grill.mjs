// The review UX grill pack (src/stories/grill), outside Storybook.
//
//   npm run grill              build one self-contained HTML file and print its path (opens from disk, no server, works offline)
//   npm run grill -- shots     take the "today" pictures again from the running Storybook, then build
//
// The file goes to client/dist-grill/index.html (ignored by git); GRILL_OUT writes it somewhere else.
// Taking pictures needs Storybook on 17209 and a CDP browser (npm run storybook, npm run cdp-browser).

import { mkdirSync, writeFileSync } from 'node:fs'
import { dirname, join, resolve } from 'node:path'
import { fileURLToPath, pathToFileURL } from 'node:url'
import react from '@vitejs/plugin-react'
import { build } from 'vite'

const clientDir = join(dirname(fileURLToPath(import.meta.url)), '..')
const grill = join(clientDir, 'src/stories/grill')
const out = resolve(process.env.GRILL_OUT ?? join(clientDir, 'dist-grill/index.html'))

// name: [story id, width, clip x, y, width, height]. A clip taller than the page stops at its end.
const SHOTS = {
  'run-header': ['review-review-run--findings-as-gate-reviewer', 1440, 40, 100, 1360, 340],
  run: ['review-review-run--findings-as-gate-reviewer', 1440, 40, 100, 1360, 1080],
  findings: ['review-review-run--findings-as-gate-reviewer', 1440, 40, 430, 1050, 740],
  gate: ['review-review-run--findings-as-gate-reviewer', 1440, 1084, 430, 316, 520],
  'run-phone': ['review-review-run--findings-as-gate-reviewer', 390, 0, 140, 390, 1100],
  runs: ['review-review-runs--table', 1440, 40, 100, 1360, 960],
  'runs-phone': ['review-review-runs--table', 390, 0, 1470, 644, 640],
  queue: ['review-review-queue--mine', 1440, 40, 100, 1360, 580],
  home: ['pages-team-home--desktop', 1440, 40, 40, 1360, 720],
  inbox: ['pages-inbox--desktop', 1440, 150, 70, 1140, 1060],
  attention: ['pages-attention--desktop', 1440, 40, 40, 1360, 300],
  timeline: ['review-review-run--timeline', 1440, 40, 440, 1360, 570],
  workflow: ['review-review-run--workflow-live', 1440, 40, 440, 1360, 780],
  dispute: ['review-gate-panel--disputes-ruled-one-by-one', 1280, 40, 40, 400, 700],
  transcript: ['agents-session-transcript-states--still-running', 1440, 40, 40, 1360, 800],
  agents: ['pages-agents--working-agent', 1440, 40, 40, 1360, 800],
  cockpit: ['pages-home--desktop', 1440, 20, 20, 1400, 840],
  layout: ['shell-navigation--desktop', 1440, 0, 0, 1440, 500],
}

async function takeShots() {
  const { chromium } = await import('playwright-core')
  const base = process.env.STORYBOOK_URL ?? 'http://localhost:17209'
  const browser = await chromium.connectOverCDP(process.env.BU_CDP_URL ?? 'http://localhost:9222')
  const context = browser.contexts()[0] ?? (await browser.newContext())
  mkdirSync(join(grill, 'shots'), { recursive: true })
  for (const [name, [id, width, x, y, w, h]] of Object.entries(SHOTS)) {
    const page = await context.newPage()
    try {
      await page.setViewportSize({ width, height: width < 500 ? 844 : 900 })
      await page.goto(`${base}/iframe.html?viewMode=story&id=${id}`, { waitUntil: 'load' })
      await page.waitForFunction(() => (document.querySelector('#storybook-root')?.textContent ?? '').length > 20, null, { timeout: 20000 })
      await page.waitForTimeout(2000)
      const height = await page.evaluate(() => document.documentElement.scrollHeight)
      const clip = { x, y, width: w, height: Math.min(h, height - y) }
      await page.screenshot({ path: join(grill, 'shots', `${name}.jpg`), type: 'jpeg', quality: 78, fullPage: true, clip })
      console.log(`  ${name}.jpg from ${id}`)
    } finally {
      await page.close()
    }
  }
}

async function buildPage() {
  const result = await build({
    root: clientDir,
    configFile: false,
    logLevel: 'warn',
    plugins: [react()],
    build: {
      write: false,
      assetsInlineLimit: Number.MAX_SAFE_INTEGER,
      cssCodeSplit: false,
      rollupOptions: { input: join(grill, 'standalone.tsx'), output: { format: 'iife' } },
    },
  })
  const files = (Array.isArray(result) ? result : [result]).flatMap((r) => r.output)
  const chunk = files.find((f) => f.type === 'chunk')
  const css = files.filter((f) => f.type === 'asset' && f.fileName.endsWith('.css')).map((f) => f.source).join('\n')
  // "</script" inside the bundle would end the tag early.
  const js = chunk.code.replaceAll('</script', '<\\/script')
  const html = `<!DOCTYPE html>
<html lang="en">
<head>
<meta charset="utf-8">
<title>Antiphon review grill</title>
<meta name="claude:search" content="A decision pack for redesigning the review pages of a code review tool. For each of 13 questions it shows a picture of today's page, what is wrong with it, and three working options to try, then asks pointed questions, lists bugs to fix or leave, and collects the answers as text to copy. Dark and light, works on a phone.">
<meta name="viewport" content="width=device-width, initial-scale=1">
<style>body{margin:0}${css}</style>
</head>
<body>
<div id="root"><p style="font:16px system-ui;padding:24px">Loading the pack...</p></div>
<script>${js}</script>
</body>
</html>
`
  mkdirSync(dirname(out), { recursive: true })
  writeFileSync(out, html)
  console.log(`Built ${out} (${(Buffer.byteLength(html) / 1e6).toFixed(1)} MB)`)
  console.log(`Open it: ${pathToFileURL(out).href}`)
}

if (process.argv.includes('shots')) await takeShots()
await buildPage()
process.exit(0)
