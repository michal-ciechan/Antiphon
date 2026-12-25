import { Route, Routes } from 'react-router'
import { afterEach, beforeEach, expect, test } from 'vitest'
import { renderWithProviders, screen, userEvent, within } from '../../test/utils'
import { runIdFor } from './fake/seed'
import { ReviewRunPage } from './ReviewRunPage'
import { forceReviewApiMode } from './reviewApi'

// The review page as a whole, against the in-memory review API.
beforeEach(() => forceReviewApiMode('fake'))
afterEach(() => forceReviewApiMode(null))

/**
 * How long the page may take to mount. The fake answers each call after 250 ms, and the since tab needs the run and the
 * viewer, then the visit (two calls in a row). The whole page then renders in jsdom: 1 to 5 s on a loaded host
 * (docs/investigations/2026-12-25-review-run-page-first-time-wait.md). Only a wait for the page to mount uses it.
 */
const MOUNT = { timeout: 8000 }

function open(n: number, query = '') {
  window.history.replaceState(null, '', `/reviews/${runIdFor(n)}${query}`)
  return renderWithProviders(
    <Routes><Route path="/reviews/:runId" element={<ReviewRunPage />} /></Routes>,
  )
}

/** The since tab is drawn once its data (run, viewer, findings, visit) is in, so its first text is its only text. */
const sinceTab = () => screen.findByTestId('since-tab', {}, MOUNT)

test('five tabs, opening on what is new, with the rest of the actions in a menu', async () => {
  open(612)
  expect(await sinceTab()).toHaveTextContent(/new since you were here/)
  expect(screen.getAllByRole('tab').map((t) => t.textContent)).toEqual(['Since you were here', expect.stringContaining('Findings'), 'Workflow',
    'What happened', 'Details'])
  expect(await screen.findByText('What it does')).toBeInTheDocument()
  expect(screen.getByRole('link', { name: 'IdempotencyStore.cs:41' })).toHaveAttribute('href', expect.stringContaining('/blob/3b81f0d/'))
  await userEvent.click(screen.getByTestId('run-more-actions'))
  expect(await screen.findByRole('menuitem', { name: 'Close this review' })).toBeInTheDocument()
})

test('the first time, it tells the whole story', async () => {
  open(609)
  const since = await sinceTab()
  expect(since).toHaveTextContent('The story so far')
  expect(within(since).getByText('Your first time here.')).toBeInTheDocument()
})

test('a link to one finding opens the findings', async () => {
  open(612, '?finding=F1')
  expect(await screen.findByRole('tab', { name: /Findings/ }, MOUNT)).toHaveAttribute('aria-selected', 'true')
})

test('an old address opens the same view, and its neighbours are one click away', async () => {
  open(612, '?tab=config')
  const more = await screen.findByRole('radiogroup', { name: 'Details' }, MOUNT)
  expect(within(more).getByRole('radio', { name: 'Settings used' })).toBeChecked()
  expect(within(more).getAllByRole('radio')).toHaveLength(3)
})
