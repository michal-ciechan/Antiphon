#!/usr/bin/env node
// Screenshots one URL through an already-running CDP browser (BU_CDP_URL, default http://localhost:9222: the browser
// `npm run cdp-browser` starts, or the desktop's shared Edge). It opens its own tab, never touches the others, and
// leaves the browser running.
//
//   npm run cdp-screenshot -- <url> <out.png> [--width 1440] [--height 900] [--full] [--wait <selector>]
//   npm run cdp-screenshot -- 'http://localhost:17209/iframe.html?id=pages-after-merge--environments&viewMode=story' /tmp/env.png
//
// --full captures the whole scrollable page; --wait waits for a CSS selector before the shot.
import { chromium } from 'playwright-core'

const [url, out, ...rest] = process.argv.slice(2)
if (!url || !out) {
  console.error('usage: npm run cdp-screenshot -- <url> <out.png> [--width N] [--height N] [--full] [--wait <selector>]')
  process.exit(2)
}
const option = (name) => {
  const at = rest.indexOf(`--${name}`)
  return at >= 0 ? rest[at + 1] : undefined
}
const cdpUrl = process.env.BU_CDP_URL ?? 'http://localhost:9222'

let browser
try {
  browser = await chromium.connectOverCDP(cdpUrl)
} catch (error) {
  console.error(`No CDP browser at ${cdpUrl} (${error.message.split('\n')[0]}). Start one with: npm run cdp-browser`)
  process.exit(1)
}
const context = browser.contexts()[0] ?? (await browser.newContext())
const page = await context.newPage()
try {
  await page.setViewportSize({ width: Number(option('width') ?? 1440), height: Number(option('height') ?? 900) })
  await page.goto(url, { waitUntil: 'networkidle', timeout: 60_000 })
  if (option('wait')) await page.waitForSelector(option('wait'), { timeout: 30_000 })
  await page.screenshot({ path: out, fullPage: rest.includes('--full') })
  console.log(`${out} (${await page.title()})`)
} finally {
  await page.close()
}
// Disconnect only: the browser stays up for the next caller.
process.exit(0)
