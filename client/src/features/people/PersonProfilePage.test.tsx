import { screen, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { http, HttpResponse } from 'msw'
import { Route, Routes } from 'react-router'
import { afterEach, describe, expect, it } from 'vitest'
import type { AvatarConfigDto, PersonProfileDto, PersonProfileUpdate } from '../../api/people'
import { server } from '../../test/mocks/server'
import { renderWithProviders } from '../../test/utils'
import { PersonProfilePage } from './PersonProfilePage'
import { fmtCost } from '../review/reviewFormat'
import { aliasError } from './profileForm'

const gate = (n: number, assigneeLogin: string | null) => ({
  runId: `r${n}`, gateId: `g${n}`, kind: 'HumanReview', repo: 'acme/widgets', prNumber: n, title: `Change ${n}`, url: null, assigneeLogin,
  teamKey: 'acme/payments', ageWorkingMinutes: 300, slaWorkingMinutes: 480, slaState: 'Ok',
})

const base: PersonProfileDto = {
  login: 'gina', displayName: 'Gina Lee', shortAlias: 'GL', chosenAlias: null, avatarIcon: null, known: true, isOperator: false,
  email: null, teams: ['acme/payments'], identitySource: 'github', lastSeenAt: null, timeZone: null,
  identities: [{ kind: 'code-host', provider: 'github', handle: '@gina', url: 'https://github.com/gina' }],
  reviewing: [gate(7, 'gina')], prsWaiting: [gate(8, 'hal')], canEdit: true,
}

const avatars: AvatarConfigDto = {
  style: 'Icon', uploadsNeedApproval: true, maxUploadBytes: 262144, maxUploadPixels: 512, serviceAccountIcon: 'robot',
  icons: [
    { key: 'robot', name: 'Robot', tags: ['bot'] },
    { key: 'cat', name: 'Cat', tags: ['animal'] },
    { key: 'owl', name: 'Owl', tags: ['animal', 'bird'] },
    { key: 'teapot', name: 'Teapot', tags: ['drink'] },
  ],
  reserved: [{ key: 'owl', note: 'for the night bot', reservedBy: 'admin', reservedAt: '2026-12-16T00:00:00Z' }],
}

function serve(profile: PersonProfileDto, saved: PersonProfileUpdate[] = []) {
  server.use(
    http.get('/api/people/gina', () => HttpResponse.json(profile)),
    http.put('/api/people/gina/profile', async ({ request }) => {
      const body = (await request.json()) as PersonProfileUpdate
      saved.push(body)
      return HttpResponse.json({ ...profile, displayName: body.displayName, chosenAlias: body.shortAlias, shortAlias: body.shortAlias ?? 'GL', avatarIcon: body.avatarIcon })
    }),
    http.get('/api/review-runs', () => HttpResponse.json({ items: [], total: 0 })),
    http.get('/api/avatars', () => HttpResponse.json(avatars)),
    http.get('/api/review-costs/authors', () =>
      HttpResponse.json({
        by: 'authors', since: '', until: '', teamBy: 'author', rapidMinutes: 10, bots: true, team: null, repo: null, truncated: false,
        total: null, rows: [{ key: 'gina', pullRequests: 4, rounds: 9, roundsPerPrMedian: 2, costUsd: 12.5, costPerPr: 3.125, findingsRaised: 6, findingsFixed: 5 }],
      })),
  )
  return saved
}

function renderPage() {
  window.history.pushState({}, '', '/people/gina')
  return renderWithProviders(
    <Routes>
      <Route path="/people/:login" element={<PersonProfilePage />} />
    </Routes>,
  )
}

afterEach(() => window.history.pushState({}, '', '/'))

describe('GH289 profile page', () => {
  it('GH289_the_profile_shows_identity_teams_queues_and_review_costs', async () => {
    serve(base)
    renderPage()
    expect(await screen.findByRole('heading', { name: 'Gina Lee' })).toBeInTheDocument()
    expect(screen.getByTestId('person-teams')).toHaveTextContent('acme/payments')
    expect(within(screen.getByTestId('person-identities')).getByRole('link', { name: 'github @gina' })).toHaveAttribute('href', 'https://github.com/gina')
    expect(screen.getByRole('heading', { name: 'Waiting on them (1)' }).closest('[id]')).toHaveAttribute('id', 'queue')
    expect(screen.getByTestId('person-gates-queue')).toHaveTextContent('Change 7')
    expect(within(screen.getByTestId('person-gates-prs')).getByRole('link', { name: '@hal' })).toBeInTheDocument()
    const stats = screen.getByTestId('person-review-stats')
    expect(await within(stats).findByText('6 raised, 5 fixed')).toBeInTheDocument()
    expect(stats).toHaveTextContent(`Cost${fmtCost(12.5)}`)
  })

  it('GH289_the_person_sets_their_alias_name_and_icon', async () => {
    const saved = serve(base)
    renderPage()
    const editor = await screen.findByTestId('person-profile-editor')
    const alias = within(editor).getByLabelText(/Short alias/)
    await userEvent.type(alias, 'GINA')
    expect(within(editor).getByText('At most 3 characters')).toBeInTheDocument()
    expect(within(editor).getByTestId('person-profile-save')).toBeDisabled()
    await userEvent.clear(alias)
    await userEvent.type(alias, 'gl')
    // GitHub #290: the icon comes from the shipped set, found by search.
    await userEvent.click(within(editor).getByRole('radio', { name: 'Icon' }))
    await userEvent.type(await within(editor).findByTestId('person-icon-search'), 'animal')
    expect(within(editor).queryByRole('button', { name: 'Icon Teapot' })).toBeNull()
    await userEvent.click(within(editor).getByRole('button', { name: 'Icon Cat' }))
    const name = within(editor).getByLabelText(/Display name/)
    await userEvent.clear(name)
    await userEvent.type(name, 'Gina L.')
    await userEvent.click(within(editor).getByTestId('person-profile-save'))
    expect(await within(editor).findByText('Saved')).toBeInTheDocument()
    expect(saved).toEqual([{ displayName: 'Gina L.', shortAlias: 'gl', avatarIcon: 'cat', avatarKind: 'icon' }])
  })

  it('GH290_a_reserved_icon_is_locked_for_the_person_and_a_new_picture_waits_for_approval', async () => {
    serve({ ...base, pendingUploadUrl: '/api/people/gina/avatar?v=abc&pending=true', avatar: { kind: 'icon', icon: 'cat', url: null, source: 'auto' }, avatarIcon: 'cat' })
    server.use(http.get('/api/me', () => HttpResponse.json({ login: 'gina', displayName: 'Gina Lee', isOperator: false, teams: [], isBootstrapAdmin: false })))
    renderPage()
    const pending = await screen.findByTestId('person-pending-picture')
    expect(within(pending).getByRole('img', { name: 'Picture uploaded for @gina' })).toHaveAttribute('src', '/api/people/gina/avatar?v=abc&pending=true')
    expect(within(pending).queryByRole('button', { name: 'Approve' })).toBeNull()
    const editor = screen.getByTestId('person-profile-editor')
    expect(within(editor).getByRole('radio', { name: 'Icon' })).toBeChecked()
    expect(await within(editor).findByRole('button', { name: 'Icon Owl' })).toBeDisabled()
    expect(within(editor).getByRole('button', { name: 'Icon Cat' })).toHaveAttribute('aria-pressed', 'true')
    expect(within(editor).queryByTestId('person-avatar-reset')).toBeNull()
    await userEvent.click(within(editor).getByRole('radio', { name: 'Picture' }))
    expect(within(editor).getByText('An operator approves a new picture before others see it.')).toBeInTheDocument()
    // No approved picture yet: nothing to keep showing.
    expect(within(editor).getByTestId('person-profile-save')).toBeDisabled()
  })

  it('GH290_an_operator_approves_the_waiting_picture_and_resets_the_avatar', async () => {
    serve({ ...base, pendingUploadUrl: '/api/people/gina/avatar?v=abc&pending=true' })
    const calls: string[] = []
    server.use(
      http.post('/api/people/gina/avatar/:action', ({ params }) => {
        calls.push(String(params.action))
        return HttpResponse.json({ ...base, avatar: { kind: 'upload', icon: null, url: '/api/people/gina/avatar?v=abc', source: 'upload' } })
      }),
    )
    renderPage()
    const pending = await screen.findByTestId('person-pending-picture')
    await userEvent.click(within(pending).getByRole('button', { name: 'Approve' }))
    await userEvent.click(await screen.findByTestId('person-avatar-reset'))
    await screen.findByTestId('person-profile-editor')
    expect(calls).toEqual(['approve', 'reset'])
  })

  it('GH289_someone_else_sees_no_editor', async () => {
    serve({ ...base, canEdit: false })
    renderPage()
    expect(await screen.findByRole('heading', { name: 'Gina Lee' })).toBeInTheDocument()
    expect(screen.queryByTestId('person-profile-editor')).toBeNull()
  })

  it('GH289_alias_rules_match_the_server', () => {
    expect(aliasError('')).toBeNull()
    expect(aliasError('JPL')).toBeNull()
    expect(aliasError('🤖')).toBeNull()
    expect(aliasError('ABCD')).toBe('At most 3 characters')
    expect(aliasError('A B')).toBe('No spaces')
  })
})
