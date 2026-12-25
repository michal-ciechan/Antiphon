#!/usr/bin/env node
// Starts a Chromium that answers the Chrome DevTools Protocol (CDP) on localhost:9222 (or CDP_PORT), for
// `npm run screenshots` and any other CDP client (playwright-core's connectOverCDP, browser-harness, curl /json).
// It uses playwright-core's own Chromium build, so it works on macOS, Linux and Windows with no Chrome or Edge
// installed. Install that build once with `npx playwright-core install chromium` (it goes to the user's
// Playwright cache, not the repo).
//
//   npm run cdp-browser                 headless, port 9222, stays up until Ctrl+C
//   npm run cdp-browser -- --headed     a visible window
//   CDP_PORT=9333 npm run cdp-browser   another port (then BU_CDP_URL=http://localhost:9333 for the screenshots)
//
// On the Windows desktop the shared Edge already listens on 9222 (docs/external-site-operations.md): use that one
// and do not start this. The script refuses to start when the port is already answering.
import { spawn } from 'node:child_process'
import { existsSync, mkdtempSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { chromium } from 'playwright-core'

const port = Number(process.env.CDP_PORT ?? 9222)
const headed = process.argv.includes('--headed')
const versionUrl = `http://127.0.0.1:${port}/json/version`

async function answering() {
  try {
    const response = await fetch(versionUrl, { signal: AbortSignal.timeout(1500) })
    return response.ok ? await response.json() : null
  } catch {
    return null
  }
}

if (await answering()) {
  console.error(`Port ${port} already answers CDP (${versionUrl}); using that browser. Nothing started.`)
  process.exit(0)
}

const executable = chromium.executablePath()
if (!existsSync(executable)) {
  console.error(`No Chromium at ${executable}. Install it once with: npx playwright-core install chromium`)
  process.exit(1)
}

// A throwaway profile, so the run never touches a person's own browser profile.
const profile = mkdtempSync(join(tmpdir(), 'antiphon-cdp-'))
// On a Mac, headless Chromium stops drawing about a minute after start while the display is off, and every screenshot
// then times out. Not waiting for the display's refresh avoids that.
const drawWithDisplayOff = process.platform === 'darwin' ? ['--disable-gpu-vsync', '--disable-frame-rate-limit'] : []
const args = [
  `--remote-debugging-port=${port}`,
  '--remote-debugging-address=127.0.0.1',
  `--user-data-dir=${profile}`,
  '--no-first-run',
  '--no-default-browser-check',
  ...(headed ? [] : ['--headless=new', ...drawWithDisplayOff]),
  'about:blank',
]
const child = spawn(executable, args, { stdio: 'ignore' })
child.on('exit', (code) => {
  console.log(`Chromium exited (${code ?? 'signal'}).`)
  process.exit(code ?? 0)
})
for (const signal of ['SIGINT', 'SIGTERM'])
  process.on(signal, () => child.kill(signal))

const deadline = Date.now() + 20_000
let version = null
while (Date.now() < deadline && !(version = await answering()))
  await new Promise((resolve) => setTimeout(resolve, 250))
if (!version) {
  console.error(`Chromium did not answer on ${versionUrl} within 20 s.`)
  child.kill()
  process.exit(1)
}
console.log(`CDP ready: ${version.Browser} at http://localhost:${port} (${headed ? 'headed' : 'headless'}; profile ${profile}). Ctrl+C stops it.`)
