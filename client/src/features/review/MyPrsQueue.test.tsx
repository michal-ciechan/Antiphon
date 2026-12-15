import { HttpResponse, http } from 'msw'
import { afterEach, describe, expect, it } from 'vitest'
import type { QueueItemDto, QueueScope } from '../../api/reviewEngine'
import { renderWithProviders, screen, settleQueries, userEvent, within } from '../../test/utils'
import { server } from '../../test/mocks/server'
import { createFakeReviewApi } from './fake/fakeReviewApi'
import { ReviewQueuePage } from './ReviewQueuePage'
import { forceReviewApiMode } from './reviewApi'
import { useReviewUiStore } from './useReviewUiStore'

// GitHub #288: the viewer's own PRs waiting on others are under "My PRs" (with the author's actions, never Take), not under Mine or My teams.
const now = Date.parse('2026-11-30T12:00:00Z')
const fake = createFakeReviewApi({ latencyMs: 0, now: () => now })

afterEach(() => {
  forceReviewApiMode(null)
  window.history.replaceState(null, '', '/')
})

async function renderQueue({ teams = ['payments-core'], edit = (i: QueueItemDto) => i } = {}) {
  forceReviewApiMode('http')
  const all = (await fake.getQueue('All')).items
  const own = edit({ ...all[0], run: { ...all[0].run, subject: { ...all[0].run.subject, authorLogin: 'asmith' } } })
  const other = all[1]
  const byScope: Record<QueueScope, QueueItemDto[]> = { MyPrs: [own], Mine: [other], Teams: [other], All: [own, other] }
  const nudged: string[] = []
  server.use(
    http.get('/api/review-me', () => HttpResponse.json({ login: 'asmith', displayName: 'A Smith', teams })),
    http.get('/api/review-queue', ({ request }) => {
      const items = byScope[(new URL(request.url).searchParams.get('scope') ?? 'All') as QueueScope]
      return HttpResponse.json({ items, total: items.length })
    }),
    http.post('/api/review-gates/:id/nudge', ({ params }) => {
      nudged.push(String(params.id))
      return HttpResponse.json({ gateId: params.id, to: '@acme/payments-core', sentTo: ['slack:CTEAM'], at: '2026-11-30T12:00:00Z', nextAt: '2026-11-30T12:30:00Z', text: '' })
    }),
  )
  useReviewUiStore.getState().setQueueScope('Mine')
  const { queryClient } = renderWithProviders(<ReviewQueuePage />)
  await settleQueries(queryClient)
  return { own, other, nudged }
}

describe('GH288 My PRs', () => {
  it('GH288_my_prs_tab_counts_and_lists_the_viewers_own_prs_with_author_actions_and_no_take', async () => {
    const { own, other, nudged } = await renderQueue()
    const tab = await screen.findByRole('tab', { name: /My PRs/ })
    expect(tab).toHaveTextContent('1')
    expect(screen.queryByTestId(`review-queue-row-${own.run.id}`)).not.toBeInTheDocument()

    const user = userEvent.setup()
    await user.click(tab)
    const row = await screen.findByTestId(`review-queue-row-${own.run.id}`)
    expect(screen.queryByTestId(`review-queue-row-${other.run.id}`)).not.toBeInTheDocument()
    const actions = within(row).getByTestId('review-queue-author-actions')
    expect(within(row).queryByRole('button', { name: 'Take' })).not.toBeInTheDocument()
    await user.click(within(actions).getByRole('button', { name: /Nudge reviewers/ }))
    expect(await screen.findByText('Nudged @acme/payments-core')).toBeInTheDocument()
    expect(nudged).toEqual([own.gate.id])
  })

  it('GH288_merge_shows_on_the_authors_merge_gate_when_they_may_decide_it', async () => {
    const { own } = await renderQueue({
      edit: (i) => ({ ...i, gate: { ...i.gate, kind: 'MergeGate', viewerCanDecide: true, allowedDecisions: ['Approve', 'Close'] } }),
    })
    await userEvent.setup().click(await screen.findByRole('tab', { name: /My PRs/ }))
    const row = await screen.findByTestId(`review-queue-row-${own.run.id}`)
    expect(within(row).getByRole('button', { name: 'Merge' })).toBeInTheDocument()
  })

  it('GH288_header_says_my_teams_lists_every_team_when_the_viewer_has_none', async () => {
    await renderQueue({ teams: [] })
    expect(await screen.findByText(/no teams \(My teams lists every team's gates\)/)).toBeInTheDocument()
  })
})
