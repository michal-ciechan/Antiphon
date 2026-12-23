import { Route, Routes } from 'react-router'
import { afterEach, beforeEach, expect, test } from 'vitest'
import { renderWithProviders, screen, userEvent, within } from '../../test/utils'
import { SuggestionContext } from '../../shared/suggestions'
import { runIdFor } from './fake/seed'
import { ReviewRunPage } from './ReviewRunPage'
import { forceReviewApiMode } from './reviewApi'

// The review page's suggestions (src/stories/suggestions, entries/run-page.ts), on and off, against the in-memory review API.
beforeEach(() => forceReviewApiMode('fake'))
afterEach(() => forceReviewApiMode(null))

function open(n: number, query = '', value: 'all' | ReadonlySet<string> = 'all') {
  window.history.replaceState(null, '', `/reviews/${runIdFor(n)}${query}`)
  return renderWithProviders(
    <SuggestionContext.Provider value={value}>
      <Routes><Route path="/reviews/:runId" element={<ReviewRunPage />} /></Routes>
    </SuggestionContext.Provider>,
  )
}

test('off, the page keeps its eight tabs and opens on the findings', async () => {
  open(612, '', new Set())
  expect(await screen.findByRole('tab', { name: /Findings/ })).toHaveAttribute('aria-selected', 'true')
  expect(screen.getAllByRole('tab')).toHaveLength(8)
  expect(screen.queryByTestId('since-tab')).toBeNull()
})

test('on, it opens on what is new, with five tabs', async () => {
  open(612)
  expect(await screen.findByTestId('since-tab')).toBeInTheDocument()
  expect(screen.getAllByRole('tab').map((t) => t.textContent)).toEqual(
    ['Since you were here', expect.stringContaining('Findings'), 'Workflow', 'What happened', 'Details'])
  await userEvent.click(screen.getByTestId('run-more-actions'))
  expect(await screen.findByRole('menuitem', { name: 'Close this review' })).toBeInTheDocument()
})

test('on, an old address opens the same view, and its neighbours are one click away', async () => {
  open(612, '?tab=config')
  const more = await screen.findByRole('radiogroup', { name: 'Details' })
  expect(within(more).getByRole('radio', { name: 'Settings used' })).toBeChecked()
  expect(within(more).getAllByRole('radio')).toHaveLength(3)
})
