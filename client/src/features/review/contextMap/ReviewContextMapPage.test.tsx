import { describe, expect, it, vi } from 'vitest'
import type { ContextMap } from '../../../api/reviewContextMap'
import { renderWithProviders, screen, userEvent, within } from '../../../test/utils'
import { ReviewContextMapPage } from './ReviewContextMapPage'

/** GitHub #274: the repository's context map: ranked items with their evidence, and pin, exclude and clear. */

const map: ContextMap = {
  repo: 'acme/widgets',
  repos: ['acme/widgets', 'acme/widgets-eval'],
  halfLifeDays: 14,
  minPullRequests: 2,
  since: '2026-08-17T00:00:00Z',
  truncated: false,
  items: [
    {
      kind: 'file', key: 'src/Cache/Hydrator.cs', score: 1.5, pullRequests: 2, runs: 3, calls: 6, outsidePackRuns: 3, heldRuns: 0, heldShare: 0,
      heldAndUsed: false, repoWide: true, groups: ['deep', 'security'], firstSeen: '2026-12-01T00:00:00Z', lastSeen: '2026-12-15T00:00:00Z', pin: null,
      evidence: [{ runId: 'r1', repo: 'acme/widgets', prNumber: 10, at: '2026-12-15T00:00:00Z' }],
    },
    {
      kind: 'file', key: 'src/Billing/Tax.cs', score: 0.5, pullRequests: 1, runs: 1, calls: 2, outsidePackRuns: 0, heldRuns: 1, heldShare: 1,
      heldAndUsed: true, repoWide: false, groups: ['deep'], firstSeen: '2026-12-01T00:00:00Z', lastSeen: '2026-12-01T00:00:00Z', pin: 'exclude',
      evidence: [],
    },
  ],
}

const api = vi.hoisted(() => ({ map: vi.fn(), pin: vi.fn(), unpin: vi.fn() }))
vi.mock('../../../api/reviewContextMap', () => ({ reviewContextMapApi: api }))

describe('ReviewContextMapPage', () => {
  it('ranks the items with their evidence and pins, excludes and clears them', async () => {
    api.map.mockResolvedValue(map)
    api.pin.mockResolvedValue({})
    api.unpin.mockResolvedValue(undefined)
    const user = userEvent.setup()
    window.history.pushState({}, '', '/reviews/context-map?repo=acme/widgets')
    renderWithProviders(<ReviewContextMapPage />)

    const table = await screen.findByRole('table', { name: 'Context map items' })
    expect(api.map).toHaveBeenCalledWith('acme/widgets', undefined, 300)
    expect(screen.getByTestId('context-map-summary').textContent).toContain('from acme/widgets, acme/widgets-eval since 2026-08-17; half-life 14 days')
    const rows = within(table).getAllByRole('row').slice(1)
    expect(within(rows[0]).getByText('src/Cache/Hydrator.cs')).toBeInTheDocument()
    expect(within(rows[0]).getByText('repo-wide')).toBeInTheDocument()
    expect(within(rows[0]).getByText('3 of 3')).toBeInTheDocument()
    expect(within(rows[1]).getByText('100%, held and used')).toBeInTheDocument()
    expect(within(rows[1]).getByText('excluded')).toBeInTheDocument()

    await user.click(screen.getByRole('button', { name: 'Pin src/Cache/Hydrator.cs' }))
    expect(api.pin).toHaveBeenCalledWith('acme/widgets', 'file', 'src/Cache/Hydrator.cs', 'pin')
    await user.click(screen.getByRole('button', { name: 'Clear src/Billing/Tax.cs' }))
    expect(api.unpin).toHaveBeenCalledWith('acme/widgets', 'file', 'src/Billing/Tax.cs')

    await user.click(screen.getByRole('switch', { name: 'Repo-wide only' }))
    expect(within(screen.getByRole('table', { name: 'Context map items' })).queryByText('src/Billing/Tax.cs')).not.toBeNull()
  })
})
