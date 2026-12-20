// CARD-2629 D-1. Run on a fresh client/dist. jsdom cannot hit-test the stretched link.
import assert from 'node:assert/strict'
import { execFileSync } from 'node:child_process'
import { chromium } from 'playwright-core'

const origin = 'https://board.test'
const sha = execFileSync('git', ['rev-parse', 'HEAD'], { encoding: 'utf8' }).trim()
const startedAt = new Date(Date.now() - 120_000).toISOString()
const run = {
  id: 'running', status: 'Running', stage: 'Review', round: 1, botOnlyRounds: 0, updatedAt: startedAt,
  subject: { repo: 'lumen/payments-api', prNumber: 612, title: 'Refunds', authorLogin: 'asmith' },
  activeExecutions: [{ nodeId: 'review', itemKey: null, startedAt }],
  openFindings: 2, openBlockers: 0, openAdvice: 1,
  models: ['haiku', 'sonnet', 'review-model-large'], costUsd: 1234, costActualUsd: 1234, costEstimatedUsd: 0,
}

const browser = await chromium.launch()
try {
  const page = await browser.newPage({ viewport: { width: 1440, height: 1200 }, serviceWorkers: 'block' })
  const card = page.getByTestId('review-board-card')
  let clientSha
  await page.route('**/*', route => {
    const url = new URL(route.request().url())
    if (url.origin !== origin) return route.abort()
    if (url.pathname === '/reviews') return route.fulfill({ path: 'client/dist/index.html' })
    if (url.pathname.startsWith('/assets/')) return route.fulfill({ path: 'client/dist' + url.pathname })
    if (url.pathname === '/api/review-runs') {
      clientSha = route.request().headers()['x-antiphon-client-sha']
      return route.fulfill({ json: { items: [run], finished: 0 } })
    }
    return route.fulfill({ status: 404, json: {} })
  })

  const failures = []
  for (const name of ['timestamp', 'model gap', 'wrapped whitespace', 'findings count']) {
    console.time(name)
    await page.goto(origin + '/reviews?view=board&group=flat')
    await card.scrollIntoViewIfNeeded()
    assert.equal(clientSha, sha, 'Rebuild client/dist from HEAD')
    const [x, y] = await card.evaluate((el, name) => {
      const center = ({ x, y, width, height }) => [x + width / 2, y + height / 2]
      if (name === 'timestamp') return center(el.querySelector('time').getBoundingClientRect())
      if (name === 'findings count') {
        const count = [...el.querySelectorAll('p')].find(p => p.textContent === '2')
        return center(count.getBoundingClientRect())
      }
      const models = [...el.querySelectorAll('.mantine-Badge-root')].find(b => b.textContent === 'haiku').parentElement
      const [a, b, c] = [...models.children].map(badge => badge.getBoundingClientRect())
      const right = models.getBoundingClientRect().right
      if (a.top !== b.top || b.left <= a.right || c.top < b.bottom || right <= c.right) throw Error('Expected two rows with gaps')
      return name === 'model gap' ? [(a.right + b.left) / 2, a.y + a.height / 2] : [(c.right + right) / 2, c.y + c.height / 2]
    }, name)

    await page.mouse.move(x, y)
    const hit = await page.evaluate(([x, y]) => document.elementFromPoint(x, y).tagName, [x, y])
    if (name === 'timestamp') {
      if (!await card.locator('time[title^="Started "]:hover').count()) failures.push(name)
    } else {
      await page.mouse.click(x, y)
      if (hit === 'A') await page.waitForURL(origin + '/reviews/' + run.id)
      if (hit !== 'A' || page.url() !== origin + '/reviews/' + run.id) failures.push(name)
    }
    console.log(name, { x, y, hit, url: page.url() })
    console.timeEnd(name)
  }
  console.log('Chromium', browser.version(), 'client', clientSha, 'executed=4 failed=' + failures.length)
  assert.deepEqual(failures, [])
} finally {
  await browser.close()
}
