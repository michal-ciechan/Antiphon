import { HttpResponse, http } from 'msw'
import { afterEach, beforeEach, describe, expect, test } from 'vitest'
import { server } from '../test/mocks/server'
import { renderWithProviders, screen, userEvent } from '../test/utils'
import { forceReviewApiMode } from '../features/review/reviewApi'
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
    await expect.poll(() => puts).toEqual([{ login: 'flast-other' }])
  })
})
