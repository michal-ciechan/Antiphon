import { HttpResponse, http } from 'msw'
import { Route, Routes } from 'react-router'
import { describe, expect, it } from 'vitest'
import type { PersonProfileDto } from '../../api/people'
import { server } from '../../test/mocks/server'
import { renderWithProviders, screen, userEvent, waitFor } from '../../test/utils'
import { PersonPage } from './PersonPage'

const base: PersonProfileDto = {
  login: 'first-last', displayName: 'First Last', shortAlias: null, email: null, isOperator: false, isAdmin: false, isService: false,
  identitySource: 'proxy header', createdAt: '2026-12-01T00:00:00Z', lastSeenAt: null, teams: ['payments-core'], canEdit: true,
}

function renderAt(login: string) {
  window.history.pushState({}, '', `/people/${login}`)
  return renderWithProviders(
    <Routes>
      <Route path="/people/:login" element={<PersonPage />} />
    </Routes>,
  )
}

/** GitHub #289 (CARD-2517): `/people/<login>`, the profile page every avatar links to. */
describe('PersonPage', () => {
  it('shows the person and lets them set their alias and display name', async () => {
    let sent: unknown = null
    let current = base
    server.use(
      http.get('/api/people/first-last', () => HttpResponse.json(current)),
      http.put('/api/people/first-last/profile', async ({ request }) => {
        sent = await request.json()
        current = { ...base, displayName: 'Fi Last', shortAlias: 'FIL' }
        return HttpResponse.json(current)
      }),
    )
    const user = userEvent.setup()
    renderAt('first-last')

    expect(await screen.findByRole('heading', { name: 'First Last' })).toBeInTheDocument()
    expect(screen.getByText('payments-core')).toBeInTheDocument()
    expect(screen.getByRole('link', { name: 'Their pull requests' })).toHaveAttribute('href', '/reviews?q=author%3Afirst-last')
    expect(screen.getByText(/Blank uses initials \(FL\)/)).toBeInTheDocument()

    const name = screen.getByLabelText('Display name')
    await user.clear(name)
    await user.type(name, ' Fi Last ')
    await user.type(screen.getByLabelText('Short alias'), 'fil')
    await user.click(screen.getByRole('button', { name: 'Save' }))

    await waitFor(() => expect(sent).toEqual({ displayName: 'Fi Last', shortAlias: 'fil' }))
    expect(await screen.findByRole('heading', { name: 'Fi Last' })).toBeInTheDocument()
  })

  it('shows a field error the server returns for the alias', async () => {
    server.use(
      http.get('/api/people/first-last', () => HttpResponse.json(base)),
      http.put('/api/people/first-last/profile', () =>
        HttpResponse.json({ status: 422, title: 'One or more validation errors occurred.', errors: { ShortAlias: ['A short alias is letters and digits only.'] } }, { status: 422 })),
    )
    const user = userEvent.setup()
    renderAt('first-last')
    await user.type(await screen.findByLabelText('Short alias'), 'a-b')
    await user.click(screen.getByRole('button', { name: 'Save' }))
    expect(await screen.findByText('A short alias is letters and digits only.')).toBeInTheDocument()
  })

  it('has no editor for someone else', async () => {
    server.use(http.get('/api/people/other', () => HttpResponse.json({ ...base, login: 'other', displayName: null, canEdit: false })))
    renderAt('other')
    expect(await screen.findByRole('heading', { name: '@other' })).toBeInTheDocument()
    expect(screen.queryByTestId('person-profile-editor')).toBeNull()
  })

  it('says so when nobody has the login', async () => {
    renderAt('nobody')
    expect(await screen.findByText('No such person')).toBeInTheDocument()
  })
})
