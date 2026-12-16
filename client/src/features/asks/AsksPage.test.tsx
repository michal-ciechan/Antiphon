import { HttpResponse, http } from 'msw'
import { describe, expect, it } from 'vitest'
import { renderWithProviders, screen, userEvent, waitFor } from '../../test/utils'
import { server } from '../../test/mocks/server'
import { AsksPage } from './AsksPage'
import type { AskDto } from '../../api/asks'

function ask(overrides: Partial<AskDto> = {}): AskDto {
  return {
    id: 'a1',
    version: 1,
    kind: 'review-gate',
    subject: { kind: 'review-gate', id: 'g1', link: '/reviews/r1' },
    title: 'acme/widgets#7: approval gate - Lease',
    body: 'The approval gate is waiting for a person because:\n- external contract',
    actions: [
      { id: 'accept', label: 'Accept', command: '/accept', style: 'primary', needsReason: false, confirm: false, answers: true, uiOnly: false, description: null },
      { id: 'reject', label: 'Reject', command: '/reject <reason>', style: 'danger', needsReason: true, confirm: false, answers: true, uiOnly: false, description: null },
      { id: 'help', label: 'Help', command: '/help', style: 'default', needsReason: false, confirm: false, answers: false, uiOnly: false, description: null },
    ],
    allowsPrompt: true,
    recipients: [{ login: 'lee', reason: 'started the review' }],
    state: 'Open',
    answeredBy: null,
    answeredAt: null,
    answerActionId: null,
    answerText: null,
    expiresAt: null,
    escalation: 'remind',
    deferredUntil: null,
    closedReason: null,
    createdAt: '2026-12-08T09:00:00Z',
    updatedAt: '2026-12-08T09:00:00Z',
    canAct: true,
    thread: [],
    ...overrides,
  }
}

const preferences = { findingAsks: true, findingMinSeverity: 'Major', findingMaxPerRound: 3 }

describe('AsksPage', () => {
  it('lists open asks with their actions, applies a button and shows the reply and the answered state', async () => {
    const acts: unknown[] = []
    server.use(
      http.get('/api/asks', () => HttpResponse.json([ask()])),
      http.get('/api/inbox', () => HttpResponse.json([])),
      http.get('/api/asks/links', () => HttpResponse.json([])),
      http.get('/api/asks/preferences', () => HttpResponse.json(preferences)),
      http.get('/api/asks/a1', () => HttpResponse.json(ask({ state: 'Answered', canAct: false, answeredBy: 'lee', answerActionId: 'accept' }))),
      http.post('/api/asks/a1/act', async ({ request }) => {
        acts.push(await request.json())
        return HttpResponse.json({
          applied: true,
          reply: 'Gate approved by lee; the run continues.',
          ask: ask({ state: 'Answered', canAct: false, answeredBy: 'lee', answerActionId: 'accept', thread: [
            { seq: 1, at: '2026-12-08T09:05:00Z', author: 'lee', channel: 'inbox', kind: 'action', text: '/accept: Gate approved', actionId: 'accept', pending: false },
          ] }),
        })
      }),
    )

    renderWithProviders(<AsksPage />)

    expect(await screen.findByText('acme/widgets#7: approval gate - Lease')).toBeInTheDocument()
    expect(screen.getByText(/lee \(started the review\)/)).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: 'Help' })).not.toBeInTheDocument()
    await userEvent.click(screen.getByRole('button', { name: 'Accept' }))
    expect(await screen.findByText('Gate approved by lee; the run continues.')).toBeInTheDocument()
    expect(acts[0]).toMatchObject({ actionId: 'accept', version: 1, channel: 'inbox' })
    await waitFor(() => expect(screen.getByText('Answered by lee (accept)')).toBeInTheDocument())
  })

  it('asks for a reason before a reject and sends typed commands as text', async () => {
    const acts: unknown[] = []
    server.use(
      http.get('/api/asks', () => HttpResponse.json([ask()])),
      http.get('/api/inbox', () => HttpResponse.json([])),
      http.get('/api/asks/links', () => HttpResponse.json([])),
      http.get('/api/asks/preferences', () => HttpResponse.json(preferences)),
      http.get('/api/asks/a1', () => HttpResponse.json(ask())),
      http.post('/api/asks/a1/act', async ({ request }) => {
        acts.push(await request.json())
        return HttpResponse.json({ applied: false, reply: 'Asked the agent.', ask: ask() })
      }),
    )

    renderWithProviders(<AsksPage />)

    await userEvent.click(await screen.findByRole('button', { name: 'Reject' }))
    await userEvent.type(screen.getByLabelText('Why (Reject)'), 'too risky')
    await userEvent.click(screen.getAllByRole('button', { name: 'Send' })[0])
    await waitFor(() => expect(acts[0]).toMatchObject({ actionId: 'reject', reason: 'too risky' }))

    await userEvent.type(screen.getByLabelText('Command or question'), 'why is a person needed?{enter}')
    await waitFor(() => expect(acts[1]).toMatchObject({ text: 'why is a person needed?' }))
  })

  it('links a chat account with a one-time code and pauses or revokes a link', async () => {
    const puts: unknown[] = []
    const deleted: string[] = []
    server.use(
      http.get('/api/asks', () => HttpResponse.json([])),
      http.get('/api/inbox', () => HttpResponse.json([])),
      http.get('/api/asks/links', () => HttpResponse.json([{
        id: 'l1', provider: 'slack', workspace: 'T1', providerUserId: 'U1', displayName: 'Lee', conversationId: 'D1', enabled: true,
        createdAt: '2026-12-08T09:00:00Z', revokedAt: null, revokedBy: null,
      }])),
      http.post('/api/asks/links/code', () => HttpResponse.json({
        code: 'ABCD2345', expiresAt: '2026-12-08T09:10:00Z', instructions: 'Send "/link ABCD2345" to the Antiphon bot.',
      })),
      http.put('/api/asks/links/l1', async ({ request }) => {
        puts.push(await request.json())
        return HttpResponse.json({})
      }),
      http.delete('/api/asks/links/l1', () => {
        deleted.push('l1')
        return new HttpResponse(null, { status: 204 })
      }),
      http.get('/api/asks/preferences', () => HttpResponse.json(preferences)),
      http.put('/api/asks/preferences', async ({ request }) => {
        const body = await request.json() as { findingAsks?: boolean }
        puts.push(body)
        return HttpResponse.json({ ...preferences, findingAsks: body.findingAsks ?? true })
      }),
    )

    renderWithProviders(<AsksPage />)

    expect(await screen.findByText('Lee (T1)')).toBeInTheDocument()
    await userEvent.click(screen.getByRole('button', { name: 'Link a chat account' }))
    expect(await screen.findByText('Link code: ABCD2345')).toBeInTheDocument()
    expect(screen.getByText('Send "/link ABCD2345" to the Antiphon bot.')).toBeInTheDocument()
    await userEvent.click(screen.getByRole('button', { name: 'Pause delivery' }))
    await waitFor(() => expect(puts[0]).toMatchObject({ enabled: false }))
    await userEvent.click(screen.getByRole('button', { name: 'Unlink' }))
    await waitFor(() => expect(deleted).toEqual(['l1']))

    // GitHub #183 phase 3: the author opts out of findings sent as asks.
    const findingAsks = screen.getByLabelText('Send me findings on my pull requests (major and above, at most 3 per round)')
    expect(findingAsks).toBeChecked()
    await userEvent.click(findingAsks)
    await waitFor(() => expect(puts[1]).toMatchObject({ findingAsks: false }))

    // GitHub #183 phase 4: quiet hours in a time zone.
    await userEvent.type(screen.getByLabelText('Quiet hours'), '22:00-07:00')
    await userEvent.type(screen.getByLabelText('Time zone'), 'Europe/London')
    await userEvent.click(screen.getByRole('button', { name: 'Save quiet hours' }))
    await waitFor(() => expect(puts[2]).toMatchObject({ quietHours: '22:00-07:00', timeZone: 'Europe/London', digestMinutes: 0 }))

    // GitHub #284: the person opts out of the personal review chaser.
    const chasers = screen.getByTestId('ask-preferences-chasers')
    expect(chasers).toBeChecked()
    await userEvent.click(chasers)
    await waitFor(() => expect(puts[3]).toEqual({ chasers: false }))

    // GitHub #298: the person opts in to the personal review stats digest.
    const statsDigests = screen.getByTestId('ask-preferences-stats-digests')
    expect(statsDigests).not.toBeChecked()
    await waitFor(() => expect(statsDigests).toBeEnabled())
    await userEvent.click(statsDigests)
    await waitFor(() => expect(puts[4]).toEqual({ statsDigests: true }))
  })

  it('saves how findings arrive: a digest only, an own per-round cap and an own lowest severity (grill Q5)', async () => {
    const puts: unknown[] = []
    const defaults = {
      findingAsks: true, findingMinSeverity: 'Minor', findingMaxPerRound: 3, findingDelivery: 'each',
      ownFindingMinSeverity: null, ownFindingMaxPerRound: null, defaultFindingMinSeverity: 'Minor', defaultFindingMaxPerRound: 3,
    }
    server.use(
      http.get('/api/asks', () => HttpResponse.json([])),
      http.get('/api/inbox', () => HttpResponse.json([])),
      http.get('/api/asks/links', () => HttpResponse.json([])),
      http.get('/api/asks/preferences', () => HttpResponse.json(defaults)),
      http.put('/api/asks/preferences', async ({ request }) => {
        const body = await request.json() as Record<string, unknown>
        puts.push(body)
        return HttpResponse.json({ ...defaults, findingDelivery: body.findingDelivery, ownFindingMaxPerRound: body.findingMaxPerRound || null,
          findingMaxPerRound: body.findingMaxPerRound || 3 })
      }),
    )

    renderWithProviders(<AsksPage />)

    expect(await screen.findByLabelText('Send me findings on my pull requests (minor and above, at most 3 per round)')).toBeChecked()
    await userEvent.click(screen.getByRole('textbox', { name: 'Findings arrive' }))
    await userEvent.click(await screen.findByRole('option', { name: 'In a digest only' }))
    await userEvent.type(screen.getByLabelText('Per round (default 3)'), '1')
    await userEvent.click(screen.getByRole('button', { name: 'Save finding delivery' }))
    await waitFor(() => expect(puts[0]).toMatchObject({ findingDelivery: 'digest', findingMaxPerRound: 1, findingMinSeverity: '' }))
  })
})