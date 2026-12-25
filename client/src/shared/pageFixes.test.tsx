import { HttpResponse, http } from 'msw'
import { Route, Routes } from 'react-router'
import { afterEach, describe, expect, it, vi } from 'vitest'
import type { StoredCredentialDto } from '../api/credentials'
import { BOARD_ID } from '../features/agents/agentsSeed'
import { SessionTranscriptPanel } from '../features/agents/SessionTranscriptPanel'
import { COLUMNS, IMPORTED } from '../features/board/cardSeed'
import { MoveMenu } from '../features/board/MoveMenu'
import { ChannelsPage } from '../features/channels/ChannelsPage'
import { CredentialsPage } from '../features/credentials/CredentialsPage'
import { BlockedQuestionCard } from '../features/delegations/BlockedQuestionCard'
import { BLOCKED_DETAIL } from '../features/delegations/taskSeed'
import { triggerSettingText } from '../features/review/triggers/useTriggerPolicy'
import { NotFoundPage } from './NotFoundPage'
import { PhoneTable } from './PhoneTable'
import { server } from '../test/mocks/server'
import { renderWithProviders, screen, userEvent, waitFor } from '../test/utils'

const ME = { login: 'asmith', displayName: 'Alice Smith', isOperator: true, avatar: null }
const refusal = (detail: string) => HttpResponse.json({ title: 'Conflict', detail }, { status: 409 })
const people = [http.get('/api/me', () => HttpResponse.json(ME)), http.get('/api/people', () => HttpResponse.json([]))]

const { matchMedia } = window
afterEach(() => { window.matchMedia = matchMedia })

describe('a blocked question whose button is refused', () => {
  const outOfMoney = { ...BLOCKED_DETAIL, blocked: { ...BLOCKED_DETAIL.blocked!, kind: 'CostCeiling' as const, canAnswer: false } }
  const sessionGone = { ...BLOCKED_DETAIL, blocked: { ...BLOCKED_DETAIL.blocked!, canAnswer: false } }

  it.each([['Cancel', outOfMoney], ['Escalate', outOfMoney], ['Retry', sessionGone]])('says why %s did not happen', async (name, detail) => {
    server.use(...people, http.post('/api/agent-tasks/:id/:action', () => refusal('Still saving its last commit.')))
    renderWithProviders(<BlockedQuestionCard detail={detail} variant="full" />)
    await userEvent.click(screen.getByRole('button', { name: new RegExp(`^${name}`) }))
    expect(await screen.findByText(/was not .*Still saving its last commit\./)).toBeInTheDocument()
  })
})

describe('a refused move', () => {
  it('keeps the window and the typed reason when the server refuses, and sends the same text again', async () => {
    const reasons: unknown[] = []
    server.use(...people, http.patch('/api/cards/:id', async ({ request }) => {
      reasons.push(((await request.json()) as { reason: string }).reason)
      return reasons.length === 1 ? refusal('Changed by somebody else.') : HttpResponse.json({ card: IMPORTED, spawnedSessionId: null })
    }), http.get('/api/cards/:id', () => HttpResponse.json(IMPORTED)))
    renderWithProviders(<MoveMenu boardId={BOARD_ID} card={IMPORTED} columns={COLUMNS} />)
    await userEvent.click(screen.getByRole('button', { name: /Actions for/ }))
    await userEvent.click(await screen.findByTestId('move-to-Review'))
    await userEvent.type(await screen.findByRole('textbox', { name: /Reason/ }), 'Ready to read')
    await userEvent.click(screen.getByRole('button', { name: 'Move' }))
    expect(await screen.findByText(/Changed by somebody else\./)).toBeInTheDocument()
    expect(screen.getByRole('textbox', { name: /Reason/ })).toHaveValue('Ready to read')
    await userEvent.click(screen.getByRole('button', { name: 'Move' }))
    await waitFor(() => expect(screen.queryByRole('textbox', { name: /Reason/ })).not.toBeInTheDocument())
    expect(reasons).toEqual(['Ready to read', 'Ready to read'])
  })
})

describe('who a card change is recorded under', () => {
  it('sends a reorder under the signed-in person', async () => {
    let sent: unknown
    const me = vi.fn(() => HttpResponse.json(ME))
    server.use(http.get('/api/me', me), http.patch('/api/cards/:id/position', async ({ request }) => {
      sent = await request.json()
      return HttpResponse.json(IMPORTED)
    }))
    renderWithProviders(<MoveMenu boardId={BOARD_ID} card={IMPORTED} columns={COLUMNS} />)
    await waitFor(() => expect(me).toHaveBeenCalled())
    await userEvent.click(screen.getByRole('button', { name: /Actions for/ }))
    await userEvent.click(await screen.findByTestId('move-to-top'))
    await waitFor(() => expect(sent).toMatchObject({ editedBy: ME.login }))
  })
})

describe('revoking a key', () => {
  it('sends nothing until the named key is confirmed', async () => {
    const key = {
      id: 'k1', profile: 'cred:k1', name: 'nightly evals', ownerKind: 'user', owner: 'asmith', provider: 'anthropic', allowedRepos: [],
      allowedProviders: [], allowedBaseUrls: [], fingerprint: '...last sha256:example', status: 'active', createdAt: '2026-12-01T10:00:00Z',
      executions: 3, spentUsd: 1, windowSpentUsd: 1, spendCapUsd: null, canManage: true, canRevoke: true,
    } as unknown as StoredCredentialDto
    const revoked = vi.fn(() => HttpResponse.json({ ...key, status: 'revoked' }))
    server.use(...people, http.get('/api/credentials', () => HttpResponse.json([key])), http.delete('/api/credentials/:id', revoked))
    renderWithProviders(<CredentialsPage />)
    await userEvent.click(await screen.findByTestId('credential-revoke-k1'))
    const confirm = await screen.findByRole('button', { name: 'Revoke “nightly evals”' })
    expect(revoked).not.toHaveBeenCalled()
    await userEvent.click(confirm)
    await waitFor(() => expect(revoked).toHaveBeenCalledTimes(1))
  })
})

describe('links and unknown addresses', () => {
  it('links a session that cannot be read to its agent’s incidents', () => {
    server.use(...people)
    renderWithProviders(<SessionTranscriptPanel sessionId="s1" initialEntries={[]} liveStatus="Running" transcriptBinding="unbound" agentId="a1" />)
    expect(screen.getByRole('link', { name: 'See incidents.' })).toHaveAttribute('href', '/agents?agent=a1&incidents=1')
  })

  it('names the address it does not have', () => {
    renderWithProviders(<Routes><Route path="*" element={<NotFoundPage />} /></Routes>)
    expect(screen.getByRole('heading', { name: 'There is no page at this address' })).toBeInTheDocument()
    expect(screen.getByRole('link', { name: 'Agents' })).toHaveAttribute('href', '/agents')
  })
})

describe('channels that could not load', () => {
  it('says the load failed instead of saying there are none', async () => {
    server.use(http.get('/api/agents', () => HttpResponse.json([])), http.get('/api/channels', () => refusal('The database is busy.')))
    renderWithProviders(<ChannelsPage />)
    expect(await screen.findByText('Could not load the channels', undefined, { timeout: 5000 })).toBeInTheDocument()
    expect(screen.queryByText(/No channels yet/)).not.toBeInTheDocument()
  })
})

describe('a trigger rule’s history', () => {
  it('writes who is told and which repositories', () => {
    const settings = { notify: { channel: 'slack:C1', users: ['asmith'] }, selector: { topic: 'payments' }, notifyAtPercent: [75] }
    expect(triggerSettingText('notify', settings)).toBe('slack:C1, @asmith')
    expect(triggerSettingText('selector', settings)).toBe('topic payments')
    expect(triggerSettingText('notifyAtPercent', settings)).toBe('75%')
    expect(triggerSettingText('notify', { notify: {} } as typeof settings)).toBe('Nobody')
  })
})

describe('a wide table on a phone', () => {
  const table = <PhoneTable phone={{ rows: ['line'] }}><tbody><tr><td>row</td></tr></tbody></PhoneTable>
  const phone = () => { window.matchMedia = (query) => ({ ...matchMedia(query), matches: true }) }

  it('folds rows on a phone', () => {
    phone()
    renderWithProviders(table)
    expect(screen.getByRole('table')).toHaveAttribute('data-phone-rows')
  })

  it('is the plain table on a wide screen', () => {
    renderWithProviders(table)
    expect(screen.getByRole('table')).not.toHaveAttribute('data-phone-rows')
  })
})
