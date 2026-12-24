import { beforeEach, describe, expect, it } from 'vitest'
import { screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { http, HttpResponse } from 'msw'
import { server } from '../../test/mocks/server'
import { renderWithProviders } from '../../test/utils'
import type { NeedsMeDto, NeedsMeItemDto } from '../../api/teamHome'
import { actionBody, apiPathOf } from '../../api/teamHome'
import { NeedsYouList } from './NeedsYouList'
import { newIds, vapidKeyBytes } from './needsMeVisuals'

const NOW = Date.parse('2026-12-12T12:00:00Z')

function decision(overrides: Partial<NeedsMeItemDto> = {}): NeedsMeItemDto {
  return {
    id: 'card:c1',
    source: 'CardDecision',
    kind: 'Decision',
    title: 'Pick a queue',
    detail: 'Kafka or Postgres for the outbox?',
    link: '/thread/c1',
    since: '2026-12-12T11:00:00Z',
    slaState: null,
    repo: null,
    team: null,
    owner: 'alice',
    audience: 'me',
    primaryAction: {
      kind: 'decide-card', label: 'Decide', method: 'POST', url: '/api/needs-me/cards/c1/decide', needsText: true,
      body: null, textField: 'answer', choiceField: null, choices: null,
    },
    actions: [],
    ...overrides,
  }
}

function needs(items: NeedsMeItemDto[], extra: Partial<NeedsMeDto> = {}): NeedsMeDto {
  return {
    login: 'alice', displayName: null, isOperator: false, teams: [], lens: 'me', items, fleet: null,
    count: items.length, generatedAt: '2026-12-12T12:00:00Z', ...extra,
  }
}

describe('GitHub #235: what needs you', () => {
  beforeEach(() => server.use(
    http.get('/api/inbox', () => HttpResponse.json([])),
    http.get('/api/push/config', () => HttpResponse.json({ enabled: false, publicKey: null })),
  ))

  it('lists an item with its inline action and sends the answer to the action endpoint', async () => {
    const item = decision()
    item.actions = [item.primaryAction]
    let posted: unknown = null
    server.use(
      http.get('/api/needs-me', () => HttpResponse.json(needs([item]))),
      http.post('/api/needs-me/cards/c1/decide', async ({ request }) => {
        posted = await request.json()
        return HttpResponse.json({})
      }),
    )
    renderWithProviders(<NeedsYouList now={NOW} />)
    const row = await screen.findByTestId('needs-you-row-card:c1')
    expect(within(row).getByText('Pick a queue')).toBeInTheDocument()
    expect(within(row).getByText('1h')).toBeInTheDocument()
    await userEvent.type(within(row).getByRole('textbox', { name: 'Your answer (Pick a queue)' }), 'Postgres outbox')
    await userEvent.click(within(row).getByRole('button', { name: 'Send' }))
    await waitFor(() => expect(posted).toEqual({ answer: 'Postgres outbox' }))
  })

  it('says nothing needs you when the list is empty and has no machines for non-operators', async () => {
    server.use(http.get('/api/needs-me', () => HttpResponse.json(needs([]))))
    renderWithProviders(<NeedsYouList now={NOW} />)
    expect(await screen.findByText(/^Nothing needs you right now\./)).toBeInTheDocument()
    expect(screen.queryByTestId('needs-you-machines')).not.toBeInTheDocument()
  })

  it('asks the server for the chosen lens', async () => {
    const lenses: string[] = []
    server.use(
      http.get('/api/needs-me', ({ request }) => {
        const lens = new URL(request.url).searchParams.get('lens') ?? ''
        lenses.push(lens)
        return HttpResponse.json(needs([], { lens: lens as NeedsMeDto['lens'] }))
      }),
    )
    window.localStorage.removeItem('antiphon.needsMe.lens')
    renderWithProviders(<NeedsYouList now={NOW} />)
    await screen.findByText(/^Nothing needs you right now\./)
    await userEvent.click(screen.getByText('My team'))
    await waitFor(() => expect(lenses).toContain('team'))
    expect(lenses[0]).toBe('me')
    window.localStorage.removeItem('antiphon.needsMe.lens')
  })

  it('builds the action body from the fixed body, the choice and the text', () => {
    const action = {
      kind: 'answer-ask', label: 'Answer', method: 'POST', url: '/api/asks/a1/act', needsText: false,
      body: { version: 4, channel: 'inbox' }, textField: 'reason', choiceField: 'actionId', choices: [],
    }
    expect(actionBody(action, { choice: 'reject', text: '  too risky ' })).toEqual({ version: 4, channel: 'inbox', actionId: 'reject', reason: 'too risky' })
    expect(apiPathOf('/api/asks/a1/act')).toBe('/asks/a1/act')
  })

  it('only new ids notify, and the first read is the baseline', () => {
    expect(newIds(null, ['a'])).toEqual([])
    expect(newIds(['a'], ['a', 'b'])).toEqual(['b'])
    expect(Array.from(vapidKeyBytes('AQID'))).toEqual([1, 2, 3])
  })
})
