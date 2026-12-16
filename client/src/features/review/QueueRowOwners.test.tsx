import { HttpResponse, http } from 'msw'
import { afterEach, describe, expect, it } from 'vitest'
import type { CodeOwnerDto, QueueItemDto } from '../../api/reviewEngine'
import { renderWithProviders, screen, settleQueries, userEvent, within } from '../../test/utils'
import { server } from '../../test/mocks/server'
import { OwnerChips } from './components/OwnerChips'
import { createFakeReviewApi } from './fake/fakeReviewApi'
import { runIdFor } from './fake/seed'
import { ReviewQueuePage } from './ReviewQueuePage'
import { forceReviewApiMode } from './reviewApi'
import { useReviewUiStore } from './useReviewUiStore'

// GitHub #287: the queue row shows the gate team once (as the highlighted chip), keeps bot owners out of the
// visible slots, says the assignment once, and shows Age / SLA as two short lines (time, then the bar and a breached tag).
const now = Date.parse('2026-11-30T12:00:00Z')
const fake = createFakeReviewApi({ latencyMs: 0, now: () => now })

const team = (name: string): CodeOwnerDto => ({ kind: 'Team', name })
const user = (name: string): CodeOwnerDto => ({ kind: 'User', name })
const OWNERS = [team('payments-core'), user('bot-account'), team('platform-sre'), user('renovate[bot]'), user('hmartin'), team('web-experience')]

/** GitHub #289: user owners are avatars, in order, by login. */
function userOwners(root: HTMLElement): string[] {
  return [...root.querySelectorAll('[data-testid="owner-chip-user"]')].map((e) => e.getAttribute('data-owner') ?? '')
}

function chipTexts(root: HTMLElement): string[] {
  return within(root)
    .queryAllByText(/./, { selector: '.mantine-Badge-label' })
    .map((e) => e.textContent ?? '')
}

afterEach(() => {
  forceReviewApiMode(null)
  window.history.replaceState(null, '', '/')
})

describe('GH287 owner chips with the gate team', () => {
  it('GH287_gate_team_that_is_also_an_owner_shows_once_as_the_highlighted_chip', () => {
    const { container } = renderWithProviders(<OwnerChips owners={OWNERS} max={3} gateTeam="Payments-Core" />)
    const gateChip = screen.getByTestId('owner-chip-gate-team')
    expect(gateChip).toHaveTextContent('Payments-Core')
    expect(gateChip.getAttribute('data-variant')).toBe('filled')
    const chips = chipTexts(container)
    expect(chips.filter((c) => c.toLowerCase() === 'payments-core')).toHaveLength(1)
    expect(chips).toEqual(['Payments-Core', 'platform-sre'])
    expect(userOwners(container)).toEqual(['hmartin'])
    expect(screen.getByRole('link', { name: '@hmartin' })).toHaveAttribute('href', '/people/hmartin')
  })

  it('GH287_bot_owners_never_take_a_visible_slot_and_the_more_count_lists_everyone', async () => {
    const { container } = renderWithProviders(<OwnerChips owners={OWNERS} max={3} gateTeam="payments-core" />)
    expect(userOwners(container)).toEqual(['hmartin'])
    const more = screen.getByTestId('owner-chips-more')
    expect(more).toHaveTextContent('+3')
    await userEvent.setup().hover(more)
    expect(
      await screen.findByText('All owners: payments-core, platform-sre, @hmartin, web-experience, @bot-account (bot), @renovate[bot] (bot)'),
    ).toBeInTheDocument()
  })

  it('GH287_without_max_bot_owners_follow_the_people_faded', () => {
    const { container } = renderWithProviders(<OwnerChips owners={OWNERS} />)
    expect(chipTexts(container)).toEqual(['payments-core', 'platform-sre', 'web-experience'])
    expect(userOwners(container)).toEqual(['hmartin', 'bot-account', 'renovate[bot]'])
    const bots = container.querySelectorAll('[data-bot="true"]')
    expect([...bots].map((b) => b.getAttribute('data-owner'))).toEqual(['bot-account', 'renovate[bot]'])
    expect(screen.queryByTestId('owner-chip-gate-team')).not.toBeInTheDocument()
  })

  it('GH287_no_gate_team_keeps_the_owner_chips_as_before', () => {
    const { container } = renderWithProviders(<OwnerChips owners={[team('payments-core'), team('platform-sre')]} max={3} gateTeam={null} />)
    expect(screen.queryByTestId('owner-chip-gate-team')).not.toBeInTheDocument()
    expect(chipTexts(container)).toEqual(['payments-core', 'platform-sre'])
  })

  it('GH287_gate_team_with_no_other_owner_is_the_only_chip', () => {
    const { container } = renderWithProviders(<OwnerChips owners={[team('payments-core')]} max={3} gateTeam="payments-core" />)
    expect(chipTexts(container)).toEqual(['payments-core'])
    expect(screen.queryByText('none resolved')).not.toBeInTheDocument()
  })
})

describe('GH287 queue row', () => {
  async function renderQueue(edit: (item: QueueItemDto) => QueueItemDto): Promise<HTMLElement> {
    forceReviewApiMode('http')
    const queue = await fake.getQueue('All')
    const items = queue.items.map((i) => (i.run.id === runIdFor(612) ? edit(i) : i))
    server.use(
      http.get('/api/review-me', () => HttpResponse.json({ login: 'asmith', displayName: 'A Smith', teams: ['payments-core'] })),
      http.get('/api/review-queue', () => HttpResponse.json({ ...queue, items })),
    )
    useReviewUiStore.getState().setQueueScope('All')
    const { queryClient } = renderWithProviders(<ReviewQueuePage />)
    await settleQueries(queryClient)
    return screen.findByTestId(`review-queue-row-${runIdFor(612)}`)
  }

  it('GH287_row_shows_the_gate_team_once_and_unassigned_once_with_a_two_line_sla', async () => {
    const row = await renderQueue((i) => ({
      ...i,
      gate: { ...i.gate, teamKey: 'payments-core', assigneeLogin: null, assigneeDisplayName: null, status: 'Unassigned' },
      run: { ...i.run, subject: { ...i.run.subject, owners: OWNERS } },
      ageWorkingMinutes: 400,
      slaWorkingMinutes: 480,
    }))
    expect(within(row).getAllByText(/^payments-core$/i)).toHaveLength(1)
    expect(within(row).getAllByText(/^unassigned$/i)).toHaveLength(1)
    const owners = within(row).getByTestId('review-queue-owners')
    expect(within(owners).getByTestId('owner-chip-gate-team')).toHaveTextContent('payments-core')
    expect(within(owners).queryByText('—')).not.toBeInTheDocument()
    const sla = within(row).getByTestId('review-queue-sla')
    expect(within(sla).getByTestId('review-queue-sla-text')).toHaveTextContent(/^6\.7h \/ 8h$/)
    expect(within(sla).getByTestId('review-queue-sla-bar')).toBeInTheDocument()
    expect(within(sla).queryByTestId('review-queue-sla-breached')).not.toBeInTheDocument()
  })

  it('GH287_breached_sla_shows_short_units_a_breached_tag_and_says_working_time_in_the_tooltip', async () => {
    const row = await renderQueue((i) => ({ ...i, ageWorkingMinutes: 1260, slaWorkingMinutes: 480, slaState: 'Breached' }))
    const sla = within(row).getByTestId('review-queue-sla')
    expect(within(sla).getByTestId('review-queue-sla-text')).toHaveTextContent(/^21h \/ 8h$/)
    expect(within(sla).getByTestId('review-queue-sla-breached')).toHaveTextContent('breached')
    expect(sla).not.toHaveTextContent('wh')
    await userEvent.setup().hover(within(sla).getByTestId('review-queue-sla-text'))
    expect(
      await screen.findByText("21 working hours against an SLA of 8 working hours, breached by 13h. Weekends and out-of-hours don't count."),
    ).toBeInTheDocument()
  })

  it('GH287_assigned_row_shows_the_person_without_an_assigned_badge_and_in_progress_keeps_its_badge', async () => {
    const assigned = await renderQueue((i) => ({
      ...i,
      gate: { ...i.gate, assigneeLogin: 'hmartin', assigneeDisplayName: 'H Martin', status: 'Assigned' },
    }))
    const cell = within(assigned).getByTestId('gate-assignment')
    expect(within(cell).getByRole('link', { name: 'H Martin (@hmartin)' })).toBeInTheDocument()
    expect(within(assigned).queryByText(/^assigned$/i)).not.toBeInTheDocument()
  })

  it('GH287_in_progress_row_keeps_its_status_badge', async () => {
    const row = await renderQueue((i) => ({
      ...i,
      gate: { ...i.gate, assigneeLogin: 'hmartin', assigneeDisplayName: 'H Martin', status: 'InProgress' },
    }))
    const cell = within(row).getByTestId('gate-assignment')
    expect(within(cell).getByRole('link', { name: 'H Martin (@hmartin)' })).toBeInTheDocument()
    expect(within(cell).getByText(/in progress/i)).toBeInTheDocument()
  })

  it('GH287_row_without_a_gate_team_shows_a_dash_and_the_owner_chips', async () => {
    const row = await renderQueue((i) => ({
      ...i,
      gate: { ...i.gate, teamKey: null },
      run: { ...i.run, subject: { ...i.run.subject, owners: [team('platform-runtime'), team('platform-sre')] } },
    }))
    // Unchanged behaviour: a regression guard, green before and after GitHub #287.
    const owners = within(row).getByText('—').closest('td') as HTMLElement
    expect(within(owners).queryByTestId('owner-chip-gate-team')).not.toBeInTheDocument()
    expect(chipTexts(owners)).toEqual(['platform-runtime', 'platform-sre'])
  })
})
