import { HttpResponse, http } from 'msw'
import { Route, Routes } from 'react-router'
import { afterEach, beforeEach, describe, expect, test } from 'vitest'
import type { CheckDetail } from '../../../api/reviewChecks'
import { server } from '../../../test/mocks/server'
import { renderWithProviders, screen, settleQueries, userEvent, waitFor, within } from '../../../test/utils'
import { forceReviewApiMode } from '../reviewApi'
import { CheckLink, CheckReasonText } from './CheckLink'
import { checkPagePath, splitCheckReason } from './checkPaths'
import { ReviewCheckPage } from './ReviewCheckPage'

const RUN = 'run-202'

const detail: CheckDetail = {
  id: 'DATA_CHECK',
  title: 'Persistent data changes need a human',
  category: 'data',
  severity: 'major',
  status: 'active',
  requiresHuman: true,
  flags: [],
  triggers: { globs: ['db/**'], languages: [], tags: [], symbols: [] },
  relatedFiles: [],
  model: 'tier deep from category data',
  purpose: 'Schema and data changes are hard to reverse.',
  layer: 'team acme/payments@abc123abc123',
  layerKind: 'team',
  action: 'added',
  source: 'layer:team acme/payments@abc123abc123:data.md',
  file: 'acme/review-layers:teams/payments/checks/data.md',
  link: 'https://github.com/acme/review-layers/blob/abc123/teams/payments/checks/data.md',
  commit: 'abc123abc123abc123',
  commitLink: 'https://github.com/acme/review-layers/commit/abc123abc123abc123',
  promptHash: 'feedfacefeedface',
  patchedBy: [],
  fields: [],
  layers: [{ label: 'team acme/payments@abc123abc123', kind: 'team', repo: 'acme/review-layers', path: 'teams/payments', sha: 'abc123abc123abc123' }],
  sections: [
    { audience: 'model', name: 'Selector', body: 'Does the change write persistent data?' },
    { audience: 'model', name: 'Prompt', body: 'Look for migrations that drop data.' },
  ],
  text: '',
  from: 'run',
  configRunId: RUN,
  run: {
    runId: RUN,
    iteration: 1,
    selected: true,
    trigger: 'glob matched db/m.sql',
    probability: 0.91,
    reason: 'glob matched db/m.sql; applies p=0.91',
    result: 'finding',
    resultDetail: null,
    findings: [{ runId: RUN, key: 'F1', title: 'Drops a column', severity: 'Major', status: 'Open' }],
  },
  recentRuns: [
    { runId: RUN, repo: 'acme/widgets', prNumber: 7, title: 'Drop legacy table', status: 'AtGate', at: '2026-12-07T12:00:00Z', selected: true, shadowSelected: true, reason: 'glob matched db/m.sql; applies p=0.91', findings: 1, dismissed: 0 },
    { runId: 'run-shadow-no', repo: 'acme/widgets', prNumber: 8, title: 'Leave the column', status: 'Closed', at: '2026-12-06T12:00:00Z', selected: false, shadowSelected: false, reason: 'no trigger matched', findings: 0, dismissed: 0 },
  ],
  stats: {
    windowDays: 90,
    runsSelected: 4,
    runsWithFindings: 1,
    findingRate: 0.25,
    findings: 2,
    dismissed: 1,
    disputed: 0,
    dismissalRate: 0.5,
    shadowRuns: 5,
    shadowCandidateRuns: 1,
    candidateRate: 0.2,
    shadowSelectedRuns: 1,
    shadowSelectedRate: 1,
    shadowPass: 0,
    shadowFinding: 1,
    shadowUnverified: 0,
    shadowNotApplicable: 0,
  },
  problems: [],
}

function serve() {
  return serveDetail(detail)
}

function serveDetail(payload: CheckDetail) {
  const requests: string[] = []
  server.use(
    http.get('/api/review-checks/:id', ({ params, request }) => {
      requests.push(`${params.id}${new URL(request.url).search}`)
      return params.id === 'DATA_CHECK'
        ? HttpResponse.json(payload)
        : HttpResponse.json({ title: 'Not Found', status: 404 }, { status: 404, headers: { 'Content-Type': 'application/problem+json' } })
    }),
  )
  return requests
}

async function renderCheck(payload: CheckDetail) {
  serveDetail(payload)
  window.history.replaceState(null, '', checkPagePath('DATA_CHECK', RUN))
  const view = renderWithProviders(
    <Routes>
      <Route path="/review-checks/:checkId" element={<ReviewCheckPage />} />
    </Routes>,
  )
  await settleQueries(view.queryClient)
  return view
}

describe('check links and the check page (GitHub #202)', () => {
  beforeEach(() => forceReviewApiMode('http'))
  afterEach(() => forceReviewApiMode(null))

  test('builds the page path and splits a gate reason around the check it names', () => {
    expect(checkPagePath('DATA_CHECK', 'run 1')).toBe('/review-checks/DATA_CHECK?run=run%201')
    expect(checkPagePath('a/b')).toBe('/review-checks/a%2Fb')
    expect(splitCheckReason('check DATA_CHECK requires a human')).toEqual([{ text: 'check ' }, { checkId: 'DATA_CHECK' }, { text: ' requires a human' }])
    expect(splitCheckReason('high-severity check SEC-1 was marked unverified (HumanRequiredWhenUnverifiedHighSeverity)')[1]).toEqual({ checkId: 'SEC-1' })
    expect(splitCheckReason('the PR is large (size XL, LargeSizes)')).toEqual([{ text: 'the PR is large (size XL, LargeSizes)' }])
  })

  test('a gate reason links its check to the page with the run, and the hover card shows what it is and why it fired', async () => {
    const requests = serve()
    const { queryClient } = renderWithProviders(<CheckReasonText reason="check DATA_CHECK requires a human" runId={RUN} />)

    const link = screen.getByTestId('check-link-DATA_CHECK')
    expect(link).toHaveAttribute('href', `/review-checks/DATA_CHECK?run=${RUN}`)
    expect(requests).toEqual([])

    await userEvent.hover(link)
    await waitFor(() => expect(requests).toEqual([`DATA_CHECK?runId=${RUN}`]))
    await settleQueries(queryClient)
    const card = await screen.findByTestId('check-card-DATA_CHECK')
    expect(card).toHaveTextContent('Persistent data changes need a human')
    expect(card).toHaveTextContent('requires a human')
    expect(card).toHaveTextContent('team acme/payments@abc123abc123')
    expect(screen.getByTestId('check-run-context')).toHaveTextContent('selected: glob matched db/m.sql, selector p=0.91')
    expect(screen.getByTestId('check-run-context')).toHaveTextContent('finding')
  })

  test('a check link is a real link, so a middle-click or ctrl-click opens it in a new tab', () => {
    renderWithProviders(<CheckLink checkId="DATA_CHECK" code />)
    const link = screen.getByTestId('check-link-DATA_CHECK')
    expect(link.tagName).toBe('A')
    expect(link).toHaveAttribute('href', '/review-checks/DATA_CHECK')
  })

  test('the page shows the definition, source, rates, recent runs, full text and the run context', async () => {
    const requests = serve()
    window.history.replaceState(null, '', checkPagePath('DATA_CHECK', RUN))
    const { queryClient } = renderWithProviders(
      <Routes>
        <Route path="/review-checks/:checkId" element={<ReviewCheckPage />} />
      </Routes>,
    )
    await settleQueries(queryClient)

    expect(requests).toEqual([`DATA_CHECK?runId=${RUN}`])
    expect(screen.getByTestId('check-page')).toHaveTextContent('Persistent data changes need a human')
    expect(screen.getByTestId('check-definition')).toHaveTextContent('globs db/**')
    expect(screen.getByTestId('check-definition')).toHaveTextContent('tier deep from category data')
    expect(screen.getByTestId('check-source')).toHaveTextContent('acme/review-layers:teams/payments/checks/data.md')
    expect(screen.getByTestId('check-source')).toHaveTextContent('abc123abc123')
    expect(screen.getByTestId('check-stats')).toHaveTextContent('25%')
    expect(screen.getByTestId('check-stats')).toHaveTextContent('50%')
    expect(screen.getByTestId('check-stats')).not.toHaveTextContent('20%')
    expect(screen.getByTestId('check-shadow-stats')).toHaveTextContent('20%')
    expect(screen.getByTestId('check-shadow-stats')).toHaveTextContent('Shadow-selected rate')
    expect(screen.getByTestId('check-shadow-stats')).toHaveTextContent('100%')
    expect(screen.getByTestId('check-recent-runs')).toHaveTextContent('Shadow')
    expect(screen.getByTestId('check-recent-runs')).toHaveTextContent('yes')
    expect(screen.getByTestId('check-recent-runs')).toHaveTextContent('no')
    expect(screen.getByTestId('check-page')).not.toHaveTextContent('Promote to active')
    expect(screen.getByTestId('check-page')).not.toHaveTextContent('selected30d')
    expect(screen.getByTestId('check-recent-runs')).toHaveTextContent('acme/widgets#7')
    expect(within(screen.getByTestId('check-recent-runs')).getByRole('link', { name: 'Open the run for acme/widgets#7' })).toHaveAttribute('href', `/reviews/${RUN}`)
    expect(screen.getByTestId('check-text')).toHaveTextContent('Look for migrations that drop data.')
    expect(screen.getByTestId('check-run-context')).toHaveTextContent('selected: glob matched db/m.sql')
    expect(screen.getByText(/F1 · Major · Open · Drops a column/)).toBeInTheDocument()
  })

  test('a check with no shadow record does not show a zero rate', async () => {
    const cleared: CheckDetail = {
      ...detail,
      stats: {
        ...detail.stats,
        shadowRuns: null,
        shadowCandidateRuns: null,
        candidateRate: null,
        shadowSelectedRuns: null,
        shadowSelectedRate: null,
        shadowPass: null,
        shadowFinding: null,
        shadowUnverified: null,
        shadowNotApplicable: null,
      },
    }
    const first = await renderCheck(cleared)
    const node = screen.getByTestId('check-shadow-stats')
    expect(node).toHaveTextContent('No shadow record in the last 90 days.')
    expect(node).not.toHaveTextContent('0%')
    first.unmount()

    const omitted: CheckDetail = {
      ...detail,
      stats: {
        windowDays: 90,
        runsSelected: 4,
        runsWithFindings: 1,
        findingRate: 0.25,
        findings: 2,
        dismissed: 1,
        disputed: 0,
        dismissalRate: 0.5,
      },
    }
    await renderCheck(omitted)
    const again = screen.getByTestId('check-shadow-stats')
    expect(again).toHaveTextContent('No shadow record in the last 90 days.')
    expect(again).not.toHaveTextContent('0%')
  })

  test('GitHub #366: eval and dry runs are counted apart, and a definition from an eval run says so', async () => {
    const fromEval: CheckDetail = { ...detail, run: null, configRunKind: 'eval', stats: { ...detail.stats, evalRuns: 66 } }
    const first = await renderCheck(fromEval)
    expect(screen.getByTestId('check-stats')).toHaveTextContent('Eval and dry runs (not counted)66')
    expect(screen.getByTestId('check-page')).toHaveTextContent(
      `As eval run ${RUN}'s configuration resolved it: no live run in the last 90 days used this check`,
    )
    first.unmount()

    await renderCheck({ ...detail, run: null, configRunKind: 'live' })
    expect(screen.getByTestId('check-page')).toHaveTextContent(`As run ${RUN}'s configuration resolved it.`)
    expect(screen.getByTestId('check-page')).not.toHaveTextContent('no live run')
    expect(screen.getByTestId('check-stats')).toHaveTextContent('Eval and dry runs (not counted)0')
  })

  test('an unknown check is "No such check"', async () => {
    serve()
    window.history.replaceState(null, '', checkPagePath('NOPE'))
    const { queryClient } = renderWithProviders(
      <Routes>
        <Route path="/review-checks/:checkId" element={<ReviewCheckPage />} />
      </Routes>,
    )
    await settleQueries(queryClient)
    expect(screen.getByText('No such check')).toBeInTheDocument()
  })
})
