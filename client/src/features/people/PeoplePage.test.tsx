import { screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { http, HttpResponse } from 'msw'
import { describe, expect, it } from 'vitest'
import type { AvatarConfigDto, AvatarUploadDto, PersonDto } from '../../api/people'
import { server } from '../../test/mocks/server'
import { renderWithProviders } from '../../test/utils'
import { PeoplePage } from './PeoplePage'

const people: PersonDto[] = [
  { login: 'gina', displayName: 'Gina Lee', isOperator: false, identitySource: 'github', lastSeenAt: null, shortAlias: 'GL', avatarIcon: 'cat',
    avatar: { kind: 'icon', icon: 'cat', url: null, source: 'auto' } },
  { login: 'hal', displayName: null, isOperator: true, identitySource: 'github', lastSeenAt: null, shortAlias: 'HA', avatarIcon: null,
    avatar: { kind: 'upload', icon: null, url: '/api/people/hal/avatar?v=1', source: 'upload' } },
]

const config: AvatarConfigDto = {
  style: 'IconWithAlias', uploadsNeedApproval: true, maxUploadBytes: 262144, maxUploadPixels: 512, serviceAccountIcon: 'robot',
  icons: [
    { key: 'robot', name: 'Robot', tags: [] },
    { key: 'cat', name: 'Cat', tags: [] },
    { key: 'teapot', name: 'Teapot', tags: [] },
  ],
  reserved: [{ key: 'robot', note: 'service accounts', reservedBy: 'admin', reservedAt: '2026-12-16T00:00:00Z' }],
}

const uploads: AvatarUploadDto[] = [
  { login: 'gina', status: 'Pending', size: 20480, uploadedBy: 'gina', uploadedAt: '2026-12-16T00:00:00Z', url: '/api/people/gina/avatar?v=2&pending=true' },
]

function serve() {
  const calls: string[] = []
  server.use(
    http.get('/api/people', () => HttpResponse.json(people)),
    http.get('/api/avatars', () => HttpResponse.json(config)),
    http.get('/api/avatars/uploads', () => HttpResponse.json(uploads)),
    http.post('/api/people/:login/avatar/:action', ({ params }) => {
      calls.push(`${String(params.action)} ${String(params.login)}`)
      return HttpResponse.json({ login: params.login })
    }),
    http.put('/api/avatars/icons/:key/reservation', async ({ params, request }) => {
      calls.push(`reserve ${String(params.key)} ${JSON.stringify(await request.json())}`)
      return HttpResponse.json({ key: params.key, note: null, reservedBy: 'admin', reservedAt: '2026-12-16T00:00:00Z' })
    }),
    http.delete('/api/avatars/icons/:key/reservation', ({ params }) => {
      calls.push(`release ${String(params.key)}`)
      return new HttpResponse(null, { status: 204 })
    }),
  )
  return calls
}

describe('GH290 people page', () => {
  it('GH290_an_operator_moderates_pictures_reserves_icons_and_resets_avatars', async () => {
    const calls = serve()
    renderWithProviders(<PeoplePage />)
    const table = await screen.findByTestId('people-table')
    const gina = await within(table).findByRole('link', { name: 'Gina Lee (@gina)' })
    expect(gina.querySelector('img')).toHaveAttribute('src', '/avatars/icons/cat.svg')
    // IconWithAlias: the alias rides on the icon as a badge.
    expect(within(gina).getByTestId('user-avatar-badge')).toHaveTextContent('GL')
    expect(within(table).getByRole('link', { name: '@hal' }).querySelector('img')).toHaveAttribute('src', '/api/people/hal/avatar?v=1')
    expect(table.querySelector('[data-login="gina"]')).toHaveTextContent('assigned')
    expect(table.querySelector('[data-login="hal"]')).toHaveTextContent('picture')

    const pending = screen.getByTestId('people-pending-uploads')
    expect(await within(pending).findByRole('img', { name: 'Picture uploaded for @gina' })).toBeInTheDocument()
    await userEvent.click(within(pending).getByRole('button', { name: 'Approve the picture of gina' }))
    await userEvent.click(within(table).getByRole('button', { name: 'Reset the avatar of hal' }))

    const reserved = screen.getByTestId('people-reserved-icons')
    expect(within(reserved).getByText('service accounts')).toBeInTheDocument()
    await userEvent.click(within(reserved).getByRole('button', { name: 'Release the icon robot' }))
    await userEvent.click(within(reserved).getByRole('textbox', { name: 'Icon' }))
    await userEvent.click(await screen.findByRole('option', { name: 'Teapot (teapot)' }))
    await userEvent.type(within(reserved).getByRole('textbox', { name: 'Note' }), 'tea bot')
    await userEvent.click(within(reserved).getByTestId('people-reserve'))
    await waitFor(() =>
      expect(calls).toEqual(['approve gina', 'reset hal', 'release robot', 'reserve teapot {"note":"tea bot"}']))
  })

  it('GH290_someone_who_is_not_an_operator_sees_the_directory_only', async () => {
    serve()
    server.use(http.get('/api/me', () => HttpResponse.json({ login: 'gina', displayName: 'Gina Lee', isOperator: false, teams: [], isBootstrapAdmin: false })))
    renderWithProviders(<PeoplePage />)
    expect(await screen.findByRole('link', { name: 'Gina Lee (@gina)' })).toBeInTheDocument()
    expect(screen.queryByTestId('people-pending-uploads')).toBeNull()
    expect(screen.queryByTestId('people-reserved-icons')).toBeNull()
    expect(screen.queryByRole('button', { name: /Reset the avatar/ })).toBeNull()
  })
})
