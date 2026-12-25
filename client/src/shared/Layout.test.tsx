import { afterEach, beforeEach, expect, it } from 'vitest'
import { Route, Routes } from 'react-router'
import { stubApi } from '../stories/support/stubApi'
import { renderWithProviders, screen, userEvent, within } from '../test/utils'
import { CHROME_ROUTES } from './chromeSeed'
import { Layout } from './Layout'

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

const show = () => renderWithProviders(
  <Routes><Route element={<Layout />}><Route path="*" element={<p>page</p>} /></Route></Routes>,
)
const PAGES = ['/', '/cockpit', '/workflows', '/boards', '/agents', '/schedules', '/hosts', '/channels', '/reviews', '/scenarios', '/orchestrator',
  '/settings']

it('has every page and tool, marks the page you are on, and counts what waits', async () => {
  show()
  const menu = within(await screen.findByRole('navigation', { name: 'Main' }))
  const links = menu.getAllByRole('link').map((link) => link.getAttribute('href'))
  expect(links).toEqual(expect.arrayContaining(PAGES))
  expect(menu.getByRole('link', { current: 'page' })).toHaveAttribute('href', '/reviews/costs')
  expect(await menu.findByRole('link', { name: /^Needs you, \d+ need you$/ })).toHaveAttribute('href', '/')
  expect(await menu.findByRole('link', { name: 'Cockpit, 2 waiting for an answer, 5 running' })).toBeInTheDocument()
  expect(screen.getByRole('link', { name: 'Guides' })).toBeInTheDocument()
  expect(screen.getByRole('button', { name: 'Report bug' })).toBeInTheDocument()
  expect(screen.queryByRole('banner')).not.toBeInTheDocument()
})

it('folds to icons that keep their names, and remembers it', async () => {
  show()
  await userEvent.click(await screen.findByRole('button', { name: 'Show icons only' }))
  expect(within(screen.getByRole('navigation', { name: 'Main' })).getByRole('link', { name: 'Hosts' })).toBeInTheDocument()
  expect(window.localStorage.getItem('antiphon-menu-narrow')).toBe('true')
})
