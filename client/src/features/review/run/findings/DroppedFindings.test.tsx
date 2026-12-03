import { HttpResponse, http } from 'msw'
import { afterEach, beforeEach, expect, test } from 'vitest'
import { renderWithProviders, screen, userEvent, waitFor } from '../../../../test/utils'
import { server } from '../../../../test/mocks/server'
import { forceReviewApiMode } from '../../reviewApi'
import { DroppedFindings } from './DroppedFindings'

const runId = '7f1c9a52-1111-4c3e-9d1a-2b3c4d5e6f70'

beforeEach(() => forceReviewApiMode('http'))
afterEach(() => forceReviewApiMode(null))

test('GH79_dropped_section_loads_only_when_opened_and_links_the_export', async () => {
  let calls = 0
  server.use(
    http.get('/api/review-runs/:id/findings/dropped', () => {
      calls++
      return HttpResponse.json({
        items: [
          {
            iteration: 1, stage: 'verify', group: 'correctness', checkId: 'SEED-0001', filePath: 'src/Lease.cs', line: 13,
            anchor: 'finally { _lock.Release(); }', title: 'The release can run twice', severity: 'major', confidence: 0.85,
            verifierProbability: 0.1, reason: 'disproved by the verifier (p=0.10)',
            verification: { facts: 0.1, worth: 0.9, factsReason: 'The path is unreachable', worthReason: 'The failure would matter' },
          },
        ],
      })
    }),
  )
  renderWithProviders(<DroppedFindings runId={runId} />)

  const exportLink = screen.getByRole('link', { name: 'Export JSON' })
  expect(exportLink).toHaveAttribute('href', `/api/review-runs/${runId}/findings/export`)
  expect(exportLink).toHaveAttribute('download', `review-${runId}-findings.json`)
  expect(calls).toBe(0)

  await userEvent.click(screen.getByRole('button', { name: /Dropped before posting/ }))
  expect(await screen.findByText('The release can run twice')).toBeInTheDocument()
  expect(screen.getByText(/disproved by the verifier \(p=0\.10\)/)).toBeInTheDocument()
  expect(screen.getByText('Facts hold 0.10 · The path is unreachable')).toBeInTheDocument()
  expect(screen.getByText('Worth raising 0.90 · The failure would matter')).toBeInTheDocument()
  expect(calls).toBe(1)
})

test('GH79_dropped_section_shows_an_error_when_the_request_fails', async () => {
  server.use(http.get('/api/review-runs/:id/findings/dropped', () => HttpResponse.json({ title: 'boom' }, { status: 500 })))
  renderWithProviders(<DroppedFindings runId={runId} />)

  await userEvent.click(screen.getByRole('button', { name: /Dropped before posting/ }))
  await waitFor(() => expect(screen.getByRole('alert')).toHaveTextContent('Could not load the dropped candidates'))
  expect(screen.queryByText('Nothing was dropped.')).not.toBeInTheDocument()
})
