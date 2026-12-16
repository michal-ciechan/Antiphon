import { screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { http, HttpResponse } from 'msw'
import { describe, expect, it, vi } from 'vitest'
import type { PersonDto, PersonProfileDto } from '../../api/people'
import { server } from '../../test/mocks/server'
import { renderWithProviders } from '../../test/utils'
import { UserAvatar } from './UserAvatar'

const person = (login: string, displayName: string | null, shortAlias: string | null, avatarIcon: string | null = null): PersonDto => ({
  login, displayName, isOperator: false, identitySource: 'github', lastSeenAt: null, shortAlias, avatarIcon,
})

const gate = (n: number) => ({
  runId: `r${n}`, gateId: `g${n}`, kind: 'HumanReview', repo: 'acme/widgets', prNumber: n, title: `PR ${n}`, url: null, assigneeLogin: null,
  teamKey: null, ageWorkingMinutes: 60, slaWorkingMinutes: 480, slaState: 'Ok',
})

const profile: PersonProfileDto = {
  login: 'mchan', displayName: 'Mary Chan', shortAlias: 'MC', chosenAlias: 'MC', avatarIcon: null, known: true, isOperator: true,
  email: 'mary@example.test', teams: ['acme/payments'], identitySource: 'github', lastSeenAt: null, timeZone: 'Europe/London',
  identities: [{ kind: 'code-host', provider: 'github', handle: '@mchan', url: 'https://github.com/mchan' }, { kind: 'chat', provider: 'slack', handle: 'Mary', url: null }],
  reviewing: [gate(1)], prsWaiting: [gate(2), gate(3)], canEdit: false,
}

function withPeople() {
  server.use(
    http.get('/api/people', () => HttpResponse.json([person('mchan', 'Mary Chan', 'MC'), person('mcole', 'Mark Cole', 'MC', 'cat')])),
    http.get('/api/people/mchan', () => HttpResponse.json(profile)),
  )
}

describe('GH289 UserAvatar', () => {
  it('GH289_an_avatar_is_the_alias_or_the_chosen_icon_named_in_full_and_links_to_the_profile', async () => {
    withPeople()
    renderWithProviders(
      <>
        <UserAvatar login="mchan" />
        <UserAvatar login="mcole" />
        <UserAvatar login="ghost-user" />
      </>,
    )
    const mary = await screen.findByRole('link', { name: 'Mary Chan (@mchan)' })
    expect(mary).toHaveAttribute('href', '/people/mchan')
    expect(within(mary).getByText('MC')).toBeInTheDocument()
    expect(mary).not.toHaveTextContent('mchan')
    const mark = await screen.findByRole('link', { name: 'Mark Cole (@mcole)' })
    expect(within(mark).queryByText('MC')).toBeNull()
    // GitHub #290: an icon is the shipped picture on the person's colour.
    expect(mark.querySelector('img')).toHaveAttribute('src', '/avatars/icons/cat.svg')
    // Same alias, different colours.
    const discs = screen.getAllByTestId('user-avatar-disc')
    expect(discs[0].className).not.toBe('')
    expect(getComputedStyle(discs[0]).getPropertyValue('--avatar-bg')).not.toBe(getComputedStyle(discs[1]).getPropertyValue('--avatar-bg'))
    // Nobody listed: initials of the login, named by the login.
    const ghost = screen.getByRole('link', { name: '@ghost-user' })
    expect(within(ghost).getByText('GU')).toBeInTheDocument()
  })

  it('GH289_a_service_login_shows_a_robot_and_with_name_shows_the_name_beside_it', async () => {
    renderWithProviders(
      <>
        <UserAvatar login="renovate[bot]" />
        <UserAvatar login="mchan" displayName="Mary Chan" withName />
      </>,
    )
    expect(screen.getByRole('link', { name: '@renovate[bot]' }).querySelector('img')).toHaveAttribute('src', '/avatars/icons/robot.svg')
    expect(screen.getByRole('link', { name: 'Mary Chan (@mchan)' })).toHaveTextContent('Mary Chan')
  })

  it('GH289_a_click_opens_the_profile_without_reaching_the_clickable_row', async () => {
    const row = vi.fn()
    renderWithProviders(
      <div onClick={row}>
        <UserAvatar login="mchan" displayName="Mary Chan" />
      </div>,
    )
    await userEvent.click(screen.getByRole('link', { name: 'Mary Chan (@mchan)' }))
    expect(row).not.toHaveBeenCalled()
    await waitFor(() => expect(window.location.pathname).toBe('/people/mchan'))
    window.history.pushState({}, '', '/')
  })

  // CARD-2517 D-2: the hover card is portalled, but React bubbles its clicks through the avatar's owner, so a link in it reached a
  // clickable row too (the runs table row and board card open the run).
  it('a click on a hover-card link opens it without reaching the clickable row', async () => {
    withPeople()
    const row = vi.fn()
    renderWithProviders(
      <div onClick={row}>
        <UserAvatar login="mchan" />
      </div>,
    )
    await userEvent.hover(await screen.findByRole('link', { name: 'Mary Chan (@mchan)' }))
    const card = await screen.findByTestId('user-avatar-card')
    await userEvent.click(within(card).getByRole('link', { name: 'Their queue' }))
    expect(row).not.toHaveBeenCalled()
    await waitFor(() => expect(window.location.pathname).toBe('/people/mchan'))
    expect(window.location.hash).toBe('#queue')
    window.history.pushState({}, '', '/')
  })

  it('GH289_hovering_shows_the_details_teams_status_and_links', async () => {
    withPeople()
    renderWithProviders(<UserAvatar login="mchan" />)
    await userEvent.hover(await screen.findByRole('link', { name: 'Mary Chan (@mchan)' }))
    const card = await screen.findByTestId('user-avatar-card')
    await within(card).findByText('mary@example.test')
    expect(card).toHaveTextContent('@mchan · MC · operator')
    expect(card).toHaveTextContent('Teams: acme/payments')
    expect(card).toHaveTextContent('reviewing 1 · 2 PRs waiting')
    expect(card).toHaveTextContent('github @mchan · slack Mary')
    expect(card).toHaveTextContent(/Local time \d\d:\d\d \(Europe\/London\)/)
    expect(within(card).getByRole('link', { name: 'Their PRs' })).toHaveAttribute('href', '/reviews?q=author%3Amchan')
    expect(within(card).getByRole('link', { name: 'Their queue' })).toHaveAttribute('href', '/people/mchan#queue')
  })
})
