import { afterEach, beforeEach, describe, expect, it } from 'vitest'
import { act, renderWithProviders, screen, userEvent, waitFor, within } from '../../../test/utils'
import { forceReviewApiMode } from '../reviewApi'
import { ReviewRunsPage } from '../ReviewRunsPage'
import { EMPTY_RUNS_FILTERS, useReviewUiStore } from '../useReviewUiStore'
import type { ReviewRunSummaryDto } from '../../../api/reviewEngine'
import { BUILT_IN_SECTIONS, type SectionView } from '../queue/queueSections'
import { RUN_SECTIONS_STORAGE_KEY, sectionRuns } from './runSectionModel'
import { RunSectionsView } from './RunSections'

// GitHub #226: the runs list in sections by who must act, with a remembered flat-grid toggle and counts that match the rows.
beforeEach(() => {
  forceReviewApiMode('fake')
  useReviewUiStore.setState({ runsFilters: EMPTY_RUNS_FILTERS })
  window.localStorage.removeItem(RUN_SECTIONS_STORAGE_KEY)
  window.history.replaceState(null, '', '/reviews')
})

afterEach(() => {
  forceReviewApiMode(null)
  window.localStorage.removeItem(RUN_SECTIONS_STORAGE_KEY)
  window.history.replaceState(null, '', '/')
})

function expectCountsMatchRows() {
  for (const section of screen.getAllByTestId(/^review-run-section-(me|anyone|team)$/)) {
    const count = Number(within(section).getByTestId('review-run-section-count').textContent)
    expect(within(section).queryAllByTestId('review-run-section-row')).toHaveLength(count)
  }
}

describe('GH226 run sections', () => {
  it('GH226_sections_are_the_default_with_everything_else_collapsed_and_counts_match_the_rows', async () => {
    renderWithProviders(<ReviewRunsPage />)

    const sections = await screen.findByTestId('review-run-sections', {}, { timeout: 8000 })
    expect(within(sections).getByText('Waiting for me')).toBeInTheDocument()
    expect(within(sections).getByText('Waiting for anyone')).toBeInTheDocument()
    expect(within(screen.getByTestId('review-run-section-rest')).getByRole('button', { name: /^Everything else/ })).toHaveAttribute('aria-expanded', 'false')
    expectCountsMatchRows()

    // The filters apply inside every section: counts still match the rows shown.
    act(() => useReviewUiStore.getState().patchRunsFilters({ humans: true }))
    await waitFor(() => expectCountsMatchRows(), { timeout: 8000 })
  })

  it('GH226_the_flat_grid_toggle_works_and_is_remembered_per_person', async () => {
    const { unmount } = renderWithProviders(<ReviewRunsPage />)
    await screen.findByTestId('review-run-sections', {}, { timeout: 8000 })

    await userEvent.setup().click(within(screen.getByTestId('review-runs-sections-toggle')).getByText('Flat list'))

    await waitFor(() => expect(screen.queryByTestId('review-run-sections')).not.toBeInTheDocument(), { timeout: 8000 })
    const stored = JSON.parse(window.localStorage.getItem(RUN_SECTIONS_STORAGE_KEY) ?? '{}') as Record<string, { flat: boolean }>
    expect(Object.values(stored).map((p) => p.flat)).toEqual([true])
    unmount()

    renderWithProviders(<ReviewRunsPage />)
    await screen.findByTestId('review-runs-sections-toggle', {}, { timeout: 8000 })
    expect(screen.queryByTestId('review-run-sections')).not.toBeInTheDocument()
  })
})

// GitHub #285: other owner teams by name, the rest by state with the step or reason, and evals by eval and variant with their cost.
describe('GH285 built-in sections', () => {
  const run = (id: string, o: Partial<ReviewRunSummaryDto>) =>
    ({
      id, status: 'AtGate', stage: 'Review', waitingOn: 'Humans', openGate: null, costUsd: 0, updatedAt: '2026-12-15T09:00:00Z',
      subject: { repo: 'acme/api', prNumber: Number(id.replace(/\D/g, '') || 1), title: `PR ${id}`, authorLogin: 'dana', owners: [] },
      ...o,
    }) as unknown as ReviewRunSummaryDto
  const view = {
    sections: BUILT_IN_SECTIONS, custom: [], isCollapsed: () => false, isHidden: () => false, setCollapsed: () => {}, setHidden: () => {},
    removeSection: async () => {},
  } as unknown as SectionView

  it('GH285_other_teams_failed_running_and_evals_render_with_their_detail_and_counts', () => {
    const e = (variant: string, c: string) => ({ evalId: 'ab12', suite: 'golden', case: c, variant, repeat: 1 })
    const builtIn = sectionRuns(
      [
        run('r1', { subject: { repo: 'acme/api', prNumber: 1, title: 'Other team', authorLogin: 'dana', owners: [{ kind: 'Team', name: '@org/billing' }] } as never }),
        run('r2', { status: 'Failed', waitingOn: null, failureReason: 'review: the reviewer CLI exited 1' }),
        run('r3', { status: 'Running', waitingOn: 'Bot', activeExecutions: [{ nodeId: 'review', itemKey: 'group-a', startedAt: null }] }),
        run('r4', { eval: e('candidate', 'one'), dryRun: true, costUsd: 0.5 }),
        run('r5', { eval: e('candidate', 'two'), dryRun: true, costUsd: 0.25 }),
      ],
      { login: 'lee', teams: ['platform'] },
    )
    renderWithProviders(<RunSectionsView builtIn={builtIn} custom={new Map()} view={view} login="lee" rest={null} />)

    const other = screen.getByTestId('review-run-section-other-team')
    expect(other.dataset.key).toBe('other-team:org/billing')
    expect(within(other).getByText('Waiting for @org/billing')).toBeInTheDocument()
    expect(within(screen.getByTestId('review-run-section-anyone')).getByTestId('review-run-section-count').textContent).toBe('0')
    expect(within(screen.getByTestId('review-run-section-failed')).getByTestId('review-run-section-detail').textContent).toBe('review: the reviewer CLI exited 1')
    expect(within(screen.getByTestId('review-run-section-running')).getByTestId('review-run-section-detail').textContent).toBe('review (group-a)')
    const evals = screen.getByTestId('review-run-section-evals')
    expect(within(evals).getByTestId('review-run-section-count').textContent).toBe('2')
    const group = within(evals).getByTestId('review-run-eval-group')
    expect(within(group).getByText('golden · eval ab12 · candidate')).toBeInTheDocument()
    expect(within(group).getByText(/2 runs/)).toBeInTheDocument()
    expect(within(group).getAllByTestId('review-run-section-detail').map((d) => d.textContent)).toEqual(['one', 'two'])
  })
})
