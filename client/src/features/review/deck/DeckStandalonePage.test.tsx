import { HttpResponse, http } from 'msw'
import { Route, Routes } from 'react-router'
import { describe, expect, test } from 'vitest'
import { server } from '../../../test/mocks/server'
import { renderWithProviders, screen, settleQueries } from '../../../test/utils'
import { focusFromLocation, slideFromHash } from './deckApi'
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
})
