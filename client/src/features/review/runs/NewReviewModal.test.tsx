import { HttpResponse, http } from 'msw'
import { Route, Routes } from 'react-router'
import { afterEach, beforeEach, describe, expect, test, vi } from 'vitest'
import { renderWithProviders, screen, userEvent } from '../../../test/utils'
import { server } from '../../../test/mocks/server'
import type { CreateReviewRunRequest } from '../../../api/reviewEngine'
import { createSeed } from '../fake/seed'
import { forceReviewApiMode } from '../reviewApi'
import { NewReviewModal } from './NewReviewModal'

// GitHub #209: a second run on a head that already has one is refused (409 review_run_exists_for_head); the dialog shows that run and
// starts a new one only through "Start a new run anyway" (newRun: true).
const HEAD = 'b'.repeat(40)
const EXISTING = '11111111-2222-3333-4444-555555555555'

beforeEach(() => forceReviewApiMode('http'))
afterEach(() => forceReviewApiMode(null))

describe('GH209 new review on a head that already has a run', () => {
  test('GH209_a_refused_duplicate_shows_the_existing_run_and_starts_a_new_one_only_when_asked', async () => {
    const created = createSeed(Date.parse('2026-12-08T09:00:00Z')).runs[0]
    const sent: CreateReviewRunRequest[] = []
    server.use(
      http.post('/api/review-runs', async ({ request }) => {
        const body = (await request.json()) as CreateReviewRunRequest
        sent.push(body)
        if (!body.newRun)
          return HttpResponse.json(
            {
              type: 'about:blank', title: 'Conflict', status: 409, code: 'review_run_exists_for_head',
              detail: `Review run ${EXISTING} already ran on acme/widgets #42 at head bbbbbbb (Approved). Start a new run anyway with newRun: true.`,
              existingRunId: EXISTING, existingStatus: 'Approved', existingDryRun: false, existingOutcome: 'Approved', headSha: HEAD,
            },
            { status: 409, headers: { 'Content-Type': 'application/problem+json' } },
          )
        return HttpResponse.json(created, { status: 201 })
      }),
    )
    const onClose = vi.fn()
    window.history.replaceState(null, '', '/reviews')
    renderWithProviders(
      <Routes>
        <Route path="/reviews" element={<NewReviewModal opened onClose={onClose} />} />
        <Route path="/reviews/:runId" element={<div data-testid="run-page" />} />
      </Routes>,
    )
    const user = userEvent.setup()

    await user.click(await screen.findByTestId('review-intake-manual'))
    await user.type(screen.getByTestId('review-intake-repo'), 'acme/widgets')
    await user.type(screen.getByRole('textbox', { name: /PR number/ }), '42')
    await user.click(screen.getByTestId('review-intake-submit'))

    const notice = await screen.findByTestId('review-intake-head-run')
    expect(notice).toHaveTextContent('bbbbbbb')
    expect(notice).toHaveTextContent('11111111')
    expect(notice).toHaveTextContent('(Approved)')
    expect(sent).toHaveLength(1)
    expect(sent[0].newRun).toBeUndefined()
    expect(onClose).not.toHaveBeenCalled()

    await user.click(screen.getByTestId('review-intake-new-run'))
    expect(await screen.findByTestId('run-page')).toBeInTheDocument()
    expect(sent).toHaveLength(2)
    expect(sent[1]).toMatchObject({ host: 'GitHub', repo: 'acme/widgets', prNumber: 42, newRun: true })
    expect(onClose).toHaveBeenCalled()
  })
})
