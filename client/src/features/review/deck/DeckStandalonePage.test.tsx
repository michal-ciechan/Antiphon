import { HttpResponse, http } from 'msw'
import { Route, Routes } from 'react-router'
import { describe, expect, test } from 'vitest'
import { server } from '../../../test/mocks/server'
import { renderWithProviders, screen, settleQueries, userEvent } from '../../../test/utils'
import { findingDeckUrl, focusFromLocation, slideFromHash } from './deckApi'
import { DeckStandalonePage } from './DeckStandalonePage'

const runId = '11111111-1111-1111-1111-111111111111'

function renderAt(path: string) {
  window.history.replaceState(null, '', path)
  return renderWithProviders(
    <Routes>
      <Route path="/reviews/:runId/decks/:deckId" element={<DeckStandalonePage />} />
    </Routes>,
  )
}

describe('the deck standalone page (GitHub #217)', () => {
  test('reads the slide from the hash and the focus from the run page link', () => {
    expect(slideFromHash('#/3')).toBe(3)
    expect(slideFromHash('#/0')).toBeUndefined()
    expect(slideFromHash('')).toBeUndefined()
    expect(focusFromLocation('#diff-abc123R4', new URLSearchParams())).toBe('diff-abc123R4')
    expect(focusFromLocation('', new URLSearchParams('focus=src/a.cs'))).toBe('src/a.cs')
    expect(focusFromLocation('#/2', new URLSearchParams())).toBeUndefined()
  })

  test('a viewer who cannot read the run sees the 403', async () => {
    server.use(
      http.get('/api/review-runs/:id/decks', () =>
        HttpResponse.json({ title: 'Forbidden', status: 403, detail: 'You cannot read this review run, so you cannot open its decks.' }, {
          status: 403,
          headers: { 'Content-Type': 'application/problem+json' },
        }),
      ),
    )
    const { queryClient } = renderAt(`/reviews/${runId}/decks/22222222-2222-2222-2222-222222222222#/3`)
    await settleQueries(queryClient)
    expect(screen.getByTestId('deck-page-missing')).toHaveTextContent('You cannot read this review run')
  })

  test('opens the deck at the slide the URL names and lists the other decks of the PR (GitHub #221)', async () => {
    const deckId = '22222222-2222-2222-2222-222222222222'
    const summary = (id: string, current: boolean) => ({
      id, runId, repo: 'acme/widgets', prNumber: 7, headSha: id === deckId ? 'b'.repeat(40) : 'c'.repeat(40), iteration: 1, kind: 'reviewer',
      title: 'acme/widgets#7', source: 'node', slides: 3, costUsd: 0, createdAt: '2026-12-09T12:00:00Z', currentRun: current,
      standalonePath: `/reviews/${runId}/decks/${id}`, downloadPath: `/api/review-runs/${runId}/decks/${id}/download`,
    })
    const card = (title: string) => ({ kicker: 'K', title, layout: 'single', columns: [[{ type: 'card', title, body: { text: title, label: 'inferred' } }]] })
    server.use(
      http.get('/api/review-runs/:id/decks', () =>
        HttpResponse.json({ runId, deckNode: null, decks: [summary(deckId, true), summary('33333333-3333-3333-3333-333333333333', false)] }),
      ),
      http.get('/api/review-runs/:id/decks/:deckId', () =>
        HttpResponse.json({
          deck: summary(deckId, true), problems: [],
          hunks: { version: 1, headSha: 'b'.repeat(40), files: [], hunks: [] },
          story: { version: 1, pr: { host: 'GitHub', repo: 'acme/widgets', number: 7, title: 'T', baseSha: 'a', headSha: 'b', chips: [] },
            slides: [card('First'), card('Second'), card('Third')] },
        }),
      ),
    )
    const { queryClient } = renderAt(`/reviews/${runId}/decks/${deckId}#/3`)
    await settleQueries(queryClient)
    expect(screen.getByRole('heading', { name: 'Third' })).toBeInTheDocument()
    expect(screen.getByRole('link', { name: /ccccccc/ })).toHaveAttribute('href', `/reviews/${runId}/decks/33333333-3333-3333-3333-333333333333`)
    expect(screen.getByRole('link', { name: /Download HTML/ })).toHaveAttribute('href', `/api/review-runs/${runId}/decks/${deckId}/download`)
  })
})

describe('the current-deck sentence (GitHub #218)', () => {
  test('retry preserves the requested kind and stops offering a retry for a disabled deck', async () => {
    const kinds: (string | null)[] = []
    server.use(
      http.get('/api/review-runs/:id/decks', () => HttpResponse.json({ runId, decks: [], state: 'none' })),
      http.post('/api/review-runs/:id/decks/open', ({ request }) => {
        kinds.push(new URL(request.url).searchParams.get('kind'))
        return HttpResponse.json(kinds.length === 1
          ? { code: 'review_deck_inputs_pending', detail: 'Waiting for select.' }
          : { code: 'review_deck_disabled', detail: 'Generation is off.' }, { status: 409 })
      }),
    )
    renderAt(`/reviews/${runId}/decks/current?kind=summary`)
    expect(await screen.findByText('Waiting for select.')).toBeInTheDocument()
    await userEvent.click(screen.getByRole('button', { name: 'Retry opening deck' }))
    expect(await screen.findByText('Generation is off.')).toBeInTheDocument()
    expect(kinds).toEqual(['summary', 'summary'])
    expect(screen.queryByRole('button', { name: 'Retry opening deck' })).not.toBeInTheDocument()
  })

  test('a finding deck link names its finding when it opens (GitHub #317)', async () => {
    const opened: string[] = []
    server.use(
      http.get('/api/review-runs/:id/decks', () => HttpResponse.json({ runId, decks: [], state: 'none' })),
      http.post('/api/review-runs/:id/decks/open', ({ request }) => {
        opened.push(new URL(request.url).search)
        return HttpResponse.json({ code: 'review_deck_disabled', detail: 'Finding decks are off.' }, { status: 409 })
      }),
    )
    expect(findingDeckUrl(runId, 'F3')).toBe(`/reviews/${runId}/decks/current?kind=finding&finding=F3`)
    renderAt(findingDeckUrl(runId, 'F3'))
    expect(await screen.findByText('Finding decks are off.')).toBeInTheDocument()
    expect(opened).toEqual(['?kind=finding&finding=F3'])
  })

  function holdOpen() {
    let release = () => {}
    const gate = new Promise<void>((resolve) => {
      release = resolve
    })
    server.use(
      http.post('/api/review-runs/:id/decks/open', async () => {
        await gate
        return new HttpResponse(null, { status: 204 })
      }),
    )
    return release
  }

  test('an outline-first open says one outline, including when perSlide is omitted', async () => {
    for (const perSlide of [undefined, true] as const) {
      const release = holdOpen()
      const list = { runId, deckNode: null, decks: [], state: 'none', ...(perSlide === undefined ? {} : { perSlide }) }
      server.use(http.get('/api/review-runs/:id/decks', () => HttpResponse.json(list)))
      const view = renderAt(`/reviews/${runId}/decks/current`)
      try {
        const generating = await screen.findByTestId('deck-page-generating')
        expect(generating).not.toHaveTextContent('writes every slide')
        expect(generating).toHaveTextContent('one outline')
      } finally {
        release()
        view.unmount()
      }
    }
  })

  test('perSlide false still says one model call writes every slide', async () => {
    const release = holdOpen()
    server.use(
      http.get('/api/review-runs/:id/decks', () =>
        HttpResponse.json({ runId, deckNode: null, decks: [], state: 'none', perSlide: false }),
      ),
    )
    const view = renderAt(`/reviews/${runId}/decks/current`)
    try {
      expect(await screen.findByTestId('deck-page-generating')).toHaveTextContent('one model call that writes every slide')
    } finally {
      release()
      view.unmount()
    }
  })
})
