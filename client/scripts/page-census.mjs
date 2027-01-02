// CARD-2940: what each page asks for while it is only open and nobody touches it, per minute, in four states (visible or
// hidden tab, hub connected or lost). Read-only: it opens pages and counts their /api and /hubs traffic.
//
//   node scripts/page-census.mjs out.json
//
// CENSUS_BASE       the client's address (default http://127.0.0.1:17203)
// CENSUS_BOARD      a board id for the board page (left out when unset)
// CENSUS_CHROME     a Chromium executable, when playwright-core has none installed
// CENSUS_WARM_S     seconds a page settles before counting (default 30)
// CENSUS_MEASURE_S  seconds counted per state (default 120)
// CENSUS_STATES     some of the state names, separated by | (default all four)
// CENSUS_NOTICES    1: the pages may show notifications (as after the push toggle), so the Needs me count reads in hidden tabs
//
// docs/investigations/2027-01-02-card-2940-open-page-census.md has the first table and how to read it.
import fs from 'node:fs'
import { chromium } from 'playwright-core'

const BASE = process.env.CENSUS_BASE ?? 'http://127.0.0.1:17203'
const OUT = process.argv[2]
if (!OUT) throw new Error('usage: node scripts/page-census.mjs out.json')
const WARM = +(process.env.CENSUS_WARM_S ?? 30) * 1000
const MEASURE = +(process.env.CENSUS_MEASURE_S ?? 120) * 1000
const board = process.env.CENSUS_BOARD
const PAGES = [
  { name: 'home (phone)', path: '/', phone: true },
  { name: 'cockpit', path: '/cockpit' },
  ...(board ? [{ name: 'board', path: `/boards/${board}` }] : []),
  { name: 'agents', path: '/agents' },
  { name: 'attention', path: '/attention' },
  { name: 'channels', path: '/channels' },
  { name: 'schedules', path: '/schedules' },
  { name: 'review', path: '/reviews' },
  { name: 'settings', path: '/settings' },
]
const only = process.env.CENSUS_STATES?.split('|')
const STATES = [
  { name: 'visible, connected', hidden: false, lost: false },
  { name: 'visible, connection lost', hidden: false, lost: true },
  { name: 'hidden, connected', hidden: true, lost: false },
  { name: 'hidden, connection lost', hidden: true, lost: true },
].filter((s) => !only || only.includes(s.name))

const norm = (u) => {
  const url = new URL(u)
  const path = url.pathname.replace(/[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}/gi, '{id}')
  return path + (url.search ? '?' + [...url.searchParams.keys()].sort().map((k) => `${k}=${/^[\w,-]{1,20}$/.test(url.searchParams.get(k)) ? url.searchParams.get(k) : '*'}`).join('&') : '')
}

const HIDE = `(() => {
  let hidden = false
  Object.defineProperty(Document.prototype, 'visibilityState', { configurable: true, get: () => hidden ? 'hidden' : 'visible' })
  Object.defineProperty(Document.prototype, 'hidden', { configurable: true, get: () => hidden })
  window.__censusHide = () => { hidden = true; document.dispatchEvent(new Event('visibilitychange')); window.dispatchEvent(new Event('blur')) }
})()`

async function one(browser, page0, state) {
  const context = await browser.newContext(page0.phone ? { viewport: { width: 390, height: 844 }, isMobile: true, hasTouch: true } : { viewport: { width: 1600, height: 1000 } })
  await context.addInitScript(HIDE)
  if (process.env.CENSUS_NOTICES === '1') await context.grantPermissions(['notifications'], { origin: BASE })
  const page = await context.newPage()
  const sockets = []
  let cut = false
  await page.routeWebSocket(/\/hubs\//, (ws) => {
    if (cut) { ws.close({ code: 1006 }); return }
    const server = ws.connectToServer()
    const entry = { ws, server, recv: 0, recvBytes: 0, sent: 0 }
    sockets.push(entry)
    server.onMessage((m) => { entry.recv++; entry.recvBytes += typeof m === 'string' ? Buffer.byteLength(m) : m.length; ws.send(m) })
    ws.onMessage((m) => { entry.sent++; server.send(m) })
  })
  await page.route(/\/hubs\//, (route) => (cut ? route.abort('connectionrefused') : route.continue()))
  let measuring = false
  const t0 = { t: 0 }
  const reqs = []
  page.on('requestfinished', async (r) => {
    if (!measuring) return
    const u = r.url()
    if (!/\/(api|hubs)\//.test(u)) return
    const at = Date.now() - t0.t
    let bytes = 0
    try { const s = await r.sizes(); bytes = s.responseBodySize + s.responseHeadersSize } catch {}
    reqs.push({ at, method: r.method(), route: norm(u), bytes, failed: false })
  })
  page.on('requestfailed', (r) => {
    if (!measuring || !/\/(api|hubs)\//.test(r.url())) return
    reqs.push({ at: Date.now() - t0.t, method: r.method(), route: norm(r.url()), bytes: 0, failed: true })
  })
  await page.goto(BASE + page0.path, { waitUntil: 'load' })
  await page.waitForTimeout(WARM)
  if (state.lost) {
    cut = true
    for (const s of sockets) { try { s.ws.close({ code: 1006, reason: 'census' }) } catch {}; try { s.server.close() } catch {} }
  }
  if (state.hidden) await page.evaluate(() => window.__censusHide())
  await page.waitForTimeout(2000)
  const before = sockets.reduce((a, s) => a + s.recvBytes, 0), beforeN = sockets.reduce((a, s) => a + s.recv, 0)
  t0.t = Date.now(); measuring = true
  await page.waitForTimeout(MEASURE)
  measuring = false
  await page.waitForTimeout(1500) // let sizes() of the last requests settle
  const hubBytes = sockets.reduce((a, s) => a + s.recvBytes, 0) - before, hubFrames = sockets.reduce((a, s) => a + s.recv, 0) - beforeN
  const status = await page.evaluate(() => document.title).catch(() => '')
  await context.close()
  const minutes = MEASURE / 60000
  const byRoute = {}
  for (const r of reqs) {
    const k = `${r.method} ${r.route}`
    byRoute[k] ??= { n: 0, bytes: 0, failed: 0, at: [] }
    byRoute[k].n++; byRoute[k].bytes += r.bytes; if (r.failed) byRoute[k].failed++; byRoute[k].at.push(r.at)
  }
  return {
    page: page0.name, state: state.name, title: status, minutes,
    perMinute: +(reqs.length / minutes).toFixed(1),
    kbPerMinute: +(reqs.reduce((a, r) => a + r.bytes, 0) / 1024 / minutes).toFixed(1),
    hubFramesPerMinute: +(hubFrames / minutes).toFixed(1), hubKbPerMinute: +(hubBytes / 1024 / minutes).toFixed(1),
    byRoute,
  }
}

const browser = await chromium.launch({ headless: true, executablePath: process.env.CENSUS_CHROME })
const results = []
for (const state of STATES) {
  const started = Date.now()
  const rows = await Promise.all(PAGES.map((p) => one(browser, p, state).catch((e) => ({ page: p.name, state: state.name, error: String(e) }))))
  results.push(...rows)
  console.log(`${state.name}: ${((Date.now() - started) / 1000).toFixed(0)} s`)
  for (const r of rows) console.log(`  ${r.page.padEnd(14)} ${r.error ?? `${r.perMinute} req/min ${r.kbPerMinute} KB/min hub ${r.hubFramesPerMinute} frames ${r.hubKbPerMinute} KB/min`}`)
  fs.writeFileSync(OUT, JSON.stringify(results, null, 1))
}
await browser.close()
