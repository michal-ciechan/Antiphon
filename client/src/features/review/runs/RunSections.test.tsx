import { http, HttpResponse } from 'msw'
import { afterEach, beforeEach, describe, expect, it } from 'vitest'
import { server } from '../../../test/mocks/server'
import { act, MOUNT, renderWithProviders, screen, userEvent, waitFor, within } from '../../../test/utils'
import { FAKE_DEFAULT_VIEWER_LOGIN } from '../fake/fakeViewer'
import { forceReviewApiMode } from '../reviewApi'
import { ReviewRunsPage } from '../ReviewRunsPage'
import { useReviewMe, useReviewRuns } from '../useReview'
import { EMPTY_RUNS_FILTERS, useReviewUiStore } from '../useReviewUiStore'
import type { QueueItemDto, ReviewRunSummaryDto } from '../../../api/reviewEngine'
import { BUILT_IN_SECTIONS, useSectionView, type SectionView } from '../queue/queueSections'
import { RunLinesContext } from './runLineModel'
import { RUN_SECTIONS_STORAGE_KEY, sectionRuns } from './runSectionModel'
import { RunSectionsView } from './RunSections'

// GitHub #226: the runs list in sections by who must act, with a remembered flat list and counts that match the rows.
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

    const sections = await screen.findByTestId('review-run-sections', {}, MOUNT)
    expect(within(sections).getByText('Mine: waiting for me')).toBeInTheDocument()
    expect(within(sections).getByText('Unauthored or unowned')).toBeInTheDocument()
    expect(within(screen.getByTestId('review-run-section-rest')).getByRole('button', { name: /^Everything else/ })).toHaveAttribute('aria-expanded', 'false')
    expectCountsMatchRows()

    // The filters apply inside every section: counts still match the rows shown.
    act(() => useReviewUiStore.getState().patchRunsFilters({ humans: true }))
    await waitFor(() => expectCountsMatchRows(), MOUNT)
  })

  // The flat list is remembered for the viewer in this browser, exactly as below; the next test opens the page from that alone. One page
  // mount each: the two mounts in one test took 9.2 s alone and 21.1 s in a full run, over the 20 s limit.
  const rememberedFlat = { [FAKE_DEFAULT_VIEWER_LOGIN]: { flat: true } }

  it('GH226_choosing_the_list_puts_it_in_the_url_and_remembers_it_for_this_person', async () => {
    renderWithProviders(<ReviewRunsPage />)
    await screen.findByTestId('review-run-sections', {}, MOUNT)

    await userEvent.setup().click(screen.getByRole('radio', { name: 'List' }))

    await waitFor(() => expect(screen.queryByTestId('review-run-sections')).not.toBeInTheDocument(), { timeout: 8000 })
    expect(new URLSearchParams(window.location.search).get('group')).toBe('flat')
    expect(JSON.parse(window.localStorage.getItem(RUN_SECTIONS_STORAGE_KEY) ?? '{}')).toEqual(rememberedFlat)
  })

  it('GH226_the_remembered_list_opens_without_the_url', async () => {
    window.localStorage.setItem(RUN_SECTIONS_STORAGE_KEY, JSON.stringify(rememberedFlat))
    renderWithProviders(<ReviewRunsPage />)

    await waitFor(() => expect(screen.getByRole('radio', { name: 'List' })).toBeChecked(), MOUNT)
    expect(screen.queryByTestId('review-run-sections')).not.toBeInTheDocument()
    expect(new URLSearchParams(window.location.search).get('group')).toBeNull()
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
    ignoredMode: () => 'hide', setIgnoredMode: () => {}, removeSection: async () => {},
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
    renderWithProviders(<RunSectionsView builtIn={builtIn} view={view} login="lee" />)

    const other = screen.getByTestId('review-run-section-other-team')
    expect(other.dataset.key).toBe('other-team:org/billing')
    expect(within(other).getByText('Waiting for @org/billing')).toBeInTheDocument()
    expect(within(screen.getByTestId('review-run-section-anyone')).getByTestId('review-run-section-count').textContent).toBe('0')
    expect(within(screen.getByTestId('review-run-section-failed')).getByTestId('review-run-line-why').textContent).toBe('review: the reviewer CLI exited 1')
    expect(within(screen.getByTestId('review-run-section-running')).getByTestId('review-run-line-why').textContent).toBe('now: review (group-a)')
    const evals = screen.getByTestId('review-run-section-evals')
    expect(within(evals).getByTestId('review-run-section-count').textContent).toBe('2')
    const group = within(evals).getByTestId('review-run-eval-group')
    expect(within(group).getByText('golden · eval ab12 · candidate')).toBeInTheDocument()
    expect(within(group).getByText(/2 runs/)).toBeInTheDocument()
    expect(within(group).getAllByTestId('review-run-line-why').map((d) => d.textContent)).toEqual(['one', 'two'])
  })
})

// Two lines per review: who has the next move, for how long, and what the viewer can do.
describe('two-line rows in the cards', () => {
  const gated = (id: string, openedAt: string, o: { author?: string; assignee?: string } = {}) =>
    ({
      id, status: 'AtGate', stage: 'Approval', waitingOn: 'Humans', round: 1, botOnlyRounds: 0, costUsd: 0, updatedAt: openedAt,
      subject: { repo: 'acme/api', prNumber: 1, title: `PR ${id}`, authorLogin: o.author ?? 'dana', owners: [{ kind: 'Team', name: '@org/platform' }] },
      openGate: { id: `g-${id}`, kind: 'ApprovalGate', title: 'Approval gate', openedAt, assignee: o.assignee ?? null,
        assigneeLogin: o.assignee ?? null, addressedTo: [], addressedPersonally: [], teamKey: '@org/platform' },
    }) as unknown as ReviewRunSummaryDto
  const view = {
    sections: BUILT_IN_SECTIONS, custom: [], isCollapsed: () => false, isHidden: () => false, setCollapsed: () => {}, setHidden: () => {},
    ignoredMode: () => 'hide', setIgnoredMode: () => {}, removeSection: async () => {},
  } as unknown as SectionView
  const runs = [
    gated('taken', '2026-12-13T09:00:00Z', { assignee: 'kim' }), gated('new', '2026-12-15T09:00:00Z'), gated('old', '2026-12-14T09:00:00Z'),
    gated('mine', '2026-12-15T09:00:00Z', { assignee: 'lee' }),
  ]
  const cards = () => (
    <RunSectionsView builtIn={sectionRuns(runs, { login: 'lee', teams: ['@org/platform'] })} view={view} login="lee" />
  )
  const order = (testId: string) => within(screen.getByTestId(testId)).getAllByTestId('review-run-section-row').map((r) => r.dataset.run)

  it('lists what nobody has taken first, the longest wait on top, and names both parts', () => {
    const items = new Map([['g-old', { ageWorkingMinutes: 300, gate: { reasons: [] } } as unknown as QueueItemDto]])
    renderWithProviders(<RunLinesContext.Provider value={{ items, now: Date.parse('2026-12-15T12:00:00Z') }}>{cards()}</RunLinesContext.Provider>)
    expect(order('review-run-section-team')).toEqual(['old', 'new', 'taken'])
    const team = within(screen.getByTestId('review-run-section-team'))
    expect(team.getAllByText(/^(Nobody has taken these|Taken)$/).map((e) => e.textContent)).toEqual(['Nobody has taken these', 'Taken'])
    expect(team.getByTestId('review-run-section-late').textContent).toBe('1 late')
    expect(within(screen.getByTestId('review-run-section-me')).getByRole('link', { name: 'Decide' })).toBeInTheDocument()
  })

  it('reminds whoever has it, on the viewer’s own pull request, once', async () => {
    const asked: string[] = []
    forceReviewApiMode('http')
    server.use(http.post('/api/review-gates/:id/nudge', ({ params }) => {
      asked.push(String(params.id))
      return HttpResponse.json({ gateId: params.id, to: '@org/platform', sentTo: ['slack:CTEAM'], at: '2026-12-15T12:00:00Z',
        nextAt: '2026-12-15T12:30:00Z', text: '' })
    }))
    const own = sectionRuns([gated('own', '2026-12-15T09:00:00Z', { author: 'lee' })], { login: 'lee', teams: ['@org/platform'] })
    renderWithProviders(<RunSectionsView builtIn={own} view={view} login="lee" />)

    const row = within(screen.getByTestId('review-run-section-my-prs')).getByTestId('review-run-section-row')
    expect(within(row).getByText('Needs approval')).toBeInTheDocument()
    expect(within(row).queryByRole('button', { name: 'Take' })).not.toBeInTheDocument()
    await userEvent.setup().click(within(row).getByRole('button', { name: 'Remind' }))
    expect(await within(row).findByRole('button', { name: 'Reminded' })).toBeDisabled()
    expect(asked).toEqual(['g-own'])
  })
})

// GitHub #344: a person ignores a PR in their own sections; others see who ignores it.
describe('GH344 ignored PRs', () => {
  const run = (id: string, o: Partial<ReviewRunSummaryDto>) =>
    ({
      id, status: 'AtGate', stage: 'Review', waitingOn: 'Humans', openGate: null, costUsd: 0, updatedAt: '2026-12-15T09:00:00Z',
      subject: { repo: 'acme/api', prNumber: Number(id.replace(/\D/g, '') || 1), title: `PR ${id}`, authorLogin: 'dana', owners: [] },
      ...o,
    }) as unknown as ReviewRunSummaryDto
  const viewWith = (mode: 'hide' | 'show' | 'only', setIgnoredMode: (key: string, mode: string) => void = () => {}) =>
    ({
      sections: BUILT_IN_SECTIONS, custom: [], isCollapsed: () => false, isHidden: () => false, setCollapsed: () => {}, setHidden: () => {},
      ignoredMode: () => mode, setIgnoredMode, removeSection: async () => {},
    }) as unknown as SectionView
  const runs = () =>
    sectionRuns(
      [
        run('r1', { title: 'Mine ignored', ignoredByMe: true, ignoreCount: 1, ignoredBy: [{ login: 'lee', displayName: 'Lee', at: '2026-12-18T09:00:00Z' }] } as never),
        run('r2', {
          ignoreCount: 2,
          ignoredBy: [
            { login: 'ana', displayName: 'Ana', at: '2026-12-18T08:00:00Z' },
            { login: 'bo', displayName: null, at: '2026-12-18T08:30:00Z' },
          ],
        }),
        run('r3', {}),
      ],
      { login: 'lee', teams: [] },
    )

  it('GH344_hide_leaves_the_viewers_ignored_pr_out_with_a_count_and_shows_who_else_ignores_on_hover', async () => {
    const changes: string[] = []
    renderWithProviders(<RunSectionsView builtIn={runs()} view={viewWith('hide', (k, m) => changes.push(`${k}=${m}`))} login="lee" />)

    const anyone = screen.getByTestId('review-run-section-anyone')
    expect(within(anyone).getAllByTestId('review-run-section-row').map((r) => r.dataset.run)).toEqual(['r2', 'r3'])
    expect(within(anyone).getByTestId('review-run-section-count').textContent).toBe('2')
    expect(within(anyone).getByTestId('review-run-section-ignored').textContent).toBe('(+1 ignored)')
    const chip = within(anyone).getByTestId('review-run-ignores')
    expect(chip.textContent).toBe('2 ignores')
    await userEvent.setup().hover(chip)
    const list = await screen.findByTestId('review-run-ignores-list')
    expect(within(list).getByText('Ana')).toBeInTheDocument()
    expect(within(list).getByText(/bo/)).toBeInTheDocument()

    await userEvent.setup().click(within(within(anyone).getByTestId('review-section-ignored-mode')).getByText('Show ignored'))
    expect(changes).toEqual(['anyone=show'])
    // Everything the viewer ignores is listed once at the bottom, to un-ignore.
    await userEvent.setup().click(screen.getByTestId('review-ignored-by-me-toggle'))
    expect(screen.getByTestId('review-ignored-by-me').textContent).toContain('Ignored by me (1)')
  })

  it('GH344_show_dims_the_ignored_pr_and_only_lists_just_the_ignored', () => {
    const { unmount } = renderWithProviders(<RunSectionsView builtIn={runs()} view={viewWith('show')} login="lee" />)
    let anyone = screen.getByTestId('review-run-section-anyone')
    const rows = within(anyone).getAllByTestId('review-run-section-row')
    expect(rows.map((r) => [r.dataset.run, r.dataset.ignored])).toEqual([['r1', 'true'], ['r2', 'false'], ['r3', 'false']])
    expect(within(anyone).queryByTestId('review-run-section-ignored')).not.toBeInTheDocument()
    unmount()

    renderWithProviders(<RunSectionsView builtIn={runs()} view={viewWith('only')} login="lee" />)
    anyone = screen.getByTestId('review-run-section-anyone')
    expect(within(anyone).getAllByTestId('review-run-section-row').map((r) => r.dataset.run)).toEqual(['r1'])
    expect(within(anyone).getByTestId('review-run-section-count').textContent).toBe('1')
  })

  /** The viewer's sections over the fake API's runs, with the real section view, ignore and its cache patch, without the rest of the page. */
  function LiveSections() {
    const me = useReviewMe().data
    const runs = useReviewRuns({ active: true }).data
    const view = useSectionView()
    if (!me || !runs) return null
    return (
      <div data-testid="review-run-sections">
        <RunSectionsView builtIn={sectionRuns(runs.items, { login: me.login, teams: me.teams ?? [] })} view={view} login={me.login} />
      </div>
    )
  }

  // The sections alone: the whole page took 7.7 s alone and 19.2 s in a full run. The page shows the same sections (GH226 above).
  it('GH344_ignoring_a_row_takes_it_out_of_the_viewers_section_at_once_and_bulk_un_ignore_brings_it_back', async () => {
    renderWithProviders(<LiveSections />)
    await screen.findByTestId('review-run-sections', {}, MOUNT)
    const section = screen
      .getAllByTestId(/^review-run-section-(me|anyone|team)$/)
      .find((s) => within(s).queryAllByTestId('review-run-section-row').length > 0)!
    const row = within(section).getAllByTestId('review-run-section-row')[0]
    const id = row.dataset.run!
    const before = Number(within(section).getByTestId('review-run-section-count').textContent)

    await userEvent.setup().click(within(row).getByTestId('review-run-ignore'))

    await waitFor(() => expect(within(section).queryAllByTestId('review-run-section-row').map((r) => r.dataset.run)).not.toContain(id))
    expect(Number(within(section).getByTestId('review-run-section-count').textContent)).toBe(before - 1)
    expect(within(section).getByTestId('review-run-section-ignored').textContent).toBe('(+1 ignored)')
    expect(screen.getByTestId('review-ignored-by-me').textContent).toContain('Ignored by me (1)')

    // Bulk: pick the row in "Ignored by me" and un-ignore it.
    await userEvent.setup().click(screen.getByTestId('review-ignored-by-me-toggle'))
    const ignored = within(screen.getByTestId('review-ignored-by-me')).getAllByTestId('review-run-section-row')
    await userEvent.setup().click(within(ignored[0]).getByTestId('review-run-select'))
    await userEvent.setup().click(screen.getByTestId('review-run-bulk-unignore'))
    await waitFor(() => expect(within(section).queryAllByTestId('review-run-section-row').map((r) => r.dataset.run)).toContain(id), { timeout: 8000 })
    expect(screen.queryByTestId('review-ignored-by-me')).not.toBeInTheDocument()
  })
})

// GitHub #361: every row shows the PR's person, and an unowned row says what is missing and how to fix it.
describe('GH361 row author and unowned reasons', () => {
  const run = (id: string, subject: Record<string, unknown>, o: Partial<ReviewRunSummaryDto> = {}) =>
    ({
      id, status: 'AtGate', stage: 'Review', waitingOn: 'Humans', openGate: null, costUsd: 0, updatedAt: '2026-12-15T09:00:00Z',
      subject: { repo: 'acme/api', prNumber: Number(id.replace(/\D/g, '') || 1), title: `PR ${id}`, authorLogin: 'dana', openedByLogin: 'dana',
        authorDisplayName: null, authorResolvedBy: null, owners: [], ...subject },
      ...o,
    }) as unknown as ReviewRunSummaryDto
  const view = {
    sections: BUILT_IN_SECTIONS, custom: [], isCollapsed: () => false, isHidden: () => false, setCollapsed: () => {}, setHidden: () => {},
    ignoredMode: () => 'hide', setIgnoredMode: () => {}, removeSection: async () => {},
  } as unknown as SectionView

  it('GH361_a_row_a_bot_opened_shows_the_resolved_author_and_via_the_bot', () => {
    const builtIn = sectionRuns(
      [run('r1', { authorLogin: 'ana', openedByLogin: 'release-bot[bot]', authorResolvedBy: 'requested-by', owners: [{ kind: 'Team', name: '@org/billing' }] })],
      { login: 'lee', teams: ['platform'] },
    )
    renderWithProviders(<RunSectionsView builtIn={builtIn} view={view} login="lee" />)

    const row = within(screen.getByTestId('review-run-section-other-team')).getByTestId('review-run-section-row')
    const author = within(row).getByTestId('review-run-author')
    expect(within(author).getByTestId('user-avatar').dataset.login).toBe('ana')
    expect(within(author).getByRole('img', { name: 'Opened by @release-bot[bot] for @ana' })).toBeInTheDocument()
  })

  it('GH361_an_unowned_row_says_which_is_missing_and_how_to_fix_it', () => {
    const builtIn = sectionRuns(
      [
        run('r2', { authorLogin: 'deps[bot]', openedByLogin: 'deps[bot]', authorResolvedBy: 'unknown', owners: [{ kind: 'Team', name: '@org/billing' }] }),
        run('r3', {}),
        run('r4', { authorLogin: 'deps[bot]', openedByLogin: 'deps[bot]', authorResolvedBy: 'unknown' }),
      ],
      { login: 'lee', teams: ['platform'] },
    )
    renderWithProviders(<RunSectionsView builtIn={builtIn} view={view} login="lee" />)

    const anyone = screen.getByTestId('review-run-section-anyone')
    expect(within(anyone).getAllByTestId('review-run-line-why').map((d) => d.textContent)).toEqual([
      'Author unknown: add a `Requested by: @login` line to the PR',
      'No owner team: add a CODEOWNERS line or a Review:Owners fallback',
      'Author unknown: add a `Requested by: @login` line to the PR; No owner team: add a CODEOWNERS line or a Review:Owners fallback',
    ])
  })
})
