import { afterEach, beforeEach, expect, it } from 'vitest'
import { Route, Routes } from 'react-router'
import { stubApi } from '../stories/support/stubApi'
import { renderWithProviders, screen, userEvent, within } from '../test/utils'
import { CHROME_ROUTES } from './chromeSeed'
import { Layout } from './Layout'
import { SuggestionContext } from './suggestions'

let restore: () => void
beforeEach(() => {
  window.localStorage.clear()
  window.history.replaceState(null, '', '/reviews/costs')
  restore = stubApi({ ...CHROME_ROUTES,
    'GET /api/agent-tasks/summary': { active: 9, blocked: 2, runs: 3, totalCostUsd: 1, byStatus: { Working: 5, Blocked: 2 } } })
})
afterEach(() => {
  restore()
  window.history.replaceState(null, '', '/')
})

const show = (...ids: string[]) => renderWithProviders(
  <SuggestionContext.Provider value={new Set(ids)}>
    <Routes><Route element={<Layout />}><Route path="*" element={<p>page</p>} /></Route></Routes>
  </SuggestionContext.Provider>,
)
const TODAY = ['/', '/cockpit', '/inbox', '/workflows', '/boards', '/agents', '/schedules', '/hosts', '/channels', '/reviews',
  '/review-queue',
  '/scenarios', '/orchestrator', '/settings']

it('keeps every link and tool of the top bar, and marks the page you are on', async () => {
  show('side-menu', 'menu-cut', 'phone-menu')
  const menu = within(await screen.findByRole('navigation', { name: 'Main' }))
  const links = menu.getAllByRole('link').map((link) => link.getAttribute('href'))
  expect(links).toEqual(expect.arrayContaining(TODAY))
  expect(menu.getByRole('link', { current: 'page' })).toHaveAttribute('href', '/reviews/costs')
  expect(await menu.findByRole('link', { name: 'Cockpit, 2 waiting for an answer, 5 running' })).toBeInTheDocument()
  expect(screen.getByRole('link', { name: 'Guides' })).toBeInTheDocument()
  expect(screen.getByRole('button', { name: 'Report bug' })).toBeInTheDocument()
  expect(screen.queryByRole('banner')).not.toBeInTheDocument()
})

it('folds to icons that keep their names, and remembers it', async () => {
  show('side-menu')
  await userEvent.click(await screen.findByRole('button', { name: 'Show icons only' }))
  expect(within(screen.getByRole('navigation', { name: 'Main' })).getByRole('link', { name: 'Hosts' })).toBeInTheDocument()
  expect(window.localStorage.getItem('antiphon-menu-narrow')).toBe('true')
})

it('leaves the top bar as it is when every suggestion is off', async () => {
  show()
  expect(await screen.findByRole('banner')).toBeInTheDocument()
  expect(screen.queryByRole('navigation', { name: 'Main' })).not.toBeInTheDocument()
})
