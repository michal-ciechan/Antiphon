import { describe, expect, it } from 'vitest'
import type { CodeOwnerDto } from '../../../api/reviewEngine'
import { renderWithProviders, screen, userEvent, within } from '../../../test/utils'
import { OwnerChips } from './OwnerChips'

// GitHub #287: the gate team shows once (as the highlighted chip) and bot owners stay out of the visible slots.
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
