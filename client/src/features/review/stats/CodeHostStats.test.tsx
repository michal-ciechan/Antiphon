import { http, HttpResponse } from 'msw'
import { Route, Routes } from 'react-router'
import { afterEach, describe, expect, it } from 'vitest'
import { server } from '../../../test/mocks/server'
import { renderWithProviders, screen, settleQueries, userEvent, within } from '../../../test/utils'
import { ReviewStatsPage } from './ReviewStatsPage'

const path = '/reviews/stats/code-host'
const api = '/api/review-stats/code-host'
const endpoint = 'GET /repositories/{id}/pulls/{number}'
const runId = '11111111-1111-1111-1111-111111111111'
const deliveryId = '22222222-2222-2222-2222-222222222222'
const at = '2026-12-17T00:01:00Z'
const summary = { key: endpoint, count: 21, totalMs: 2310, p50Ms: 110, p95Ms: 200, maxMs: 210, requestBytes: 0, responseBytes: 4301 }
const call = { sequence: 73, at, endpoint, caller: 'refresh', durationMs: 29.5, status: '304', requestBytes: 0,
  responseBytes: 0, runId, eventType: 'push', deliveryId }
const report = {
  observed: 83, retained: 80, oldestAt: '2026-12-16T22:01:00Z', newestAt: at, matched: 80,
  byEndpoint: [summary], byCaller: [{ ...summary, key: 'refresh', count: 9, totalMs: 800, requestBytes: 128 }],
  recent: [call], nextBefore: 73,
}

async function openPage() {
  window.history.pushState({}, '', path)
  const { queryClient } = renderWithProviders(<Routes><Route path={path} element={<ReviewStatsPage />} /></Routes>)
  await settleQueries(queryClient)
  return queryClient
}

afterEach(() => window.history.pushState({}, '', '/'))

describe('Code host calls', () => {
  it('shows the retained window, both breakdowns, body bytes and run and delivery details', async () => {
    server.use(http.get(api, () => HttpResponse.json(report)))
    await openPage()
    expect(screen.getByRole('heading', { name: 'Code host calls' })).toBeInTheDocument()
    expect(screen.getByText(/80 of 83 calls/)).toBeInTheDocument()
    const endpoints = within(screen.getByRole('table', { name: 'By endpoint' }))
    expect(endpoints.getAllByRole('columnheader').map(h => h.textContent))
      .toEqual(['Endpoint', 'Calls', 'Total ms', 'p50 ms', 'p95 ms', 'Max ms', 'Sent B', 'Received B'])
    expect(endpoints.getAllByRole('cell').map(c => c.textContent))
      .toEqual([endpoint, '21', '2310', '110', '200', '210', '0', '4301'])
    const callers = within(screen.getByRole('table', { name: 'By caller' }))
    expect(callers.getAllByRole('cell').map(c => c.textContent))
      .toEqual(['refresh', '9', '800', '110', '200', '210', '128', '4301'])
    const recent = within(screen.getByRole('table', { name: 'Recent calls' }))
    for (const value of [endpoint, 'refresh', '304', '29.5', 'push', deliveryId])
      expect(recent.getByText(value)).toBeInTheDocument()
    expect(recent.getByRole('link', { name: runId })).toHaveAttribute('href', '/reviews/' + runId)
  })

  it('reads older calls, intersects filters, clears the cursor and refreshes the report', async () => {
    const requests: URLSearchParams[] = []
    server.use(http.get(api, ({ request }) => {
      const params = new URL(request.url).searchParams
      requests.push(params)
      return HttpResponse.json(params.has('before') ? {
        ...report, recent: [{ ...call, sequence: 72, status: 'error', runId: null, eventType: null, deliveryId: null }], nextBefore: null,
      } : report)
    }))
    const client = await openPage()
    async function click(name: string) {
      await userEvent.click(screen.getByRole('button', { name }))
      await settleQueries(client)
    }
    await click('Older calls')
    expect(requests.at(-1)?.get('before')).toBe('73')
    expect(screen.getByText('error')).toBeInTheDocument()
    expect(screen.queryByRole('link', { name: runId })).not.toBeInTheDocument()
    await click(endpoint)
    expect(Object.fromEntries(requests.at(-1)!)).toEqual({ endpoint })
    await click('refresh')
    expect(Object.fromEntries(requests.at(-1)!)).toEqual({ endpoint, caller: 'refresh' })
    await click('Clear filters')
    expect(requests.at(-1)?.size).toBe(0)
    const reads = requests.length
    await click('Refresh report')
    expect(requests).toHaveLength(reads + 1)
  })

  it('distinguishes empty history from a denied operator read', async () => {
    server.use(http.get(api, () => HttpResponse.json({
      observed: 0, retained: 0, matched: 0, oldestAt: null, newestAt: null, byEndpoint: [], byCaller: [], recent: [], nextBefore: null,
    })))
    const client = await openPage()
    expect(screen.getByText(/No GitHub calls recorded/)).toBeInTheDocument()
    server.use(http.get(api, () => HttpResponse.json({ detail: 'Operator access required.' }, { status: 403 })))
    await userEvent.click(screen.getByRole('button', { name: 'Refresh report' }))
    await settleQueries(client)
    expect(screen.getByText('Operator access required.')).toBeInTheDocument()
    expect(screen.queryByText(/No GitHub calls recorded/)).not.toBeInTheDocument()
  })
})

describe('Daily reconcile', () => {
  it('shows the last pass with what drifted and what it did, and says when none has run', async () => {
    server.use(http.get(api, () => HttpResponse.json(report)))
    const queryClient = await openPage()
    expect(screen.getByText(/No pass yet/)).toBeInTheDocument()

    server.use(http.get('/api/review-stats/reconcile', () => HttpResponse.json({
      last: {
        startedAt: '2026-12-19T06:00:00Z', finishedAt: '2026-12-19T06:02:00Z', trigger: 'daily', tracked: 12, checked: 12, drifted: 2,
        fixed: 1, recorded: 3, failed: 1, left: 0,
        items: [
          { repo: 'acme/widgets', pr: 42, runId, drift: ['head', 'run head'], action: 'refreshed' },
          { repo: 'acme/widgets', pr: 43, runId: deliveryId, drift: [], action: 'failed', error: 'GitHub GET pulls/43: HTTP 502' },
        ],
      },
    })))
    await queryClient.invalidateQueries({ queryKey: ['reviewStats', 'reconcile'] })
    await settleQueries(queryClient)
    expect(screen.getByText(/read 12 of 12 tracked pull\s+requests · 2 drifted · 1 repaired · 3 recorded for the first time · 1 failed/))
      .toBeInTheDocument()
    const table = within(screen.getByRole('table', { name: 'Drifted pull requests' }))
    expect(table.getByText('acme/widgets#42')).toBeInTheDocument()
    expect(table.getByRole('link', { name: 'Open the run for acme/widgets#42' })).toHaveAttribute('href', '/reviews/' + runId)
    expect(table.getByText('run head')).toBeInTheDocument()
    expect(table.getByText('refreshed')).toBeInTheDocument()
    expect(table.getByText('failed: GitHub GET pulls/43: HTTP 502')).toBeInTheDocument()
  })
})
