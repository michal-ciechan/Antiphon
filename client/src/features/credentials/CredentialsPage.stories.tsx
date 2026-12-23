import type { Meta, StoryObj } from '@storybook/react'
import { QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter } from 'react-router'
import { userEvent, within } from 'storybook/test'
import type { StoredCredentialDto, StoredCredentialEventDto, StoredCredentialTestDto } from '../../api/credentials'
import { PEOPLE_ROUTES, storyClient } from '../../shared/chromeSeed'
import { status, stubApi, type StubRoutes } from '../../stories/support/stubApi'
import { CredentialsPage } from './CredentialsPage'

/** LLM credentials (user menu, `/credentials`). Fingerprints here are words, so nothing looks like a real key. */
const meta: Meta<typeof CredentialsPage> = {
  title: 'Pages/LLM credentials',
  component: CredentialsPage,
  parameters: { layout: 'fullscreen' },
  decorators: [
    (Story) => (
      <QueryClientProvider client={storyClient()}>
        <MemoryRouter>
          <Story />
        </MemoryRouter>
      </QueryClientProvider>
    ),
  ],
}
export default meta

type Story = StoryObj<typeof CredentialsPage>

const credential = (id: string, name: string, extra: Partial<StoredCredentialDto>): StoredCredentialDto => ({
  id, profile: `cred:${id}`, name, ownerKind: 'user', owner: 'asmith', provider: 'anthropic', baseUrl: null, allowedRepos: [],
  allowedProviders: [], allowedBaseUrls: [],
  expiresAt: null, spendCapUsd: null, spendCapDays: null, ownerRunsOnly: false, fingerprint: '...last sha256:example', last4: 'last',
  sha256Prefix: 'example',
  keyWrapper: 'data-protection', status: 'active', createdAt: '2026-11-02T09:00:00Z', createdBy: 'asmith', lastRotatedAt: null,
  lastUsedAt: '2026-12-21T14:40:00Z',
  lastTestedAt: null, revokedAt: null, revokedBy: null, spentUsd: 12.4, windowSpentUsd: null, executions: 96, canManage: true,
  canRevoke: true, ...extra,
})

const CREDENTIALS: StoredCredentialDto[] = [
  credential('alice', 'alice evals', { spendCapUsd: 50, spendCapDays: 30, windowSpentUsd: 41.8, spentUsd: 133.2, ownerRunsOnly: true,
    allowedRepos: ['lumen/payments-api'] }),
  credential('payments', 'payments-core reviews', {
    ownerKind: 'team', owner: 'payments-core', createdBy: 'hmartin', spentUsd: 1284.06, executions: 5120,
    allowedRepos: ['lumen/payments-*', 'lumen/ledger'], canManage: false, canRevoke: false,
  }),
  credential('openai', 'comparison runs', { provider: 'openai', status: 'expired', expiresAt: '2026-12-15T23:59:59Z',
    baseUrl: 'https://models.lumen.example/v1', lastUsedAt: '2026-12-15T18:00:00Z' }),
  credential('old', 'old laptop', { status: 'revoked', revokedAt: '2026-11-20T10:00:00Z', revokedBy: 'asmith', spentUsd: 3.1,
    executions: 12, canManage: false, canRevoke: false }),
]

const event = (n: number, action: string, detail: string | null, runId: string | null = null): StoredCredentialEventDto => ({
  id: `e${n}`, action, actor: 'asmith', runId, detail, createdAt: `2026-12-${String(21 - n).padStart(2, '0')}T10:00:00Z`,
})
const EVENTS = [event(0, 'used', 'review of lumen/payments-api#612', 'run-612'), event(1, 'tested', 'ok in 640 ms'),
  event(5, 'rotated', null), event(19, 'created', null)]

const FAILED_TEST: StoredCredentialTestDto = {
  ok: false, provider: 'anthropic', model: null, latencyMs: 210, failureKind: 'auth', statusCode: 401,
  message: 'The provider refused this credential (401).', remainingThisHour: 9,
}

const credentials = (answer: StubRoutes[string], more: StubRoutes = {}) => () => stubApi({ ...PEOPLE_ROUTES, 'GET /api/credentials': answer,
  'GET /api/credentials/:id/events': EVENTS, ...more })

/** Your own near its spend cap, a team's you cannot change, one that ran out and one revoked. */
export const Credentials: Story = { beforeEach: credentials(CREDENTIALS) }

/** The first visit: the form to add one. */
export const Empty: Story = { beforeEach: credentials([]) }

export const LoadFailed: Story = { beforeEach: credentials(status(500, { title: 'Server error' })) }

/** Test made one small call and the provider refused it. */
export const TestFailed: Story = {
  beforeEach: credentials(CREDENTIALS.slice(0, 2), { 'POST /api/credentials/:id/test': FAILED_TEST }),
  play: async ({ canvasElement }) => {
    const row = await within(canvasElement).findByTestId('credential-alice')
    await userEvent.click(within(row).getByRole('button', { name: /Test/ }))
    await within(canvasElement).findByText(/The provider refused/)
  },
}

/** Who used it, and for which run. */
export const History: Story = {
  beforeEach: credentials(CREDENTIALS),
  play: async ({ canvasElement }) => {
    const row = await within(canvasElement).findByTestId('credential-alice')
    await userEvent.click(within(row).getByRole('button', { name: /History/ }))
    await within(document.body).findByText(/ok in 640 ms/)
  },
}

export const OnPhone: Story = { globals: { viewport: { value: 'iphone12' } }, beforeEach: credentials(CREDENTIALS) }

/** Revoke was pressed once on a key that is in use. */
export const RevokePressed: Story = {
  beforeEach: () => {
    let list = CREDENTIALS
    return credentials(CREDENTIALS, {
      'GET /api/credentials': () => list,
      'DELETE /api/credentials/:id': ({ params }) => {
        list = list.map((c) => (c.id === params.id ? { ...c, status: 'revoked', canManage: false, canRevoke: false } : c))
        return undefined
      },
    })()
  },
  play: async ({ canvasElement }) => {
    await userEvent.click(await within(canvasElement).findByTestId('credential-revoke-alice'))
  },
}
