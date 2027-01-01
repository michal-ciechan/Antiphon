import { HttpResponse, http } from 'msw'
import { afterEach, beforeEach, describe, expect, test } from 'vitest'
import { server } from '../test/mocks/server'
import { renderWithProviders, screen, userEvent, waitFor } from '../test/utils'
import { forceReviewApiMode } from '../features/review/reviewApi'
import { teamHomeKeys } from '../api/teamHome'
import { UserMenu } from './UserMenu'

const none = { mode: 'None', signedIn: false, login: null, displayName: null, gatewayMode: 'direct' }
const github = { mode: 'GitHub', signedIn: true, login: 'flast', displayName: 'F Last', gatewayMode: 'direct' }

const meUser = { login: 'flast-mine', identity: 'first.last', loginSource: 'user', displayName: null, teams: [] }
const identities = {
  identity: 'first.last',
  canEdit: true,
  items: [{ host: 'github', login: 'flast-mine', updatedAt: '2026-12-10T00:00:00Z' }],
}

function auth(body: object) {
  return http.get('/api/review-auth/status', () => HttpResponse.json(body))
}

describe('the header user menu identity', () => {
  beforeEach(() => forceReviewApiMode('http'))
  afterEach(() => forceReviewApiMode(null))

  test('the header menu shows the identity and the source', async () => {
    server.use(
      auth(none),
      http.get('/api/review-me', () => HttpResponse.json(meUser)),
      http.get('/api/me/identities', () => HttpResponse.json(identities)),
    )
    const user = userEvent.setup()
    renderWithProviders(<UserMenu fallback={<span>fallback</span>} />)
    await user.click(screen.getByTestId('user-menu'))
    expect(await screen.findByTestId('user-menu-identity')).toHaveTextContent('first.last')
    expect(screen.getByTestId('user-menu-login-source')).toHaveTextContent('user')
    expect(screen.getByTestId('user-menu-mapped-login')).toHaveTextContent('flast-mine')
  })

  test('a GitHub sign-in shows the source and no editor', async () => {
    server.use(
      auth(github),
      http.get('/api/review-me', () =>
        HttpResponse.json({ login: 'flast', identity: 'flast', loginSource: 'code-host sign-in', displayName: 'F Last', teams: [] }),
      ),
      http.get('/api/me/identities', () => HttpResponse.json({ identity: 'flast', canEdit: false, items: [] })),
    )
    const user = userEvent.setup()
    renderWithProviders(<UserMenu fallback={<span>fallback</span>} />)
    await screen.findByRole('button', { name: 'Signed in as flast' })
    await user.click(screen.getByTestId('user-menu'))
    expect(await screen.findByTestId('user-menu-identity')).toHaveTextContent('flast')
    expect(screen.getByTestId('user-menu-login-source')).toHaveTextContent('code-host sign-in')
    expect(screen.queryByTestId('user-menu-identity-login')).toBeNull()
  })

  test('an OIDC sign-in shows the signed-in menu', async () => {
    server.use(
      auth({ mode: 'Oidc', signedIn: true, login: 'octocat', displayName: 'Octo Cat', gatewayMode: 'sign-in' }),
      http.get('/api/review-me', () =>
        HttpResponse.json({ login: 'octocat', identity: 'octocat', loginSource: 'OIDC sign-in', displayName: 'Octo Cat', teams: [] }),
      ),
      http.get('/api/me/identities', () => HttpResponse.json({ identity: 'octocat', canEdit: false, items: [] })),
    )
    const user = userEvent.setup()
    renderWithProviders(<UserMenu fallback={<span>fallback</span>} />)
    await screen.findByRole('button', { name: 'Signed in as octocat' })
    await user.click(screen.getByTestId('user-menu'))
    expect(await screen.findByText('Signed in with OIDC')).toBeInTheDocument()
    expect(screen.queryByText('Signed in with GitHub')).toBeNull()
    expect(screen.getByTestId('user-menu-sign-out')).toBeInTheDocument()
  })

  test('save sends the typed login', async () => {
    const puts: unknown[] = []
    server.use(
      auth(none),
      http.get('/api/review-me', () => HttpResponse.json(meUser)),
      http.get('/api/me/identities', () => HttpResponse.json(identities)),
      http.put('/api/me/identities', async ({ request }) => {
        puts.push(await request.json())
        return HttpResponse.json(identities)
      }),
    )
    const user = userEvent.setup()
    renderWithProviders(<UserMenu fallback={<span>fallback</span>} />)
    await user.click(screen.getByTestId('user-menu'))
    const input = await screen.findByTestId('user-menu-identity-login')
    await user.clear(input)
    await user.type(input, 'flast-other')
    await user.click(screen.getByTestId('user-menu-identity-save'))
    await expect.poll(() => puts).toEqual([{ login: 'flast-other', identity: 'first.last' }])
  })
})

describe('CARD-2933 review: the identity editor belongs to the person signed in', () => {
  const otherIdentities = { identity: 'other.person', canEdit: true, items: [{ host: 'github', login: 'other-gh', updatedAt: '2026-12-11T00:00:00Z' }] }

  test("a person changed in another tab gets their own editor on the next open, never the previous one's text", async () => {
    let who: 'a' | 'b' = 'a'
    const puts: unknown[] = []
    server.use(
      http.get('/api/review-auth/status', () => HttpResponse.json({ ...none, login: who === 'a' ? 'flast-mine' : 'other-gh' })),
      http.get('/api/review-me', () => HttpResponse.json(who === 'a' ? meUser : { ...meUser, login: 'other-gh', identity: 'other.person' })),
      http.get('/api/me/identities', () => HttpResponse.json(who === 'a' ? identities : otherIdentities)),
      http.put('/api/me/identities', async ({ request }) => { puts.push(await request.json()); return HttpResponse.json(otherIdentities) }),
    )
    const user = userEvent.setup()
    renderWithProviders(<UserMenu fallback={<span>fallback</span>} />)
    await user.click(screen.getByTestId('user-menu'))
    const first = await screen.findByTestId('user-menu-identity-login')
    expect(first).toHaveValue('flast-mine')
    await user.clear(first)
    await user.type(first, 'typed-for-a')
    await user.keyboard('{Escape}')

    who = 'b'
    await user.click(screen.getByTestId('user-menu'))
    await waitFor(() => expect(screen.getByTestId('user-menu-identity')).toHaveTextContent('other.person'))
    const input = await screen.findByTestId('user-menu-identity-login')
    await waitFor(() => expect(input).toHaveValue('other-gh'))
    await user.click(screen.getByTestId('user-menu-identity-save'))
    await expect.poll(() => puts).toEqual([{ login: 'other-gh', identity: 'other.person' }])
  })

  test('a save the server refuses because the person changed writes nothing, shows the new person and saves for them', async () => {
    let refused = false
    const puts: unknown[] = []
    const other = { ...meUser, login: 'other-gh', identity: 'other.person' }
    server.use(
      auth(none),
      http.get('/api/review-me', () => HttpResponse.json(refused ? other : meUser)),
      http.get('/api/me/identities', () => HttpResponse.json(refused ? otherIdentities : identities)),
      http.put('/api/me/identities', async ({ request }) => {
        puts.push(await request.json())
        if (!refused) {
          refused = true
          return HttpResponse.json({ title: 'The signed-in person changed', code: 'identity_changed' }, { status: 409 })
        }
        return HttpResponse.json(otherIdentities)
      }),
    )
    const user = userEvent.setup()
    renderWithProviders(<UserMenu fallback={<span>fallback</span>} />)
    await user.click(screen.getByTestId('user-menu'))
    const input = await screen.findByTestId('user-menu-identity-login')
    await user.clear(input)
    await user.type(input, 'typed-for-a')
    await user.click(screen.getByTestId('user-menu-identity-save'))

    expect(await screen.findByTestId('user-menu-identity-changed')).toBeInTheDocument()
    await waitFor(() => expect(screen.getByTestId('user-menu-identity-login')).toHaveValue('other-gh'))
    expect(screen.getByTestId('user-menu-identity')).toHaveTextContent('other.person')
    await user.click(screen.getByTestId('user-menu-identity-save'))
    await expect.poll(() => puts).toEqual([
      { login: 'typed-for-a', identity: 'first.last' },
      { login: 'other-gh', identity: 'other.person' },
    ])
  })

  test('a viewer read and an identity read naming different people show loading and no Save', async () => {
    // CARD-2933 review 2: the name shown (viewer) and the identity saved (identities) come from two reads; when they
    // disagree the page must not show A while offering to save for B.
    server.use(
      auth(none),
      http.get('/api/review-me', () => HttpResponse.json(meUser)),
      http.get('/api/me/identities', () => HttpResponse.json(otherIdentities)),
    )
    const user = userEvent.setup()
    renderWithProviders(<UserMenu fallback={<span>fallback</span>} />)
    await user.click(screen.getByTestId('user-menu'))

    expect(await screen.findByTestId('user-menu-identity-loading')).toBeInTheDocument()
    await new Promise((resolve) => setTimeout(resolve, 50))
    expect(screen.queryByTestId('user-menu-identity-save')).toBeNull()
    expect(screen.queryByTestId('user-menu-identity-login')).toBeNull()
    expect(screen.queryByTestId('user-menu-identity')).toBeNull()
  })
})

describe('CARD-2933 the header menu defers its reads', () => {
  beforeEach(() => forceReviewApiMode('http'))
  afterEach(() => forceReviewApiMode(null))

  function counting(status: object) {
    const asked: Record<string, number> = { status: 0, me: 0, identities: 0, people: 0, avatars: 0 }
    server.use(
      http.get('/api/review-auth/status', () => { asked.status++; return HttpResponse.json(status) }),
      http.get('/api/review-me', () => { asked.me++; return HttpResponse.json(meUser) }),
      http.get('/api/me/identities', () => { asked.identities++; return HttpResponse.json(identities) }),
      http.get('/api/people', () => { asked.people++; return HttpResponse.json([]) }),
      http.get('/api/avatars', () => { asked.avatars++; return HttpResponse.json({ icons: [] }) }),
    )
    return asked
  }

  test('without sign-in only the sign-in check runs until the menu opens', async () => {
    const asked = counting(none)
    const user = userEvent.setup()
    renderWithProviders(<UserMenu fallback={<span>fallback</span>} />)
    await waitFor(() => expect(asked.status).toBe(1))
    expect(asked).toEqual({ status: 1, me: 0, identities: 0, people: 0, avatars: 0 })

    await user.click(screen.getByTestId('user-menu'))
    expect(await screen.findByTestId('user-menu-identity')).toHaveTextContent('first.last')
    // Opening asks the sign-in state again and reads the viewer and identities once.
    await waitFor(() => expect(asked.status).toBe(2))
    expect(asked.me).toBe(1)
    expect(asked.identities).toBe(1)
    expect(asked.people + asked.avatars).toBe(0)
  })

  test('a signed-in person reads the avatar data but not the viewer until the menu opens', async () => {
    const asked = counting(github)
    renderWithProviders(<UserMenu fallback={<span>fallback</span>} />)
    expect(await screen.findByLabelText('Signed in as flast')).toBeInTheDocument()
    await waitFor(() => expect(asked.people).toBe(1))
    await waitFor(() => expect(asked.avatars).toBe(1))
    expect(asked.me + asked.identities).toBe(0)
  })

  test('saving another login drops the Needs me count read for the previous viewer', async () => {
    server.use(
      auth(none),
      http.get('/api/review-me', () => HttpResponse.json(meUser)),
      http.get('/api/me/identities', () => HttpResponse.json(identities)),
      http.put('/api/me/identities', () => HttpResponse.json(identities)),
    )
    const user = userEvent.setup()
    const { queryClient } = renderWithProviders(<UserMenu fallback={<span>fallback</span>} />)
    queryClient.setQueryData([...teamHomeKeys.count, 'None:'], { count: 1, ids: ['gate:old'], newest: [] })
    await user.click(screen.getByTestId('user-menu'))
    const input = await screen.findByTestId('user-menu-identity-login')
    await user.clear(input)
    await user.type(input, 'flast-other')
    await user.click(screen.getByTestId('user-menu-identity-save'))
    await waitFor(() => expect(queryClient.getQueryData([...teamHomeKeys.count, 'None:'])).toBeUndefined())
  })
})
