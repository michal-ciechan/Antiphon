import { afterEach, expect, it, vi } from 'vitest'
import { act, renderWithProviders, screen, userEvent, within } from '../../../test/utils'
import { createSeed, runIdFor } from '../fake/seed'
import { RunsBoard } from './RunsBoard'

const now = Date.parse('2026-12-20T12:00:00Z')
const run = createSeed(now).runs.find((r) => r.id === runIdFor(612))!

afterEach(() => {
  window.history.replaceState(null, '', '/')
})

it('C2629_card_opens_once_and_PR_details_are_independent', async () => {
  const user = userEvent.setup()
  window.history.replaceState(null, '', '/reviews')
  const board = renderWithProviders(<RunsBoard runs={[run]} now={now} />)
  const card = within(screen.getByTestId('review-board-card'))
  const pr = card.getByRole('link', { name: 'payments-api#612' })
  const title = card.getByRole('link', { name: run.subject.title })
  const profile = card.getByRole('link', { name: /@asmith/ })
  expect(pr).toHaveAttribute('href', 'https://github.com/lumen/payments-api/pull/612')
  expect(profile).toHaveAttribute('href', '/people/asmith')
  expect(title).toHaveAttribute('href', `/reviews/${run.id}`)
  expect(card.getAllByRole('link')).toHaveLength(3)
  for (const link of [pr, title, profile]) {
    expect(link.parentElement?.closest('a, button, [role="button"], [role="link"], [tabindex="0"]')).toBeNull()
  }

  const before = window.history.length
  await user.hover(pr)
  const panel = await screen.findByTestId('pr-ref-card')
  await user.click(within(panel).getByText('by asmith'))
  expect(window.location.pathname).toBe('/reviews')

  const externalClick = vi.fn((event: MouseEvent) => event.preventDefault())
  pr.addEventListener('click', externalClick)
  act(() => pr.focus())
  await user.keyboard('{Enter}')
  expect(externalClick).toHaveBeenCalledOnce()
  expect(window.location.pathname).toBe('/reviews')
  expect(window.history.length).toBe(before)
  await user.keyboard('{Escape}')
  await user.tab()
  expect(title).toHaveFocus()
  await user.keyboard('{Enter}')
  expect(window.location.pathname).toBe(`/reviews/${run.id}`)
  expect(window.history.length).toBe(before + 1)

  board.unmount()
  window.history.replaceState(null, '', '/reviews')
  renderWithProviders(<RunsBoard runs={[run]} now={now} />)
  await user.click(screen.getByRole('link', { name: run.subject.title }))
  expect(window.location.pathname).toBe(`/reviews/${run.id}`)
  expect(window.history.length).toBe(before + 2)
})
