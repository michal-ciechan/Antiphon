import { act, screen, waitFor } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { http, HttpResponse } from 'msw'
import { afterEach, describe, expect, it, vi } from 'vitest'
import type { PersonDto } from '../../api/people'
import { PeopleDisplaySetting } from '../../features/review/components/PeopleDisplaySetting'
import { server } from '../../test/mocks/server'
import { renderWithProviders } from '../../test/utils'
import { narrower, personLetters, personVariant, wider } from './peopleDisplay'
import { UserAvatar } from './UserAvatar'

/** GitHub #329: avatar, avatar + letters and full-name chips, chosen by the viewer's people display and each place's room. */

const person = (login: string, displayName: string | null, shortAlias: string | null): PersonDto => ({
  login, displayName, isOperator: false, identitySource: 'github', lastSeenAt: null, shortAlias, avatarIcon: null,
})

function withPeople(peopleDisplay: string | null = null, instance?: string) {
  server.use(
    http.get('/api/people', () => HttpResponse.json([person('mchan', 'Mary Chan', 'MC'), person('jbloggs', 'Joe Bloggs', 'joebloggs')])),
    http.get('/api/review-preferences', () => HttpResponse.json({ login: 'admin', deckGeneration: null, peopleDisplay })),
    http.get('/api/avatars', () =>
      HttpResponse.json({ style: 'Icon', uploadsNeedApproval: false, maxUploadBytes: 262144, maxUploadPixels: 512, serviceAccountIcon: 'robot', icons: [], reserved: [],
        ...(instance ? { display: instance } : {}) })),
  )
}

const chip = (login: string) => screen.getAllByTestId('user-avatar').find((a) => a.dataset.login === login)!

describe('GH329 people display', () => {
  const original = globalThis.ResizeObserver
  afterEach(() => {
    globalThis.ResizeObserver = original
    vi.restoreAllMocks()
  })

  it('C329_each_display_picks_the_widest_form_a_place_may_use', () => {
    expect(personVariant('auto', 'tight')).toBe('avatar')
    expect(personVariant('auto', 'medium')).toBe('letters')
    expect(personVariant('auto', 'wide')).toBe('full')
    expect(personVariant('avatar', 'wide')).toBe('avatar')
    expect(personVariant('letters', 'wide')).toBe('letters')
    expect(personVariant('letters', 'tight')).toBe('avatar')
    expect(personVariant('full', 'medium')).toBe('full')
    expect([narrower('full'), narrower('letters'), narrower('avatar')]).toEqual(['letters', 'avatar', null])
    expect([wider('avatar', 'full'), wider('letters', 'full'), wider('letters', 'letters'), wider('full', 'full')]).toEqual(['letters', 'full', null, null])
    expect(personLetters('joebloggs')).toBe('joeblo')
  })

  it('C329_auto_shows_letters_in_a_column_and_the_full_name_in_a_header_and_the_full_name_is_always_the_accessible_name', async () => {
    withPeople()
    renderWithProviders(
      <>
        <UserAvatar login="mchan" size="xs" room="medium" />
        <UserAvatar login="jbloggs" size="xs" room="wide" />
        <UserAvatar login="mchan" size="xs" />
      </>,
    )
    await waitFor(() => expect(screen.getByTestId('user-avatar-name')).toHaveTextContent('Joe Bloggs'))
    expect(screen.getByTestId('user-avatar-letters')).toHaveTextContent('MC')
    const avatars = screen.getAllByTestId('user-avatar')
    expect(avatars.map((a) => a.dataset.variant)).toEqual(['letters', 'full', 'avatar'])
    expect(avatars[0]).toHaveAccessibleName('Mary Chan (@mchan)')
    expect(avatars[1]).toHaveAccessibleName('Joe Bloggs (@jbloggs)')
    expect(avatars[2]).toHaveAccessibleName('Mary Chan (@mchan)')
  })

  it('C329_the_viewers_choice_wins_over_the_instance_default_and_saving_it_changes_every_view_at_once', async () => {
    withPeople(null, 'avatar')
    let saved: unknown = null
    server.use(http.put('/api/review-preferences/people-display', async ({ request }) => {
      saved = await request.json()
      return HttpResponse.json({ login: 'admin', deckGeneration: null, peopleDisplay: 'full' })
    }))
    renderWithProviders(
      <>
        <PeopleDisplaySetting />
        <UserAvatar login="mchan" size="xs" room="medium" />
      </>,
    )
    await waitFor(() => expect(screen.getByText(/The instance default is Avatars only/)).toBeInTheDocument())
    expect(chip('mchan').dataset.variant).toBe('avatar')

    await userEvent.click(screen.getByText('Full names where room'))
    await waitFor(() => expect(chip('mchan').dataset.variant).toBe('full'))
    expect(saved).toEqual({ peopleDisplay: 'full' })
    expect(screen.getByTestId('user-avatar-name')).toHaveTextContent('Mary Chan')
  })

  it('C329_a_full_name_that_does_not_fit_steps_down_to_letters_and_back_up_when_the_space_returns', async () => {
    withPeople()
    let room = 120
    let resize: () => void = () => {}
    globalThis.ResizeObserver = class {
      constructor(callback: () => void) { resize = callback }
      observe() {}
      unobserve() {}
      disconnect() {}
    } as unknown as typeof ResizeObserver
    const isName = (el: HTMLElement) => el.dataset.testid === 'user-avatar-name'
    vi.spyOn(HTMLElement.prototype, 'scrollWidth', 'get').mockImplementation(function (this: HTMLElement) {
      return isName(this) ? 300 : this.dataset.testid === 'user-avatar' ? Math.min(room, 330) : 30
    })
    vi.spyOn(HTMLElement.prototype, 'clientWidth', 'get').mockImplementation(function (this: HTMLElement) {
      return isName(this) ? Math.min(300, room - 30) : this.dataset.testid === 'user-avatar' ? Math.min(room, 330) : room
    })
    renderWithProviders(<div><UserAvatar login="jbloggs" size="xs" room="wide" /></div>)

    await waitFor(() => expect(screen.getByTestId('user-avatar-letters')).toHaveTextContent('joeblo'))
    expect(chip('jbloggs').dataset.variant).toBe('letters')
    room = 400
    act(() => resize())
    await waitFor(() => expect(chip('jbloggs').dataset.variant).toBe('full'))
    expect(chip('jbloggs')).toHaveAccessibleName('Joe Bloggs (@jbloggs)')
  })
})
