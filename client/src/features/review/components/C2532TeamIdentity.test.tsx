import { describe, expect, it } from 'vitest'
import type { CodeOwnerDto } from '../../../api/reviewEngine'
import { renderWithProviders, within } from '../../../test/utils'
import { sameTeam, teamIdentity } from '../reviewFormat'
import { OwnerChips } from './OwnerChips'

// CARD-2532: the gate team and a team owner are one chip when they name the same team: case, a leading "@",
// whitespace (folded like a GitHub slug) and a bare slug against "org/slug", as the server's ReviewRunQuery.SameTeam.
const team = (name: string): CodeOwnerDto => ({ kind: 'Team', name })
const user = (name: string): CodeOwnerDto => ({ kind: 'User', name })

function userOwners(root: HTMLElement): string[] {
  return [...root.querySelectorAll('[data-testid="owner-chip-user"]')].map((e) => e.getAttribute('data-owner') ?? '')
}

function chipTexts(root: HTMLElement): string[] {
  return within(root)
    .queryAllByText(/./, { selector: '.mantine-Badge-label' })
    .map((e) => e.textContent ?? '')
}

describe('C2532 team identity', () => {
  it('C2532_gate_team_slug_matches_owner_display_name_once', () => {
    const { container } = renderWithProviders(<OwnerChips owners={[team('Payments Core'), team('platform-sre')]} gateTeam="payments-core" />)
    expect(chipTexts(container)).toEqual(['payments-core', 'platform-sre'])
  })

  it('C2532_whitespace_around_and_inside_a_team_name_adds_no_chip', () => {
    const { container } = renderWithProviders(<OwnerChips owners={[team('  Payments   Core '), team('platform-sre')]} gateTeam="payments-core " />)
    expect(chipTexts(container)).toEqual(['payments-core ', 'platform-sre'])
  })

  it('C2532_org_qualified_owner_matches_a_bare_gate_slug', () => {
    const { container } = renderWithProviders(<OwnerChips owners={[team('@acme/payments-core'), team('platform-sre')]} gateTeam="payments-core" />)
    expect(chipTexts(container)).toEqual(['payments-core', 'platform-sre'])
  })

  it('C2532_user_owner_named_like_the_gate_team_keeps_its_avatar', () => {
    const { container } = renderWithProviders(<OwnerChips owners={[user('payments-core'), team('platform-sre')]} gateTeam="payments-core" />)
    expect(userOwners(container)).toEqual(['payments-core'])
    expect(chipTexts(container)).toEqual(['payments-core', 'platform-sre'])
  })

  it('C2532_sameTeam_rules', () => {
    expect(teamIdentity('  @Payments   Core ')).toBe('payments-core')
    const same: [string, string][] = [
      ['payments-core', '@acme/payments-core'],
      ['Payments Core', 'payments-core'],
      ['@ACME/x ', 'acme/x'],
    ]
    const different: [string, string][] = [
      ['payments-core', 'payments-core-eu'],
      ['@acme/payments', '@other/payments'],
      ['payments', 'acme/payments-core'],
      ['core', 'acme/payments-core'],
    ]
    for (const [a, b] of same) {
      expect(sameTeam(a, b), `${a} ~ ${b}`).toBe(true)
      expect(sameTeam(b, a), `${b} ~ ${a}`).toBe(true)
    }
    for (const [a, b] of different) {
      expect(sameTeam(a, b), `${a} !~ ${b}`).toBe(false)
      expect(sameTeam(b, a), `${b} !~ ${a}`).toBe(false)
    }
  })
})
