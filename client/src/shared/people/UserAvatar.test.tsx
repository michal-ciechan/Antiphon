import { HttpResponse, http } from 'msw'
import { describe, expect, it } from 'vitest'
import { server } from '../../test/mocks/server'
import { renderWithProviders, screen, userEvent, waitFor } from '../../test/utils'
import { PersonChip } from '../../features/review/components/PersonChip'
import { UserAvatar } from './UserAvatar'
import { hashedAvatarColor } from './avatarIdentity'

const people = [
  { login: 'mary-cole', displayName: 'Mary Cole', isOperator: false, identitySource: 'proxy header', lastSeenAt: null, shortAlias: null, isService: false },
  { login: 'matt-cruz', displayName: 'Matt Cruz', isOperator: false, identitySource: 'proxy header', lastSeenAt: null, shortAlias: null, isService: false },
  { login: 'jpl', displayName: 'Jean Paul Lucas', isOperator: true, identitySource: 'code-host sign-in', lastSeenAt: null, shortAlias: 'JPL', isService: false },
  { login: 'svc-bot-reviewer', displayName: 'Review Bot', isOperator: false, identitySource: 'BYOA', lastSeenAt: null, shortAlias: 'RB', isService: true },
]

const profile = {
  login: 'jpl', displayName: 'Jean Paul Lucas', shortAlias: 'JPL', email: 'jpl@example.test', isOperator: true, isAdmin: false,
  isService: false, identitySource: 'code-host sign-in', createdAt: '2026-12-01T00:00:00Z', lastSeenAt: '2026-12-15T09:00:00Z',
  teams: ['payments-core', 'acme/payments-core'], canEdit: false,
}

function withPeople() {
  server.use(http.get('/api/people', () => HttpResponse.json(people)))
}

/** GitHub #289 (CARD-2517): one compact avatar for a person everywhere they appear. */
describe('UserAvatar', () => {
  it('shows the person’s own alias, names them in full for screen readers and links to their profile', async () => {
    withPeople()
    renderWithProviders(<UserAvatar login="jpl" />)
    const link = await screen.findByRole('link', { name: 'Jean Paul Lucas (@jpl)' })
    expect(link).toHaveAttribute('href', '/people/jpl')
    await waitFor(() => expect(link).toHaveTextContent('JPL'))
    expect(link).not.toHaveTextContent('@jpl')
  })

  it('falls back to initials and a hashed colour when the directory does not know the login', async () => {
    renderWithProviders(<UserAvatar login="first-last" />)
    const link = screen.getByRole('link', { name: '@first-last' })
    expect(link).toHaveTextContent('FL')
    expect(screen.getByTestId('user-avatar-mark')).toHaveAttribute('data-avatar-color', hashedAvatarColor('first-last'))
  })

  it('gives two people with the same initials different colours', async () => {
    withPeople()
    renderWithProviders(
      <>
        <UserAvatar login="mary-cole" />
        <UserAvatar login="matt-cruz" />
      </>,
    )
    const mary = await screen.findByRole('link', { name: 'Mary Cole (@mary-cole)' })
    const matt = screen.getByRole('link', { name: 'Matt Cruz (@matt-cruz)' })
    expect(mary).toHaveTextContent('MC')
    expect(matt).toHaveTextContent('MC')
    const [a, b] = screen.getAllByTestId('user-avatar-mark').map((m) => m.getAttribute('data-avatar-color'))
    expect(a).not.toBe(b)
  })

  it('shows a service account with its alias and a robot', async () => {
    withPeople()
    renderWithProviders(<UserAvatar login="svc-bot-reviewer" />)
    const link = await screen.findByRole('link', { name: 'Review Bot (@svc-bot-reviewer)' })
    await waitFor(() => expect(link).toHaveTextContent('RB'))
    expect(screen.getByTestId('user-avatar-robot')).toBeInTheDocument()
    expect(screen.getByTestId('user-avatar-mark')).toHaveAttribute('data-avatar-color', 'gray')
  })

  it('shows the full details on hover', async () => {
    withPeople()
    server.use(http.get('/api/people/:login', ({ params }) => (params.login === 'jpl' ? HttpResponse.json(profile) : HttpResponse.json({}, { status: 404 }))))
    const user = userEvent.setup()
    renderWithProviders(<UserAvatar login="jpl" />)
    await user.hover(await screen.findByRole('link', { name: 'Jean Paul Lucas (@jpl)' }))
    const card = await screen.findByTestId('user-avatar-card')
    await waitFor(() => expect(card).toHaveTextContent('jpl@example.test'))
    expect(card).toHaveTextContent('Jean Paul Lucas')
    expect(card).toHaveTextContent('@jpl')
    expect(card).toHaveTextContent('Operator')
    expect(card).toHaveTextContent('payments-core')
    expect(screen.getByRole('link', { name: 'Open profile' })).toHaveAttribute('href', '/people/jpl')
    expect(screen.getByRole('link', { name: 'Their PRs' })).toHaveAttribute('href', '/reviews?q=author%3Ajpl')
  })

  it('without a link it is an image named in full, and no login is Unassigned', () => {
    renderWithProviders(
      <>
        <UserAvatar login="first-last" link={false} hoverCard={false} />
        <UserAvatar login={null} />
      </>,
    )
    expect(screen.getByRole('img', { name: '@first-last' })).toHaveTextContent('FL')
    expect(screen.queryByRole('link')).toBeNull()
    expect(screen.getByText('Unassigned')).toBeInTheDocument()
  })

  it('the review PersonChip is the same compact avatar, never the raw login', async () => {
    withPeople()
    renderWithProviders(<PersonChip login="mary-cole" displayName="Mary Cole" size="xs" />)
    const link = screen.getByRole('link', { name: 'Mary Cole (@mary-cole)' })
    expect(link).toHaveTextContent('MC')
    expect(link).not.toHaveTextContent('mary-cole')
  })
})
