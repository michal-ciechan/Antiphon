import { HttpResponse, http } from 'msw'
import { describe, expect, it } from 'vitest'
import type { StoredCredentialDto } from '../../api/credentials'
import { server } from '../../test/mocks/server'
import { renderWithProviders, screen, userEvent, waitFor, within } from '../../test/utils'
import { CredentialsPage } from './CredentialsPage'

/** GitHub #159: the Credentials page lists metadata only, adds write-only values, tests, rotates and revokes. */

const FAKE_VALUE = 'fake-ui-llm-key-0159'

function credential(overrides: Partial<StoredCredentialDto> = {}): StoredCredentialDto {
  return {
    id: '11111111-1111-1111-1111-111111111111',
    profile: 'cred:11111111111111111111111111111111',
    name: 'alice-anthropic',
    ownerKind: 'user',
    owner: 'alice',
    provider: 'anthropic',
    baseUrl: null,
    allowedRepos: ['acme/*'],
    allowedProviders: [],
    allowedBaseUrls: [],
    expiresAt: null,
    spendCapUsd: 20,
    spendCapDays: 30,
    ownerRunsOnly: true,
    fingerprint: '...0159 sha256:0123abcd',
    last4: '0159',
    sha256Prefix: '0123abcd',
    keyWrapper: 'data-protection',
    status: 'active',
    createdAt: '2026-12-06T12:00:00Z',
    createdBy: 'alice',
    lastRotatedAt: null,
    lastUsedAt: '2026-12-06T13:00:00Z',
    lastTestedAt: null,
    revokedAt: null,
    revokedBy: null,
    spentUsd: 1.25,
    windowSpentUsd: 1.25,
    executions: 3,
    canManage: true,
    canRevoke: true,
    ...overrides,
  }
}

describe('Credentials page', () => {
  it('lists each credential with its profile, fingerprint, scope and spend, never a value', async () => {
    server.use(http.get('/api/credentials', () => HttpResponse.json([credential()])))
    renderWithProviders(<CredentialsPage />)

    const row = await screen.findByTestId('credential-11111111-1111-1111-1111-111111111111')
    expect(within(row).getByText('alice-anthropic')).toBeInTheDocument()
    expect(within(row).getByText('cred:11111111111111111111111111111111')).toBeInTheDocument()
    expect(within(row).getByText('...0159 sha256:0123abcd')).toBeInTheDocument()
    expect(within(row).getByText(/repos acme\/\*/)).toBeInTheDocument()
    expect(within(row).getByText(/only runs alice starts/)).toBeInTheDocument()
    expect(within(row).getByText('$1.25')).toBeInTheDocument()
    expect(within(row).getByText('active')).toBeInTheDocument()
  })

  it('adds a credential with a write-only value and clears the form', async () => {
    let posted: Record<string, unknown> | null = null
    const rows: StoredCredentialDto[] = []
    server.use(
      http.get('/api/credentials', () => HttpResponse.json(rows)),
      http.post('/api/credentials', async ({ request }) => {
        posted = (await request.json()) as Record<string, unknown>
        rows.push(credential({ name: 'new-key' }))
        return HttpResponse.json(rows[0], { status: 201 })
      }),
    )
    renderWithProviders(<CredentialsPage />)
    await screen.findByText('No credentials yet. Add one below.')

    const user = userEvent.setup()
    await user.type(screen.getByLabelText('Name'), 'new-key')
    const value = screen.getByLabelText('Value', { exact: false })
    await user.type(value, FAKE_VALUE)
    await user.click(screen.getByTestId('credential-create'))

    await waitFor(() => expect(posted).not.toBeNull())
    expect(posted).toMatchObject({ name: 'new-key', value: FAKE_VALUE, allowedRepos: [], ownerRunsOnly: false })
    await screen.findByText('new-key')
    await waitFor(() => expect((screen.getByLabelText('Value', { exact: false }) as HTMLInputElement).value).toBe(''))
    expect(document.body.textContent).not.toContain(FAKE_VALUE)
  })

  it('tests, then revokes a credential', async () => {
    let revoked = false
    server.use(
      http.get('/api/credentials', () => HttpResponse.json([credential(revoked ? { status: 'revoked', canManage: false, canRevoke: false } : {})])),
      http.post('/api/credentials/:id/test', () =>
        HttpResponse.json({ ok: true, provider: 'litellm-chat', model: 'luna', latencyMs: 42, failureKind: null, statusCode: null, message: 'The provider answered.', remainingThisHour: 5 }),
      ),
      http.delete('/api/credentials/:id', () => {
        revoked = true
        return HttpResponse.json(credential({ status: 'revoked' }))
      }),
    )
    renderWithProviders(<CredentialsPage />)
    const user = userEvent.setup()

    await user.click(await screen.findByTestId('credential-test-11111111-1111-1111-1111-111111111111'))
    const result = await screen.findByTestId('credential-test-result')
    expect(within(result).getByText('“alice-anthropic” works')).toBeInTheDocument()
    expect(within(result).getByText(/5 test call\(s\) left this hour/)).toBeInTheDocument()

    await user.click(screen.getByTestId('credential-revoke-11111111-1111-1111-1111-111111111111'))
    await user.click(await screen.findByRole('button', { name: 'Revoke “alice-anthropic”' }))
    await waitFor(() => expect(screen.getByText('revoked')).toBeInTheDocument())
    expect(screen.queryByTestId('credential-revoke-11111111-1111-1111-1111-111111111111')).not.toBeInTheDocument()
  })
})
